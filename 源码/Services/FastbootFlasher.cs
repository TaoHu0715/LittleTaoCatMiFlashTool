using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>
/// 线刷：解压 fastboot 包后直接调用官方 flash_*.bat（把自带 platform-tools 加进 PATH），
/// 卡刷用 adb sideload。不再依赖 romx。
/// </summary>
public static class FastbootFlasher
{
    public sealed record Variant(string Name, string Desc);

    /// <summary>
    /// 小米官方 flash_*.bat 的输出走系统 ANSI 代码页（中文系统 = GBK）。
    /// .NET Core 里 Encoding.Default 是 UTF-8，直接用会把中文日志读成乱码；
    /// 这里按系统 ANSI 解码（进度 [prog]/OKAY 等 ASCII 标记不受影响）。
    /// </summary>
    private static readonly Encoding BatEncoding = CreateBatEncoding();

    private static Encoding CreateBatEncoding()
    {
        try
        {
            Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
        }
        catch { return Encoding.UTF8; }
    }

    public static string DescribeVariant(string batName)
    {
        var n = batName.ToLowerInvariant();
        if (n.Contains("except_storage") || n.Contains("except-storage")) return "保留数据";
        if (n.Contains("lock")) return "清除数据 + 回锁";
        if (n.Contains("all")) return "清除数据";
        return "刷入";
    }

    /// <summary>列出刷入方式。src 可为 fastboot 包 zip，或已解压目录 / 单个 bat。</summary>
    public static List<Variant> ListVariants(string src, Action<string> log)
    {
        var list = new List<Variant>();
        try
        {
            if (src.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new Variant(Path.GetFileName(src), DescribeVariant(Path.GetFileName(src))));
                return list;
            }
            if (src.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(src);
                foreach (var e in zip.Entries)
                {
                    var name = Path.GetFileName(e.FullName);
                    if (name.StartsWith("flash_", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                        list.Add(new Variant(name, DescribeVariant(name)));
                }
                return list.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
            if (Directory.Exists(src))
            {
                foreach (var f in Directory.GetFiles(src, "flash_*.bat"))
                    list.Add(new Variant(Path.GetFileName(f), DescribeVariant(Path.GetFileName(f))));
                return list.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }
        catch (Exception ex) { log($"[-] 读取刷入方式失败: {ex.Message}"); }
        return list;
    }

    /// <summary>执行线刷：直接调用官方 flash_*.bat（用自带 fastboot）。返回是否成功。
    /// progress 非空时：预扫刷写总量并把脚本/子进程的每一行喂给它做实时进度。</summary>
    public static async Task<bool> FlashAsync(string src, string variant, Action<string> log, CancellationToken ct,
        FastbootProgress? progress = null)
    {
        var platformTools = Path.Combine(AppContext.BaseDirectory, "tools", "platform-tools");
        if (!File.Exists(Path.Combine(platformTools, "fastboot.exe")))
        {
            log("[-] 未找到 tools\\platform-tools\\fastboot.exe");
            return false;
        }

        string workDir;
        string batPath;
        if (src.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            workDir = Path.Combine(Path.GetTempPath(), "fbflash_" + Guid.NewGuid().ToString("N"));
            log("[*] 解压线刷包到临时目录…");
            try { await Task.Run(() => ZipFile.ExtractToDirectory(src, workDir, true), ct); }
            catch (OperationCanceledException)
            {
                // 取消不能吞成「解压失败」；半解压的临时目录（几 GB）顺手清掉
                try { Directory.Delete(workDir, true); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                log($"[-] 解压失败: {ex.Message}");
                try { Directory.Delete(workDir, true); } catch { }
                return false;
            }
            batPath = Directory.GetFiles(workDir, variant, SearchOption.AllDirectories).FirstOrDefault()
                      ?? Path.Combine(workDir, variant);
        }
        else if (src.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            batPath = src;
            workDir = Path.GetDirectoryName(src) ?? ".";
        }
        else
        {
            workDir = src;
            batPath = Path.Combine(src, variant);
        }

        try
        {
            // 缺 bat 检查放进 try：zip 分支的临时目录由 finally 统一清理
            if (!File.Exists(batPath)) { log($"[-] 未找到脚本: {batPath}"); return false; }

            // 进度总量预扫：先从 bat 抓 flash 引用的镜像（准），抓不到退回目录全部镜像
            //（线刷包目录≈将刷入集合；预扫只影响进度条速度，不影响任何判定）
            if (progress is not null)
            {
                var total = PrescanImageBytes(workDir, batPath);
                if (total > 0) progress.SetKnownTotal(total);
            }

            log($"[*] 执行官方脚本: {Path.GetFileName(batPath)}（用自带 fastboot）…");
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                WorkingDirectory = Path.GetDirectoryName(batPath) ?? workDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                StandardOutputEncoding = BatEncoding,
                StandardErrorEncoding = BatEncoding
            };
            // ArgumentList 代替手工拼引号：路径含空格/尾随反斜杠不再破坏命令行
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(batPath);
            var currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            psi.Environment["PATH"] = platformTools + ";" + currentPath;

            using var proc = new Process { StartInfo = psi };
            proc.Start();
            try { proc.StandardInput.Close(); } catch { } // 若脚本含 pause，读到 EOF 直接返回

            async Task PumpAsync(StreamReader reader)
            {
                string? l;
                while ((l = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    log(l);
                    progress?.OnLine(l); // 阶段行喂给进度解析器（脚本 echo 的杂行会被它忽略）
                }
            }
            var t1 = Task.Run(() => PumpAsync(proc.StandardOutput));
            var t2 = Task.Run(() => PumpAsync(proc.StandardError));
            // 先等进程退出（唯一能感知取消的一步），退出后再收干净输出：
            // 泵任务要等子进程关管道（即退出）才完成，顺序反了取消在子进程运行期间完全失效
            try { await proc.WaitForExitAsync(ct); }
            catch (OperationCanceledException) { try { proc.Kill(true); } catch { } progress?.End(false); throw; }
            await Task.WhenAll(t1, t2);

            var ok = proc.ExitCode == 0;
            progress?.End(ok);
            if (ok) { log("[+] 脚本执行完成"); return true; }
            log($"[-] 脚本退出码 {proc.ExitCode}");
            return false;
        }
        finally
        {
            if (src.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }
    }

    /// <summary>
    /// 预扫线刷脚本将写入的镜像总字节（进度条分母）：
    /// 先从 bat 文本抓 "flash &lt;分区&gt; &lt;文件&gt;" 引用的镜像（更准），一条都没抓到
    /// 再退回目录内全部镜像文件之和（线刷包目录≈将刷入集合）。
    /// 预扫只决定进度条快慢，不影响任何成功判定；解析失败返回 0 → 调用方退回不确定态。
    /// </summary>
    public static long PrescanImageBytes(string workDir, string batPath)
    {
        try
        {
            long total = 0;
            var hits = 0;
            var text = File.ReadAllText(batPath);
            // 形如：fastboot flash boot boot.img / %FASTBOOT% flash boot boot.img /
            // call :flash boot boot.img —— 取 flash 后第二个词（文件名，允许带引号）
            foreach (Match m in Regex.Matches(text,
                         @"flash\s+\S+\s*""?([^\s""&|<>]+\.(?:img|bin|elf|mbn))""?",
                         RegexOptions.IgnoreCase))
            {
                var rel = m.Groups[1].Value;
                var path = Path.IsPathRooted(rel) ? rel : Path.Combine(workDir, rel);
                if (!File.Exists(path))
                {
                    // 脚本里常是纯文件名，实际在子目录
                    var found = Directory.EnumerateFiles(workDir, Path.GetFileName(rel),
                        SearchOption.AllDirectories).FirstOrDefault();
                    if (found is null) continue;
                    path = found;
                }
                total += new FileInfo(path).Length;
                hits++;
            }
            if (hits > 0) return total;

            foreach (var ext in new[] { "*.img", "*.bin", "*.elf", "*.mbn" })
                foreach (var f in Directory.EnumerateFiles(workDir, ext, SearchOption.AllDirectories))
                    total += new FileInfo(f).Length;
            return total;
        }
        catch { return 0; }
    }

    /// <summary>fastboot update 的 zip：镜像条目字节和（update 内部解包刷入的就是这些）。</summary>
    public static long PrescanZipImageBytes(string zip)
    {
        try
        {
            using var z = ZipFile.OpenRead(zip);
            return z.Entries
                .Where(e => e.FullName.EndsWith(".img", StringComparison.OrdinalIgnoreCase)
                         || e.FullName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                .Sum(e => e.Length);
        }
        catch { return 0; }
    }

    /// <summary>adb sideload 卡刷。</summary>
    public static async Task<bool> SideloadAsync(string zip, Action<string> log, CancellationToken ct)
    {
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { log("[-] 未找到 adb.exe"); return false; }
        log("[*] adb sideload 开始（耗时较长，请勿断开）…");
        var rc = await RunAsync(adb, new List<string> { "sideload", zip }, log, ct);
        return rc == 0;
    }

    private static async Task<int> RunAsync(string exe, IReadOnlyList<string> args, Action<string> log, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = new Process { StartInfo = psi };
        p.Start();
        var t1 = Task.Run(async () => { string? l; while ((l = await p.StandardOutput.ReadLineAsync()) is not null) log(l); });
        var t2 = Task.Run(async () => { string? l; while ((l = await p.StandardError.ReadLineAsync()) is not null) log(l); });
        // 先等进程退出（唯一能感知取消的一步），退出后再收干净输出：
        // 泵任务要等子进程关管道（即退出）才完成，顺序反了取消在子进程运行期间完全失效
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        await Task.WhenAll(t1, t2);
        return p.ExitCode;
    }
}
