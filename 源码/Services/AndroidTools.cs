using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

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
        => _suStyles.TryGetValue(DeviceKey(spfx) + "|" + SuBin(), out var s) ? s : null;

    /// <summary>设备端 su 二进制：设置页可自定义绝对路径（KernelSU/APatch 的 su 常不在默认
    /// PATH 里，root 探测一直失败时填）。留空 = 设备 PATH 里的默认 su。
    /// 改动后需 ResetSuStyle 重新探测（设置页已自动处理）。</summary>
    public static string SuBin()
    {
        var p = AppSettings.GetString("SuPath")?.Trim();
        return string.IsNullOrWhiteSpace(p) ? "su" : p;
    }

    /// <summary>风格 → 命令前缀（带自定义 su 二进制）。</summary>
    private static string StylePrefix(string style) => style == "0"
        ? $"{SuBin()} 0 "
        : $"{SuBin()} -c ";

    /// <summary>检测 su 风格并返回命令前缀。su 0 = KernelSU, su -c = Magisk。按设备（spfx）分别缓存。
    /// 缓存键带 SuBin：改了自定义 su 路径后自动重新探测，不串旧风格。</summary>
    public static async Task<string> DetectSuPrefix(string adb, string spfx)
    {
        var key = DeviceKey(spfx) + "|" + SuBin();
        if (_suStyles.TryGetValue(key, out var cached))
            return StylePrefix(cached);

        var style = await DetectSuStyleAsync(adb, spfx);
        _suStyles[key] = style;
        return StylePrefix(style);
    }

    private static async Task<string> DetectSuStyleAsync(string adb, string spfx)
    {
        // 先测试 su 0（KernelSU 风格）。10 秒：su 首次授权弹窗/多管理器抢 su 时会先挂几秒
        var bin = SuBin();
        var custom = !string.Equals(bin, "su", StringComparison.Ordinal);
        var test0 = await RunToolLines(adb, $"{spfx}shell {bin} 0 id", timeout: TimeSpan.FromSeconds(10));
        if (test0.Any(l => l.Contains("uid=0", StringComparison.OrdinalIgnoreCase)))
            return "0";

        // 再测试 su -c（Magisk 风格）
        var testC = await RunToolLines(adb, $"{spfx}shell {bin} -c id", timeout: TimeSpan.FromSeconds(10));
        if (testC.Any(l => l.Contains("uid=0", StringComparison.OrdinalIgnoreCase)))
            return "c";

        // 都不行：自定义路径时给一条明确的排查提示（每设备只探测一次，不刷屏）
        if (custom)
        {
            try
            {
                EncryptedLogger.Log("WARN", "SuDetect",
                    $"自定义 su 路径探测失败（{bin}）：请确认路径正确、二进制可执行，且已在管理器里授权本机");
                MainWindow.GlobalLogs?.Log("warn", "[!] 自定义 su 路径探测失败，请到 设置→Root/su 核对路径");
            }
            catch { }
        }

        // 都不行，默认 su 0
        return "0";
    }

    /// <summary>把一条 shell 命令整体包成 su 调用。内层用单引号（设备 sh 语法）：
    /// 双引号会被 Windows argv 解析吃掉，而 adb shell 对多参数是裸 join——引号根本到不了设备端 su。
    /// 前置 PATH：su -c/sh -c 的环境是纯系统 PATH，ksud/apd/magisk 都住在 /data/adb/* 下 → 不加必 127
    /// （不存在的目录 PATH 查找自动跳过；/data/local/tmp 兜底 ksud 被手动放那的设备——
    /// 悬空符号链接是 ENOENT，shell PATH 搜索会继续到下一项，互不干扰）。</summary>
    public static string SuShell(string suPrefix, string command)
    {
        var cmd = "export PATH=/data/adb/ksu/bin:/data/adb/ap/bin:/data/adb/magisk:/data/local/tmp:$PATH; " + (command ?? "");
        var q = "'" + cmd.Replace("'", "'\\''") + "'";
        return suPrefix.EndsWith(" 0 ", StringComparison.Ordinal)
            ? $"{suPrefix.TrimEnd()} sh -c {q}"
            : $"{suPrefix.TrimEnd()} {q}";
    }

    /// <summary>Windows argv 级打包：把设备端整条命令变成「一个 adb 参数」。
    /// adb shell 对多参数是裸 join（双引号在到设备前就被吃掉）→ su -c 引号失效：
    /// cat 挂死读 stdin、ls 列错目录、--version 变 $0。单参数则原样送设备端 shell 再解析。
    /// 约定：命令内不得出现「\ 紧邻双引号」的组合（Unix 设备命令天然满足）。</summary>
    public static string OneArg(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";

    /// <summary>拼 adb shell + su 命令（整条单参数打包）。suPrefix 为空 = 无 root 直接执行。</summary>
    public static string Sh(string spfx, string suPrefix, string cmd)
        => $"{spfx}shell {OneArg(string.IsNullOrEmpty(suPrefix) ? cmd : SuShell(suPrefix, cmd))}";

    /// <summary>构建 su 命令。auto 模式自动检测风格；否则按指定风格。
    /// pty=true 时给 adb shell 分配 pty（-t）：设备端 stdout 从块缓冲变行缓冲，
    /// 安装脚本的「按音量键确认」类提示才能实时流出（否则憋到进程退出才 flush，用户错过按键窗口）。</summary>
    public static string SuCommand(string spfx, string command, bool autoDetect = false, string? style = null, bool pty = false)
    {
        // 未显式指定风格时优先用该设备已检测出的风格，避免套用别的机型的 su 习惯
        var s = style ?? CachedSuStyle(spfx) ?? "0";
        var shell = pty ? "shell -t" : "shell";
        var inner = SuShell(StylePrefix(s), command);
        return $"{spfx}{shell} {OneArg(inner)}";
    }

    /// <summary>清除 su 风格缓存。传 spfx 只清该设备，不传则全清（设备切换/重新授权后调用）。</summary>
    public static void ResetSuStyle(string? spfx = null)
    {
        if (spfx is null) _suStyles.Clear();
        else _suStyles.TryRemove(DeviceKey(spfx), out _);
    }
    public static string? ToolPath(string exe)
    {
        // 覆盖目录优先（工具更新把新版装在 %APPDATA%\RomExtractor\tools），回落内置 platform-tools
        var p = ToolsUpdateService.ResolveFile(Path.Combine("platform-tools", exe));
        return File.Exists(p) ? p : null;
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

    /// <param name="logCmd">false = 不写 CMD 日志（高频轮询场景防日志爆量；调用方自行用 Detect 级日志留痕）。</param>
    public static async Task<List<string>> RunToolLines(string exe, string args,
        CancellationToken ct = default, TimeSpan? timeout = null, bool logCmd = true)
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
        if (logCmd)
        {
            try { EncryptedLogger.LogCommand($"{exe} {args}", text.Trim(), proc.ExitCode, sw.Elapsed); } catch { }
        }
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

    /// <summary>复核 BL 锁定状态（仅在「属性说已锁」时调用）：读内核启动参数 /proc/cmdline 与
    /// /proc/bootconfig——bootloader 开机写入、运行中的系统改不了，和可被 resetprop 伪造的
    /// ro.boot.* 属性互相印证。小米这类设备 shell 被 SELinux 拒读这两个文件，root 能读，所以直读失败走 su。
    /// 返回 true=内核参数明确解锁（属性被伪造，放行）、false=内核参数明确锁定、
    /// null=读不到内核参数（无法判定——隐藏环境连 su 一起藏，adb 阶段原理上无法区分
    /// 「真锁无 root」与「伪锁隐藏 root」，交给刷入前 fastboot getvar unlocked 终审）。
    /// 属性说解锁时不调用（伪造方向无害，刷入前 fastboot getvar 终审兜底）。</summary>
    public static async Task<bool?> CrossCheckBlFromBootParamsAsync(string adb, string serial, CancellationToken ct = default)
    {
        var spfx = $"-s {serial} ";
        async Task<string> ReadAsync(string args)
            => string.Join("\n", await RunToolLines(adb, args, ct, TimeSpan.FromSeconds(5)));

        // cmdline 是空格分隔 key=value；bootconfig 是换行分隔 key = "value"——一种正则通吃
        static bool? Parse(string text)
        {
            string? Val(string key)
            {
                var m = Regex.Match(text,
                    $@"(?:^|\s){Regex.Escape(key)}\s*[=:]\s*""?([\w\-]+)");
                return m.Success ? m.Groups[1].Value : null;
            }
            var fl = Val("androidboot.flash.locked");      // 小米/Pixel 系：0=解锁 1=锁定
            if (fl == "0") return true;
            if (fl == "1") return false;
            var vs = Val("androidboot.vbmeta.device_state");
            if (vs == "unlocked") return true;
            if (vs == "locked") return false;
            var vb = Val("androidboot.verifiedbootstate"); // orange=解锁；green=锁定且校验通过（与设备信息页语义一致）
            if (vb == "orange") return true;
            if (vb == "green") return false;
            return null;
        }

        string text = "";
        try
        {
            text = await ReadAsync($"{spfx}shell cat /proc/cmdline")
                 + "\n" + await ReadAsync($"{spfx}shell cat /proc/bootconfig");
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        var verdict = Parse(text);
        if (verdict is null)
        {
            try
            {
                var su = await DetectSuPrefix(adb, spfx);
                text += "\n" + await ReadAsync(Sh(spfx, su, "cat /proc/cmdline; cat /proc/bootconfig"));
                verdict = Parse(text);
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
        if (verdict is not null) return verdict;

        // 读不到内核参数时，不要再试图用「探测不到 su」反推锁定：
        // 伪回锁恰恰来自隐藏环境——有 root（正是它改的属性）但 su 对 shell 隐藏，
        // 探测不到 su ≠ 没有 root。「真锁无 root」与「伪锁隐藏 root」在 adb 阶段
        // 观测完全一致，原理上不可区分；这里返回 false 会把真已解锁的伪回锁设备
        // 在一键 Root 预检里误拦。一律返回 null（无法判定），放行走完流程，交给
        // 刷入前的 fastboot getvar unlocked 终审——bootloader 硬件真值伪造不了，
        // 真锁设备在那里照样被拦，安全性不降级。
        return null;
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
                if (line.Length > 0) line = line.TrimEnd('\r');
                // pty 模式行尾是 \r\n：ReadLineAsync 遇 \r 切一行、\n 再切一个空行 → 跳过空行防日志刷屏
                if (line.Length == 0) continue;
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
