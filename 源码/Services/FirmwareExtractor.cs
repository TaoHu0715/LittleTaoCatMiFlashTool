using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>
/// 分区提取：payload.bin → payload-dumper-go；super.img → lpunpack/lpdumps。
/// 不再依赖 romx。
/// </summary>
public static class FirmwareExtractor
{
    public sealed record PartInfo(string Name, string Size);

    private static string ToolsDir => Path.Combine(AppContext.BaseDirectory, "tools");
    private static string Pdg => Path.Combine(ToolsDir, "payload-dumper", "payload-dumper-go.exe");
    private static string LpDir => Path.Combine(ToolsDir, "lpunpack");

    // ---------- payload.bin ----------

    public static async Task<List<PartInfo>> ListPayloadAsync(string file, Action<string> log, CancellationToken ct)
    {
        var payload = await ResolvePayloadAsync(file, log, ct);
        if (payload is null) return new();
        try
        {
            // -m 机器可读：每行 "name:size(KiB)"，避开人类可读输出的表头行干扰
            var outp = await RunCaptureAsync(Pdg, new[] { "-m", "-l", payload }, log, ct);
            if (outp is null) return new();

            var list = new List<PartInfo>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in outp.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                var m = Regex.Match(line, @"^(.+):(\d+)$");
                if (!m.Success) continue;
                var name = m.Groups[1].Value;
                // 防重复项：ItemsControl 含重复项会让 UIA 遍历进入 UiaNodeTraverser 死循环 (microsoft-ui-xaml#11226)
                if (!seen.Add(name)) continue;
                var kib = long.Parse(m.Groups[2].Value);
                list.Add(new PartInfo(name, kib > 0 ? PayloadFormat.FormatSize(kib * 1024) : ""));
            }
            return list;
        }
        finally { CleanupOtaTemp(payload); }
    }

    public static async Task<bool> ExtractPayloadAsync(string file, IReadOnlyList<string> parts, string outDir, Action<string> log, CancellationToken ct)
    {
        var payload = await ResolvePayloadAsync(file, log, ct);
        if (payload is null) return false;
        try
        {
            Directory.CreateDirectory(outDir);
            var args = new List<string> { "-o", outDir };
            if (parts.Count > 0) { args.Add("-p"); args.Add(string.Join(",", parts)); }
            args.Add(payload);
            var rc = await RunAsync(Pdg, args, log, ct);
            return rc == 0;
        }
        finally { CleanupOtaTemp(payload); }
    }

    /// <summary>用完删掉 ResolvePayloadAsync 解出的临时 OTA 目录（payload.bin 动辄 1-2GB，不能留在 %TEMP%）。</summary>
    private static void CleanupOtaTemp(string payloadPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(payloadPath);
            if (dir is not null && Path.GetFileName(dir).StartsWith("ota_", StringComparison.Ordinal))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    /// <summary>如果给的是 OTA zip，先解出 payload.bin 到临时目录。</summary>
    private static async Task<string?> ResolvePayloadAsync(string file, Action<string> log, CancellationToken ct)
    {
        if (file.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) return file;
        if (!file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return file;
        try
        {
            // 顺手清掉历史残留（崩溃/强杀留下的 ota_* 目录），超过 1 天的都算垃圾
            try
            {
                var cutoff = DateTime.UtcNow - TimeSpan.FromDays(1);
                foreach (var d in Directory.GetDirectories(Path.GetTempPath(), "ota_*"))
                    if (Directory.GetLastWriteTimeUtc(d) < cutoff)
                        Directory.Delete(d, recursive: true);
            }
            catch { }

            log("[*] 从 OTA zip 提取 payload.bin…");
            var dir = Path.Combine(Path.GetTempPath(), "ota_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            await Task.Run(() =>
            {
                using var zip = ZipFile.OpenRead(file);
                var e = zip.Entries.FirstOrDefault(x => x.Name.Equals("payload.bin", StringComparison.OrdinalIgnoreCase));
                e?.ExtractToFile(Path.Combine(dir, "payload.bin"), true);
            }, ct);
            var p = Path.Combine(dir, "payload.bin");
            if (File.Exists(p)) { log($"[+] 已解出: {p}"); return p; }
            log("[-] zip 内未找到 payload.bin");
            return null;
        }
        catch (OperationCanceledException) { throw; } // 取消不能报成「解压失败」；残留 ota_* 由历史清理兜底
        catch (Exception ex) { log($"[-] 解压 OTA zip 失败: {ex.Message}"); return null; }
    }

    // ---------- super.img ----------

    public static async Task<List<PartInfo>> ListSuperAsync(string file, Action<string> log, CancellationToken ct)
    {
        var super = await ResolveSuperAsync(file, log, ct);
        if (super is null) return new();
        try
        {
            var outp = await RunCaptureAsync(Path.Combine(LpDir, "lpdumps.exe"), new[] { "-j", super }, log, ct);
            if (outp is null) return new();

            var list = new List<PartInfo>();
            try
            {
                using var doc = JsonDocument.Parse(outp);
                if (doc.RootElement.TryGetProperty("partitions", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in arr.EnumerateArray())
                    {
                        var name = p.TryGetProperty("name", out var ne) ? ne.GetString() ?? "" : "";
                        var size = p.TryGetProperty("size", out var se) ? se.ValueKind == JsonValueKind.Number ? se.GetInt64().ToString() : se.ToString() : "";
                        if (name.Length > 0) list.Add(new PartInfo(name, size));
                    }
                }
            }
            catch (Exception ex) { log($"[-] 解析 lpdumps JSON 失败: {ex.Message}"); }
            return list;
        }
        finally { CleanupSuperTemp(file, super); } // 转出的 _raw.img 用完即删，不让用户固件目录膨胀几 GB
    }

    public static async Task<bool> ExtractSuperAsync(string file, IReadOnlyList<string> parts, string outDir, Action<string> log, CancellationToken ct)
    {
        var super = await ResolveSuperAsync(file, log, ct);
        if (super is null) return false;
        try
        {
            Directory.CreateDirectory(outDir);
            var args = new List<string>();
            foreach (var p in parts) { args.Add("-p"); args.Add(p); }
            args.Add(super);
            args.Add(outDir);
            var rc = await RunAsync(Path.Combine(LpDir, "lpunpack.exe"), args, log, ct);
            return rc == 0;
        }
        finally { CleanupSuperTemp(file, super); } // 转出的 _raw.img 用完即删，不让用户固件目录膨胀几 GB
    }

    /// <summary>sparse 镜像先转成 raw（simg2img）。</summary>
    private static async Task<string?> ResolveSuperAsync(string file, Action<string> log, CancellationToken ct)
    {
        try
        {
            var magic = new byte[4];
            using (var fs = File.OpenRead(file)) { if (fs.Read(magic, 0, 4) < 4) return file; }
            if (BitConverter.ToUInt32(magic, 0) != 0xED26FF3A) return file;

            var raw = Path.Combine(Path.GetDirectoryName(file) ?? ".", Path.GetFileNameWithoutExtension(file) + "_raw.img");
            // 快路径：上次转换的 raw 还在（上次异常没走到清理）就直接复用，几 GB 的转换不重来
            if (File.Exists(raw) && new FileInfo(raw).Length > 0) return raw;

            log("[*] 检测到 sparse 镜像，转换为 raw…");
            var rc = await RunAsync(Path.Combine(LpDir, "simg2img.exe"), new[] { file, raw }, log, ct);
            if (rc != 0 || !File.Exists(raw)) { log("[-] sparse 转换失败"); return null; }
            return raw;
        }
        catch (OperationCanceledException) { throw; } // 取消不能打「sparse 检测失败」日志后当普通失败
        catch (Exception ex) { log($"[-] sparse 检测失败: {ex.Message}"); return file; }
    }

    /// <summary>用完删掉 ResolveSuperAsync 转出的 _raw.img（数 GB，不能留在用户固件目录）；
    /// 原图直接返回（未转换）时不动。</summary>
    private static void CleanupSuperTemp(string orig, string resolved)
    {
        try
        {
            if (!string.Equals(orig, resolved, StringComparison.OrdinalIgnoreCase) && File.Exists(resolved))
                File.Delete(resolved);
        }
        catch { }
    }

    // ---------- 进程封装 ----------

    private static async Task<int> RunAsync(string exe, IReadOnlyList<string> args, Action<string> log, CancellationToken ct)
    {
        if (!File.Exists(exe)) { log($"[-] 未找到 {Path.GetFileName(exe)}"); return -1; }
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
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

    private static async Task<string?> RunCaptureAsync(string exe, IReadOnlyList<string> args, Action<string> log, CancellationToken ct)
    {
        if (!File.Exists(exe)) { log($"[-] 未找到 {Path.GetFileName(exe)}"); return null; }
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = new Process { StartInfo = psi };
        p.Start();
        var sb = new StringBuilder();
        var t1 = Task.Run(async () => { string? l; while ((l = await p.StandardOutput.ReadLineAsync()) is not null) sb.AppendLine(l); });
        var t2 = Task.Run(async () => { string? l; while ((l = await p.StandardError.ReadLineAsync()) is not null) log(l); });
        // 先等进程退出（唯一能感知取消的一步），退出后再收干净输出：
        // 泵任务要等子进程关管道（即退出）才完成，顺序反了取消在子进程运行期间完全失效
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        await Task.WhenAll(t1, t2);
        return p.ExitCode == 0 ? sb.ToString() : null;
    }
}
