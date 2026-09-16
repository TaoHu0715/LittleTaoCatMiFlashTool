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

    /// <summary>设备详情页每次检测后写入：完整设备列表 + 当前活动设备。</summary>
    public static void SetDetection(List<(string Serial, string Mode)> devices, string? activeSerial, string? activeMode)
    {
        lock (_lock)
        {
            _devices = devices ?? new List<(string, string)>();
            _lastDetect = DateTime.UtcNow;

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

            // 清除断开设备的名称缓存
            var currentSerials = new HashSet<string>(_devices.Select(d => d.Serial));
            var toRemove = _deviceNames.Keys.Where(k => !currentSerials.Contains(k)).ToList();
            foreach (var k in toRemove)
            {
                _deviceNames.Remove(k);
                _deviceDisplayNames.Remove(k);
            }

            // 设备变化时通知 UI
            try { DevicesChanged?.Invoke(); } catch { }
        }
    }

    /// <summary>设备详情页读完整设备信息后写入。</summary>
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

    /// <summary>启动 USB 设备监听（App 启动时调用一次）。</summary>
    public static void StartAutoPolling()
    {
        lock (_watcherLock)
        {
            if (_usbWatcher is not null) return;

            try
            {
                // 监听 USB 设备插入/移除事件
                var insertQuery = new WqlEventQuery("SELECT * FROM __InstanceCreationEvent WITHIN 2 WHERE TargetInstance ISA 'Win32_USBControllerDevice'");
                var removeQuery = new WqlEventQuery("SELECT * FROM __InstanceDeletionEvent WITHIN 2 WHERE TargetInstance ISA 'Win32_USBControllerDevice'");

                _usbWatcher = new ManagementEventWatcher(insertQuery);
                _usbWatcher.EventArrived += (_, _) => OnUsbChange();
                _usbWatcher.Start();

                // 必须保存引用：局部变量既停不掉也 Dispose 不了，还可能被 GC 提前回收
                _usbRemoveWatcher = new ManagementEventWatcher(removeQuery);
                _usbRemoveWatcher.EventArrived += (_, _) => OnUsbChange();
                _usbRemoveWatcher.Start();

                // 启动时先检测一次
                _ = DetectAndNotifyAsync();
            }
            catch
            {
                // WMI 不可用时回退到低频轮询
                StopWatchers();
                _usbWatcher = null;
                StartFallbackPolling();
            }
        }
    }

    /// <summary>释放 USB 事件监听（退出/切换轮询模式时调用）。</summary>
    private static void StopWatchers()
    {
        try { _usbWatcher?.Stop(); } catch { }
        try { _usbWatcher?.Dispose(); } catch { }
        _usbWatcher = null;
        try { _usbRemoveWatcher?.Stop(); } catch { }
        try { _usbRemoveWatcher?.Dispose(); } catch { }
        _usbRemoveWatcher = null;
    }

    /// <summary>停止 USB 监听（供退出时调用）。</summary>
    public static void StopAutoPolling()
    {
        lock (_watcherLock) StopWatchers();
    }

    /// <summary>USB 变化回调（带防抖，避免插拔瞬间多次触发）。</summary>
    private static void OnUsbChange()
    {
        lock (_watcherLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(async _ =>
            {
                try { await DetectAndNotifyAsync(); }
                catch { }
            }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>低频兜底轮询（WMI 不可用时）。</summary>
    private static void StartFallbackPolling()
    {
        var timer = new Timer(async _ =>
        {
            try { await DetectAndNotifyAsync(); }
            catch { }
        }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    /// <summary>检测设备并通知 UI。</summary>
    private static async Task DetectAndNotifyAsync()
    {
        try
        {
            var devices = await DetectDevicesAsync();
            SetDetection(devices,
                devices.Count > 0 ? devices[0].Serial : null,
                devices.Count > 0 ? devices[0].Mode : null);

            try
            {
                EncryptedLogger.Log("INFO", "设备检测",
                    $"count={devices.Count}, devices=[{string.Join(", ", devices.Select(d => $"{d.Serial}({d.Mode})"))}]");
            }
            catch { }
        }
        catch { }
    }

    /// <summary>统一探测：同时查 fastboot(含 FastbootD 区分) 与 adb（含 recovery/sideload 状态）。</summary>
    public static async Task<List<(string Serial, string Mode)>> DetectDevicesAsync()
    {
        var result = new List<(string, string)>();
        var adb = AndroidTools.ToolPath("adb.exe");
        var fastboot = AndroidTools.ToolPath("fastboot.exe");
        var adbTask = adb is not null ? SafeLinesAsync(adb, "devices") : Task.FromResult(new List<string>());
        var fbTask = fastboot is not null ? SafeLinesAsync(fastboot, "devices") : Task.FromResult(new List<string>());
        await Task.WhenAll(adbTask, fbTask);

        foreach (var line in fbTask.Result)
        {
            if (line.StartsWith("List") || string.IsNullOrWhiteSpace(line)) continue;
            var serial = line.Split('\t', ' ')[0].Trim();
            if (string.IsNullOrEmpty(serial)) continue;

            var mode = "Fastboot";
            if (fastboot is not null)
            {
                try
                {
                    var vars = await AndroidTools.RunToolLines(fastboot, $"-s {serial} getvar is-userspace", default, TimeSpan.FromSeconds(8));
                    var v = vars.FirstOrDefault(l => l.Contains("is-userspace"))?.Trim() ?? "";
                    if (v.Contains("yes", StringComparison.OrdinalIgnoreCase))
                        mode = "FastbootD";
                }
                catch { }
            }
            result.Add((serial, mode));
        }

        foreach (var line in adbTask.Result)
        {
            if (line.StartsWith("List") || string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split('\t');
            if (parts.Length < 2) continue;
            result.Add((parts[0].Trim(), parts[1].Trim() switch
            {
                "device" => "ADB",
                "unauthorized" => "未授权",
                "recovery" => "Recovery",
                "sideload" => "Sideload",
                "offline" => "离线",
                _ => parts[1].Trim()
            }));
        }
        return result;
    }

    private static async Task<List<string>> SafeLinesAsync(string exe, string args)
    {
        try
        {
            return await AndroidTools.RunToolLines(exe, args, default, TimeSpan.FromSeconds(3));
        }
        catch
        {
            return new List<string>();
        }
    }
}
