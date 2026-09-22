using System.Management;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>璁惧鐘舵€佸叡浜崟渚嬶細閫氳繃 WMI 鐩戝惉 USB 璁惧鎻掓嫈浜嬩欢瑙﹀彂妫€娴嬶紝涓嶅啀杞銆?/summary>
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

    /// <summary>璁惧鍒楄〃鍙樺寲鏃惰Е鍙戯紙鎻掓嫈/杩炴帴/鏂紑锛夈€?/summary>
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
        return $"{serial} 路 {mode}";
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

    /// <summary>璁惧璇︽儏椤垫瘡娆℃娴嬪悗鍐欏叆锛氬畬鏁磋澶囧垪琛?+ 褰撳墠娲诲姩璁惧銆?/summary>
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

            var currentSerials = new HashSet<string>(_devices.Select(d => d.Serial));
            var toRemove = _deviceNames.Keys.Where(k => !currentSerials.Contains(k)).ToList();
            foreach (var k in toRemove)
            {
                _deviceNames.Remove(k);
                _deviceDisplayNames.Remove(k);
            }

            // 璁惧鍙樺寲鏃堕€氱煡 UI
            try { DevicesChanged?.Invoke(); } catch { }
        }
    }

    /// <summary>璁惧璇︽儏椤佃瀹屾暣璁惧淇℃伅鍚庡啓鍏ャ€?/summary>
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

    /// <summary>鍚姩 USB 璁惧鐩戝惉锛圓pp 鍚姩鏃惰皟鐢ㄤ竴娆★級銆?/summary>
    public static void StartAutoPolling()
    {
        lock (_watcherLock)
        {
            if (_usbWatcher is not null) return;

            try
            {
                // 鐩戝惉 USB 璁惧鎻掑叆/绉婚櫎浜嬩欢
                var insertQuery = new WqlEventQuery("SELECT * FROM __InstanceCreationEvent WITHIN 2 WHERE TargetInstance ISA 'Win32_USBControllerDevice'");
                var removeQuery = new WqlEventQuery("SELECT * FROM __InstanceDeletionEvent WITHIN 2 WHERE TargetInstance ISA 'Win32_USBControllerDevice'");

                _usbWatcher = new ManagementEventWatcher(insertQuery);
                _usbWatcher.EventArrived += (_, _) => OnUsbChange();
                _usbWatcher.Start();

                // 蹇呴』淇濆瓨寮曠敤锛氬眬閮ㄥ彉閲忔棦鍋滀笉鎺変篃 Dispose 涓嶄簡锛岃繕鍙兘琚?GC 鎻愬墠鍥炴敹
                _usbRemoveWatcher = new ManagementEventWatcher(removeQuery);
                _usbRemoveWatcher.EventArrived += (_, _) => OnUsbChange();
                _usbRemoveWatcher.Start();

                // 鍚姩鏃跺厛妫€娴嬩竴娆?                _ = DetectAndNotifyAsync();
            }
            catch
            {
                // WMI 涓嶅彲鐢ㄦ椂鍥為€€鍒颁綆棰戣疆璇?                StopWatchers();
                _usbWatcher = null;
                StartFallbackPolling();
            }
        }
    }

    /// <summary>閲婃斁 USB 浜嬩欢鐩戝惉锛堥€€鍑?鍒囨崲杞妯″紡鏃惰皟鐢級銆?/summary>
    private static void StopWatchers()
    {
        try { _usbWatcher?.Stop(); } catch { }
        try { _usbWatcher?.Dispose(); } catch { }
        _usbWatcher = null;
        try { _usbRemoveWatcher?.Stop(); } catch { }
        try { _usbRemoveWatcher?.Dispose(); } catch { }
        _usbRemoveWatcher = null;
    }

    /// <summary>鍋滄 USB 鐩戝惉锛堜緵閫€鍑烘椂璋冪敤锛夈€?/summary>
    public static void StopAutoPolling()
    {
        lock (_watcherLock) StopWatchers();
    }

    /// <summary>USB 鍙樺寲鍥炶皟锛堝甫闃叉姈锛岄伩鍏嶆彃鎷旂灛闂村娆¤Е鍙戯級銆?/summary>
    private static void OnUsbChange()
    {
        lock (_watcherLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(async _ =>
            {
                try { await DetectAndNotifyAsync(); }
                catch { }
            }, null, TimeSpan.FromMilliseconds(200), Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>浣庨鍏滃簳杞锛圵MI 涓嶅彲鐢ㄦ椂锛夈€?/summary>
    private static void StartFallbackPolling()
    {
        var timer = new Timer(async _ =>
        {
            try { await DetectAndNotifyAsync(); }
            catch { }
        }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    /// <summary>妫€娴嬭澶囧苟閫氱煡 UI銆?/summary>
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
                EncryptedLogger.Log("INFO", "Detect",
                    $"count={devices.Count}, devices=[{string.Join(", ", devices.Select(d => $"{d.Serial}({d.Mode})"))}]");
            }
            catch { }
        }
        catch { }
    }

    /// <summary>
    /// 缁熶竴鎺㈡祴锛歐MI Win32_PnPEntity 鐬棿璇诲彇璁惧绠＄悊鍣ㄧ殑 Android 璁惧銆?    /// USB 璁惧锛歐MI 鐩存帴鎷?serial + 妯″紡锛屼笉璺戜换浣曞懡浠?鈫?鐬棿杩斿洖銆?    /// 鏃犵嚎 ADB锛歐MI 鐪嬩笉鍒帮紝鍙湪 WMI 娌″彂鐜颁换浣?USB 璁惧鏃舵墠璺?adb devices 琛ュ厖銆?    /// </summary>
    public static async Task<List<(string Serial, string Mode)>> DetectDevicesAsync()
    {
        // WMI 鐬棿妫€娴?USB 璁惧
        var result = DetectUsbDevices();
        // WMI 鎵惧埌 USB 璁惧 鈫?鐩存帴杩斿洖锛屼笉璺?adb锛堣繖鎵嶆槸蹇殑鍏抽敭锛侊級
        if (result.Count > 0) return result;

        // WMI 娌″彂鐜?USB 璁惧 鈫?鍙兘鏄棤绾?ADB锛岃窇 adb devices 纭
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is not null)
        {
            var adbLines = await SafeLinesAsync(adb, "devices");
            foreach (var line in adbLines)
            {
                if (line.StartsWith("List") || string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('\t');
                if (parts.Length < 2) continue;
                var serial = parts[0].Trim();
                if (result.Any(r => r.Serial == serial)) continue;
                result.Add((serial, parts[1].Trim() switch
                {
                    "device" => "ADB",
                    "unauthorized" => "Unauthorized",
                    "recovery" => "Recovery",
                    "sideload" => "Sideload",
                    "offline" => "绂荤嚎",
                    _ => parts[1].Trim()
                }));
            }
        }
        return result;
    }

    /// <summary>
    /// 鐢?WMI Win32_PnPEntity 鐬棿妫€娴?USB 涓婄殑 Android 璁惧銆?    /// PNPDeviceID 鏍煎紡锛歎SB\VID_xxxx&PID_xxxx\搴忓垪鍙凤紝鏈€鍚庝竴娈靛氨鏄澶囧簭鍒楀彿銆?    /// </summary>
    private static List<(string Serial, string Mode)> DetectUsbDevices()
    {
        var result = new List<(string Serial, string Mode)>();
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USB\\VID_%'");
            foreach (var o in searcher.Get())
            {
                var pnp = o["PNPDeviceID"] as string ?? "";
                if (pnp.Length == 0) continue;

                var lastSlash = pnp.LastIndexOfAny(new char[] { Convert.ToChar(92) });
                if (lastSlash < 0 || lastSlash == pnp.Length - 1) continue;
                var serial = pnp[(lastSlash + 1)..];
                if (string.IsNullOrEmpty(serial) || serial.Length < 4) continue;

                // 鏍规嵁 VID/PID 鍒ゆ柇妯″紡
                var mode = DetectModeFromPnpId(pnp, o["Name"] as string ?? "");
                if (mode is null) continue;

                // 鍘婚噸锛堝悓涓€璁惧鍙兘鏈夊涓帴鍙ｏ級
                if (result.Any(r => r.Serial == serial)) continue;
                result.Add((serial, mode));
            }
        }
        catch { }
        return result;
    }

    /// <summary>鏍规嵁 PNPDeviceID 鐨?VID/PID 鍒ゆ柇璁惧妯″紡锛屼笉鍖归厤杩斿洖 null銆?/summary>
    private static string? DetectModeFromPnpId(string pnp, string name)
    {
        var upper = pnp.ToUpperInvariant();
        var nameLower = name.ToLowerInvariant();

        if (upper.Contains("VID_18D1&PID_4EE0")
            || upper.Contains("VID_2717&PID_FF40")
            || upper.Contains("VID_2A70&PID_FF40")
            || upper.Contains("VID_05C6&PID_9008")
            || upper.Contains("VID_05C6&PID_9006")
            || upper.Contains("VID_05C6&PID_900E")
            || nameLower.Contains("fastboot")
            || nameLower.Contains("bootloader"))
        {
            if (upper.Contains("VID_05C6&PID_9008") || upper.Contains("VID_05C6&PID_9006")
                || upper.Contains("VID_05C6&PID_900E") || nameLower.Contains("qdloader"))
                return "9008";
            return "Fastboot";
        }

        if (upper.Contains("VID_18D1")
            || upper.Contains("VID_2717")
            || upper.Contains("VID_2A70")
            || upper.Contains("VID_0BB4")
            || upper.Contains("VID_0FCE")
            || upper.Contains("VID_04E8")
            || upper.Contains("VID_22D9")
            || upper.Contains("VID_2AE5")
            || upper.Contains("VID_2345")
            || upper.Contains("VID_1D6B"))
        {
            if (nameLower.Contains("audio") || nameLower.Contains("charging")
                || nameLower.Contains("mtp") || nameLower.Contains("ptp")
                || nameLower.Contains("mass storage"))
                return null;
            return "ADB";
        }

        return null;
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
