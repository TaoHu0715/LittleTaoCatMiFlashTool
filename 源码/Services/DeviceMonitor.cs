using System.Management;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>设备状态共享单例：通过 WMI 监听 USB 设备插拔事件触发检测，不再轮询。</summary>
public static class DeviceMonitor
{
    private static readonly object _lock = new();
    private static List<(string Serial, string Mode)> _devices = new();
    private static DateTime _lastDetect = DateTime.MinValue;
    private static string? _activeSerial;
    private static string? _activeMode;
    private static string _codename = "-";
    private static string _bl = "-";
    private static string _ab = "-";

    private static readonly Dictionary<string, (string Brand, string Model, string Codename)> _deviceNames = new();
    private static readonly Dictionary<string, string> _deviceDisplayNames = new();

    private static ManagementEventWatcher? _usbWatcher;
    private static ManagementEventWatcher? _usbRemoveWatcher;
    private static Timer? _debounceTimer;
    private static Timer? _confirmTimer;
    private static Timer? _heartbeatTimer;
    private static int _authStreak;    // 未授权/离线过渡态的已复查次数（限次）
    private static int _timeoutStreak; // 检测超时的已重试次数（限次）
    private static bool _pendingLogged; // PnpPending 等待态的日志只报一次
    private static string _lastSig = "\u0000init";

    /// <summary>最近一次看到无线设备（serial 含 “:”）的时刻；10 分钟窗口期内心跳扫描保持
    /// 无线感知（无线连断不产生 USB 事件），窗口外且空仓时零指令。</summary>
    private static DateTime _wirelessSeenUtc = DateTime.MinValue;
    private static readonly TimeSpan WirelessWindow = TimeSpan.FromMinutes(10);

    /// <summary>启动后第一轮空仓检测是否允许扫一次 adb devices（发现开机前就已连上的无线设备）。</summary>
    private static bool _startupScanPending = true;
    private static int _detectBusy;
    private static readonly object _watcherLock = new();

    /// <summary>设备列表变化时触发（插拔/连接/断开）。</summary>
    public static event Action? DevicesChanged;

    public static IReadOnlyList<(string Serial, string Mode)> Devices
    {
        get { lock (_lock) { return _devices.ToList(); } }
    }

    public static DateTime LastDetectUtc
    {
        get { lock (_lock) { return _lastDetect; } }
    }

    public static string? ActiveSerial
    {
        get { lock (_lock) { return _activeSerial; } }
    }

    public static string? ActiveMode
    {
        get { lock (_lock) { return _activeMode; } }
    }

    public static string Codename
    {
        get { lock (_lock) { return _codename; } }
    }

    public static string BlStatus
    {
        get { lock (_lock) { return _bl; } }
    }

    public static string AbSlot
    {
        get { lock (_lock) { return _ab; } }
    }

    public static string GetDisplayName(string serial, string mode)
    {
        lock (_lock)
        {
            if (_deviceDisplayNames.TryGetValue(serial, out var name))
                return name;
        }
        return $"{serial} · {mode}";
    }

    public static void SetDeviceName(string serial, string brand, string model, string codename)
    {
        lock (_lock)
        {
            _deviceNames[serial] = (brand, model, codename);
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(brand) && brand != "-") parts.Add(brand);
            if (!string.IsNullOrEmpty(model) && model != "-") parts.Add(model);
            if (parts.Count > 0 && !string.IsNullOrEmpty(codename) && codename != "-")
                _deviceDisplayNames[serial] = $"{string.Join(" ", parts)} ({codename})";
            else if (parts.Count > 0)
                _deviceDisplayNames[serial] = string.Join(" ", parts);
            else
                _deviceDisplayNames[serial] = serial;
        }
    }

    public static void ClearDeviceName(string serial)
    {
        lock (_lock)
        {
            _deviceNames.Remove(serial);
            _deviceDisplayNames.Remove(serial);
        }
    }

    /// <summary>设备详情每次检测后写入：完整设备列表 + 当前活动设备。</summary>
    public static void SetDetection(List<(string Serial, string Mode)> devices, string? activeSerial, string? activeMode)
    {
        lock (_lock)
        {
            var oldSig = string.Join("|", _devices.Select(d => $"{d.Serial}={d.Mode}"));

            // 离线的无线条目（serial 含 “:”，adb server 的陈旧 TCP 残留）不是真实连接的设备：
            // 过滤掉，否则选择器挂着一个永远连不上的「离线」项，心跳还会永远跟踪它
            devices = (devices ?? new List<(string, string)>())
                .Where(d => !(d.Mode == "离线" && d.Serial.Contains(':')))
                .ToList();

            _devices = devices;
            _lastDetect = DateTime.UtcNow;

            // 无线设备（serial 形如 ip:port）在线 → 刷新心跳扫描窗口（无线连断不产生 USB 事件）
            if (_devices.Any(d => d.Serial.Contains(':')))
                _wirelessSeenUtc = DateTime.UtcNow;

            var userSerial = MainWindow.SelectedSerial;
            var userStillOnline = !string.IsNullOrEmpty(userSerial) && _devices.Any(d => d.Serial == userSerial);

            if (userStillOnline)
            {
                var userDev = _devices.First(d => d.Serial == userSerial);
                _activeSerial = userSerial;
                _activeMode = userDev.Mode;
            }
            else if (activeSerial is not null && _devices.Any(d => d.Serial == activeSerial))
            {
                _activeSerial = activeSerial;
                _activeMode = activeMode;
            }
            else
            {
                _activeSerial = _devices.Count > 0 ? _devices[0].Serial : null;
                _activeMode = _devices.Count > 0 ? _devices[0].Mode : null;
                if (_devices.Count == 0)
                {
                    _codename = "-";
                    _bl = "-";
                    _ab = "-";
                }
            }

            var currentSerials = new HashSet<string>(_devices.Select(d => d.Serial));
            var toRemove = _deviceNames.Keys.Where(k => !currentSerials.Contains(k)).ToList();
            foreach (var k in toRemove)
            {
                _deviceNames.Remove(k);
                _deviceDisplayNames.Remove(k);
            }

            // 设备变化时通知 UI
            // 设备集合真正变化时才通知 UI（复查轮次结果无变化时不触发，避免无谓刷新）
            var newSig = string.Join("|", _devices.Select(d => $"{d.Serial}={d.Mode}"));
            if (newSig != oldSig)
            {
                try { DevicesChanged?.Invoke(); } catch { }
            }
        }
    }

    /// <summary>设备详情页完整设备信息后写入。</summary>
    public static void SetInfo(string codename, string bl, string ab)
    {
        lock (_lock)
        {
            _codename = string.IsNullOrEmpty(codename) ? "-" : codename;
            _bl = string.IsNullOrEmpty(bl) ? "-" : bl;
            _ab = string.IsNullOrEmpty(ab) ? "-" : ab;
        }
    }

    public static bool IsAdbMode(string? mode)
    {
        return !string.IsNullOrEmpty(mode) && !IsFastbootMode(mode);
    }

    public static bool IsFastbootMode(string? mode)
    {
        var m = mode ?? "";
        return m.StartsWith("Fastboot", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>启动 USB 事件监听并立即检测一次；此后完全由插拔事件驱动，无常驻轮询。</summary>
    public static void StartDeviceWatch()
    {
        lock (_watcherLock)
        {
            if (_usbWatcher is not null) return;

            try
            {
                // 监听 USB 设备插入/移除事件（WITHIN 1 = WMI 内部 1 秒轮询一次，事件送达最多迟 1 秒；
                // 2 的时候实测插线后要等 2-3 秒才刷出来，是「设备检查不及时」的一半原因）
                var insertQuery = new WqlEventQuery("SELECT * FROM __InstanceCreationEvent WITHIN 1 WHERE TargetInstance ISA 'Win32_USBControllerDevice'");
                var removeQuery = new WqlEventQuery("SELECT * FROM __InstanceDeletionEvent WITHIN 1 WHERE TargetInstance ISA 'Win32_USBControllerDevice'");

                _usbWatcher = new ManagementEventWatcher(insertQuery);
                _usbWatcher.EventArrived += (_, _) => OnUsbChange();
                _usbWatcher.Start();

                // 必须保存引用：局部变量既停不掉也 Dispose 不了，还可能被 GC 提前回收
                _usbRemoveWatcher = new ManagementEventWatcher(removeQuery);
                _usbRemoveWatcher.EventArrived += (_, _) => OnUsbChange();
                _usbRemoveWatcher.Start();
            }
            catch
            {
                // WMI 不可用：失去插拔即时感知，只剩启动时这一次检测（罕见，重启应用可恢复）
                StopWatchers();
                _usbWatcher = null;
            }

            // 启动时先出 PnP 快照（设备管理器瞬时上屏），再跑一次 adb 权威检测补全状态。
            // PnP 空仓时允许扫一次 adb devices：发现开机前就已连上的无线设备（只此一次）
            _startupScanPending = true;
            _ = Task.Run(PublishPnpSnapshot);
            _ = DetectAndNotifyAsync();

            // 低频兜底心跳：无线 ADB 的连断、adb 守护进程重启、偶尔错过的 WMI 事件——
            // 这些状态变化统统不产生 USB 事件，纯事件驱动对它们是永久失明的（实测设备检查
            // 「有时不及时」的另一半根源）。10 秒一次复检成本可忽略：_detectBusy 单飞 +
            // 签名无变化时不动 UI 不写日志，不是回到当年 3 秒盲轮询的老路
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = new Timer(async _ =>
            {
                try { await DetectAndNotifyAsync(); } catch { }
            }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>释放 USB 事件监听（退出/切换轻模式时调用）。</summary>
    private static void StopWatchers()
    {
        try { _usbWatcher?.Stop(); } catch { }
        try { _usbWatcher?.Dispose(); } catch { }
        _usbWatcher = null;
        try { _usbRemoveWatcher?.Stop(); } catch { }
        try { _usbRemoveWatcher?.Dispose(); } catch { }
        _usbRemoveWatcher = null;
    }

    /// <summary>停止 USB 事件监听与待触发的复查定时器（退出时调用）。</summary>
    public static void StopDeviceWatch()
    {
            lock (_watcherLock)
            {
                StopWatchers();
                try { _debounceTimer?.Dispose(); } catch { }
                _debounceTimer = null;
                try { _confirmTimer?.Dispose(); } catch { }
                _confirmTimer = null;
                try { _heartbeatTimer?.Dispose(); } catch { }
                _heartbeatTimer = null;
            }
    }

    /// <summary>USB 变化回调（带防抖，避免插拔瞬间多次触发）。</summary>
    private static DateTime _lastPnpSnap = DateTime.MinValue;

    /// <summary>PnP 已上报 Android 设备但 adb 尚未确认（选择器此时不显示可选项）。</summary>
    public static bool PnpPending { get; private set; }

    /// <summary>发布 PnP 快照：设备管理器读到 Android 设备 = 进入「识别中」状态（不发布可选项——
    /// PnP 给出的是 Windows 设备实例 ID，不是 adb 序列号，拿去 -s 只会全部失败）。
    /// adb devices 复核确认后才发布真实序列号。</summary>
    private static void PublishPnpSnapshot()
    {
        try
        {
            var pnp = DetectUsbDevices();
            var wasPending = PnpPending;
            // 仅 adb/fastboot 可枚举的模式才算「识别中」：9008/MTK 由 ③½ 直接发布，
            // 不进 pending（否则 EDL 手机插着侧边栏永远「识别中」）
            PnpPending = pnp.Any(d => d.Mode is "ADB" or "Fastboot");
            if (PnpPending != wasPending)
            {
                try { DevicesChanged?.Invoke(); } catch { }
                try { EncryptedLogger.Log("INFO", "Detect", $"PnP 快照: count={pnp.Count}, pending={PnpPending}"); } catch { }
            }
        }
        catch { }
    }

    private static void OnUsbChange()
    {
        lock (_watcherLock)
        {
            // ① 即时 PnP 快照（设备管理器为准）：插入/拔出零命令瞬时反映到 UI。
            //    复合接口成对插拔的事件风暴用 300ms 时间戳去重
            if ((DateTime.UtcNow - _lastPnpSnap).TotalMilliseconds >= 300)
            {
                _lastPnpSnap = DateTime.UtcNow;
                PublishPnpSnapshot();
            }

            _debounceTimer?.Dispose();
            // ② 200ms 防抖后 adb 权威复核（真实状态/正确大小写/无线设备），再延迟复查一次：
            //    插线瞬间 ADB 接口常未就绪且就绪不会再产生 USB 事件（实测），只查一次会把
            //    刚插上的设备漏报成「未连接」
            _debounceTimer = new Timer(async _ =>
            {
                try { await DetectAndNotifyAsync(); } catch { }
                try { await Task.Delay(2500); } catch { }
                try { await DetectAndNotifyAsync(); } catch { }
            }, null, TimeSpan.FromMilliseconds(200), Timeout.InfiniteTimeSpan);
        }
    }


    /// <summary>检测设备并通知 UI。</summary>
    /// <summary>一次性延迟复查（断开确认/超时重试/授权等待），不构成常驻轮询。</summary>
    private static void ScheduleRecheck(int delayMs)
    {
        lock (_watcherLock)
        {
            _confirmTimer?.Dispose();
            _confirmTimer = new Timer(async _ =>
            {
                try { await DetectAndNotifyAsync(); } catch { }
            }, null, delayMs, Timeout.Infinite);
        }
    }

    /// <summary>检测设备并通知 UI（防重入；仅状态变化时写日志/动 UI）。
    /// 第一信号 = 设备管理器 PnP：PnP 没上报 Android 设备时，不跑任何 adb/fastboot 命令（用户要求：
    /// 以设备管理器为准，命令只在有设备时才允许执行，直到能正常读取）。</summary>
    private static async Task DetectAndNotifyAsync()
    {
        if (Interlocked.Exchange(ref _detectBusy, 1) == 1) return;
        try
        {
            // ① 设备管理器快照为第一信号（零命令）
            var pnp = DetectUsbDevices();

            // ② PnP 无 Android 设备（WMI 查询成功）。空仓 → 零指令返回：设备管理器没设备
            //    就不跑命令（用户要求，启动只扫一次例外）。缓存非空 → USB 可能刚拔出，但
            //    无线设备（PnP 永远看不见）的存留只有 adb devices 能确认：跑一轮存留核查，
            //    仍在线的保留（全无线时 UI 不动）、空了才清空。每次拔出事件/心跳只跑这一轮，
            //    不进重试循环
            if (pnp.Count == 0)
            {
                PnpPending = false;
                _pendingLogged = false;
                if (Devices.Count == 0)
                {
                    bool scan = _startupScanPending;
                    _startupScanPending = false;
                    // 无线窗口期（10 分钟内见过无线设备）心跳扫一次：纯无线连接不产生 USB
                    // 事件，掉线重连在窗口期内靠心跳补捉；窗口外零指令
                    if (!scan && DateTime.UtcNow - _wirelessSeenUtc < WirelessWindow)
                        scan = true;
                    if (scan)
                    {
                        var wireless = await DetectDevicesAsync(logToUi: false);
                        if (wireless.Count > 0)
                        {
                            var wSig = string.Join("|", wireless.Select(d => $"{d.Serial}={d.Mode}"));
                            if (wSig != _lastSig)
                            {
                                _lastSig = wSig;
                                SetDetection(wireless, wireless[0].Serial, wireless[0].Mode);
                                // 离线残留会被 SetDetection 过滤，日志按实际保留数说话
                                var kept = DeviceMonitor.Devices.Count;
                                try
                                {
                                    EncryptedLogger.Log("INFO", "Detect", kept > 0
                                        ? $"PnP 无 USB 设备：无线存留 {kept} 台"
                                        : "PnP 无 USB 设备：扫描到离线残留，未发布");
                                }
                                catch { }
                            }
                        }
                    }
                    return;
                }

                var survivors = await DetectDevicesAsync(logToUi: false);
                var newSig = string.Join("|", survivors.Select(d => $"{d.Serial}={d.Mode}"));
                var oldSig = string.Join("|", Devices.Select(d => $"{d.Serial}={d.Mode}"));
                if (newSig != oldSig)
                {
                    SetDetection(survivors,
                        survivors.Count > 0 ? survivors[0].Serial : null,
                        survivors.Count > 0 ? survivors[0].Mode : null);
                    _lastSig = newSig;
                    if (survivors.Count == 0)
                        _wirelessSeenUtc = DateTime.MinValue; // 全部掉线：关窗，恢复零指令待机
                    try
                    {
                        EncryptedLogger.Log("INFO", "Detect", survivors.Count == 0
                            ? "PnP 无 USB 设备且 adb 无存留：已清空"
                            : $"PnP 无 USB 设备：保留无线存留 {survivors.Count} 台");
                    }
                    catch { }
                }
                return;
            }

            // ③ PnP 有设备 → 跑权威命令复核（直到能正常读取设备）。
            //    纯 9008/MTK 会话例外：串口设备 adb/fastboot 永远枚举不到，命令白跑
            var needCmdProbe = pnp.Any(d => d.Mode is not ("9008" or "MTK"));
            var devices = needCmdProbe
                ? await DetectDevicesAsync(logToUi: true)
                : new List<(string Serial, string Mode)>();

            // ③½ 9008/MTK 不经过 adb/fastboot 协议——PnP 命中即并入发布列表，
            //     EDL/VCOM 手机插着就能进左下角选择器，而不是永远「识别中」
            foreach (var s in pnp)
            {
                if (s.Mode != "9008" && s.Mode != "MTK") continue;
                if (!devices.Any(d => d.Serial == s.Serial))
                    devices.Add(s);
            }

            // ④ PnP 有设备但 adb devices 为空：驱动/接口未就绪，不是拔线——不清空选择，
            //    进入 PnpPending 等待态持续重试（选择器保持无可选项，防 Windows 实例 ID 混入）。
            //    持续等待的日志只报一次（进入等待态时），3 秒复查期间不刷屏
            if (devices.Count == 0)
            {
                PnpPending = true;
                // 等待态选择器必须清成无可选项：残留条目会让用户点到一台已不在 adb 里的设备。
                // Devices.Count 守卫 = 只清一次，3 秒复查期间不反复刷 UI
                if (Devices.Count > 0)
                    SetDetection(new List<(string Serial, string Mode)>(), null, null);
                if (!_pendingLogged)
                {
                    _pendingLogged = true;
                    try { EncryptedLogger.Log("WARN", "Detect", "设备已接入但 adb/fastboot 未枚举到（驱动或接口未就绪），持续等待"); } catch { }
                    MainWindow.GlobalLogs?.Log("warn", "[!] 设备已接入但 adb 未枚举到（驱动/接口未就绪？），持续等待…");
                }
                if (_authStreak < 20)
                {
                    _authStreak++;
                    ScheduleRecheck(3000);
                }
                return;
            }
            PnpPending = false;
            _pendingLogged = false;

            // 稳态结果（有设备且无过渡态）→ 清空各限次重试计数
            var transitional = devices.Any(d => d.Mode == "未授权" || d.Mode == "离线");
            if (devices.Count > 0 && !transitional)
            {
                _authStreak = 0;
                _timeoutStreak = 0;
            }

            // （此处无设备分支已删：devices.Count==0 在上方 ④ 路径必然已 return）

            var sig = string.Join("|", devices.Select(d => $"{d.Serial}={d.Mode}"));
            if (sig == _lastSig) return; // 无变化：不刷日志不打扰 UI
            _lastSig = sig;

            SetDetection(devices,
                devices.Count > 0 ? devices[0].Serial : null,
                devices.Count > 0 ? devices[0].Mode : null);

            try
            {
                EncryptedLogger.Log("INFO", "Detect",
                    $"count={devices.Count}, devices=[{string.Join(", ", devices.Select(d => $"{d.Serial}({d.Mode})"))}]");
            }
            catch { }

            // 过渡态（未授权/离线）等不来新的 USB 事件：限次延迟复查，
            // 覆盖用户在手机上点「允许调试」的窗口期，过后停止直到下次插拔
            if (transitional && _authStreak < 10)
            {
                _authStreak++;
                ScheduleRecheck(3000);
            }
        }
        catch (TimeoutException ex)
        {
            // adb/fastboot 超时 ≠ 无设备：跳过本轮（不累计空结果连击、不 SetDetection、不动
            // 缓存设备名）——否则拔线卡死 adb server 时连续两次 3 秒超时会把设备物理还在的
            // 误判成断开，用户选中的设备被静默清除。真实拔线（连续两次真·空结果）不受影响
            try { EncryptedLogger.Log("WARN", "Detect", $"检测超时（跳过本轮，不计断开）: {ex.Message}"); } catch { }

            // 无轮询兜底后超时不能就此停摆：限次延迟重试（adb server 拉起中通常 1-2 次内恢复）
            if (_timeoutStreak < 5)
            {
                _timeoutStreak++;
                ScheduleRecheck(3000);
            }
        }
        catch (Exception ex)
        {
            // 检测故障留痕到 session 日志
            try { EncryptedLogger.Log("ERROR", "Detect", ex.ToString()); } catch { }
        }
        finally { Interlocked.Exchange(ref _detectBusy, 0); }
    }

    /// <summary>
    /// 统一探测：WMI Win32_PnPEntity 瞬间读取设备管理器的 Android 设备。
    /// USB 设备：WMI 直接拿 serial + 模式，不跑任何命令 → 瞬间返回。
    /// 无线 ADB：WMI 看不到，仅在 WMI 没发现任何 USB 设备时才跑 adb devices 补充。
    /// </summary>
    public static async Task<List<(string Serial, string Mode)>> DetectDevicesAsync(bool logToUi = false)
    {
        // 设备列表始终以 adb devices 为权威（序列号大小写规范、含无线 adb、含真实状态）。
        // 触发时机以设备管理器 PnP 快照为准：PnP 没上报 Android 设备就不跑任何命令（用户要求）。
        var result = new List<(string Serial, string Mode)>();

        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is not null)
        {
            var adbLines = await SafeLinesAsync(adb, "devices");
            var adbDevs = 0;
            foreach (var line in adbLines)
            {
                if (line.StartsWith("List") || string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('\t');
                if (parts.Length < 2) continue;
                var serial = parts[0].Trim();
                if (result.Any(r => r.Serial == serial)) continue;
                adbDevs++;
                result.Add((serial, parts[1].Trim() switch
                {
                    "device" => "ADB",
                    "unauthorized" => "未授权",
                    "recovery" => "Recovery",
                    "sideload" => "Sideload",
                    "offline" => "离线",
                    _ => parts[1].Trim()
                }));
            }
            if (logToUi) MainWindow.GlobalLogs?.Log("info", $"[检测] adb devices → {adbDevs} 台");
        }

        // fastboot 设备不会出现在 adb devices 里（bootloader 协议不同），必须单独跑 fastboot devices。
        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (fb is not null)
        {
            var fbLines = await SafeLinesAsync(fb, "devices");
            var fbDevs = 0;
            foreach (var line in fbLines)
            {
                if (line.StartsWith("List", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(line)) continue;
                var fbParts = line.Split('\t');
                if (fbParts.Length < 2) continue;
                var fbSerial = fbParts[0].Trim();
                if (fbSerial.Length == 0 || result.Any(r => r.Serial == fbSerial)) continue;
                fbDevs++;
                result.Add((fbSerial, "Fastboot"));
            }
            if (logToUi) MainWindow.GlobalLogs?.Log("info", $"[检测] fastboot devices → {fbDevs} 台");
        }
        return result;
    }

    /// <summary>
    /// <summary>
    /// 用 WMI Win32_PnPEntity 瞬间探测 USB 上的 Android 设备。
    /// PNPDeviceID 格式：USB\VID_xxxx&PID_xxxx\序列号，最后一段就是设备序列号。
    /// </summary>
    // [PnP 快照专用] 仅作插拔事件的瞬时信号源：PNP 序列号会被 Windows 大写化（adb -s 大小写
    // 敏感），因此快照进 UI 前必须过 MergePnpWithCached 保留缓存中的真实大小写；且 PnP 看不到
    // 真实状态（device/未授权/recovery）——权威状态永远以 adb devices 复核为准。
    private static List<(string Serial, string Mode)> DetectUsbDevices()
    {
        var result = new List<(string Serial, string Mode)>();
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USB\\\\VID_%'");
            foreach (var o in searcher.Get())
            {
                var pnp = o["PNPDeviceID"] as string ?? "";
                if (pnp.Length == 0) continue;

                var lastSlash = pnp.LastIndexOfAny(new char[] { Convert.ToChar(92) });
                if (lastSlash < 0 || lastSlash == pnp.Length - 1) continue;
                var serial = pnp[(lastSlash + 1)..];
                if (string.IsNullOrEmpty(serial) || serial.Length < 4) continue;

                // 根据 VID/PID 判断模式
                var mode = DetectModeFromPnpId(pnp, o["Name"] as string ?? "");
                if (mode is null) continue;

                // 9008/MTK 走串口（QDLoader/VCOM 驱动）：名字带 (COMx) 时序列号用 COM 口名，
                // 与 EdlComTools 的枚举口径一致；缺驱动时无 COM 后缀，退回 Windows 实例 ID（仅展示）
                if (mode == "9008" || mode == "MTK")
                {
                    var cm = System.Text.RegularExpressions.Regex.Match(
                        o["Name"] as string ?? "", @"\((COM\d+)\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (cm.Success) serial = cm.Groups[1].Value;
                }

                if (result.Any(r => r.Serial == serial)) continue;
                result.Add((serial, mode));
            }
        }
        catch { }
        return result;
    }

    /// <summary>根据 PNPDeviceID 的 VID/PID 判断设备模式，不匹配返回 null。</summary>
    private static string? DetectModeFromPnpId(string pnp, string name)
    {
        var upper = pnp.ToUpperInvariant();
        var nameLower = name.ToLowerInvariant();

        // ① 名字直接点名 9008/QDLoader 优先判定：小米自有 VID（2717）的 EDL 复合接口
        //    PNP ID 不带 Qualcomm PID_9008，只靠 VID 表会掉进通用 ADB 分支误标（实证）
        if (nameLower.Contains("9008") || nameLower.Contains("qdloader"))
            return "9008";

        // ② Qualcomm EDL 的 VID+PID 白名单（PID 固定，无外设撞车）
        if (upper.Contains("VID_05C6&PID_9008") || upper.Contains("VID_05C6&PID_9006")
            || upper.Contains("VID_05C6&PID_900E"))
            return "9008";

        // ③ 设备管理器里的手机模式接口都带明确名称（Google 通用驱动命名）：
        //    Android Composite ADB Interface / Android Bootloader Interface / Android ADB Interface
        if (nameLower.Contains("fastboot") || nameLower.Contains("bootloader"))
            return "Fastboot";

        if (nameLower.Contains("adb") || nameLower.Contains("android"))
        {
            // 名字点名了传输类接口（MTP/PTP/音频/充电/大容量存储）：不可刷机，不计入
            if (nameLower.Contains("audio") || nameLower.Contains("charging")
                || nameLower.Contains("mtp") || nameLower.Contains("ptp")
                || nameLower.Contains("mass storage"))
                return null;
            return "ADB";
        }

        // ④ 名字是泛称（USB Composite Device / USB 输入设备）时，仅认手机模式的稳定 VID+PID
        //    白名单。禁止裸厂商 VID 匹配：VID_2717 覆盖小米全线外设，键鼠接收器
        //    VID_2717&PID_50DF 曾被当成 ADB 手机 → 幽灵「识别中」死循环（实证）
        if (upper.Contains("VID_18D1&PID_D00D") || upper.Contains("VID_18D1&PID_4EE0")
            || upper.Contains("VID_2717&PID_FF40") || upper.Contains("VID_2A70&PID_FF40"))
            return "Fastboot";
        if (upper.Contains("VID_18D1&PID_D001") || upper.Contains("VID_18D1&PID_D002")
            || upper.Contains("VID_2717&PID_FF48") || upper.Contains("VID_2717&PID_FF49")
            || upper.Contains("VID_2A70&PID_FF48") || upper.Contains("VID_2A70&PID_FF49"))
            return "ADB";

        // ⑤ MTK（联发科）BROM/preloader VCOM 口：名字点名（MediaTek/MTK USB Port、
        //    PreLoader、VCOM、BROM）。裸 VID_0E8D 不匹配——联发科芯片也用在蓝牙等
        //    外设上，会重蹈键鼠接收器幽灵的覆辙
        if (nameLower.Contains("mediatek usb port") || nameLower.Contains("mtk usb port")
            || nameLower.Contains("vcom") || nameLower.Contains("preloader")
            || nameLower.Contains("brom"))
            return "MTK";
        if (upper.Contains("VID_0E8D&PID_0003") || upper.Contains("VID_0E8D&PID_0023")
            || upper.Contains("VID_0E8D&PID_2000"))
            return "MTK";

        return null;
    }
    private static async Task<List<string>> SafeLinesAsync(string exe, string args)
    {
        try
        {
            // 检测指令记录进会话日志（[CMD] 条目，用户要求每条指令留痕）
            return await AndroidTools.RunToolLines(exe, args, default, TimeSpan.FromSeconds(3), logCmd: true);
        }
        catch (TimeoutException)
        {
            // 超时不能吞成空列表：与「adb devices 真返回空」不可区分会被误判成无设备
            // （adb server 卡死时连续超时是常态）——向上传播由 DetectAndNotifyAsync 跳过本轮
            throw;
        }
        catch
        {
            return new List<string>();
        }
    }
}
