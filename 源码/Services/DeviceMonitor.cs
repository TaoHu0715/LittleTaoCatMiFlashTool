using System.Management;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>设备状态共享单例：USB 事件即时检测，带按接口类型门控的恢复复查。</summary>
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
    private static bool _cmRegistered; // CM 内核通知已注册（false = 回落 WMI WITHIN 1 轮询）
    private static Timer? _debounceTimer;
    private static Timer? _confirmTimer;
    private static Timer? _heartbeatTimer;
    private static int _authStreak;    // 未授权/离线过渡态的已复查次数（限次）
    private static int _timeoutStreak; // 检测超时的已重试次数（限次）
    private static bool _pendingLogged; // PnpPending 等待态的日志只报一次
    private static string _lastSig = "\u0000init";
    private static string _probeSnapshotSig = "\u0000init";
    private static int _emptyProbeAttempts;
    private static int _emptyPnpSnapshots;
    private static DateTime _lastProtocolProbeUtc = DateTime.MinValue;

    /// <summary>最近一次看到无线设备（IP:端口或 mDNS 序列号）的时刻；10 分钟窗口期内心跳扫描保持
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

            // 离线的无线条目（adb server 的陈旧 TCP/mDNS 残留）不是真实连接的设备：
            // 过滤掉，否则选择器挂着一个永远连不上的「离线」项，心跳还会永远跟踪它
            devices = (devices ?? new List<(string, string)>())
                .Where(d => !(d.Mode == "离线" && DeviceProbePolicy.IsWirelessSerial(d.Serial)))
                .ToList();

            _devices = devices;
            _lastDetect = DateTime.UtcNow;

            // 无线设备在线 → 刷新心跳扫描窗口（无线连断不产生 USB 事件）
            if (_devices.Any(d => DeviceProbePolicy.IsWirelessSerial(d.Serial)))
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

    /// <summary>启动 USB 事件监听并立即检测一次，同时以接口门控的复查补漏。</summary>
    public static void StartDeviceWatch()
    {
        lock (_watcherLock)
        {
            if (_usbWatcher is not null || _cmRegistered) return;

            // 首选 CfgMgr32 内核通知：插拔事件即时送达。WMI WITHIN 1 是内部 1 秒轮询，
            // 事件最多迟 1 秒（2 的时候实测插线后要等 2-3 秒才刷出来）；注册失败回落 WMI，
            // 感知路径不降级为零。两通道走同一条 OnUsbChange 管线，重复事件由 300ms 节流兜住
            var cmStarted = false;
            try { cmStarted = UsbCmNotify.TryRegister(OnUsbChange); } catch { cmStarted = false; }
            _cmRegistered = cmStarted;
            if (!cmStarted)
            {
                try
                {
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
                    // WMI 也不可用：失去插拔即时感知，只剩启动时这一次检测（罕见，重启应用可恢复）
                    StopWatchers();
                    _usbWatcher = null;
                }
            }
            try { EncryptedLogger.Log("INFO", "Detect", cmStarted ? "插拔事件通道: CM 内核通知（即时）" : "插拔事件通道: WMI 1 秒轮询（CM 注册失败）"); } catch { }

            // 启动时先出 PnP 快照（设备管理器瞬时上屏），再跑一次 adb 权威检测补全状态。
            // PnP 空仓时允许扫一次 adb devices：发现开机前就已连上的无线设备（只此一次）
            _startupScanPending = true;
            _ = Task.Run(PublishPnpSnapshot);
            _ = DetectAndNotifyAsync();

            // 低频兜底心跳：无线 ADB 的连断、adb 守护进程重启、偶尔错过的 WMI 事件——
            // 这些状态变化统统不产生 USB 事件，纯事件驱动对它们是永久失明的（实测设备检查
            // 「有时不及时」的另一半根源）。3 秒一次复检，_detectBusy 保证单飞，
            // 签名无变化时不动 UI；没有相关接口时不运行工具命令。
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = new Timer(async _ =>
            {
                try { await DetectAndNotifyAsync(); } catch { }
            }, null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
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
            if (_cmRegistered)
            {
                try { UsbCmNotify.Unregister(); } catch { }
                _cmRegistered = false;
            }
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
            var pnp = DetectUsbDevices(out var snapshotSucceeded);
            if (!snapshotSucceeded) return;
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
            if ((DateTime.UtcNow - _lastPnpSnap).TotalMilliseconds >= 300)
            {
                _lastPnpSnap = DateTime.UtcNow;
                PublishPnpSnapshot();
            }

            _debounceTimer?.Dispose();
            _emptyProbeAttempts = 0;
            _pendingLogged = false;
            _authStreak = 0;
            _debounceTimer = new Timer(async _ =>
            {
                // 首轮拿到稳定设备（非空、无未授权/离线）时 +2.5s 复查是纯白跑：每个未就绪
                // 场景（空结果/授权等待/超时）内部已有 3 秒限次复查兜底，无需固定二轮
                bool firstPassStable;
                try { firstPassStable = await DetectAndNotifyAsync(); }
                catch { firstPassStable = false; }
                if (!DeviceProbePolicy.ShouldRunFollowUpProbe(firstPassStable)) return;
                try { await Task.Delay(2500); } catch { }
                try { await DetectAndNotifyAsync(); } catch { }
            }, null, TimeSpan.FromMilliseconds(100), Timeout.InfiniteTimeSpan);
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
    /// 以设备管理器为准，命令只在有设备时才允许执行，直到能正常读取）。
    /// 返回 true = 本轮已得到稳定结果（有设备且无未授权/离线过渡态），插线防抖的
    /// +2.5s 延迟复查可以跳过；false = 未稳定，防抖定时器会安排一次立即复查。</summary>
    private static async Task<bool> DetectAndNotifyAsync()
    {
        if (Interlocked.Exchange(ref _detectBusy, 1) == 1) return false;
        try
        {
            // ① 设备管理器快照为第一信号（零命令）
            var pnp = DetectUsbDevices(out var snapshotSucceeded);
            if (!snapshotSucceeded)
            {
                _emptyPnpSnapshots = 0;
                return false;
            }
            _emptyPnpSnapshots = pnp.Count == 0 ? Math.Min(_emptyPnpSnapshots + 1, 2) : 0;
            if (pnp.Count > 0) _startupScanPending = false;
            var probeProtocols = pnp.Aggregate(DeviceProbeProtocols.None,
                (current, device) => current | DeviceProbePolicy.ProtocolForMode(device.Mode));
            var snapshotSig = DeviceProbePolicy.SnapshotSignature(pnp);
            if (snapshotSig != _probeSnapshotSig)
            {
                _probeSnapshotSig = snapshotSig;
                _emptyProbeAttempts = 0;
                _authStreak = 0;
                _pendingLogged = false;
            }

            // ② PnP 无 Android 设备（WMI 查询成功）。空仓 → 零指令返回：设备管理器没设备
            //    就不跑命令（用户要求，启动只扫一次例外）。有线设备经过两次成功的空快照
            //    确认断开；无线设备（PnP 永远看不见）继续用 adb devices 核查存留。
            if (pnp.Count == 0)
            {
                PnpPending = false;
                _pendingLogged = false;
                if (Devices.Count == 0)
                {
                    bool scan = _startupScanPending;
                    _startupScanPending = false;
                    if (!scan && DateTime.UtcNow - _wirelessSeenUtc < WirelessWindow)
                        scan = true;
                    if (scan)
                    {
                        var wireless = await DetectDevicesAsync(logToUi: false, protocols: DeviceProbeProtocols.Adb);
                        if (wireless.Count > 0)
                        {
                            var wSig = string.Join("|", wireless.Select(d => $"{d.Serial}={d.Mode}"));
                            var wirelessPublishedSig = string.Join("|", Devices.Select(d => $"{d.Serial}={d.Mode}"));
                            if (wSig != _lastSig || wSig != wirelessPublishedSig)
                            {
                                _lastSig = wSig;
                                SetDetection(wireless, wireless[0].Serial, wireless[0].Mode);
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
                    return false;
                }

                var cachedDevices = Devices;
                var hasWireless = cachedDevices.Any(d => DeviceProbePolicy.IsWirelessSerial(d.Serial));
                if (!hasWireless)
                {
                    // 两次成功的空快照确认断开，漏掉插拔事件时也能恢复，且无需运行设备命令。
                    if (_emptyPnpSnapshots >= 2)
                    {
                        SetDetection(new List<(string Serial, string Mode)>(), null, null);
                        _lastSig = "";
                    }
                    return false;
                }

                var survivors = await DetectDevicesAsync(logToUi: false, protocols: DeviceProbeProtocols.Adb);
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
                return false;
            }

            // ③ 按 PnP 接口类型复核：只调用该接口对应的协议；无线例外在空 PnP 分支只查 ADB。
            var canProbeSnapshot = DeviceProbePolicy.ShouldProbe(probeProtocols, _emptyProbeAttempts,
                _lastProtocolProbeUtc, DateTime.UtcNow);
            if (probeProtocols != DeviceProbeProtocols.None && !canProbeSnapshot) return false;
            if (canProbeSnapshot) _lastProtocolProbeUtc = DateTime.UtcNow;
            var devices = canProbeSnapshot
                ? await DetectDevicesAsync(logToUi: false, protocols: probeProtocols)
                : new List<(string Serial, string Mode)>();

            // ③½ 9008/MTK 不经过 adb/fastboot 协议——PnP 命中即并入发布列表。
            foreach (var s in pnp)
            {
                if (s.Mode != "9008" && s.Mode != "MTK") continue;
                if (!devices.Any(d => d.Serial == s.Serial))
                    devices.Add(s);
            }

            // 普通 USB 接口不进入协议等待态，也不会因心跳反复启动工具。
            if (probeProtocols == DeviceProbeProtocols.None)
            {
                PnpPending = false;
                _pendingLogged = false;
                if (devices.Count > 0)
                    SetDetection(devices, devices[0].Serial, devices[0].Mode);
                else if (Devices.Count > 0)
                    SetDetection(devices, null, null);
                return false;
            }

            // 插入后先快速复查；次数耗尽后由心跳按恢复间隔继续，避免驱动晚就绪后永久漏报。
            if (devices.Count == 0)
            {
                PnpPending = true;
                if (canProbeSnapshot)
                    _emptyProbeAttempts = Math.Min(_emptyProbeAttempts + 1, DeviceProbePolicy.MaxEmptyProbeAttempts);
                if (Devices.Count > 0)
                    SetDetection(new List<(string Serial, string Mode)>(), null, null);
                if (!_pendingLogged)
                {
                    _pendingLogged = true;
                    try { EncryptedLogger.Log("WARN", "Detect", "已发现 ADB/Fastboot 接口但协议未枚举到设备，将自动复查接口就绪状态"); } catch { }
                    MainWindow.GlobalLogs?.Log("warn", "[!] 已发现 ADB/Fastboot 接口，正在等待设备就绪并自动复查…");
                }
                if (DeviceProbePolicy.ShouldRetryEmpty(_emptyProbeAttempts))
                    ScheduleRecheck(3000);
                return false;
            }

            PnpPending = false;
            _pendingLogged = false;

            // 稳态结果（有设备且无过渡态）→ 清空各限次重试计数
            var transitional = devices.Any(d => d.Mode == "未授权" || d.Mode == "离线");
            var settled = devices.Count > 0 && !transitional;
            if (settled)
            {
                _emptyProbeAttempts = 0;
                _authStreak = 0;
                _timeoutStreak = 0;
            }

            // 授权状态不变也要继续短间隔复查，用户点击允许不会产生 USB 事件。
            if (transitional && _authStreak < 10)
            {
                _authStreak++;
                ScheduleRecheck(3000);
            }

            // （此处无设备分支已删：devices.Count==0 在上方 ④ 路径必然已 return）

            var sig = string.Join("|", devices.Select(d => $"{d.Serial}={d.Mode}"));
            var publishedSig = string.Join("|", Devices.Select(d => $"{d.Serial}={d.Mode}"));
            if (sig == _lastSig && sig == publishedSig) return settled;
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

            return settled;
        }
        catch (TimeoutException ex)
        {
            // adb/fastboot 超时 ≠ 无设备：跳过本轮（不累计空结果连击、不 SetDetection、不动
            // 缓存设备名）——否则拔线卡死 adb server 时连续两次 3 秒超时会把设备物理还在的
            // 误判成断开，用户选中的设备被静默清除。真实拔线（连续两次真·空结果）不受影响
            try { EncryptedLogger.Log("WARN", "Detect", $"检测超时（跳过本轮，不计断开）: {ex.Message}"); } catch { }

            // adb server 拉起中先短间隔重试，后续由心跳兜底。
            if (_timeoutStreak < 5)
            {
                _timeoutStreak++;
                ScheduleRecheck(3000);
            }
            return false;
        }
        catch (Exception ex)
        {
            // 检测故障留痕到 session 日志
            try { EncryptedLogger.Log("ERROR", "Detect", ex.ToString()); } catch { }
            return false;
        }
        finally { Interlocked.Exchange(ref _detectBusy, 0); }
    }

    /// <summary>
    /// 按指定协议读取设备列表；真实序列号、授权状态和连接状态以协议输出为准。
    /// 自动监控先根据 PnP 决定允许调用的协议，手动检测可同时读取两种协议。
    /// </summary>
    public static async Task<List<(string Serial, string Mode)>> DetectDevicesAsync(
        bool logToUi = false, DeviceProbeProtocols protocols = DeviceProbeProtocols.Both)
    {
        // 设备列表始终以 adb devices 为权威（序列号大小写规范、含无线 adb、含真实状态）。
        // 触发时机以设备管理器 PnP 快照为准：PnP 没上报 Android 设备就不跑任何命令（用户要求）。
        var result = new List<(string Serial, string Mode)>();

        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is not null && protocols.HasFlag(DeviceProbeProtocols.Adb))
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
        if (fb is not null && protocols.HasFlag(DeviceProbeProtocols.Fastboot))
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
    private static List<(string Serial, string Mode)> DetectUsbDevices(out bool snapshotSucceeded)
    {
        snapshotSucceeded = false;
        var result = new List<(string Serial, string Mode)>();
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID, CompatibleID FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USB\\\\VID_%'");
            foreach (var o in searcher.Get())
            {
                var pnp = o["PNPDeviceID"] as string ?? "";
                if (pnp.Length == 0) continue;

                var lastSlash = pnp.LastIndexOfAny(new char[] { Convert.ToChar(92) });
                if (lastSlash < 0 || lastSlash == pnp.Length - 1) continue;
                var serial = pnp[(lastSlash + 1)..];
                if (string.IsNullOrEmpty(serial) || serial.Length < 4) continue;

                // 根据 VID/PID 判断模式
                var mode = DeviceProbePolicy.Classify(pnp, o["Name"] as string ?? "",
                    o["CompatibleID"] as string[]);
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
            snapshotSucceeded = true;
        }
        catch { }
        return result;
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
