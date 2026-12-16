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
    public sealed record Variant(string Name, string Desc)
    {
        public FlashScriptAnalysis? Analysis { get; init; }
    }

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

    public static string DescribeVariant(string batPath) => FlashScriptAnalyzer.AnalyzeToolInvocation(batPath).Description;

    private static Variant CreateVariant(string name, FlashScriptAnalysis analysis) =>
        new(name, analysis.Description) { Analysis = analysis };

    /// <summary>列出刷入方式。src 可为 fastboot 包 zip，或已解压目录 / 单个 bat。</summary>
    public static List<Variant> ListVariants(string src, Action<string> log)
    {
        var list = new List<Variant>();
        try
        {
            if (src.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                if (!File.Exists(src)) return list;
                var directory = Path.GetDirectoryName(Path.GetFullPath(src))!;
                list.AddRange(ListVariants(directory, log));
                var name = Path.GetFileName(src);
                if (!list.Any(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    list.Add(CreateVariant(name, FlashScriptAnalyzer.AnalyzeToolInvocation(src)));
                return list.OrderBy(VariantOrder).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
            if (src.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(src);
                var scripts = zip.Entries.Where(e =>
                {
                    var name = Path.GetFileName(e.FullName);
                    return name.StartsWith("flash_", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
                }).GroupBy(e => Path.GetFileName(e.FullName), StringComparer.OrdinalIgnoreCase);
                foreach (var group in scripts)
                {
                    if (group.Count() != 1)
                    {
                        log($"[-] 压缩包中存在多个同名脚本 {group.Key}，无法确定执行对象，请解压后选择具体脚本");
                        continue;
                    }
                    var entry = group.Single();
                    list.Add(CreateVariant(group.Key, FlashScriptAnalyzer.AnalyzeArchiveToolInvocation(zip, entry)));
                }
                return list.OrderBy(VariantOrder).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
            if (Directory.Exists(src))
            {
                foreach (var f in Directory.GetFiles(src, "flash_*.bat"))
                    list.Add(CreateVariant(Path.GetFileName(f), FlashScriptAnalyzer.AnalyzeToolInvocation(f)));
                return list.OrderBy(VariantOrder).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }
        catch (Exception ex) { log($"[-] 读取刷入方式失败: {ex.Message}"); }
        return list;
    }

    private static int VariantOrder(Variant variant) =>
        variant.Analysis is { HasRelock: true } ? 3 :
        variant.Analysis is not { IsComplete: true } ? 2 : variant.Analysis.HasDataWipe ? 1 : 0;

    /// <summary>已解压包的最终脚本路径，发现、检查、分析和执行共用同一选择。</summary>
    public static string ResolveScriptPath(string src, string variant)
    {
        if (string.IsNullOrWhiteSpace(variant) || Path.GetFileName(variant) != variant ||
            variant.Contains('\\') || variant.Contains('/') || !variant.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择有效的线刷脚本文件名", nameof(variant));
        var directory = src.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(Path.GetFullPath(src))! : Path.GetFullPath(src);
        return Path.Combine(directory, variant);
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
            try
            {
                using (var archive = ZipFile.OpenRead(src))
                {
                    var count = archive.Entries.Count(entry =>
                        Path.GetFileName(entry.FullName).Equals(variant, StringComparison.OrdinalIgnoreCase));
                    if (count != 1)
                    {
                        log(count == 0 ? $"[-] 压缩包中未找到脚本 {variant}" :
                            $"[-] 压缩包中存在多个同名脚本 {variant}，已停止，请解压后选择具体脚本");
                        return false;
                    }
                }
                await Task.Run(() => ZipFile.ExtractToDirectory(src, workDir, true), ct);
            }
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
            var matches = Directory.GetFiles(workDir, variant, SearchOption.AllDirectories);
            if (matches.Length > 1)
            {
                log($"[-] 压缩包中存在多个同名脚本 {variant}，已停止，请解压后选择具体脚本");
                try { Directory.Delete(workDir, true); } catch { }
                return false;
            }
            batPath = matches.SingleOrDefault() ?? Path.Combine(workDir, variant);
        }
        else
        {
            batPath = ResolveScriptPath(src, variant);
            workDir = Path.GetDirectoryName(batPath) ?? ".";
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
            // cmd has its own quoting rules; stdin from NUL keeps pause/read noninteractive in ConPTY.
            var psi = ProcessRunner.CreateStartInfo("cmd.exe", Array.Empty<string>(),
                Path.GetDirectoryName(batPath) ?? workDir, BatEncoding);
            psi.Arguments = $"/d /s /c \"\"{batPath}\" <nul\"";
            psi.RedirectStandardInput = true;
            var currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            psi.Environment["PATH"] = platformTools + ";" + currentPath;
            ProcessRunner.ConfigurePlatformToolsEnvironment(psi);

            var reportedFailure = 0;
            void OnLine(string line)
            {
                if (FastbootProgress.IsFailureLine(line)) Interlocked.Exchange(ref reportedFailure, 1);
                log(line);
                progress?.OnLine(line); // 阶段行喂给进度解析器（脚本 echo 的杂行会被它忽略）
            }
            int exitCode;
            try { exitCode = await ProcessRunner.RunWithConsoleAsync(psi, OnLine, ct); }
            catch (OperationCanceledException) { progress?.End(false); throw; }

            var ok = exitCode == 0 && reportedFailure == 0;
            progress?.End(ok);
            if (ok) { log("[+] 脚本执行完成"); return true; }
            log(reportedFailure != 0 ? $"[-] fastboot 报告失败（脚本退出码 {exitCode}），请检查日志" : $"[-] 脚本退出码 {exitCode}");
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
        var psi = ProcessRunner.CreateStartInfo(exe, args, encoding: Encoding.UTF8);
        return await ProcessRunner.RunAsync(psi, log, log, ct);
    }
}
