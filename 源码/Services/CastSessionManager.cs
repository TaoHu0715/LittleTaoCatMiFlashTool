using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>
/// 多应用同时投屏会话管理：每个应用一个 scrcpy 虚拟屏窗口（--new-display --start-app）。
/// 负责启动、按包名去重、网格摆放窗口、跟踪进程退出、全部停止、瞬态掉线自动重连。
/// 静态单例，AppsPage（多选投屏）与 ScrcpyPage（包名多开）共用。
/// </summary>
public static class CastSessionManager
{
    private static readonly object _lock = new();
    private static readonly List<Session> _sessions = new();
    private const int MaxRetry = 15;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromMinutes(10);

    public sealed class Session
    {
        public int Pid { get; set; }
        public string Pkg { get; init; } = "";
        public string AppName { get; init; } = "";
        public string Serial { get; init; } = "";
        public string Title { get; init; } = "";
        public string ScrcpyPath { get; init; } = "";
        public int Wx { get; init; }
        public int Wy { get; init; }
        public bool NoAudio { get; init; }
        public int Retry { get; set; }
        public bool Cancelled { get; set; }
        public DateTime Started { get; set; }
        public Process? Proc { get; set; }
        public volatile bool WindowSeen; // 摆位任务发现过窗口；false + 进程退出 = 卡死（会占"已在投屏"坑）
    }

    /// <summary>会话数变化（启动/退出/重连/停止）时触发；可能在任意线程触发，订阅方自行调度回 UI 线程。</summary>
    public static event Action? SessionsChanged;

    public static int Count
    {
        get { lock (_lock) return _sessions.Count; }
    }

    public static List<Session> Snapshot()
    {
        lock (_lock) return _sessions.ToList();
    }

    public static bool IsCasting(string pkg)
    {
        lock (_lock) return _sessions.Any(s => s.Pkg == pkg && s.Proc is { HasExited: false });
    }

    /// <summary>
    /// 退出尾部是否属于瞬态连接类失败（USB 抖动/设备掉线）——这类才值得自动重连。
    /// ScrcpyPage 主投屏退出判定也复用此方法。
    /// </summary>
    public static bool IsTransientExit(string tail) =>
        tail.Contains("Server connection failed") ||
        tail.Contains("Device disconnected") ||
        tail.Contains("error: device") ||
        tail.Contains("Connection reset") ||
        tail.Contains("Broken pipe") ||
        tail.Contains("Unknown device message type") || // Android 17 设备消息不兼容（实测 type 50）
        tail.Contains("Controller error");

    /// <summary>
    /// 等待设备进入可用态（adb state=device）。offline/unauthorized/拔线都算未就绪——
    /// scrcpy 只认 device，盲重连会白烧预算（实测设备卡 offline 时 15 次 40 秒烧光）。
    /// 等待本身不计入重连预算；超时或 abort 返回 false。
    /// </summary>
    public static async Task<bool> WaitForDeviceReady(string serial, TimeSpan timeout, Func<bool>? abort = null)
    {
        if (string.IsNullOrEmpty(serial)) return false;
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) return false;
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (abort?.Invoke() == true) return false;
            try
            {
                var lines = await AndroidTools.RunToolLines(adb, "devices", default, TimeSpan.FromSeconds(5), logCmd: false);
                foreach (var line in lines)
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 2 && parts[0].Trim() == serial && parts[1].Trim() == "device")
                        return true;
                }
            }
            catch { }
            await Task.Delay(3000);
        }
        return false;
    }

    /// <summary>启动进行中标志：Launch 是耗时进程启动，期间用标志串行化，
    /// 否则两个并发 TryLaunch 都能通过「已在投屏」检查造成同包双开。</summary>
    private static bool _launching;

    /// <summary>
    /// 启动一个应用的投屏窗口（独立虚拟屏）。
    /// 返回 false：包名无效 / 该包已在投屏 / 进程启动失败；错误原因放 error。
    /// </summary>
    public static bool TryLaunch(string scrcpyPath, string serial, string pkg, string appName, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(scrcpyPath)) { error = "未找到 scrcpy.exe"; return false; }
        if (string.IsNullOrEmpty(pkg) || !Regex.IsMatch(pkg, @"^[a-zA-Z0-9._]+$"))
        {
            error = $"包名无效: {pkg}";
            return false;
        }

        int seq;
        lock (_lock)
        {
            if (_launching) { error = "上一个窗口还在启动，请稍候"; return false; }
            // 先清掉已退出的残影，再按包名去重
            _sessions.RemoveAll(s => s.Proc is null || s.Proc.HasExited);
            if (_sessions.Any(s => s.Pkg == pkg)) { error = "已在投屏"; return false; }
            _launching = true;
            seq = _sessions.Count;
        }

        try
        {
            // 每行 3 个网格摆放：横向步长 500（窗口约 444~667 宽，保证肉眼明显分开），
            // 行间纵向错 50 使标题栏互不遮挡。修正首版步长过小导致窗口叠成一个的问题。
            var col = seq % 3;
            var row = seq / 3;
            var title = $"{appName} · 投屏".Replace("\"", "'");
            var session = new Session
            {
                Pkg = pkg,
                AppName = appName,
                Serial = serial,
                Title = title,
                ScrcpyPath = scrcpyPath,
                Wx = 30 + col * 500,
                Wy = 30 + row * 50,
                // 音频只给唯一窗口：多实例并发音频采集会被 HyperOS 打断；
                // 已有外部 scrcpy（投屏控制页主投屏等）在跑时一律 --no-audio（双采集同样冲突）
                NoAudio = seq > 0 || HasExternalScrcpy(),
            };

            if (!Launch(session, out error)) return false;
            lock (_lock) _sessions.Add(session);
            SessionsChanged?.Invoke();
            try { EncryptedLogger.Log("INFO", "投屏-多开", $"start pkg={pkg}, pid={session.Pid}, title={title}, pos=({session.Wx},{session.Wy}), noAudio={session.NoAudio}"); } catch { }
            return true;
        }
        finally
        {
            lock (_lock) _launching = false;
        }
    }

    /// <summary>系统里是否有不属于本管理器的 scrcpy 进程（如投屏控制页主投屏）。</summary>
    private static bool HasExternalScrcpy()
    {
        try
        {
            var own = new HashSet<int>();
            lock (_lock) foreach (var s in _sessions) own.Add(s.Pid);
            foreach (var p in Process.GetProcessesByName("scrcpy"))
            {
                try { if (!own.Contains(p.Id)) return true; }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    /// <summary>启动会话进程并接好退出/stderr 消费。调用方负责会话入列与日志。</summary>
    private static bool Launch(Session s, out string error)
    {
        error = "";
        if (s.Cancelled) { error = "已停止"; return false; }
        var args = $"-s {s.Serial} --new-display --start-app={s.Pkg} --window-title=\"{s.Title}\" --window-x={s.Wx} --window-y={s.Wy}";
        if (s.NoAudio) args += " --no-audio";

        try
        {
            // 覆盖目录可能被早期清单换入成残缺版（exe 在、DLL 缺），启动前先自愈补齐
            ToolsUpdateService.EnsureDirComplete("platform-tools");
            // 不重定向 stdout（scrcpy 默认不往 stdout 写，视频走内部通道）；
            // 重定向 stderr：scrcpy 所有日志/错误走 stderr，出问题要能看见
            var psi = new ProcessStartInfo
            {
                FileName = s.ScrcpyPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            // scrcpy 独立目录（tools\scrcpy\），不在 platform-tools 里——靠 ADB 环境变量定位 adb
            var adbPath = AndroidTools.ToolPath("adb.exe");
            if (!string.IsNullOrEmpty(adbPath)) psi.Environment["ADB"] = adbPath;
            var proc = Process.Start(psi);
            if (proc is null) { error = "Process.Start 返回 null"; return false; }

            s.Proc = proc;
            s.Pid = proc.Id;
            s.Started = DateTime.UtcNow;
            s.WindowSeen = false; // 重连复用同一 Session：清掉上一轮的窗口标志

            var myPid = proc.Id; // 捕获本次 pid：重连后 Exited 回调不得按新 pid 误删新会话
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) =>
            {
                lock (_lock) _sessions.RemoveAll(x => x.Pkg == s.Pkg && x.Pid == myPid);
                SessionsChanged?.Invoke();
            };

            // 后台消费 stderr（不读会把管道写满卡死 scrcpy），退出时判定是否重连
            _ = ConsumeStderrAsync(proc, s);
            // 窗口看护：摆位校正 + 卡死检测（60 秒无窗口 → 清理，防僵尸占坑导致重开 dup）
            _ = WatchWindowAsync(myPid, s);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            try { EncryptedLogger.Log("ERROR", "投屏-多开", $"pkg={s.Pkg}, ex={ex.Message}"); } catch { }
            return false;
        }
    }

    private static async Task ConsumeStderrAsync(Process proc, Session s)
    {
        var tail = new Queue<string>();
        try
        {
            var stderr = proc.StandardError;
            string? line;
            while ((line = await stderr.ReadLineAsync()) != null)
            {
                lock (tail)
                {
                    if (tail.Count >= 40) tail.Dequeue();
                    tail.Enqueue(line);
                }
            }
            proc.WaitForExit();
        }
        catch { }

        var exitCode = -1;
        try { exitCode = proc.ExitCode; } catch { }
        string tailStr;
        lock (tail) tailStr = string.Join(" | ", tail);
        if (tailStr.Length > 900) tailStr = tailStr[^900..];

        if (exitCode == 0)
        {
            try { EncryptedLogger.Log("INFO", "投屏-多开退出", $"pkg={s.Pkg}, code=0（窗口正常关闭）"); } catch { }
            try { MainWindow.GlobalLogs?.Log("info", $"[*] 投屏窗口已关闭: {s.Pkg}"); } catch { }
            return;
        }

        try { EncryptedLogger.Log("ERROR", "投屏-多开退出", $"pkg={s.Pkg}, code={exitCode}, retry={s.Retry}, seen={s.WindowSeen}, stderr=[{tailStr}]"); } catch { }

        // 两类值得自动重连：
        // 1) 瞬态连接类失败（USB 抖动/设备掉线/协议抖动）
        // 2) 卡死（窗口从未创建就退了——并发启动卡在建窗前，杀掉重开）
        // 存活超过 20 秒才死说明是中途抖动，重置连击计数，慢性掉线可以一直陪跑
        var stuck = !s.WindowSeen;
        if (s.Cancelled) return;
        if (!IsTransientExit(tailStr) && !stuck) return;
        // 卡死路径必须消耗预算（60 秒才触发，必然 >20s，若重置就永远杀不完 → 死循环）
        if (!stuck && DateTime.UtcNow - s.Started > TimeSpan.FromSeconds(20)) s.Retry = 0;
        if (s.Retry >= MaxRetry)
        {
            try { EncryptedLogger.Log("WARN", "投屏-多开重连", $"pkg={s.Pkg} 放弃: 已连续失败 {s.Retry} 次"); } catch { }
            try { MainWindow.GlobalLogs?.Log("err", $"[-] {s.AppName} 重连 {MaxRetry} 次仍失败，已放弃"); } catch { }
            return;
        }

        try { MainWindow.GlobalLogs?.Log("warn", $"[!] {s.AppName} 投屏中断，等设备恢复后自动重连…"); } catch { }
        await Task.Delay(RetryDelay);
        if (s.Cancelled) return;

        // 等设备真正就绪（state=device）。offline/拔线期间 scrcpy 必然秒败，
        // 盲重连会白烧预算（实测设备卡 offline：15 次 40 秒烧光后放弃）。
        // 等待不计入 MaxRetry，预算只数真实拉起。
        var ready = await WaitForDeviceReady(s.Serial, ReadyTimeout, () => s.Cancelled);
        if (s.Cancelled) return;
        if (!ready)
        {
            try { EncryptedLogger.Log("WARN", "投屏-多开重连", $"pkg={s.Pkg} 放弃: 设备 {ReadyTimeout.TotalMinutes} 分钟内未恢复"); } catch { }
            try { MainWindow.GlobalLogs?.Log("err", $"[-] {s.AppName} 重连放弃：设备 10 分钟未恢复"); } catch { }
            return;
        }

        s.Retry++;
        var attempt = s.Retry;
        try { EncryptedLogger.Log("INFO", "投屏-多开重连", $"pkg={s.Pkg}, device ready, attempt={attempt}/{MaxRetry}"); } catch { }
        try { MainWindow.GlobalLogs?.Log("warn", $"[!] 设备已恢复，自动重连 {s.AppName}（{attempt}/{MaxRetry}）"); } catch { }

        // 重连 Launch 与用户 TryLaunch 用同一把 _launching 门串行化（形态同 TryLaunch）：
        // 锁外裸 Launch 会与手动启动竞态 → 同包两个 scrcpy 进程、两条会话、两个窗口
        lock (_lock)
        {
            if (_launching) return; // 用户手动启动进行中，放弃本次重连
            // 同包已有活窗口（用户手动重新发起）→ 放弃重连，避免双开
            if (_sessions.Any(x => x.Pkg == s.Pkg && x.Proc is { HasExited: false })) return;
            _launching = true;
        }

        try
        {
            if (!Launch(s, out var err))
            {
                try { EncryptedLogger.Log("ERROR", "投屏-多开重连", $"pkg={s.Pkg} 重启失败: {err}"); } catch { }
                return;
            }
            lock (_lock)
            {
                // Launch 已把 s.Pid 更新为新进程 id：自身（可能仍挂在列表里，Exited 尚未清）
                // 与用户手动开出的同包活会话都要能识别，避免同包两条会话并存
                if (!_sessions.Any(x => x.Pkg == s.Pkg && (ReferenceEquals(x, s) || x.Proc is { HasExited: false })))
                    _sessions.Add(s);
            }
            SessionsChanged?.Invoke();
            try { EncryptedLogger.Log("INFO", "投屏-多开", $"reconnect pkg={s.Pkg}, pid={s.Pid}, attempt={attempt}"); } catch { }
        }
        finally
        {
            lock (_lock) _launching = false;
        }
    }

    // ===== 窗口摆位兜底：多开窗口必须肉眼分开，不信任 scrcpy 自己的 --window-x =====

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    private struct RECT { public int Left, Top, Right, Bottom; }
    private const uint SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;

    /// <summary>找该 pid 的顶层窗口（优先可见的）。</summary>
    private static IntPtr FindTopLevelWindow(int pid)
    {
        var visible = IntPtr.Zero;
        var any = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var p);
            if (p != (uint)pid) return true;
            if (any == IntPtr.Zero) any = h;
            if (IsWindowVisible(h)) { visible = h; return false; }
            return true;
        }, IntPtr.Zero);
        return visible != IntPtr.Zero ? visible : any;
    }

    /// <summary>
    /// 窗口看护（启动后 60 秒）：
    /// 1) 窗口出现 → 校正位置（叠放/错位强制归位）→ 标记 WindowSeen；
    /// 2) 60 秒仍无窗口 → 判定卡死，杀掉进程——否则僵尸进程占着"已在投屏"坑，
    ///    用户重开会被 dup 拦住（实测「选三个只开一个」的直接机制），杀掉后走重连清理。
    /// 进程先死则收工（退出逻辑接管）。
    /// </summary>
    private static async Task WatchWindowAsync(int pid, Session s)
    {
        try
        {
            var logged = false;
            var okStreak = 0;
            for (var i = 0; i < 120; i++) // 120 × 500ms = 60s
            {
                await Task.Delay(500);
                if (s.Cancelled) return;
                bool alive;
                try { using var p = Process.GetProcessById(pid); alive = !p.HasExited; } catch { alive = false; }
                if (!alive) return; // 进程已退出：退出回调接管（stuck 判定见 ConsumeStderrAsync）

                var hwnd = FindTopLevelWindow(pid);
                if (hwnd == IntPtr.Zero) continue;
                if (!GetWindowRect(hwnd, out var r)) continue;

                s.WindowSeen = true;
                if (Math.Abs(r.Left - s.Wx) <= 4 && Math.Abs(r.Top - s.Wy) <= 4)
                {
                    if (!logged)
                    {
                        logged = true;
                        try { EncryptedLogger.Log("INFO", "投屏-多开", $"窗口已就位 pkg={s.Pkg}, rect=({r.Left},{r.Top})-({r.Right},{r.Bottom})"); } catch { }
                    }
                    if (++okStreak >= 4) return; // 连续 2 秒对位，收工
                    continue;
                }
                okStreak = 0;
                SetWindowPos(hwnd, IntPtr.Zero, s.Wx, s.Wy, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                try { EncryptedLogger.Log("WARN", "投屏-多开", $"窗口摆位修正 pkg={s.Pkg}, pid={pid}: 实际({r.Left},{r.Top})→目标({s.Wx},{s.Wy})"); } catch { }
            }

            // 60 秒无窗口 = 卡死（实测并发启动时后两个实例卡在建窗前，进程不退）：
            // 杀掉释放坑位，退出回调按 stuck 走就绪重连
            try { EncryptedLogger.Log("WARN", "投屏-多开", $"pkg={s.Pkg} 60 秒无窗口，判定卡死 pid={pid}，已清理并转重连"); } catch { }
            try { MainWindow.GlobalLogs?.Log("warn", $"[!] {s.AppName} 窗口创建卡死，自动清理并重连…"); } catch { }
            try { if (s.Proc is { HasExited: false }) s.Proc.Kill(entireProcessTree: true); } catch { }
        }
        catch { }
    }

    /// <summary>停止全部投屏窗口（含取消挂起的重连），返回停止数量。</summary>
    public static int StopAll()
    {
        List<Session> snap;
        lock (_lock)
        {
            snap = _sessions.ToList();
            foreach (var s in snap) s.Cancelled = true;
            _sessions.Clear();
        }
        foreach (var s in snap)
        {
            try { if (s.Proc is { HasExited: false }) s.Proc.Kill(entireProcessTree: true); } catch { }
        }
        SessionsChanged?.Invoke();
        try { EncryptedLogger.Log("INFO", "投屏-多开", $"stop_all count={snap.Count}"); } catch { }
        return snap.Count;
    }
}
