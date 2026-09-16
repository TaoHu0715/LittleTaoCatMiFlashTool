using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace RomExtractor.Services;

/// <summary>
/// 线刷：解压 fastboot 包后直接调用官方 flash_*.bat（把自带 platform-tools 加进 PATH），
/// 卡刷用 adb sideload。不再依赖 romx。
/// </summary>
public static class FastbootFlasher
{
    public sealed record Variant(string Name, string Desc);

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

    /// <summary>执行线刷：直接调用官方 flash_*.bat（用自带 fastboot）。返回是否成功。</summary>
    public static async Task<bool> FlashAsync(string src, string variant, Action<string> log, CancellationToken ct)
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
            catch (Exception ex) { log($"[-] 解压失败: {ex.Message}"); return false; }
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

        if (!File.Exists(batPath)) { log($"[-] 未找到脚本: {batPath}"); return false; }

        log($"[*] 执行官方脚本: {Path.GetFileName(batPath)}（用自带 fastboot）…");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c \"" + batPath + "\"",
                WorkingDirectory = Path.GetDirectoryName(batPath) ?? workDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.Default,
                StandardErrorEncoding = Encoding.Default
            };
            var currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            psi.Environment["PATH"] = platformTools + ";" + currentPath;

            using var proc = new Process { StartInfo = psi };
            proc.Start();
            try { proc.StandardInput.Close(); } catch { } // 若脚本含 pause，读到 EOF 直接返回

            var t1 = Task.Run(async () => { string? l; while ((l = await proc.StandardOutput.ReadLineAsync()) is not null) log(l); });
            var t2 = Task.Run(async () => { string? l; while ((l = await proc.StandardError.ReadLineAsync()) is not null) log(l); });
            try { await Task.WhenAll(t1, t2); await proc.WaitForExitAsync(ct); }
            catch (OperationCanceledException) { try { proc.Kill(true); } catch { } throw; }

            if (proc.ExitCode == 0) { log("[+] 脚本执行完成"); return true; }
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
        try { await Task.WhenAll(t1, t2); await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        return p.ExitCode;
    }
}
