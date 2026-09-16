using System.Diagnostics;
using System.Text;

namespace RomExtractor.Services;

/// <summary>内置 adb/fastboot 工具定位与运行。</summary>
public static class AndroidTools
{
    /// <summary>
    /// 按设备缓存的 su 风格："0"=KernelSU风格(su 0 cmd), "c"=Magisk风格(su -c "cmd")。
    /// 必须按设备分开缓存：不同机型可能分别是 KernelSU / Magisk，共用一份会导致命令静默失败。
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _suStyles = new();

    /// <summary>按设备取缓存键。spfx 形如 "-s &lt;serial&gt; "，天然带设备标识。</summary>
    private static string DeviceKey(string spfx)
    {
        var k = (spfx ?? "").Trim();
        return k.Length == 0 ? "default" : k;
    }

    /// <summary>已缓存的 su 风格；未检测过返回 null。</summary>
    public static string? CachedSuStyle(string spfx)
        => _suStyles.TryGetValue(DeviceKey(spfx), out var s) ? s : null;

    /// <summary>检测 su 风格并返回命令前缀。su 0 = KernelSU, su -c = Magisk。按设备（spfx）分别缓存。</summary>
    public static async Task<string> DetectSuPrefix(string adb, string spfx)
    {
        var key = DeviceKey(spfx);
        if (_suStyles.TryGetValue(key, out var cached))
            return cached == "0" ? "su 0 " : "su -c ";

        var style = await DetectSuStyleAsync(adb, spfx);
        _suStyles[key] = style;
        return style == "0" ? "su 0 " : "su -c ";
    }

    private static async Task<string> DetectSuStyleAsync(string adb, string spfx)
    {
        // 先测试 su 0（KernelSU 风格）
        var test0 = await RunToolLines(adb, $"{spfx}shell su 0 id", timeout: TimeSpan.FromSeconds(5));
        if (test0.Any(l => l.Contains("uid=0", StringComparison.OrdinalIgnoreCase)))
            return "0";

        // 再测试 su -c（Magisk 风格）
        var testC = await RunToolLines(adb, $"{spfx}shell su -c id", timeout: TimeSpan.FromSeconds(5));
        if (testC.Any(l => l.Contains("uid=0", StringComparison.OrdinalIgnoreCase)))
            return "c";

        // 都不行，默认 su 0
        return "0";
    }

    /// <summary>把一条 shell 命令整体包成 su 调用，正确处理命令里的引号。</summary>
    public static string SuShell(string suPrefix, string command)
    {
        var esc = (command ?? "").Replace("\"", "\\\"");
        return suPrefix.StartsWith("su 0", StringComparison.Ordinal)
            ? $"su 0 sh -c \"{esc}\""
            : $"su -c \"{esc}\"";
    }

    /// <summary>构建 su 命令。auto 模式自动检测风格；否则按指定风格。</summary>
    public static string SuCommand(string spfx, string command, bool autoDetect = false, string? style = null)
    {
        // 未显式指定风格时优先用该设备已检测出的风格，避免套用别的机型的 su 习惯
        var s = style ?? CachedSuStyle(spfx) ?? "0";
        return s == "0"
            ? $"{spfx}shell su 0 {command}"
            : $"{spfx}shell su -c \"{command}\"";
    }

    /// <summary>清除 su 风格缓存。传 spfx 只清该设备，不传则全清（设备切换/重新授权后调用）。</summary>
    public static void ResetSuStyle(string? spfx = null)
    {
        if (spfx is null) _suStyles.Clear();
        else _suStyles.TryRemove(DeviceKey(spfx), out _);
    }
    public static string? ToolPath(string exe)
    {
        var baseDir = Path.Combine(AppContext.BaseDirectory, "tools", "platform-tools");
        var path = Path.Combine(baseDir, exe);
        return File.Exists(path) ? path : null;
    }

    /// <summary>RunToolLines / RunToolRaw / RunToolStreaming 共用的进程启动参数。</summary>
    private static ProcessStartInfo BuildPsi(string exe, string args) => new()
    {
        FileName = exe,
        Arguments = args,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8
    };

    /// <summary>等待进程退出；超时或取消都会尽力杀掉整个进程树后再抛出。</summary>
    private static async Task WaitExitAsync(Process proc, string exe, string args,
        CancellationToken ct, TimeSpan? timeout)
    {
        try
        {
            var waitTask = proc.WaitForExitAsync(ct);
            if (timeout is TimeSpan t)
            {
                if (await Task.WhenAny(waitTask, Task.Delay(t)) != waitTask)
                {
                    try { proc.Kill(true); } catch { }
                    throw new TimeoutException($"命令执行超时（{t.TotalSeconds:0} 秒）: {exe} {args}");
                }
            }
            await waitTask;
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(true); } catch { }
            throw;
        }
    }

    public static async Task<List<string>> RunToolLines(string exe, string args,
        CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(BuildPsi(exe, args));
        if (proc is null) return new List<string>();
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        await WaitExitAsync(proc, exe, args, ct, timeout);
        sw.Stop();
        var text = (await outTask) + "\n" + (await errTask);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                   .Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        try { EncryptedLogger.LogCommand($"{exe} {args}", text.Trim(), proc.ExitCode, sw.Elapsed); } catch { }
        return lines;
    }

    public static async Task<string> RunToolRaw(string exe, string args,
        CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(BuildPsi(exe, args));
        if (proc is null) return string.Empty;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        await WaitExitAsync(proc, exe, args, ct, timeout);
        sw.Stop();
        // 返回值只取 stdout（调用方都在解析输出）；但 stderr 必须进日志，
        // 否则命令失败时现场只剩空字符串，排查无从下手。
        var output = (await outTask).Trim();
        var stderr = (await errTask).Trim();
        try
        {
            EncryptedLogger.LogCommand($"{exe} {args}",
                stderr.Length == 0 ? output : $"{output}\n[stderr]\n{stderr}",
                proc.ExitCode, sw.Elapsed);
        }
        catch { }
        return output;
    }

    /// <summary>
    /// 逐行流式运行：每读到一行输出立即通过 onLine 回调（实时日志），返回进程退出码。
    /// 用于模块安装等需要实时回显的场景。
    /// </summary>
    public static async Task<int> RunToolStreaming(string exe, string args, Action<string> onLine,
        CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(BuildPsi(exe, args));
        if (proc is null) return -1;

        var capture = new StringBuilder();
        async Task PumpAsync(StreamReader reader)
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                capture.AppendLine(line);
                try { onLine(line); } catch { }
            }
        }

        var outTask = PumpAsync(proc.StandardOutput);
        var errTask = PumpAsync(proc.StandardError);
        await WaitExitAsync(proc, exe, args, ct, timeout);
        await Task.WhenAll(outTask, errTask);
        sw.Stop();
        try { EncryptedLogger.LogCommand($"{exe} {args}", capture.ToString().Trim(), proc.ExitCode, sw.Elapsed); } catch { }
        return proc.ExitCode;
    }


    public static (string Partition, string Reason)? DetectPartition(string image)
    {
        var name = Path.GetFileName(image).ToLowerInvariant();
        if (name.Contains("init_boot")) return ("init_boot", "文件名含 init_boot");
        if (name.Contains("vendor_boot")) return ("vendor_boot", "文件名含 vendor_boot");
        if (name.Contains("boot") && !name.Contains("init_")) return ("boot", "文件名含 boot");
        try
        {
            using var fs = File.OpenRead(image);
            var buf = new byte[48];
            if (fs.Read(buf, 0, 48) < 48) return null;
            if (System.Text.Encoding.ASCII.GetString(buf, 0, 8) != "ANDROID!") return null;
            // header 版本按布局定位：v2 在偏移 44；v1 在 40；v3/v4 也在 40（v2 时 40 是 page_size）
            var vAt44 = BitConverter.ToUInt32(buf, 44);
            var vAt40 = BitConverter.ToUInt32(buf, 40);
            uint ver;
            if (vAt44 == 2) ver = 2;
            else if (vAt40 == 1) ver = 1;
            else if (vAt40 >= 3) ver = vAt40;
            else ver = 0;
            return ver >= 3
                ? ("init_boot", $"boot header v{ver}（GKI 设备，内核在 init_boot 分区）")
                : ("boot", $"boot header v{ver}（传统设备，内核在 boot 分区）");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>从 uname -r 输出解析 KMI。
    /// 标准 GKI："6.6.30-android15-8-g..." → "android15-6.6"（exact=true）。
    /// 自定义/魔改内核无 -androidNN- 标识时（如 "6.6.127-4k-g46a034eca005-dirty"），
    /// 按内核主版本映射 GKI 代际（exact=false，可能需用户确认）。</summary>
    public static string? KmiFromUname(string uname, out bool exact)
    {
        exact = false;
        if (string.IsNullOrWhiteSpace(uname)) return null;

        var m = System.Text.RegularExpressions.Regex.Match(uname, @"^(\d+\.\d+)\.(\d+)-android(\d+)");
        if (m.Success)
        {
            exact = true;
            return $"android{m.Groups[3].Value}-{m.Groups[1].Value}";
        }

        // 自定义内核：无 -androidNN- 分支标识，按内核主版本映射
        var k = System.Text.RegularExpressions.Regex.Match(uname, @"^(\d+\.\d+)\.");
        if (!k.Success) return null;
        var kv = k.Groups[1].Value;
        var branch = kv switch
        {
            "5.10" => "android12", "5.15" => "android13", "6.1" => "android14",
            "6.6" => "android15", "6.12" => "android16", "6.18" => "android17", _ => ""
        };
        return branch.Length == 0 ? null : $"{branch}-{kv}";
    }

    /// <summary>从 uname -r 输出解析 KMI（兼容旧调用）。</summary>
    public static string? KmiFromUname(string uname) => KmiFromUname(uname, out _);

    /// <summary>通过 adb 读取设备内核版本与安全补丁级别，返回推荐 ABK 构建参数。</summary>
    public static async Task<Dictionary<string, string>?> DetectDeviceAbkAsync(Action<string> log, CancellationToken ct = default)
    {
        var adb = ToolPath("adb.exe");
        if (adb is null)
        {
            log("[-] 未找到内置 adb.exe");
            return null;
        }
        // 1) 设备连接状态
        var devLines = await RunToolLines(adb, "devices", ct);
        var serials = devLines.Where(l => l.Contains('\t')).ToList();
        if (serials.Count == 0)
        {
            log("[-] 未检测到设备：请用 USB 连接手机并开启「USB 调试」");
            return null;
        }
        if (serials.Any(l => l.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)))
        {
            log("[-] 设备未授权：请在手机上允许 USB 调试授权后重试");
            return null;
        }
        if (serials.All(l => l.Contains("offline", StringComparison.OrdinalIgnoreCase)))
        {
            log("[-] 设备离线：请重新插拔数据线");
            return null;
        }

        // 2) 内核版本
        var uname = (await RunToolLines(adb, "shell uname -r", ct)).FirstOrDefault() ?? "";
        log($"[*] 内核版本: {uname}");

        // 3) 安全补丁
        var patch = "";
        try
        {
            var raw = (await RunToolLines(adb, "shell getprop ro.build.version.security_patch", ct))
                .FirstOrDefault()?.Trim() ?? "";
            var pm = System.Text.RegularExpressions.Regex.Match(raw, @"^(\d{4}-\d{2})");
            if (pm.Success) patch = pm.Groups[1].Value;
        }
        catch { }
        log($"[*] 安全补丁: {(patch.Length == 0 ? "未知" : patch)}");

        var dict = new Dictionary<string, string>
        {
            ["os_patch_level"] = patch.Length == 0 ? "lts" : patch,
        };

        // 4) 标准 GKI：uname 带 -androidXX- 分支标识
        var m = System.Text.RegularExpressions.Regex.Match(uname, @"^(\d+\.\d+)\.(\d+)-android(\d+)");
        if (m.Success)
        {
            dict["android_version"] = "android" + m.Groups[3].Value;
            dict["kernel_version"] = m.Groups[1].Value;
            dict["sub_level"] = m.Groups[2].Value;
            dict["revision"] = m.Groups[1].Value == "5.10" ? "r11" : "";
            log($"[+] 推荐参数: 分支 {dict["android_version"]} + 内核 {dict["kernel_version"]}.{dict["sub_level"]}（KMI 标识完整）");
            return dict;
        }

        // 5) 自定义内核：无分支标识，按内核版本 + first_api_level 推测
        var m2 = System.Text.RegularExpressions.Regex.Match(uname, @"^(\d+\.\d+)\.(\d+)");
        if (!m2.Success)
        {
            log("[-] 无法从内核版本解析任何 GKI 信息");
            return null;
        }
        var kv = m2.Groups[1].Value;
        var sub = m2.Groups[2].Value;
        var byKernel = kv switch
        {
            "5.10" => "android12", "5.15" => "android13", "6.1" => "android14",
            "6.6" => "android15", "6.12" => "android16", "6.18" => "android17", _ => ""
        };
        var firstApi = "";
        try
        {
            firstApi = (await RunToolLines(adb, "shell getprop ro.product.first_api_level", ct))
                .FirstOrDefault()?.Trim() ?? "";
        }
        catch { }
        var byApi = firstApi switch
        {
            "31" or "32" => "android12", "33" => "android13", "34" => "android14",
            "35" => "android15", "36" => "android16", "37" => "android17", _ => ""
        };
        log($"[*] 自定义内核（无 KMI 分支标识），first_api_level = {(firstApi.Length == 0 ? "未知" : firstApi)}");
        if (byKernel.Length > 0 && byApi.Length > 0 && byKernel != byApi)
        {
            log($"[!] 内核版本推测分支 {byKernel}，出厂 API 推测 {byApi}，以内核版本为准（KMI 跟随内核版本）");
        }
        var branch = byKernel.Length > 0 ? byKernel : byApi;
        if (branch.Length == 0)
        {
            log("[-] 无法推测内核分支，请手动选择");
            return null;
        }
        dict["android_version"] = branch;
        dict["kernel_version"] = kv;
        dict["sub_level"] = sub;
        dict["revision"] = kv == "5.10" ? "r11" : "";
        log($"[+] 推荐参数: 分支 {branch} + 内核 {kv}.{sub}（推测值，请确认与实际 KMI 一致）");
        return dict;
    }
}
