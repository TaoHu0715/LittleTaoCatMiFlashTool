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

        var outp = await RunCaptureAsync(Pdg, new[] { "-l", payload }, log, ct);
        if (outp is null) return new();

        var list = new List<PartInfo>();
        foreach (var raw in outp.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("Total", StringComparison.OrdinalIgnoreCase)) continue;
            // 兼容 "name: size" / "name  size" / "name"
            var m = Regex.Match(line, @"^([A-Za-z0-9_.\-]+)\s*[:\s]\s*([0-9.]+\s*[KMGT]?i?B)?", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var name = m.Groups[1].Value;
                var size = m.Groups[2].Success ? m.Groups[2].Value.Trim() : "";
                list.Add(new PartInfo(name, size));
            }
        }
        return list;
    }

    public static async Task<bool> ExtractPayloadAsync(string file, IReadOnlyList<string> parts, string outDir, Action<string> log, CancellationToken ct)
    {
        var payload = await ResolvePayloadAsync(file, log, ct);
        if (payload is null) return false;
        Directory.CreateDirectory(outDir);
        var args = new List<string> { "-o", outDir };
        if (parts.Count > 0) { args.Add("-p"); args.Add(string.Join(",", parts)); }
        args.Add(payload);
        var rc = await RunAsync(Pdg, args, log, ct);
        return rc == 0;
    }

    /// <summary>如果给的是 OTA zip，先解出 payload.bin 到临时目录。</summary>
    private static async Task<string?> ResolvePayloadAsync(string file, Action<string> log, CancellationToken ct)
    {
        if (file.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) return file;
        if (!file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return file;
        try
        {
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
        catch (Exception ex) { log($"[-] 解压 OTA zip 失败: {ex.Message}"); return null; }
    }

    // ---------- super.img ----------

    public static async Task<List<PartInfo>> ListSuperAsync(string file, Action<string> log, CancellationToken ct)
    {
        var super = await ResolveSuperAsync(file, log, ct);
        if (super is null) return new();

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

    public static async Task<bool> ExtractSuperAsync(string file, IReadOnlyList<string> parts, string outDir, Action<string> log, CancellationToken ct)
    {
        var super = await ResolveSuperAsync(file, log, ct);
        if (super is null) return false;
        Directory.CreateDirectory(outDir);
        var args = new List<string>();
        foreach (var p in parts) { args.Add("-p"); args.Add(p); }
        args.Add(super);
        args.Add(outDir);
        var rc = await RunAsync(Path.Combine(LpDir, "lpunpack.exe"), args, log, ct);
        return rc == 0;
    }

    /// <summary>sparse 镜像先转成 raw（simg2img）。</summary>
    private static async Task<string?> ResolveSuperAsync(string file, Action<string> log, CancellationToken ct)
    {
        try
        {
            var magic = new byte[4];
            using (var fs = File.OpenRead(file)) { if (fs.Read(magic, 0, 4) < 4) return file; }
            if (BitConverter.ToUInt32(magic, 0) != 0xED26FF3A) return file;

            log("[*] 检测到 sparse 镜像，转换为 raw…");
            var raw = Path.Combine(Path.GetDirectoryName(file) ?? ".", Path.GetFileNameWithoutExtension(file) + "_raw.img");
            var rc = await RunAsync(Path.Combine(LpDir, "simg2img.exe"), new[] { file, raw }, log, ct);
            if (rc != 0 || !File.Exists(raw)) { log("[-] sparse 转换失败"); return null; }
            return raw;
        }
        catch (Exception ex) { log($"[-] sparse 检测失败: {ex.Message}"); return file; }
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
        try { await Task.WhenAll(t1, t2); await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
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
        try { await Task.WhenAll(t1, t2); await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        return p.ExitCode == 0 ? sb.ToString() : null;
    }
}
