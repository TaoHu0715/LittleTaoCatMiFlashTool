using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using RomExtractor.Services;

namespace RomExtractor.Pages;

public sealed partial class DeviceInfoPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private CancellationTokenSource? _cts;
    private readonly DispatcherQueue _queue;
    private int _detecting; // 0=空闲, 1=检测中
    private string _lastStatus = "";
    private string _currentMode = "";
    private string _currentSerial = "";
    private string? _lastNavUsbSig;
    private string _lastWirelessIp = "";
    private string _lastWirelessPort = "";
    private string? _lastSelectedSerial;
    private bool _pageActive;
    private bool _fullInfoLoaded;
    private string _cachedBrand = "-", _cachedModel = "-", _cachedCodename = "-", _cachedAndroid = "-";
    private string _cachedCpuAbi = "-", _cachedCpuCodename = "-", _cachedPlatform = "-", _cachedKernel = "-";
    private string _cachedBuildId = "-", _cachedBoard = "-", _cachedFlashType = "-", _cachedStorage = "-";
    private string _cachedBl = "-", _cachedAbSlot = "-", _cachedResolution = "-", _cachedBattery = "-";

    public DeviceInfoPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        MainWindow.SelectedSerialChanged += OnGlobalSerialChanged;
        Loaded += (_, _) =>
        {
            // 读取本机 IP，预填子网到手动连接框
            try
            {
                var localIp = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up
                             && (n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                              || n.NetworkInterfaceType == NetworkInterfaceType.Ethernet))
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(u => u.Address)
                    .FirstOrDefault();
                if (localIp is not null)
                {
                    var ipBytes = localIp.GetAddressBytes();
                    _lastWirelessIp = $"{ipBytes[0]}.{ipBytes[1]}.{ipBytes[2]}.";
                    WirelessIpBox.Text = _lastWirelessIp;
                }
            }
            catch { }
        };
    }

    // 页面缓存模式（NavigationCacheMode=Required）下 Loaded 只触发一次，
    // 用导航事件管理轮询定时器。定时器常驻不停止：
    // 即使切到其他页面，设备插拔仍要实时更新左下角侧边栏（侧边栏是全局的）。
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _pageActive = true;

        // 订阅设备变化事件（USB 插拔触发）
        DeviceMonitor.DevicesChanged += OnDevicesChanged;

        var sig = UsbPnp.GetUsbTreeSignature();
        var selSerial = MainWindow.SelectedSerial;
        if (sig == _lastNavUsbSig && selSerial == _lastSelectedSerial && !string.IsNullOrEmpty(_currentSerial))
        {
            RefreshSidebarFromShared();
            return;
        }

        // 如果当前设备已经读过完整信息，只更新侧边栏不重新读取
        if (!string.IsNullOrEmpty(_currentSerial) && _fullInfoLoaded && DeviceMonitor.Devices.Count > 0)
        {
            var device = DeviceMonitor.Devices.FirstOrDefault(d => d.Serial == _currentSerial);
            if (!string.IsNullOrEmpty(device.Serial))
            {
                _lastNavUsbSig = sig;
                _lastSelectedSerial = selSerial;
                RefreshSidebarFromShared();
                return;
            }
        }

        // 如果 DeviceMonitor 已有设备，直接使用缓存（避免重复检测）
        if (DeviceMonitor.Devices.Count > 0)
        {
            var device = DeviceMonitor.Devices[0];
            _lastNavUsbSig = sig;
            _lastSelectedSerial = selSerial;
            _currentSerial = device.Serial;
            _currentMode = device.Mode;
            RefreshSidebarFromShared();
            // 如果还没读过完整信息，才异步读取
            if (!_fullInfoLoaded)
            {
                _ = LoadDeviceInfoSafe(device.Serial, CancellationToken.None);
            }
            return;
        }

        _lastNavUsbSig = sig;
        _lastSelectedSerial = selSerial;
        _lastStatus = "";
        OnDetect(null!, null!);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _pageActive = false;
        DeviceMonitor.DevicesChanged -= OnDevicesChanged;
    }

    private void OnDevicesChanged()
    {
        if (!_pageActive) return;
        DispatcherQueue.TryEnqueue(async () => await QuietDetectAsync());
    }

    private async void OnGlobalSerialChanged(string? serial)
    {
        if (!_pageActive) return;
        _lastStatus = "";
        _currentSerial = "";
        _lastNavUsbSig = null;
        await QuietDetectAsync();
    }

    /// <summary>用共享 DeviceMonitor 缓存刷新侧边栏（未经网络工具探测，快）。</summary>
    private void RefreshSidebarFromShared()
    {
        try
        {
            _queue.TryEnqueue(() =>
            {
                // 优先使用 ActiveSerial，如果没有则使用 Devices 列表的第一个
                var serial = DeviceMonitor.ActiveSerial;
                var mode = DeviceMonitor.ActiveMode;
                if (string.IsNullOrEmpty(serial) && DeviceMonitor.Devices.Count > 0)
                {
                    serial = DeviceMonitor.Devices[0].Serial;
                    mode = DeviceMonitor.Devices[0].Mode;
                }
                if (string.IsNullOrEmpty(serial))
                {
                    RefreshSidebar("未连接", "-", "-", "-");
                }
                else if (DeviceMonitor.IsFastbootMode(mode))
                {
                    RefreshSidebar(mode == "FastbootD" ? "FastbootD 已连接" : "Fastboot 已连接",
                        DeviceMonitor.Codename, DeviceMonitor.BlStatus, DeviceMonitor.AbSlot);
                }
                else
                {
                    RefreshSidebar("ADB 已连接", DeviceMonitor.Codename, DeviceMonitor.BlStatus, DeviceMonitor.AbSlot);
                }
            });
        }
        catch { }
    }

    private async Task QuietDetectAsync()
    {
        if (Interlocked.CompareExchange(ref _detecting, 1, 0) != 0) return;
        try
        {
            var devices = await ListAllDevicesAsync(CancellationToken.None);

            string? newStatus = null;
            string? serial = null;
            string? newMode = null;
            var targetSerial = MainWindow.SelectedSerial;

            // 优先匹配用户在全局选择器中选中的设备
            foreach (var dev in devices)
            {
                if (targetSerial is not null && dev.Serial != targetSerial) continue;
                serial = dev.Serial;
                newMode = dev.Mode;
                newStatus = $"{newMode}：{serial}";
                break;
            }

            if (newStatus is null)
            {
                foreach (var dev in devices)
                {
                    if (targetSerial is not null && dev.Serial != targetSerial) continue;
                    serial = dev.Serial;
                    newMode = dev.Mode;
                    newStatus = $"{newMode}：{serial}";
                    break;
                }
            }

            // 共享设备状态：分区读取页等页面通过 DeviceMonitor 复用检测结果
            // 注意：不在此处调用 SetDetection，因为 DeviceMonitor.DetectAndNotifyAsync 已负责
            // 此处调用会导致 DevicesChanged → QuietDetectAsync 无限循环

            if (newStatus is null) newStatus = "未连接";
            if (newStatus == _lastStatus) return;
            _lastStatus = newStatus;
            Logs.Log("info", $"[*] 设备状态: {newStatus}");
            _currentMode = newMode ?? "";
            _currentSerial = serial ?? "";

            // 设备状态变化时（插入/拔出/切换模式），完整刷新设备信息
            if (newMode == "ADB" && serial is not null)
            {
                AdbStatusText.Text = "ADB";
                Logs.Log("ok", $"[+] 检测到新设备 {serial}（ADB 模式）");
                if (!_fullInfoLoaded || _currentSerial != serial)
                {
                    await LoadDeviceInfo(serial, CancellationToken.None);
                    _fullInfoLoaded = true;
                }
            }
            else if ((newMode is "Fastboot" or "FastbootD") && serial is not null)
            {
                AdbStatusText.Text = newMode;
                Logs.Log("ok", $"[+] 检测到新设备 {serial}（{newMode} 模式）");
                await LoadFastbootInfo(serial, CancellationToken.None);
            }
            else if (newStatus == "未连接")
            {
                _fullInfoLoaded = false;
                AdbStatusText.Text = "-";
                ClearDeviceInfo();
                RefreshSidebar("未连接", "-", "-", "-");
            }
        }
        catch { }
        finally { Interlocked.Exchange(ref _detecting, 0); }
    }

    private void SetBusy(bool busy)
    {
        _queue.TryEnqueue(() =>
        {
            InstallDriverBtn.IsEnabled = !busy;
            Usb3PatchBtn.IsEnabled = !busy;
            Usb3RestoreBtn.IsEnabled = !busy;
            RebootSystemBtn.IsEnabled = !busy;
            RebootRecBtn.IsEnabled = !busy;
            RebootBootloaderBtn.IsEnabled = !busy;
            RebootFastbootdBtn.IsEnabled = !busy;
            RebootEdlBtn.IsEnabled = !busy;
            PowerOffBtn.IsEnabled = !busy;
            UsbToWifiBtn.IsEnabled = !busy;
            WirelessConnectBtn.IsEnabled = !busy;
            WirelessDisconnectBtn.IsEnabled = !busy;
        });
    }

    private string? SelectedSerial()
    {
        return MainWindow.SelectedSerial;
    }

    private List<(string Serial, string Mode)> _lastDevices = new();

    private async Task<List<(string Serial, string Mode)>> ListAllDevicesAsync(CancellationToken ct)
    {
        var result = new List<(string, string)>();
        var adb = AndroidTools.ToolPath("adb.exe");
        var fastboot = AndroidTools.ToolPath("fastboot.exe");
        var adbTask = adb is not null ? SafeLinesAsync(adb, "devices", ct) : Task.FromResult(new List<string>());
        var fbTask = fastboot is not null ? SafeLinesAsync(fastboot, "devices", ct) : Task.FromResult(new List<string>());
        await Task.WhenAll(adbTask, fbTask);

        foreach (var line in fbTask.Result)
        {
            if (line.StartsWith("List") || string.IsNullOrWhiteSpace(line)) continue;
            var serial = line.Split('\t', ' ')[0].Trim();
            if (string.IsNullOrEmpty(serial)) continue;

            // 区分 FastbootD（userspace）和 Bootloader
            var mode = "Fastboot";
            if (fastboot is not null)
            {
                try
                {
                    var vars = await AndroidTools.RunToolLines(fastboot, $"-s {serial} getvar is-userspace", ct, TimeSpan.FromSeconds(8));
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
            var state = parts[1].Trim();
            result.Add((parts[0].Trim(), state switch
            {
                "device" => "ADB",
                "unauthorized" => "未授权",
                "recovery" => "Recovery",
                "sideload" => "Sideload",
                "offline" => "离线",
                _ => state
            }));
        }
        return result;
    }

    private async void OnDetect(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        StatusText.Text = "检测中…";
        Logs.Log("info", "[*] 检测 adb / fastboot 设备…");
        try
        {
            var devices = await ListAllDevicesAsync(ct);

            // 选中的设备优先
            var selected = SelectedSerial();
            string? serial = null; string? state = null;
            if (selected is not null)
            {
                var hit = devices.FirstOrDefault(d => d.Serial == selected);
                if (hit.Serial is not null) { serial = hit.Serial; state = hit.Mode; }
            }
            // 否则取第一个 ADB 设备
            if (serial is null)
            {
                var hit = devices.FirstOrDefault(d => d.Mode == "ADB");
                if (hit.Serial is not null) { serial = hit.Serial; state = hit.Mode; }
            }
            // 再退到第一个任意设备
            if (serial is null && devices.Count > 0) { serial = devices[0].Serial; state = devices[0].Mode; }

            if (serial is null)
            {
                // 如果 DeviceMonitor 有缓存设备信息，使用缓存（避免重复检测失败）
                if (!string.IsNullOrEmpty(DeviceMonitor.ActiveSerial))
                {
                    Logs.Log("info", "[*] 使用缓存设备信息");
                    serial = DeviceMonitor.ActiveSerial;
                    state = DeviceMonitor.ActiveMode;
                    // 先用缓存信息更新页面和侧边栏
                    _currentMode = state ?? "";
                    _currentSerial = serial;
                    AdbStatusText.Text = state ?? "ADB";
                    var fbCache = DeviceMonitor.IsFastbootMode(state);
                    RefreshSidebar(fbCache ? (state == "FastbootD" ? "FastbootD 已连接" : "Fastboot 已连接") : "ADB 已连接",
                                   DeviceMonitor.Codename, DeviceMonitor.BlStatus, DeviceMonitor.AbSlot);
                    // 然后尝试读取详细信息（模式感知：fastboot 走 fastboot，adb 走 adb）
                    _ = LoadDeviceInfoSafe(serial, ct);
                    return;
                }
                else
                {
                    Logs.Log("info", "[*] 未检测到设备");
                    AdbStatusText.Text = "-";
                    Logs.Log("warn", "[!] 未检测到设备（adb / fastboot）");
                    ClearDeviceInfo();
                    _currentMode = "";
                    _currentSerial = "";
                    // 记住上次无线设备 IP，断开后方便重连
                    if (!string.IsNullOrEmpty(_lastWirelessIp))
                    {
                        WirelessIpBox.Text = _lastWirelessIp;
                        WirelessPortBox.Text = _lastWirelessPort;
                    }
                    RefreshSidebar("未连接", "-", "-", "-");
                    return;
                }
            }

            _currentMode = state ?? "";
            _currentSerial = serial;

            // 无线设备自动填入手动连接框，方便断开后重连
            if (serial.Contains(':'))
            {
                var parts = serial.Split(':');
                _lastWirelessIp = parts[0];
                _lastWirelessPort = parts.Length > 1 ? parts[1] : "5555";
                WirelessIpBox.Text = _lastWirelessIp;
                WirelessPortBox.Text = _lastWirelessPort;
            }

            switch (state)
            {
                case "ADB":
                    AdbStatusText.Text = "ADB";
                    Logs.Log("ok", $"[+] 设备 {serial}，ADB 模式");
                    try { EncryptedLogger.Log("INFO", "设备检测", $"serial={serial}, state=ADB"); } catch { }
                    await LoadDeviceInfo(serial, ct);
                    break;
                case "Fastboot":
                    AdbStatusText.Text = "Fastboot";
                    Logs.Log("ok", $"[+] 设备 {serial}，Fastboot 模式");
                    try { EncryptedLogger.Log("INFO", "设备检测", $"serial={serial}, state=Fastboot"); } catch { }
                    await LoadFastbootInfo(serial, ct);
                    break;
                case "FastbootD":
                    AdbStatusText.Text = "FastbootD";
                    Logs.Log("ok", $"[+] 设备 {serial}，FastbootD（userspace）模式");
                    try { EncryptedLogger.Log("INFO", "设备检测", $"serial={serial}, state=FastbootD"); } catch { }
                    await LoadFastbootInfo(serial, ct);
                    break;
                case "unauthorized":
                    AdbStatusText.Text = "未授权";
                    Logs.Log("warn", $"[!] 设备 {serial} 未授权，请在手机上允许 USB 调试");
                    try { EncryptedLogger.Log("INFO", "设备检测", $"serial={serial}, state=unauthorized"); } catch { }
                    ClearDeviceInfo();
                    break;
                case "recovery":
                    AdbStatusText.Text = "Recovery";
                    Logs.Log("ok", $"[+] 设备 {serial}，Recovery 模式");
                    try { EncryptedLogger.Log("INFO", "设备检测", $"serial={serial}, state=recovery"); } catch { }
                    ClearDeviceInfo();
                    break;
                case "sideload":
                    AdbStatusText.Text = "Sideload";
                    Logs.Log("ok", $"[+] 设备 {serial}，Sideload 模式");
                    try { EncryptedLogger.Log("INFO", "设备检测", $"serial={serial}, state=sideload"); } catch { }
                    ClearDeviceInfo();
                    break;
                default:
                    AdbStatusText.Text = state;
                    Logs.Log("info", $"[*] 设备 {serial}，{state}");
                    try { EncryptedLogger.Log("INFO", "设备检测", $"serial={serial}, state={state}"); } catch { }
                    ClearDeviceInfo();
                    break;
            }
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] 检测失败: {ex.Message}"); }
        finally { StatusText.Text = ""; }
    }

    private static async Task<List<string>> SafeLinesAsync(string exe, string args, CancellationToken ct)
    {
        try
        {
            var lines = await AndroidTools.RunToolLines(exe, args, ct, TimeSpan.FromSeconds(3));
            // 过滤 adb 错误输出：「device not found」「error:」等
            return lines.Where(l => !IsAdbError(l)).ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>判断一行是否为 adb 错误信息（不应作为设备属性值显示）。</summary>
    private static bool IsAdbError(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return true;
        var l = line.Trim();
        if (l.StartsWith("adb", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("not found", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.StartsWith("error", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("failed to", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("no devices", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("more than one", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("offline", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private async Task LoadDeviceInfo(string serial, CancellationToken ct)
    {
        Logs.Log("info", "[*] 读取设备详细信息…");
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { Logs.Log("err", "[-] 未找到 adb.exe"); return; }

        var props = new (string Prop, string Label)[]
        {
            ("ro.product.brand", "品牌"), ("ro.product.model", "型号"), ("ro.product.device", "代号"),
            ("ro.build.version.release", "系统版本"), ("ro.product.cpu.abi", "架构"),
            ("ro.board.platform", "平台"),
        };

        // 并行读取所有属性，秒出结果
        var tasks = props.Select(async p =>
        {
            try
            {
                var lines = await SafeLinesAsync(adb, $"-s {serial} shell getprop {p.Prop}", ct);
                var val = lines.FirstOrDefault()?.Trim() ?? "";
                return (p.Prop, Val: string.IsNullOrEmpty(val) ? "-" : val);
            }
            catch
            {
                return (p.Prop, Val: "-");
            }
        }).ToList();

        // BL 锁状态：多属性兜底
        tasks.Add(ReadBlStatusAsync(adb, serial, ct));
        // A/B 槽位：ro.boot.slot_suffix + ro.build.ab_update 兜底
        tasks.Add(ReadAbSlotAsync(adb, serial, ct));
        // 分辨率：wm size 读取真实分辨率
        tasks.Add(ReadResolutionAsync(adb, serial, ct));
        // CPU 代号：ro.board.platform 翻译为营销名
        tasks.Add(ReadCpuCodenameAsync(adb, serial, ct));
        // 内核版本：uname -r
        tasks.Add(ReadKernelAsync(adb, serial, ct));
        // 编译版本：ro.build.display.id
        tasks.Add(ReadBuildIdAsync(adb, serial, ct));
        // 主板ID：ro.product.board / ro.boot.hardware
        tasks.Add(ReadBoardAsync(adb, serial, ct));
        // 闪存类型：UFS / eMMC 检测
        tasks.Add(ReadFlashTypeAsync(adb, serial, ct));
        // 存储信息：df /data
        tasks.Add(ReadStorageAsync(adb, serial, ct));
        // 电池信息：dumpsys battery
        tasks.Add(ReadBatteryAsync(adb, serial, ct));

        var results = await Task.WhenAll(tasks);

        // 先用 results 构建缓存（不依赖 UI 线程）
        var resultDict = results.ToDictionary(r => r.Prop, r => r.Val);
        _cachedBrand = resultDict.GetValueOrDefault("ro.product.brand", "-");
        _cachedModel = resultDict.GetValueOrDefault("ro.product.model", "-");
        _cachedCodename = resultDict.GetValueOrDefault("ro.product.device", "-");
        _cachedAndroid = resultDict.GetValueOrDefault("ro.build.version.release", "-");
        _cachedCpuAbi = resultDict.GetValueOrDefault("ro.product.cpu.abi", "-");
        _cachedPlatform = resultDict.GetValueOrDefault("ro.board.platform", "-");
        _cachedBl = resultDict.GetValueOrDefault("__bl__", "-");
        _cachedAbSlot = resultDict.GetValueOrDefault("__ab__", "-");
        _cachedResolution = resultDict.GetValueOrDefault("__res__", "-");
        _cachedCpuCodename = resultDict.GetValueOrDefault("__cpu__", "-");
        _cachedKernel = resultDict.GetValueOrDefault("__kernel__", "-");
        _cachedBuildId = resultDict.GetValueOrDefault("__buildid__", "-");
        _cachedBoard = resultDict.GetValueOrDefault("__board__", "-");
        _cachedFlashType = resultDict.GetValueOrDefault("__flash__", "-");
        _cachedStorage = resultDict.GetValueOrDefault("__storage__", "-");
        _cachedBattery = resultDict.GetValueOrDefault("__battery__", "-");

        foreach (var (prop, val) in results)
        {
            _queue.TryEnqueue(() =>
            {
                switch (prop)
                {
                    case "ro.product.brand": BrandText.Text = val; break;
                    case "ro.product.model": ModelText.Text = val; break;
                    case "ro.product.device": CodenameText.Text = val; break;
                    case "ro.build.version.release": AndroidText.Text = val; break;
                    case "ro.product.cpu.abi": CpuAbiText.Text = val; break;
                    case "ro.board.platform": PlatformText.Text = val; break;
                    case "__bl__": BlStatusText.Text = val; break;
                    case "__ab__": AbSlotText.Text = val; break;
                    case "__res__": ResolutionText.Text = val; break;
                    case "__cpu__": CpuCodenameText.Text = val; break;
                    case "__kernel__": KernelText.Text = val; break;
                    case "__buildid__": BuildIdText.Text = val; break;
                    case "__board__": BoardText.Text = val; break;
                    case "__flash__": FlashTypeText.Text = val; break;
                    case "__storage__": StorageText.Text = val; break;
                    case "__battery__": BatteryText.Text = val; break;
                }
            });
        }
        Logs.Log("ok", "[+] 设备信息读取完成");
            // 只有至少一个属性读到有效值时才写 DeviceMonitor 缓存
            // 全部都是 "-" 说明设备已断开，保留上一次有效值避免污染侧边栏
            if (_cachedCodename != "-" || _cachedBl != "-" || _cachedAbSlot != "-")
            {
                _queue.TryEnqueue(() =>
                {
                    DeviceMonitor.SetInfo(CodenameText.Text ?? "-", BlStatusText.Text ?? "-", AbSlotText.Text ?? "-");
                    RefreshSidebar("ADB 已连接", CodenameText.Text ?? "", BlStatusText.Text ?? "", AbSlotText.Text ?? "");
                });
            }
    }

    private void RefreshSidebar(string status, string codename, string bl, string ab)
    {
        try { (App.MainWindowInstance as MainWindow)?.UpdateSidebarDevice(status, codename, bl, ab); } catch { }
    }

    private async Task LoadDeviceInfoSafe(string serial, CancellationToken ct)
    {
        try
        {
            // fastboot / FastbootD 模式：走 fastboot 读取，不能用 adb
            if (_currentMode is "Fastboot" or "FastbootD")
            {
                await Task.Delay(300, ct);
                Logs.Log("info", $"[*] 读取设备详细信息（{_currentMode}/fastboot）…");
                await LoadFastbootInfo(serial, ct);
                _fullInfoLoaded = true;
                return;
            }

            // 先用缓存填上所有字段
            DispatcherQueue.TryEnqueue(() =>
            {
                BrandText.Text = _cachedBrand;
                ModelText.Text = _cachedModel;
                CodenameText.Text = _cachedCodename;
                AndroidText.Text = _cachedAndroid;
                CpuAbiText.Text = _cachedCpuAbi;
                CpuCodenameText.Text = _cachedCpuCodename;
                PlatformText.Text = _cachedPlatform;
                KernelText.Text = _cachedKernel;
                BuildIdText.Text = _cachedBuildId;
                BoardText.Text = _cachedBoard;
                FlashTypeText.Text = _cachedFlashType;
                StorageText.Text = _cachedStorage;
                BlStatusText.Text = _cachedBl;
                AbSlotText.Text = _cachedAbSlot;
                ResolutionText.Text = _cachedResolution;
                BatteryText.Text = _cachedBattery;
                AdbStatusText.Text = "已连接";
            });

            // 等待 adb 准备好
            await Task.Delay(500, ct);
            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is null) return;

            // 尝试读取一个属性来检测 adb 是否可用
            var testLines = await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.product.device", ct);
            if (testLines.Count == 0 || string.IsNullOrEmpty(testLines.FirstOrDefault()?.Trim()))
            {
                // adb 还没准备好，使用缓存信息
                Logs.Log("info", "[*] adb 未就绪，使用缓存信息");
                return;
            }

            // adb 准备好了，读取详细信息
            Logs.Log("info", "[*] 读取设备详细信息…");
            await LoadDeviceInfo(serial, ct);
            _fullInfoLoaded = true;
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task<(string Prop, string Val)> ReadBlStatusAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            // 小米系：ro.boot.flash.locked 1=已锁 0=已解锁
            var locked = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.boot.flash.locked", ct))
                .FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(locked))
                return ("__bl__", locked == "1" ? "已上锁" : "已解锁");

            // 通用：vbmeta.device_state
            var state = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.boot.vbmeta.device_state", ct))
                .FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(state))
                return ("__bl__", state.Contains("locked", StringComparison.OrdinalIgnoreCase) ? "已上锁" : "已解锁");

            // 兜底：verifiedbootstate
            var vbs = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.boot.verifiedbootstate", ct))
                .FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(vbs))
                return ("__bl__", vbs.Equals("green", StringComparison.OrdinalIgnoreCase) ? "已上锁" : "已解锁");
        }
        catch { }
        return ("__bl__", "-");
    }

    private async Task<(string Prop, string Val)> ReadAbSlotAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            // 当前槽位：ro.boot.slot_suffix（如 _a / _b）
            var slot = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.boot.slot_suffix", ct))
                .FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(slot))
                return ("__ab__", $"当前槽位 {slot.Replace("_", "").ToUpperInvariant()}");

            // 兜底：是否 A/B 设备
            var ab = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.build.ab_update", ct))
                .FirstOrDefault()?.Trim();
            if (ab?.Equals("true", StringComparison.OrdinalIgnoreCase) == true)
                return ("__ab__", "A/B 设备");
        }
        catch { }
        return ("__ab__", "非A/B");
    }

    private async Task<(string Prop, string Val)> ReadResolutionAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            // wm size 输出 "Physical size: 1080x2400"
            var lines = await SafeLinesAsync(adb, $"-s {serial} shell wm size", ct);
            var line = lines.FirstOrDefault(l => l.Contains("Physical size"))?.Trim();
            if (line is not null)
            {
                var idx = line.IndexOf(':');
                if (idx >= 0) return ("__res__", line[(idx + 1)..].Trim());
            }

            // 兜底：屏幕密度（dpi 只显示密度值）
            var dpi = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.sf.lcd_density", ct))
                .FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(dpi))
                return ("__res__", $"密度 {dpi} dpi");
        }
        catch { }
        return ("__res__", "-");
    }

    private async Task<(string Prop, string Val)> ReadCpuCodenameAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            var platform = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.board.platform", ct))
                .FirstOrDefault()?.Trim();
            if (string.IsNullOrEmpty(platform)) return ("__cpu__", "-");

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["sun"] = "骁龙 8 Elite",
                ["kalama"] = "骁龙 8 Gen 2",
                ["pineapple"] = "骁龙 8 Gen 3",
                ["taro"] = "骁龙 8 Gen 1",
                ["lahaina"] = "骁龙 888",
                ["kona"] = "骁龙 865",
                ["sm8150"] = "骁龙 855",
                ["sm8250"] = "骁龙 865",
                ["sm8350"] = "骁龙 888",
                ["sm8450"] = "骁龙 8 Gen 1",
                ["sm8550"] = "骁龙 8 Gen 2",
                ["sm8650"] = "骁龙 8 Gen 3",
                ["sm8750"] = "骁龙 8 Elite",
                ["sm8735"] = "骁龙 8s Elite",
                ["mt6895"] = "天玑 8100",
                ["mt6983"] = "天玑 9000",
                ["mt6985"] = "天玑 9200",
                ["mt6989"] = "天玑 9300",
                ["mt6991"] = "天玑 9400",
            };
            return ("__cpu__", map.TryGetValue(platform, out var name) ? name : platform);
        }
        catch { }
        return ("__cpu__", "-");
    }

    private async Task<(string Prop, string Val)> ReadKernelAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            var ver = (await SafeLinesAsync(adb, $"-s {serial} shell uname -r", ct))
                .FirstOrDefault()?.Trim();
            return ("__kernel__", string.IsNullOrEmpty(ver) ? "-" : ver);
        }
        catch { }
        return ("__kernel__", "-");
    }

    private async Task<(string Prop, string Val)> ReadBuildIdAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            var id = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.build.display.id", ct))
                .FirstOrDefault()?.Trim();
            if (string.IsNullOrEmpty(id))
                id = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.build.version.incremental", ct))
                    .FirstOrDefault()?.Trim();
            return ("__buildid__", string.IsNullOrEmpty(id) ? "-" : id);
        }
        catch { }
        return ("__buildid__", "-");
    }

    private async Task<(string Prop, string Val)> ReadBoardAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            var board = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.product.board", ct))
                .FirstOrDefault()?.Trim();
            if (string.IsNullOrEmpty(board))
                board = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.boot.hardware", ct))
                    .FirstOrDefault()?.Trim();
            return ("__board__", string.IsNullOrEmpty(board) ? "-" : board);
        }
        catch { }
        return ("__board__", "-");
    }

    private async Task<(string Prop, string Val)> ReadFlashTypeAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            // UFS：/sys/block/sda 存在；eMMC：/sys/block/mmcblk0 存在
            var ls = await SafeLinesAsync(adb, $"-s {serial} shell ls /sys/block", ct);
            var blocks = string.Join(" ", ls);
            if (blocks.Contains("sda"))
            {
                var model = (await SafeLinesAsync(adb, $"-s {serial} shell cat /sys/block/sda/device/model", ct))
                    .FirstOrDefault()?.Trim();
                return ("__flash__", string.IsNullOrEmpty(model) ? "UFS" : $"UFS · {model}");
            }
            if (blocks.Contains("mmcblk0"))
            {
                var name = (await SafeLinesAsync(adb, $"-s {serial} shell cat /sys/block/mmcblk0/device/name", ct))
                    .FirstOrDefault()?.Trim();
                return ("__flash__", string.IsNullOrEmpty(name) ? "eMMC" : $"eMMC · {name}");
            }
        }
        catch { }
        return ("__flash__", "-");
    }

    private async Task<(string Prop, string Val)> ReadStorageAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            // df -h /data → "Filesystem Size Used Avail Use% Mounted on"
            var lines = await SafeLinesAsync(adb, $"-s {serial} shell df -h /data", ct);
            var dataLine = lines.FirstOrDefault(l => l.Contains("/data") && !l.Contains("Filesystem"));
            if (dataLine is not null)
            {
                var parts = dataLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4)
                    return ("__storage__", $"已用 {parts[2]} / 总 {parts[1]} ({parts[4] ?? "?"})");
            }
        }
        catch { }
        return ("__storage__", "-");
    }

    private async Task<(string Prop, string Val)> ReadBatteryAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            var lines = await SafeLinesAsync(adb, $"-s {serial} shell dumpsys battery", ct);
            string level = "", temp = "", volt = "", health = "";
            foreach (var l in lines)
            {
                var t = l.Trim();
                if (t.StartsWith("level:")) level = t[6..].Trim();
                else if (t.StartsWith("temperature:")) temp = t[12..].Trim();
                else if (t.StartsWith("voltage:")) volt = t[8..].Trim();
                else if (t.StartsWith("health:")) health = t[7..].Trim();
            }

            var bits = new List<string>();
            if (!string.IsNullOrEmpty(level)) bits.Add($"{level}%");
            if (!string.IsNullOrEmpty(temp) && int.TryParse(temp, out var t10)) bits.Add($"{t10 / 10.0:0.0}°C");
            if (!string.IsNullOrEmpty(volt) && int.TryParse(volt, out var mv)) bits.Add($"{mv / 1000.0:0.00}V");
            if (!string.IsNullOrEmpty(health))
            {
                var h = health switch
                {
                    "1" => "未知", "2" => "良好", "3" => "过热", "4" => "已死亡",
                    "5" => "过压", "6" => "未指定", "7" => "冷", _ => health
                };
                bits.Add(h);
            }
            return ("__battery__", bits.Count > 0 ? string.Join(" · ", bits) : "-");
        }
        catch { }
        return ("__battery__", "-");
    }

    private void ClearDeviceInfo()
    {
        BrandText.Text = "-"; ModelText.Text = "-"; CodenameText.Text = "-";
        AndroidText.Text = "-"; CpuAbiText.Text = "-"; AdbStatusText.Text = "-";
        BlStatusText.Text = "-"; AbSlotText.Text = "-"; PlatformText.Text = "-"; ResolutionText.Text = "-";
        CpuCodenameText.Text = "-"; KernelText.Text = "-"; BuildIdText.Text = "-"; BoardText.Text = "-";
        FlashTypeText.Text = "-"; StorageText.Text = "-"; BatteryText.Text = "-";
    }

    /// <summary>Fastboot 模式下通过 fastboot getvar 读取设备信息。</summary>
    private async Task LoadFastbootInfo(string serial, CancellationToken ct)
    {
        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (fb is null) { Logs.Log("err", "[-] 未找到 fastboot.exe"); return; }
        Logs.Log("info", "[*] Fastboot 模式：读取设备信息…");

        var prefix = string.IsNullOrEmpty(serial) ? "" : $"-s {serial} ";

        // 先一次性 getvar all（小米 fastboot 逐变量 getvar 经常拿不到，getvar all 最全）
        var vars = new Dictionary<string, string>();
        try
        {
            var allLines = await AndroidTools.RunToolLines(fb, $"{prefix}getvar all", ct, TimeSpan.FromSeconds(10));
            foreach (var line in allLines)
            {
                var m = Regex.Match(line, @"(?:\s*\(bootloader\)\s*)?([\w\-]+):\s*(.+?)\s*$");
                if (!m.Success) continue;
                var name = m.Groups[1].Value;
                var val = m.Groups[2].Value.Trim();
                if (name.Equals("finished", StringComparison.OrdinalIgnoreCase)) continue;
                if (val.Equals("OKAY", StringComparison.OrdinalIgnoreCase)) continue;
                if (!vars.ContainsKey(name)) vars[name] = val;
            }
        }
        catch { }

        // 兜底：getvar all 没拿到时逐个 getvar
        if (vars.Count == 0)
        {
            var getvars = new[] { "product", "serialno", "unlocked", "secure", "slot-count", "current-slot",
                                  "version-bootloader", "version-baseband", "hw-revision", "battery-voltage",
                                  "battery-soc", "battery-soc-ok", "off-mode-charge" };

            var tasks = getvars.Select(async v =>
            {
                try
                {
                    var lines = await AndroidTools.RunToolLines(fb, $"{prefix}getvar {v}", ct, TimeSpan.FromSeconds(5));
                    // fastboot getvar 输出格式: "product: xxx" 或 "Finished. total time: ..."
                    foreach (var line in lines)
                    {
                        if (line.StartsWith($"{v}:"))
                        {
                            var val = line.Substring(v.Length + 1).Trim();
                            if (!string.IsNullOrEmpty(val) && val != "OKAY" && !val.StartsWith("Finished"))
                            {
                                lock (vars) { vars[v] = val; }
                            }
                        }
                    }
                }
                catch { }
            }).ToList();

            await Task.WhenAll(tasks);
        }

        _queue.TryEnqueue(() =>
        {
            // 产品名 → 品牌/型号/代号
            if (vars.TryGetValue("product", out var product))
            {
                ModelText.Text = product;
                CodenameText.Text = product;
            }

            // BL 锁状态
            if (vars.TryGetValue("unlocked", out var unlocked))
                BlStatusText.Text = unlocked.Contains("yes", StringComparison.OrdinalIgnoreCase) ? "已解锁" : "已上锁";
            else if (vars.TryGetValue("secure", out var secure))
                BlStatusText.Text = secure.Contains("yes", StringComparison.OrdinalIgnoreCase) ? "已上锁" : "已解锁";

            // A/B 槽位
            var slotCount = vars.TryGetValue("slot-count", out var sc) ? sc.Trim() : "";
            var currentSlot = vars.TryGetValue("current-slot", out var cs) ? cs.Trim().Replace("_", "").ToUpperInvariant() : "";
            var hasSlotSystem = vars.TryGetValue("has-slot:system", out var hs) ? hs.Trim() : "";
            if (slotCount == "2")
                AbSlotText.Text = string.IsNullOrEmpty(currentSlot) ? "A/B 设备" : $"A/B（当前 {currentSlot}）";
            else if (slotCount == "1")
                AbSlotText.Text = "单槽设备";
            else if (!string.IsNullOrEmpty(currentSlot))
                AbSlotText.Text = $"当前槽位 {currentSlot}";
            else if (hasSlotSystem.Contains("yes", StringComparison.OrdinalIgnoreCase))
                AbSlotText.Text = "A/B 设备";
            else
                AbSlotText.Text = "非A/B";

            // Bootloader 版本
            if (vars.TryGetValue("version-bootloader", out var blVer))
                BuildIdText.Text = blVer;

            // 基带版本
            if (vars.TryGetValue("version-baseband", out var bbVer) && !string.IsNullOrEmpty(bbVer))
                KernelText.Text = $"基带: {bbVer}";

            // 硬件版本
            if (vars.TryGetValue("hw-revision", out var hw))
                BoardText.Text = hw;

            // 电池信息
            var batteryParts = new List<string>();
            if (vars.TryGetValue("battery-soc", out var soc)) batteryParts.Add($"电量 {soc}");
            if (vars.TryGetValue("battery-voltage", out var volt)) batteryParts.Add($"电压 {volt}");
            if (vars.TryGetValue("battery-soc-ok", out var socOk))
                batteryParts.Add(socOk.Contains("yes", StringComparison.OrdinalIgnoreCase) ? "正常" : "异常");
            if (batteryParts.Count > 0)
                BatteryText.Text = string.Join(" · ", batteryParts);

            // 共享设备状态：代号/BL/A-B 槽位供分区读取页侧边栏联动
            DeviceMonitor.SetInfo(CodenameText.Text ?? "-", BlStatusText.Text ?? "-", AbSlotText.Text ?? "-");
            // 回调内刷新侧边栏（此时 Text 已是新值）
            RefreshSidebar(_currentMode == "FastbootD" ? "FastbootD 已连接" : "Fastboot 已连接", CodenameText.Text ?? "", BlStatusText.Text ?? "", AbSlotText.Text ?? "");
        });

        Logs.Log("ok", $"[+] Fastboot 信息读取完成（{vars.Count} 项）");
    }

    /// <summary>实时探测设备当前模式（adb/fastboot），避免 _currentMode 因页面缓存而过期。</summary>
    private async Task<string?> DetectCurrentModeAsync(string? serial, CancellationToken ct)
    {
        var devices = await ListAllDevicesAsync(ct);
        if (!string.IsNullOrEmpty(serial))
        {
            var d = devices.FirstOrDefault(x => x.Serial == serial);
            if (d.Serial is not null) return d.Mode;
        }
        if (devices.Count > 0) return devices[0].Mode;
        return null;
    }

    private async void RebootDevice(string target)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        StatusText.Text = $"重启到 {target}…";
        Logs.Log("info", $"[*] 重启到 {target}（当前模式 {_currentMode}）…");
        try
        {
            var serial = SelectedSerial() ?? _currentSerial;
            // 实时探测当前模式，避免缓存导致 bootloader 状态下误用 adb
            var mode = _currentMode;
            if (!string.IsNullOrEmpty(serial))
            {
                try
                {
                    var live = await DetectCurrentModeAsync(serial, ct);
                    if (!string.IsNullOrEmpty(live)) { mode = live; _currentMode = live; }
                }
                catch { }
            }
            Logs.Log("info", $"[*] 实时模式探测: {mode}");
            var isFastboot = mode is "Fastboot" or "FastbootD";

            if (isFastboot)
            {
                // fastboot 模式：系统/recovery/bootloader/FastbootD 用 fastboot reboot；EDL 用 fastboot oem edl（小米）
                var fb = AndroidTools.ToolPath("fastboot.exe");
                if (fb is null) { Logs.Log("err", "[-] 未找到 fastboot.exe"); return; }
                var prefix = string.IsNullOrEmpty(serial) ? "" : $"-s {serial} ";
                string fbCmd;
                if (target == "edl")
                {
                    fbCmd = $"{prefix}oem edl";
                }
                else
                {
                    var fbTarget = target switch
                    {
                        "system" => "",                    // fastboot reboot = 系统
                        "fastboot" => " fastboot",         // fastboot reboot fastboot = FastbootD
                        _ => $" {target}"                  // recovery / bootloader
                    };
                    fbCmd = $"{prefix}reboot{fbTarget}";
                }
                try { EncryptedLogger.Log("INFO", "重启", $"target={target}, mode=fastboot, serial={serial}"); } catch { }
                var lines = await AndroidTools.RunToolLines(fb, fbCmd, ct, TimeSpan.FromSeconds(15));
                foreach (var l in lines) Logs.Log("info", $"[fastboot] {l}");
            }
            else
            {
                // adb 模式：用 adb reboot 命令
                var adb = AndroidTools.ToolPath("adb.exe");
                if (adb is null) { Logs.Log("err", "[-] 未找到 adb.exe"); return; }
                var prefix = string.IsNullOrEmpty(serial) ? "" : $"-s {serial} ";
                var adbTarget = target == "system" ? "" : $" {target}";
                try { EncryptedLogger.Log("INFO", "重启", $"target={target}, mode=adb, serial={serial}"); } catch { }
                var lines = await AndroidTools.RunToolLines(adb, $"{prefix}reboot{adbTarget}", ct, TimeSpan.FromSeconds(15));
                foreach (var l in lines) Logs.Log("info", $"[adb] {l}");
            }
            StatusText.Text = $"已重启到 {target}";
            Logs.Log("ok", $"[+] 已重启到 {target}");
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); }
        finally { SetBusy(false); }
    }

    private void OnRebootSystem(object sender, RoutedEventArgs e) => RebootDevice("system");
    private void OnRebootRecovery(object sender, RoutedEventArgs e) => RebootDevice("recovery");
    private void OnRebootBootloader(object sender, RoutedEventArgs e) => RebootDevice("bootloader");
    private void OnRebootFastbootd(object sender, RoutedEventArgs e) => RebootDevice("fastboot");
    private void OnRebootEdl(object sender, RoutedEventArgs e) => RebootDevice("edl");

    private async void OnPowerOff(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        StatusText.Text = "关机中…";
        Logs.Log("info", "[*] 执行关机…");
        try
        {
            var serial = SelectedSerial() ?? _currentSerial;
            // 实时探测当前模式（避免缓存过期）
            var mode = _currentMode;
            if (!string.IsNullOrEmpty(serial))
            {
                try
                {
                    var live = await DetectCurrentModeAsync(serial, ct);
                    if (!string.IsNullOrEmpty(live)) { mode = live; _currentMode = live; }
                }
                catch { }
            }
            Logs.Log("info", $"[*] 实时模式探测: {mode}");
            var isFastboot = mode is "Fastboot" or "FastbootD";

            if (isFastboot)
            {
                var fb = AndroidTools.ToolPath("fastboot.exe");
                if (fb is null) { Logs.Log("err", "[-] 未找到 fastboot.exe"); return; }
                var prefix = string.IsNullOrEmpty(serial) ? "" : $"-s {serial} ";
                List<string> lines;
                try
                {
                    lines = await AndroidTools.RunToolLines(fb, $"{prefix}oem poweroff", ct, TimeSpan.FromSeconds(10));
                }
                catch
                {
                    lines = await AndroidTools.RunToolLines(fb, $"{prefix}poweroff", ct, TimeSpan.FromSeconds(10));
                }
                foreach (var l in lines) Logs.Log("info", $"[fastboot] {l}");
            }
            else
            {
                var adb = AndroidTools.ToolPath("adb.exe");
                if (adb is null) { Logs.Log("err", "[-] 未找到 adb.exe"); return; }
                var prefix = string.IsNullOrEmpty(serial) ? "" : $"-s {serial} ";
                var lines = await AndroidTools.RunToolLines(adb, $"{prefix}shell reboot -p", ct, TimeSpan.FromSeconds(15));
                foreach (var l in lines) Logs.Log("info", $"[adb] {l}");
            }
            StatusText.Text = "已关机";
            Logs.Log("ok", "[+] 已关机");
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); }
        finally { SetBusy(false); }
    }

    private async void OnInstallDriver(object sender, RoutedEventArgs e)
    {
        var driverPath = Path.Combine(AppContext.BaseDirectory, "tools", "drivers", "OPLUS_Driver_4.0.1.6.exe");
        if (!File.Exists(driverPath))
        {
            Logs.Log("err", "[-] 未找到驱动安装程序 tools\\drivers\\OPLUS_Driver_4.0.1.6.exe");
            return;
        }

        Logs.Log("info", "[*] 启动驱动安装程序…");
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = driverPath,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(driverPath)
            };
            System.Diagnostics.Process.Start(psi);
            Logs.Log("ok", "[+] 驱动安装程序已启动，按提示操作即可");
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 启动失败: {ex.Message}");
        }
        await Task.CompletedTask;
    }

    private void OnUsb3Patch(object sender, RoutedEventArgs e)
    {
        Logs.Log("info", "[*] 应用小米 USB3.0 补丁…");
        try
        {
            var key = "HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Control\\usbflags\\18D1D00D0100";
            var results = new List<(string Name, int Code)>
            {
                ("osvc", RunReg($"add \"{key}\" /v osvc /t REG_BINARY /d 0000 /f")),
                ("SkipContainerIdQuery", RunReg($"add \"{key}\" /v SkipContainerIdQuery /t REG_BINARY /d 01000000 /f")),
                ("SkipBOSDescriptorQuery", RunReg($"add \"{key}\" /v SkipBOSDescriptorQuery /t REG_BINARY /d 01000000 /f")),
            };
            var failed = results.Where(r => r.Code != 0).ToList();
            if (failed.Count == 0)
                Logs.Log("ok", "[+] 小米 USB3.0 补丁已应用（重新插拔数据线生效）");
            else
                Logs.Log("err", $"[-] 补丁应用失败（{string.Join(", ", failed.Select(f => f.Name))}，退出码 {string.Join(",", failed.Select(f => f.Code))}）——需要以管理员身份运行本工具");
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 应用失败: {ex.Message}");
        }
    }

    private static int RunReg(string args)
    {
        using var proc = System.Diagnostics.Process.Start("reg.exe", args);
        proc.WaitForExit();
        return proc.ExitCode;
    }

    private void OnUsb3Restore(object sender, RoutedEventArgs e)
    {
        Logs.Log("info", "[*] 还原小米 USB3.0 补丁…");
        try
        {
            var key = "HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Control\\usbflags\\18D1D00D0100";
            var results = new List<(string Name, int Code)>
            {
                ("osvc", RunReg($"delete \"{key}\" /v osvc /f")),
                ("SkipContainerIdQuery", RunReg($"delete \"{key}\" /v SkipContainerIdQuery /f")),
                ("SkipBOSDescriptorQuery", RunReg($"delete \"{key}\" /v SkipBOSDescriptorQuery /f")),
            };
            // reg delete 值不存在时退出码 1，视为已还原
            var failed = results.Where(r => r.Code != 0 && r.Code != 1).ToList();
            if (failed.Count == 0)
                Logs.Log("ok", "[+] 补丁已还原");
            else
                Logs.Log("err", $"[-] 还原失败（{string.Join(", ", failed.Select(f => f.Name))}，退出码 {string.Join(",", failed.Select(f => f.Code))}）——需要以管理员身份运行本工具");
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 还原失败: {ex.Message}");
        }
    }

    private async void OnWirelessConnect(object sender, RoutedEventArgs e)
    {
        var ip = WirelessIpBox.Text?.Trim() ?? "";
        var port = WirelessPortBox.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(ip)) { Logs.Log("warn", "[!] 请输入 IP 地址"); return; }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { Logs.Log("err", "[-] 未找到 adb.exe"); return; }

        var target = string.IsNullOrEmpty(port) ? ip : $"{ip}:{port}";
        StatusText.Text = $"连接 {target}…";
        Logs.Log("info", $"[*] 连接 {target}…");
        try
        {
            try { EncryptedLogger.Log("INFO", "WiFi连接", $"target={target}"); } catch { }
            var lines = await AndroidTools.RunToolLines(adb, $"connect {target}", ct, TimeSpan.FromSeconds(10));
            var result = lines.FirstOrDefault()?.Trim() ?? "";
            Logs.Log("info", $"[connect] {result}");
            if (result.Contains("connected to") || result.Contains("already connected"))
            {
                WirelessIpBox.Text = ip;
                WirelessPortBox.Text = port;
                StatusText.Text = $"已连接 {target}";
                Logs.Log("ok", "[+] 无线调试连接成功");
                try { EncryptedLogger.Log("INFO", "WiFi连接结果", $"target={target}, result=success"); } catch { }
                await OnDetectAsync(ct);
            }
            else
            {
                StatusText.Text = "连接失败";
                Logs.Log("err", $"[-] 连接失败：{result}");
                try { EncryptedLogger.Log("INFO", "WiFi连接结果", $"target={target}, result=fail, detail={result}"); } catch { }
                if (result.Contains("10061") || result.Contains("拒绝"))
                    Logs.Log("warn", "[!] 端口被拒绝：请确认端口是手机无线调试「主页面」显示的端口（不是配对页面端口）");
            }
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); StatusText.Text = "连接出错"; }
    }

    private async void OnWirelessDisconnect(object sender, RoutedEventArgs e)
    {
        var ip = WirelessIpBox.Text?.Trim();
        var port = WirelessPortBox.Text?.Trim();
        if (string.IsNullOrEmpty(ip)) { Logs.Log("warn", "[!] 请输入要断开的 IP 地址"); return; }
        if (string.IsNullOrEmpty(port)) port = "5555";
        var target = $"{ip}:{port}";

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        StatusText.Text = $"断开 {target}…";
        Logs.Log("info", $"[*] 断开无线连接 {target}…");
        try
        {
            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is null) { Logs.Log("err", "[-] 未找到 adb.exe"); return; }

            try { EncryptedLogger.Log("INFO", "WiFi断开", $"target={target}"); } catch { }
            // 断开所有无线连接（不指定 target 也行，全部断开更干净）
            if (!string.IsNullOrEmpty(target))
                await AndroidTools.RunToolLines(adb, $"disconnect {target}", ct, TimeSpan.FromSeconds(10));
            else
                await AndroidTools.RunToolLines(adb, "disconnect", ct, TimeSpan.FromSeconds(10));

            WirelessIpBox.Text = "";
            WirelessPortBox.Text = "";
            StatusText.Text = $"已断开 {target}";
            Logs.Log("ok", $"[+] 已断开 {target}");
            try { EncryptedLogger.Log("INFO", "WiFi断开结果", $"target={target}, result=success"); } catch { }

            // 刷新设备列表
            await OnDetectAsync(ct);
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); }
        finally { SetBusy(false); }
    }


    private async void OnUsbToWifi(object sender, RoutedEventArgs e)
    {
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { Logs.Log("err", "[-] 未找到 adb.exe"); return; }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        Logs.Log("info", "[*] 有线转无线：获取手机 IP…");
        StatusText.Text = "获取手机 IP…";
        try
        {
            var devices = await SafeLinesAsync(adb, "devices", ct);
            var usbDevice = devices.FirstOrDefault(l => l.Contains("\tdevice") && !l.Contains(":"));
            if (usbDevice is null)
            {
                Logs.Log("err", "[-] 未检测到 USB 连接的设备，请先用 USB 线连接手机");
                StatusText.Text = "未发现 USB 设备";
                return;
            }
            var serial = usbDevice.Split('\t')[0];
            Logs.Log("info", $"[*] USB 设备：{serial}");
            try { EncryptedLogger.Log("INFO", "USB转WiFi", $"usbSerial={serial}"); } catch { }

            // 优先取 wlan 接口的 IP（避免取到 USB 网卡/VPN 的 IP）
            var ipLines = await SafeLinesAsync(adb, $"-s {serial} shell ip -4 addr show dev wlan0", ct);
            var ipMatch = System.Text.RegularExpressions.Regex.Match(string.Join("\n", ipLines), @"inet\s+(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})/");
            if (!ipMatch.Success)
            {
                // fallback: 用原来的方式取
                ipLines = await SafeLinesAsync(adb, $"-s {serial} shell ip addr show to 0.0.0.0/0 scope global", ct);
                ipMatch = System.Text.RegularExpressions.Regex.Match(string.Join("\n", ipLines), @"inet\s+(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})/");
            }
            if (!ipMatch.Success)
            {
                Logs.Log("err", "[-] 无法获取手机 IP 地址");
                Logs.Log("warn", "[!] 请确认手机已连接 WiFi 并开启无线调试");
                StatusText.Text = "获取 IP 失败";
                return;
            }
            var phoneIp = ipMatch.Groups[1].Value;
            Logs.Log("ok", $"[+] 手机 IP：{phoneIp}");

            StatusText.Text = "切换 TCP 模式…";
            Logs.Log("info", "[*] 执行 adb tcpip 5555…");
            var tcpipLines = await SafeLinesAsync(adb, $"-s {serial} tcpip 5555", ct);
            var tcpipResult = string.Join(" ", tcpipLines);
            if (!tcpipResult.Contains("restarting"))
            {
                Logs.Log("err", $"[-] 切换 TCP 模式失败：{tcpipResult}");
                StatusText.Text = "切换失败";
                return;
            }
            Logs.Log("ok", "[+] 已切换到 TCP 模式，等待 adbd 重启…");

            StatusText.Text = "等待 adbd 重启（2 秒）…";
            await Task.Delay(2000, ct);

            var connectTarget = $"{phoneIp}:5555";
            Logs.Log("info", $"[*] 连接 {connectTarget}…");
            StatusText.Text = $"连接 {connectTarget}…";
            // 多次重试，adb connect 国内网络可能需要较长时间
            string connResult = "";
            for (int i = 1; i <= 3; i++)
            {
                var connLines = await AndroidTools.RunToolLines(adb, $"connect {connectTarget}", ct, TimeSpan.FromSeconds(15));
                connResult = connLines.FirstOrDefault()?.Trim() ?? "";
                Logs.Log("info", $"[connect] 第 {i} 次: {connResult}");
                if (connResult.Contains("connected to") || connResult.Contains("already connected"))
                    break;
                if (i < 3)
                {
                    Logs.Log("info", "[*] 连接失败，3 秒后重试…");
                    await Task.Delay(3000, ct);
                }
            }

            if (connResult.Contains("connected to") || connResult.Contains("already connected"))
            {
                WirelessIpBox.Text = phoneIp;
                WirelessPortBox.Text = "5555";
                StatusText.Text = $"已连接 {connectTarget}";
                Logs.Log("ok", $"[+] 无线调试连接完成：{connectTarget}");
                try { EncryptedLogger.Log("INFO", "USB转WiFi结果", $"phoneIp={phoneIp}, result=success"); } catch { }
                await OnDetectAsync(ct);
            }
            else
            {
                StatusText.Text = "连接失败";
                Logs.Log("err", $"[-] 连接失败：{connResult}");
                try { EncryptedLogger.Log("INFO", "USB转WiFi结果", $"phoneIp={phoneIp}, result=fail, detail={connResult}"); } catch { }
                Logs.Log("warn", "[!] 请确认手机和电脑在同一 WiFi，且无线调试开关已打开");
            }
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); }
        finally { SetBusy(false); }
    }

    private Task OnDetectAsync(CancellationToken ct)
    {
        OnDetect(null!, null!);
        return Task.CompletedTask;
    }
}
