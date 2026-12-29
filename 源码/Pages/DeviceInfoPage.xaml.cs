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
    private int _refreshPending;
    private string _lastStatus = "";
    private string _currentMode = "";
    private string _currentSerial = "";
    private string _lastWirelessIp = "";
    private string _lastWirelessPort = "";
    private bool _pageActive;
    private bool _fullInfoLoaded;
    private string _cachedBrand = "-", _cachedModel = "-", _cachedCodename = "-";
    private string _cachedRomVersion = "-", _cachedPatch = "-";
    private string _cachedCpuAbi = "-", _cachedCpuCodename = "-", _cachedKernel = "-";
    private string _cachedBuildId = "-", _cachedSerial = "-", _cachedHwRev = "-", _cachedFlashType = "-", _cachedStorage = "-";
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

    // 导航回来时消费监控器最新快照；USB 树不变也可能已经授权、切换模式或改选设备。
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _pageActive = true;

        // 订阅设备变化事件（USB 插拔触发）
        DeviceMonitor.DevicesChanged += OnDevicesChanged;
        SetInfoCopyHints(DeviceInfoGrid);

        RefreshSidebarFromShared();
        _ = QuietDetectAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _pageActive = false;
        Interlocked.Exchange(ref _refreshPending, 0);
        DeviceMonitor.DevicesChanged -= OnDevicesChanged;
    }

    /// <summary>设备信息值点击即复制：点瓦片里的值文本块（FontSize≥13）写剪贴板并弹「已复制」气泡；小号标签文字不响应。</summary>
    private void OnInfoValueTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (e.OriginalSource is not TextBlock tb || string.IsNullOrWhiteSpace(tb.Text)) return;
        if (tb.FontSize < 13) return; // 11px 是瓦片标签，14px 才是值

        try
        {
            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage
            { RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy };
            dp.SetText(tb.Text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
        }
        catch { return; }

        var flyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Top };
        flyout.Content = new TextBlock
        {
            Text = "已复制到剪贴板",
            FontSize = 12,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
        };
        flyout.ShowAt(tb);
        var dq = DispatcherQueue;
        _ = Task.Delay(900).ContinueWith(_ => dq.TryEnqueue(() => { try { flyout.Hide(); } catch { } }));
    }

    /// <summary>给设备信息卡里的值文本块挂「点击复制」提示（一次性遍历可视树，已有说明性 tooltip 的不覆盖）。</summary>
    private static void SetInfoCopyHints(DependencyObject root)
    {
        var n = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var c = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (c is TextBlock tb && tb.FontSize >= 13 && !string.IsNullOrWhiteSpace(tb.Text)
                && ToolTipService.GetToolTip(tb) is null)
            {
                ToolTipService.SetToolTip(tb, "点击复制");
            }
            SetInfoCopyHints(c);
        }
    }

    private void OnDevicesChanged()
    {
        if (!_pageActive) return;
        DispatcherQueue.TryEnqueue(async () => await QuietDetectAsync());
    }

    private async void OnGlobalSerialChanged(string? serial)
    {
        if (!_pageActive) return;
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
                else if (mode is "9008" or "MTK")
                {
                    var hint = serial.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ? serial : "未装驱动";
                    RefreshSidebar($"{mode} 已连接（{hint}）", "-", "-", "-");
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
        if (!_pageActive) return;
        if (Interlocked.CompareExchange(ref _detecting, 1, 0) != 0)
        {
            Interlocked.Exchange(ref _refreshPending, 1);
            return;
        }
        try
        {
            var devices = DeviceMonitor.Devices.ToList();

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

            // 目标设备不在列表（已拔出 / 全局选择器残留旧序列号）→ 退而显示列表中任一设备，
            // 保持与侧栏（DeviceMonitor）一致；原两个循环条件完全相同，第二个从未生效。
            if (newStatus is null)
            {
                foreach (var dev in devices)
                {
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
            if (newStatus == _lastStatus && (newMode != "ADB" || _fullInfoLoaded)) return;
            _lastStatus = newStatus;
            Logs.Log("info", $"[*] 设备状态: {newStatus}");
            SetCurrentDevice(serial, newMode);

            // 设备状态变化时（插入/拔出/切换模式），完整刷新设备信息
            if (newMode == "ADB" && serial is not null)
            {
                AdbStatusText.Text = "ADB";
                Logs.Log("ok", $"[+] 检测到新设备 {serial}（ADB 模式）");
                if (!_fullInfoLoaded)
                {
                    _fullInfoLoaded = await LoadDeviceInfo(serial, CancellationToken.None);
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
            else if (serial is not null)
            {
                // 未授权 / 离线 / Recovery / Sideload 等：显示状态、清空读不了的详情，
                // 不再让页面停留在上一台设备的残影上
                _fullInfoLoaded = false;
                ClearDeviceInfo();
                AdbStatusText.Text = newMode;
            }
        }
        catch { _lastStatus = ""; }
        finally { CompleteDetection(); }
    }

    private void CompleteDetection()
    {
        Interlocked.Exchange(ref _detecting, 0);
        if (Interlocked.Exchange(ref _refreshPending, 0) != 0 && _pageActive)
            _queue.TryEnqueue(async () => await QuietDetectAsync());
    }

    private void ResetDeviceInfoCache()
    {
        _cachedBrand = _cachedModel = _cachedCodename = "-";
        _cachedRomVersion = _cachedPatch = "-";
        _cachedCpuAbi = _cachedCpuCodename = _cachedKernel = "-";
        _cachedBuildId = _cachedSerial = _cachedHwRev = _cachedFlashType = _cachedStorage = "-";
        _cachedBl = _cachedAbSlot = _cachedResolution = _cachedBattery = "-";
    }

    private void SetCurrentDevice(string? serial, string? mode)
    {
        var identityChanged = _currentSerial != (serial ?? "");
        if (identityChanged || _currentMode != (mode ?? ""))
            _fullInfoLoaded = false;
        if (identityChanged)
        {
            ResetDeviceInfoCache();
            ClearDeviceInfo();
        }
        _currentSerial = serial ?? "";
        _currentMode = mode ?? "";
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

    /// <summary>校验无线调试目标（IP/主机名 + 可选端口）。用户输入直接拼进 adb connect 命令行，
    /// 不校验的话可注入额外 adb 参数。</summary>
    private static bool IsValidWirelessTarget(string ip, string port)
    {
        // IPv4 或主机名（字母数字点横线）；IPv6 含冒号另行放行（不带端口场景）
        var ipOk = ip.Length > 0 && ip.Length <= 253 &&
                   (ip.All(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == ':'));
        if (!ipOk) return false;
        if (port.Length == 0) return true;
        return port.All(char.IsDigit) && port.Length <= 5 && int.TryParse(port, out var p) && p is >= 1 and <= 65535;
    }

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
        await DetectDevicesAsync(false);
    }

    private async void RefreshDevicesBtn_Click(object sender, RoutedEventArgs e)
    {
        await DetectDevicesAsync(true);
    }

    private async Task DetectDevicesAsync(bool showRefreshState)
    {
        // 全路径互斥：手动检测（OnNavigatedTo 也会触发）与 USB 插拔触发的 QuietDetectAsync
        // 之前可同时跑，竞写设备信息 UI。已在检测中则直接让位（在飞的那次会给出结果）。
        if (Interlocked.CompareExchange(ref _detecting, 1, 0) != 0)
            return;

        try
        {
            if (showRefreshState)
            {
                RefreshDevicesBtn.IsEnabled = false;
                RefreshDevicesBtn.Content = "刷新中…";
            }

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
                    if (!showRefreshState && !string.IsNullOrEmpty(DeviceMonitor.ActiveSerial))
                    {
                        Logs.Log("info", "[*] 使用缓存设备信息");
                        serial = DeviceMonitor.ActiveSerial;
                        state = DeviceMonitor.ActiveMode;
                        // 先用缓存信息更新页面和侧边栏
                        SetCurrentDevice(serial, state);
                        AdbStatusText.Text = state ?? "ADB";
                        // 9008/MTK 是串口设备（QDLoader/VCOM）：读不了品牌/代号，只显示连接状态，
                        // 不进 LoadDeviceInfoSafe（拿 COM 口跑 adb getprop 只会失败刷错误日志）
                        if (state is "9008" or "MTK")
                        {
                            var portHint = serial.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ? serial : "未装驱动";
                            Logs.Log("ok", $"[+] 设备 {serial}，{state} 模式（串口设备）");
                            RefreshSidebar($"{state} 已连接（{portHint}）", "-", "-", "-");
                            ClearDeviceInfo();
                            return;
                        }
                        var fbCache = DeviceMonitor.IsFastbootMode(state);
                        RefreshSidebar(fbCache ? (state == "FastbootD" ? "FastbootD 已连接" : "Fastboot 已连接") : "ADB 已连接",
                                       DeviceMonitor.Codename, DeviceMonitor.BlStatus, DeviceMonitor.AbSlot);
                        // 然后尝试读取详细信息（模式感知：fastboot 走 fastboot，adb 走 adb）
                        await LoadDeviceInfoSafe(serial, ct);
                        return;
                    }
                    else
                    {
                        Logs.Log("info", "[*] 未检测到设备");
                        AdbStatusText.Text = "-";
                        Logs.Log("warn", "[!] 未检测到设备（adb / fastboot）");
                        ClearDeviceInfo();
                        SetCurrentDevice(null, null);
                        // 无设备也同步清空全局下拉框，避免断开后残留旧设备
                        DeviceMonitor.SetDetection(new List<(string, string)>(), null, null);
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

                SetCurrentDevice(serial, state);

                // 同步到 DeviceMonitor：页面自己检测到的设备也要让全局下拉框可见。
                // 不调会导致 DeviceMonitor.Devices 为空 → DevicesChanged 不触发 → 左下角设备选择器始终「未连接」。
                // SetDetection 内部会触发 DevicesChanged，但 QuietDetectAsync 有 _detecting 守卫 + _lastStatus 去重，不会循环。
                DeviceMonitor.SetDetection(devices, serial, state);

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
                        _fullInfoLoaded = await LoadDeviceInfo(serial, ct);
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
                    // adb 状态经 ListAllDevicesAsync 映射为中文（未授权/Recovery/Sideload），
                    // case 必须写映射后的值，否则永远落到 default、专用提示不生效
                    case "未授权":
                        AdbStatusText.Text = "未授权";
                        Logs.Log("warn", $"[!] 设备 {serial} 未授权，请在手机上允许 USB 调试");
                        try { EncryptedLogger.Log("INFO", "设备检测", $"serial={serial}, state=unauthorized"); } catch { }
                        ClearDeviceInfo();
                        break;
                    case "Recovery":
                        AdbStatusText.Text = "Recovery";
                        Logs.Log("ok", $"[+] 设备 {serial}，Recovery 模式");
                        try { EncryptedLogger.Log("INFO", "设备检测", $"serial={serial}, state=recovery"); } catch { }
                        ClearDeviceInfo();
                        break;
                    case "Sideload":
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
            catch (OperationCanceledException)
            {
                StatusText.Text = "已取消";
            }
            catch (Exception ex)
            {
                StatusText.Text = "刷新失败";
                Logs.Log("err", $"[-] 检测失败: {ex.Message}");
                try { EncryptedLogger.Log("ERROR", "设备刷新", ex.ToString()); } catch { }
            }
            finally
            {
                if (showRefreshState)
                {
                    RefreshDevicesBtn.Content = "刷新设备";
                    RefreshDevicesBtn.IsEnabled = true;
                }
                // 只清「检测中…」进行中标记：取消/失败分支刚写的状态文本要留给用户看，不能一帧未渲染就被清掉
                if (StatusText.Text == "检测中…") StatusText.Text = "";
            }
        }
        finally
        {
            // 外层兜底：内层 try 之前的准备步骤（cts 重建等）若抛异常，同样必须释放互斥
            CompleteDetection();
        }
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
        // adb/fastboot devices 的表格数据行（含制表符）永远不是错误文本：
        // 无线调试序列号 adb-xxx._adb-tls-connect._tcp 以 "adb" 开头、离线/未授权行含
        // offline/unauthorized 字样，会被下面的规则误杀 → 详情页报「未检测到设备」，
        // 而 DeviceMonitor 的解析不过滤，侧栏照常显示同一台设备，两边打架。
        if (l.Contains('\t')) return false;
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

    private async Task<bool> LoadDeviceInfo(string serial, CancellationToken ct)
    {
        Logs.Log("info", "[*] 读取设备详细信息…");
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { Logs.Log("err", "[-] 未找到 adb.exe"); return false; }

        var props = new (string Prop, string Label)[]
        {
            ("ro.product.brand", "品牌"), ("ro.product.model", "型号"), ("ro.product.device", "代号"),
            ("ro.product.cpu.abi", "架构"),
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
        // ROM 版本：HyperOS / MIUI 固件版本号（选刷机包对照用）
        tasks.Add(ReadRomVersionAsync(adb, serial, ct));
        // 安全补丁级别：ro.build.version.security_patch
        tasks.Add(ReadSecurityPatchAsync(adb, serial, ct));
        // 分辨率：wm size 读取真实分辨率
        tasks.Add(ReadResolutionAsync(adb, serial, ct));
        // CPU 代号：ro.board.platform 翻译为营销名
        tasks.Add(ReadCpuCodenameAsync(adb, serial, ct));
        // 内核版本：uname -r
        tasks.Add(ReadKernelAsync(adb, serial, ct));
        // 编译版本：ro.build.display.id
        tasks.Add(ReadBuildIdAsync(adb, serial, ct));
        // 序列号：ro.serialno 优先（设备序列号），SoC serial_number 是芯片标识不是设备序列号，不再混用
        tasks.Add(ReadSerialAsync(adb, serial, ct));
        // 主板ID：硬件版本号（hw-revision 经内核命令行进系统，ADB 模式读 ro.boot.hw-revision）
        tasks.Add(ReadHwRevAsync(adb, serial, ct));
        // 闪存类型：UFS / eMMC 检测
        tasks.Add(ReadFlashTypeAsync(adb, serial, ct));
        // 存储信息：df /data
        tasks.Add(ReadStorageAsync(adb, serial, ct));
        // 电池信息：dumpsys battery
        tasks.Add(ReadBatteryAsync(adb, serial, ct));

        var results = await Task.WhenAll(tasks);

        // 先用 results 构建缓存（不依赖 UI 线程）。
        // 缓存只保留「读到的有效值」：某次瞬态失败（返回 "-"）不覆盖上一次的正确值，
        // 否则设备偶尔忙一下，字段就永久变成 "-" 了
        static string KeepGood(string fresh, string cached) => fresh == "-" && cached != "-" ? cached : fresh;
        var resultDict = results.ToDictionary(r => r.Prop, r => r.Val);
        _cachedBrand = KeepGood(resultDict.GetValueOrDefault("ro.product.brand", "-"), _cachedBrand);
        _cachedModel = KeepGood(resultDict.GetValueOrDefault("ro.product.model", "-"), _cachedModel);
        _cachedCodename = KeepGood(resultDict.GetValueOrDefault("ro.product.device", "-"), _cachedCodename);
        _cachedRomVersion = KeepGood(resultDict.GetValueOrDefault("__romver__", "-"), _cachedRomVersion);
        _cachedPatch = KeepGood(resultDict.GetValueOrDefault("__patch__", "-"), _cachedPatch);
        _cachedCpuAbi = KeepGood(resultDict.GetValueOrDefault("ro.product.cpu.abi", "-"), _cachedCpuAbi);
        _cachedBl = KeepGood(resultDict.GetValueOrDefault("__bl__", "-"), _cachedBl);
        _cachedAbSlot = KeepGood(resultDict.GetValueOrDefault("__ab__", "-"), _cachedAbSlot);
        _cachedResolution = KeepGood(resultDict.GetValueOrDefault("__res__", "-"), _cachedResolution);
        _cachedCpuCodename = KeepGood(resultDict.GetValueOrDefault("__cpu__", "-"), _cachedCpuCodename);
        _cachedKernel = KeepGood(resultDict.GetValueOrDefault("__kernel__", "-"), _cachedKernel);
        _cachedBuildId = KeepGood(resultDict.GetValueOrDefault("__buildid__", "-"), _cachedBuildId);
        _cachedSerial = KeepGood(resultDict.GetValueOrDefault("__serial__", "-"), _cachedSerial);
        _cachedHwRev = KeepGood(resultDict.GetValueOrDefault("__hwrev__", "-"), _cachedHwRev);
        _cachedFlashType = KeepGood(resultDict.GetValueOrDefault("__flash__", "-"), _cachedFlashType);
        _cachedStorage = KeepGood(resultDict.GetValueOrDefault("__storage__", "-"), _cachedStorage);
        _cachedBattery = KeepGood(resultDict.GetValueOrDefault("__battery__", "-"), _cachedBattery);

        foreach (var (prop, val) in results)
        {
            _queue.TryEnqueue(() =>
            {
                switch (prop)
                {
                    case "ro.product.brand": BrandText.Text = val; break;
                    case "ro.product.model": ModelText.Text = val; break;
                    case "ro.product.device": CodenameText.Text = val; break;
                    case "__romver__": RomVersionText.Text = val; break;
                    case "__patch__": PatchText.Text = val; break;
                    case "ro.product.cpu.abi": CpuAbiText.Text = val; break;
                    case "__bl__": BlStatusText.Text = val; break;
                    case "__ab__": AbSlotText.Text = val; break;
                    case "__res__": ResolutionText.Text = val; break;
                    case "__cpu__": CpuCodenameText.Text = val; break;
                    case "__kernel__": KernelText.Text = val; break;
                    case "__buildid__": BuildIdText.Text = val; break;
                    case "__serial__": SerialText.Text = val; break;
                    case "__hwrev__": HwRevText.Text = val; break;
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
        return results.Any(r => (r.Prop is "ro.product.brand" or "ro.product.model" or "ro.product.device")
            && r.Val != "-");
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
                RomVersionText.Text = _cachedRomVersion;
                PatchText.Text = _cachedPatch;
                CpuAbiText.Text = _cachedCpuAbi;
                CpuCodenameText.Text = _cachedCpuCodename;
                KernelText.Text = _cachedKernel;
                BuildIdText.Text = _cachedBuildId;
                SerialText.Text = _cachedSerial;
                HwRevText.Text = _cachedHwRev;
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
            _fullInfoLoaded = await LoadDeviceInfo(serial, ct);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task<(string Prop, string Val)> ReadBlStatusAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            string val;
            // 小米系：ro.boot.flash.locked 1=已锁 0=已解锁
            var locked = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.boot.flash.locked", ct))
                .FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(locked))
            {
                val = locked == "1" ? "已上锁" : "已解锁";
            }
            else
            {
                // 通用：vbmeta.device_state（取值只有 locked/unlocked——不能用 Contains，"unlocked" 里含 "locked"）
                var state = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.boot.vbmeta.device_state", ct))
                    .FirstOrDefault()?.Trim();
                if (!string.IsNullOrEmpty(state))
                {
                    val = state.Equals("locked", StringComparison.OrdinalIgnoreCase) ? "已上锁" : "已解锁";
                }
                else
                {
                    // 兜底：verifiedbootstate（green=锁定校验通过 / orange=解锁）
                    var vbs = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.boot.verifiedbootstate", ct))
                        .FirstOrDefault()?.Trim();
                    val = !string.IsNullOrEmpty(vbs)
                        ? (vbs.Equals("green", StringComparison.OrdinalIgnoreCase) ? "已上锁" : "已解锁")
                        : "-";
                }
            }

            // 属性可能被隐藏环境伪造成「已上锁」（resetprop 改 ro.boot.*）；内核启动参数说解锁就以它为准
            if (val == "已上锁" && await AndroidTools.CrossCheckBlFromBootParamsAsync(adb, serial, ct) == true)
                val = "已解锁";
            return ("__bl__", val);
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
            // wm size 输出 "Physical size: 1080x2400"（用户改过分辨率时还有 Override 行）。
            // 给 5 秒：3 秒超时在设备繁忙时会失败，别再把失败当「读不到」。
            var lines = await AndroidTools.RunToolLines(adb, $"-s {serial} shell wm size", ct, TimeSpan.FromSeconds(5));
            var physical = lines.FirstOrDefault(l => l.Contains("Physical size", StringComparison.OrdinalIgnoreCase));
            if (physical is not null)
            {
                var idx = physical.IndexOf(':');
                var size = idx >= 0 ? physical[(idx + 1)..].Trim() : "";
                if (size.Contains('x') || size.Contains('X')) return ("__res__", size);
            }
            var overrideLine = lines.FirstOrDefault(l => l.Contains("Override size", StringComparison.OrdinalIgnoreCase));
            if (overrideLine is not null)
            {
                var idx = overrideLine.IndexOf(':');
                var size = idx >= 0 ? overrideLine[(idx + 1)..].Trim() : "";
                if (size.Contains('x') || size.Contains('X')) return ("__res__", $"{size}（覆盖）");
            }
            // 读不到就诚实显示 "-"：把屏幕密度塞进分辨率栏纯属误导（已废弃该兜底）
        }
        catch { }
        return ("__res__", "-");
    }

    /// <summary>读处理器（SoC 一个字段说清）：营销名（型号 · 内部代号），
    /// 如 "骁龙 8 Elite（SM8750 · sun）"。映射表认得的键既可能是内部代号（sun）也可能是型号（sm8750）。</summary>
    private async Task<(string Prop, string Val)> ReadCpuCodenameAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            async Task<string> G(string prop) =>
                (await SafeLinesAsync(adb, $"-s {serial} shell getprop {prop}", ct))
                    .FirstOrDefault()?.Trim() ?? "";

            var platform = await G("ro.board.platform");  // sun / kalama / sm8750（各厂商填法不一）
            var soc = await G("ro.soc.model");            // SM8750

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
            string? Lookup(string? key) =>
                string.IsNullOrEmpty(key) || key == "-" ? null : map.TryGetValue(key, out var n) ? n : null;

            var name = Lookup(platform) ?? Lookup(soc);
            if (name is null)
            {
                // 表里没有的芯片：型号（内部代号）
                var t = string.IsNullOrEmpty(soc) ? platform
                    : string.IsNullOrEmpty(platform) || soc.Equals(platform, StringComparison.OrdinalIgnoreCase) ? soc
                    : $"{soc}（{platform}）";
                return ("__cpu__", string.IsNullOrEmpty(t) ? "-" : t);
            }

            // 营销名 + 补充信息（型号/内部代号，去重后拼括号）
            var extras = new List<string>();
            if (!string.IsNullOrEmpty(soc) && soc != "-" && !name.Contains(soc, StringComparison.OrdinalIgnoreCase))
                extras.Add(soc);
            if (!string.IsNullOrEmpty(platform) && platform != "-" &&
                Lookup(platform) is null && // platform 是内部代号（不在型号键里）才值得补
                !extras.Contains(platform, StringComparer.OrdinalIgnoreCase))
                extras.Add(platform);
            var text = extras.Count > 0 ? $"{name}（{string.Join(" · ", extras)}）" : name;
            return ("__cpu__", text);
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

    /// <summary>读 ROM 版本号：HyperOS（ro.mi.os.version.name / incremental）→ MIUI（ro.miui.ui.version.name），
    /// 后面括号带上 Android 版本（如 "OS4.0.6.0.XXXCNXM（Android 15）"）——
    /// 单独一栏「系统版本」只显示裸 Android 号没有信息量，合并显示。
    /// 各机型属性填法不一（OS4 时代 name 可能只到 "OS4.0"，完整串在 incremental），
    /// 所以取「最详细」的那个：至少 4 段点分且带区域码尾段才算完整版本号。</summary>
    private async Task<(string Prop, string Val)> ReadRomVersionAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            async Task<string> G(string prop) =>
                (await SafeLinesAsync(adb, $"-s {serial} shell getprop {prop}", ct))
                    .FirstOrDefault()?.Trim() ?? "";

            var name = await G("ro.mi.os.version.name");          // "OS4.0" 或 "OS2.0.104.0.VONCNXM"
            var incr = await G("ro.mi.os.version.incremental");   // "OS4.0.6.0.XXXCNXM"
            var miui = await G("ro.miui.ui.version.name");        // "V14.0.4.0..."（旧 MIUI）
            var android = await G("ro.build.version.release");    // "15"
            try { EncryptedLogger.Log("INFO", "ROM版本属性", $"name={name}, incr={incr}, miui={miui}, android={android}"); } catch { }

            static bool Detailed(string? v)
            {
                if (string.IsNullOrWhiteSpace(v)) return false;
                return v.Split('.').Length >= 4 && v.Length >= 12; // "OS4.0" 只有 2 段不算
            }

            var candidates = new[] { name, incr, miui };
            var rom = candidates.FirstOrDefault(Detailed)
                      ?? candidates.FirstOrDefault(v => !string.IsNullOrEmpty(v))
                      ?? "";

            // 组合：ROM（Android xx）；只有 Android 时显示 Android xx
            if (!string.IsNullOrEmpty(rom) && !string.IsNullOrEmpty(android))
                return ("__romver__", $"{rom}（Android {android}）");
            if (!string.IsNullOrEmpty(rom))
                return ("__romver__", rom);
            if (!string.IsNullOrEmpty(android))
                return ("__romver__", $"Android {android}");
            return ("__romver__", "-");
        }
        catch { }
        return ("__romver__", "-");
    }

    /// <summary>读安全补丁级别（ro.build.version.security_patch，如 2025-09-01）。</summary>
    private async Task<(string Prop, string Val)> ReadSecurityPatchAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            var p = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.build.version.security_patch", ct))
                .FirstOrDefault()?.Trim();
            return ("__patch__", string.IsNullOrEmpty(p) ? "-" : p);
        }
        catch { }
        return ("__patch__", "-");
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

    /// <summary>读设备序列号：ro.serialno → ro.boot.serialno。
    /// （原「主板ID」读的是 SoC serial_number / hw-revision，与字段名完全对不上，已废弃）</summary>
    private async Task<(string Prop, string Val)> ReadSerialAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            var sn = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.serialno", ct))
                .FirstOrDefault()?.Trim();
            if (string.IsNullOrEmpty(sn))
                sn = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.boot.serialno", ct))
                    .FirstOrDefault()?.Trim();
            return ("__serial__", string.IsNullOrEmpty(sn) ? "-" : sn);
        }
        catch { }
        return ("__serial__", "-");
    }

    /// <summary>读主板ID：SoC serial_number（换主板会变，原版主读路径）；
    /// 部分机型该节点需 root 读不到，回退硬件版本号 hw-revision / 生产阶段 hwlevel。</summary>
    private async Task<(string Prop, string Val)> ReadHwRevAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            // 1) 主读：SoC 序列号 = 主板标识（多数机型 adb 可读）
            var soc = FirstSysValue(await SafeLinesAsync(adb, $"-s {serial} shell cat /sys/devices/soc0/serial_number", ct));
            if (!string.IsNullOrEmpty(soc)) return ("__hwrev__", soc);

            // 2) 回退：硬件版本号（与 fastboot getvar hw-revision 同值）
            var hw = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.boot.hw-revision", ct))
                .FirstOrDefault()?.Trim();
            if (string.IsNullOrEmpty(hw))
            {
                hw = (await SafeLinesAsync(adb, $"-s {serial} shell getprop ro.boot.hwlevel", ct))
                    .FirstOrDefault()?.Trim();
                // 生产阶段码翻译：MP=量产，EVT/DVT/PVT=工程/设计/生产验证
                if (!string.IsNullOrEmpty(hw))
                {
                    var stage = hw.StartsWith("EVT", StringComparison.OrdinalIgnoreCase) ? "工程验证"
                              : hw.StartsWith("DVT", StringComparison.OrdinalIgnoreCase) ? "设计验证"
                              : hw.StartsWith("PVT", StringComparison.OrdinalIgnoreCase) ? "生产验证"
                              : hw.Equals("MP", StringComparison.OrdinalIgnoreCase) ? "量产"
                              : null;
                    if (stage is not null) hw = $"{stage}（{hw}）";
                }
            }
            return ("__hwrev__", string.IsNullOrEmpty(hw) ? "-" : hw);
        }
        catch { }
        return ("__hwrev__", "-");
    }

    /// <summary>过滤掉 shell 的报错行（cat/ls 的 denied、No such file 等），
    /// 否则 "cat: xxx: Permission denied" 会被当成读取值显示出来。</summary>
    private static string? FirstSysValue(IEnumerable<string> lines)
    {
        foreach (var raw in lines)
        {
            var l = raw.Trim();
            if (l.Length == 0) continue;
            if (l.StartsWith("cat:", StringComparison.OrdinalIgnoreCase) ||
                l.StartsWith("ls:", StringComparison.OrdinalIgnoreCase) ||
                l.StartsWith("sh:", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("No such file", StringComparison.OrdinalIgnoreCase))
                continue;
            return l;
        }
        return null;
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
                // 型号（如 KLUDG4UHDB-B0E1）多数机器需 root 才能读，读不到就干净地显示 UFS；
                // spec 版本 rev（0400=4.0）部分机器可读
                var model = FirstSysValue(await SafeLinesAsync(adb, $"-s {serial} shell cat /sys/block/sda/device/model", ct));
                var rev = FirstSysValue(await SafeLinesAsync(adb, $"-s {serial} shell cat /sys/block/sda/device/rev", ct));
                var ver = "";
                if (!string.IsNullOrEmpty(rev) && rev.Length >= 4 &&
                    int.TryParse(rev[..2], System.Globalization.NumberStyles.HexNumber, null, out var mj) &&
                    int.TryParse(rev.Substring(2, 2), System.Globalization.NumberStyles.HexNumber, null, out var mn))
                    ver = $" {mj}.{mn}";
                var text = $"UFS{ver}" + (string.IsNullOrEmpty(model) ? "" : $" · {model}");
                return ("__flash__", text);
            }
            if (blocks.Contains("mmcblk0"))
            {
                var name = FirstSysValue(await SafeLinesAsync(adb, $"-s {serial} shell cat /sys/block/mmcblk0/device/name", ct));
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
            // df -h /data → header + 1 data line
            // 注意：挂载点列不一定含 "/data"（dada 实测显示 /product/media/bootanimation.zip），
            // 不能按挂载点过滤，直接取第二行即可。
            var lines = await SafeLinesAsync(adb, $"-s {serial} shell df -h /data", ct);
            var dataLine = lines.Count >= 2 ? lines[1] : lines.FirstOrDefault(l => !l.Contains("Filesystem"));
            if (!string.IsNullOrWhiteSpace(dataLine))
            {
                var parts = dataLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5)
                    return ("__storage__", $"已用 {parts[2]} / 总 {parts[1]} ({parts[4]})");
                if (parts.Length >= 4)
                    return ("__storage__", $"已用 {parts[2]} / 总 {parts[1]}");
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
                    "1" => "未知",
                    "2" => "良好",
                    "3" => "过热",
                    "4" => "已死亡",
                    "5" => "过压",
                    "6" => "未指定",
                    "7" => "冷",
                    _ => health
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
        CpuAbiText.Text = "-"; AdbStatusText.Text = "-";
        BlStatusText.Text = "-"; AbSlotText.Text = "-"; ResolutionText.Text = "-";
        CpuCodenameText.Text = "-"; KernelText.Text = "-"; BuildIdText.Text = "-"; SerialText.Text = "-";
        HwRevText.Text = "-";
        FlashTypeText.Text = "-"; StorageText.Text = "-"; BatteryText.Text = "-";
        RomVersionText.Text = "-"; PatchText.Text = "-";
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

        // getvar all 里缺的关键键逐个补测（部分机型 all 不带这些，但单独 getvar 能拿到；
        // 拿不到就是没有，静默跳过）
        foreach (var v in new[] { "version-bootloader", "anti", "is-userspace", "marketname", "manufacturer", "brand", "battery-soc" })
        {
            if (vars.ContainsKey(v)) continue;
            try
            {
                var lines = await AndroidTools.RunToolLines(fb, $"{prefix}getvar {v}", ct, TimeSpan.FromSeconds(5));
                foreach (var line in lines)
                {
                    if (line.StartsWith($"{v}:", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = line.Substring(v.Length + 1).Trim();
                        if (!string.IsNullOrEmpty(val) && val != "OKAY" && !val.StartsWith("Finished"))
                            vars[v] = val;
                        break;
                    }
                }
            }
            catch { }
        }

        _queue.TryEnqueue(() =>
        {
            // 品牌（个别 bootloader 暴露 manufacturer/brand；拿不到保持 -）
            if (vars.TryGetValue("manufacturer", out var maker) && !string.IsNullOrEmpty(maker))
                BrandText.Text = maker;
            else if (vars.TryGetValue("brand", out var brand) && !string.IsNullOrEmpty(brand))
                BrandText.Text = brand;

            // 产品名 → 型号/代号：marketname（营销名，如 "Xiaomi 14"）优先做型号，
            // product（houji）做代号；没有 marketname 时型号退回 product
            if (vars.TryGetValue("product", out var product))
                CodenameText.Text = product;
            if (vars.TryGetValue("marketname", out var market) && !string.IsNullOrEmpty(market))
                ModelText.Text = market;
            else if (vars.TryGetValue("product", out var product2))
                ModelText.Text = product2;

            // BL 锁状态 + 反降级保护（anti：刷低于当前版本的包会被拒绝，刷机前必看）
            if (vars.TryGetValue("unlocked", out var unlocked))
                BlStatusText.Text = unlocked.Contains("yes", StringComparison.OrdinalIgnoreCase) ? "已解锁" : "已上锁";
            else if (vars.TryGetValue("secure", out var secure))
                BlStatusText.Text = secure.Contains("yes", StringComparison.OrdinalIgnoreCase) ? "已上锁" : "已解锁";
            if (vars.TryGetValue("anti", out var anti) && !string.IsNullOrEmpty(anti) && BlStatusText.Text != "-")
                BlStatusText.Text += $"（反降级 {anti}）";

            // 连接状态精确化：DeviceMonitor 只能标 Fastboot，is-userspace 才分得出 fastbootd
            if (vars.TryGetValue("is-userspace", out var userspace))
                AdbStatusText.Text = userspace.Contains("yes", StringComparison.OrdinalIgnoreCase) ? "FastbootD" : "Fastboot";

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

            // 序列号（getvar serialno；此前把 hw-revision 硬件版本号误标成「主板ID」，已废弃）
            if (vars.TryGetValue("serialno", out var sn) && !string.IsNullOrEmpty(sn))
                SerialText.Text = sn;

            // 主板ID：硬件版本号（与 ADB 模式的 ro.boot.hw-revision 同一个值）
            if (vars.TryGetValue("hw-revision", out var hw) && !string.IsNullOrEmpty(hw))
                HwRevText.Text = hw;

            // 电池信息（与 ADB 模式的 dumpsys 显示格式对齐：电量 % · 电压 V · 状态）
            var batteryParts = new List<string>();
            if (vars.TryGetValue("battery-soc", out var soc) && !string.IsNullOrEmpty(soc))
                batteryParts.Add(char.IsDigit(soc[0]) ? $"电量 {soc}%" : $"电量 {soc}");
            if (vars.TryGetValue("battery-voltage", out var volt) && long.TryParse(volt, out var uv))
            {
                // bootloader 报 µV（如 4187000）或 mV（如 4187），统一换算成 V
                var volts = uv >= 100_000 ? uv / 1_000_000.0 : uv / 1_000.0;
                batteryParts.Add($"{volts:0.00}V");
            }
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
            var rebooted = false;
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
                // fastboot 重启执行成功会输出 OKAY（bootloader 收下即重启）；FAILED/无输出 = 未生效
                rebooted = lines.Any(l => l.Contains("OKAY", StringComparison.OrdinalIgnoreCase))
                       && !lines.Any(l => l.Contains("FAILED", StringComparison.OrdinalIgnoreCase));
                if (!rebooted && lines.Count == 0)
                    Logs.Log("warn", "[!] fastboot 无输出（设备可能已掉线）");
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
                // adb reboot 成功时无输出（退出码 0）；出现 error/failed 字样才算失败
                rebooted = !lines.Any(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)
                                        || l.Contains("failed", StringComparison.OrdinalIgnoreCase));
            }
            if (rebooted)
            {
                StatusText.Text = $"已重启到 {target}";
                Logs.Log("ok", $"[+] 重启指令执行成功（OKAY）→ {target}");
            }
            else
            {
                StatusText.Text = "重启指令未生效——长按电源键强制重启，或重新执行";
                Logs.Log("err", "[-] 重启未确认（无 OKAY / 输出报错），请长按电源键强制重启后重试");
                try { EncryptedLogger.Log("WARN", "重启结果", $"target={target}, verified=false"); } catch { }
            }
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
        if (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64)
        {
            StatusText.Text = "ARM64 电脑请安装设备厂商提供的 ARM64 USB 驱动。";
            Logs.Log("warn", "[!] 内置 OPLUS 驱动包未适配 ARM64；请安装厂商提供的签名 ARM64 驱动后重新连接设备。");
            return;
        }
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

    private async void OnUsb3Patch(object sender, RoutedEventArgs e)
    {
        Logs.Log("info", "[*] 应用小米 USB3.0 补丁…");
        try
        {
            var key = "HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Control\\usbflags\\18D1D00D0100";
            // reg.exe 同步等待要 3 次，放后台线程跑，避免卡 UI
            var results = await Task.Run(() => new List<(string Name, int Code)>
            {
                ("osvc", RunReg($"add \"{key}\" /v osvc /t REG_BINARY /d 0000 /f")),
                ("SkipContainerIdQuery", RunReg($"add \"{key}\" /v SkipContainerIdQuery /t REG_BINARY /d 01000000 /f")),
                ("SkipBOSDescriptorQuery", RunReg($"add \"{key}\" /v SkipBOSDescriptorQuery /t REG_BINARY /d 01000000 /f")),
            });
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
        if (proc is null) return -1;
        proc.WaitForExit(15000);
        return proc.HasExited ? proc.ExitCode : -1;
    }

    private async void OnEnableSecureAdb(object sender, RoutedEventArgs e)
    {
        var serial = SelectedSerial() ?? _currentSerial;
        if (string.IsNullOrWhiteSpace(serial))
        {
            Logs.Log("warn", "[!] 请先连接并选择一台已授权 ADB 的小米设备");
            return;
        }
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null)
        {
            Logs.Log("err", "[-] 未找到 adb.exe");
            return;
        }

        EnableSecureAdbBtn.IsEnabled = false;
        try
        {
            var spfx = $"-s {AndroidTools.OneArg(serial)} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);
            // Keep this deliberately flat.  Android's toybox sh receives the
            // command through several quoting layers; an if/elif block here
            // was parsed differently on some HyperOS builds and silently
            // failed before changing the security-center preference.
            const string command = "setprop persist.security.adbinput 1; " +
                "f=/data/data/com.miui.securitycenter/shared_prefs/remote_provider_preferences.xml; " +
                "if grep -q security_adb_install_enable $f; then sed -i /security_adb_install_enable/s/false/true/ $f; " +
                "else sed -i '3a\\    <boolean name=\"security_adb_install_enable\" value=\"true\" />' $f; fi; " +
                "echo adbinput=$(getprop persist.security.adbinput); grep security_adb_install_enable $f";
            // HyperOS/KSU handles this exact operation through `su -c`; forcing
            // the -c form is important because `su 0 sh -c` can remain in the
            // ksu SELinux domain and receive Permission denied for SecurityCenter.
            var args = AndroidTools.SuCommand(spfx, command, style: "c");
            var lines = await AndroidTools.RunToolLines(adb, args, timeout: TimeSpan.FromSeconds(15));
            var output = string.Join(" | ", lines);
            var propertyOk = lines.Any(l => l.Trim() == "adbinput=1");
            var fileOk = lines.Any(l => l.Contains("security_adb_install_enable") && l.Contains("value=\"true\"", StringComparison.Ordinal));
            if (propertyOk && fileOk)
            {
                Logs.Log("ok", "[+] 已写入 USB 安全调试相关配置；请到手机开发者选项确认开关状态（必要时重启安全中心或手机）");
            }
            else
            {
                Logs.Log("warn", $"[!] 未能确认完整生效（属性={propertyOk}，安全中心配置={fileOk}）：{output}");
            }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 尝试启用 USB 安全调试失败：{ex.Message}");
        }
        finally
        {
            EnableSecureAdbBtn.IsEnabled = true;
        }
    }

    private async void OnUsb3Restore(object sender, RoutedEventArgs e)
    {
        Logs.Log("info", "[*] 还原小米 USB3.0 补丁…");
        try
        {
            var key = "HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Control\\usbflags\\18D1D00D0100";
            var results = await Task.Run(() => new List<(string Name, int Code)>
            {
                ("osvc", RunReg($"delete \"{key}\" /v osvc /f")),
                ("SkipContainerIdQuery", RunReg($"delete \"{key}\" /v SkipContainerIdQuery /f")),
                ("SkipBOSDescriptorQuery", RunReg($"delete \"{key}\" /v SkipBOSDescriptorQuery /f")),
            });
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
        if (!IsValidWirelessTarget(ip, port))
        {
            Logs.Log("warn", "[!] IP / 端口格式无效（示例：192.168.1.20 + 37251）");
            return;
        }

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
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        StatusText.Text = "断开无线连接…";
        Logs.Log("info", "[*] 断开无线连接（全部 TCP/IP 通道）…");
        try
        {
            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is null) { Logs.Log("err", "[-] 未找到 adb.exe"); return; }

            try { EncryptedLogger.Log("INFO", "WiFi断开", "target=all"); } catch { }
            // 全量断开：mdns 自动发现的 adb-xxx._adb-tls-connect._tcp 端点不带 ip:port，
            // 原实现「IP 为空直接 return、填了只断 ip:port」既漏掉它，空 IP 时点了等于没点
            var lines = await AndroidTools.RunToolLines(adb, "disconnect", ct, TimeSpan.FromSeconds(10));
            Logs.Log("info", $"[disconnect] {lines.FirstOrDefault()?.Trim()}");

            // 等 mdns 一个广播周期，确认 adb 不会立刻自动重连
            await Task.Delay(1200, ct);
            var devLines = await AndroidTools.RunToolLines(adb, "devices", ct, TimeSpan.FromSeconds(10));
            var rest = devLines
                .Where(l => !l.StartsWith("List") && l.Contains('\t'))
                .Select(l => l.Split('\t')[0].Trim())
                .Where(s => s.Length > 0)
                .ToList();
            var wireless = rest.Where(s => s.Contains(':') || s.Contains("_adb-tls")).ToList();

            // 权威刷新（true=跳过 DeviceMonitor 旧缓存兜底，否则断开后页面会从缓存把设备复活）。
            // 它内部把真实结果同步进 DeviceMonitor，侧栏随 DevicesChanged 一起清。
            await DetectDevicesAsync(true);

            if (wireless.Count > 0)
            {
                StatusText.Text = "断开失败";
                Logs.Log("warn", $"[!] 仍有无线设备在线：{string.Join("、", wireless)}");
                Logs.Log("warn", "[!] 手机「无线调试」开启时 adb 会保持该通道，请在手机上关闭无线调试后重试");
                try { EncryptedLogger.Log("INFO", "WiFi断开结果", $"result=still_connected, rest={string.Join(",", wireless)}"); } catch { }
            }
            else
            {
                WirelessIpBox.Text = "";
                WirelessPortBox.Text = "";
                StatusText.Text = "已断开全部无线连接";
                Logs.Log("ok", "[+] 无线连接已全部断开");
                try { EncryptedLogger.Log("INFO", "WiFi断开结果", "result=success"); } catch { }
            }
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); }
        finally { SetBusy(false); }
    }

    // ==================== 扫码无线配对（Android 11+ 二维码配对） ====================
    // 流程：电脑生成二维码（WIFI:T:ADB;S:配对名;P:配对码;;）→ 手机在 无线调试→使用二维码配对设备 扫码 →
    // 手机以配对名广播 _adb-tls-pairing._tcp → 电脑 mDNS 发现后 adb pair → 再发现 _adb-tls-connect._tcp 完成连接。

    private static string RandomHex(int len)
    {
        const string chars = "abcdef0123456789";
        var sb = new System.Text.StringBuilder(len);
        for (var i = 0; i < len; i++) sb.Append(chars[Random.Shared.Next(chars.Length)]);
        return sb.ToString();
    }

    private async void OnQrPair(object sender, RoutedEventArgs e)
    {
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { Logs.Log("err", "[-] 未找到 adb.exe（扫码配对需要）"); return; }

        var name = RandomHex(8);
        var password = Random.Shared.Next(100000, 1000000).ToString(); // 6 位数字，与手动配对码同格式
        var qrText = $"WIFI:T:ADB;S:{name};P:{password};;";

        // 二维码 PNG（写临时文件用 Uri 加载，避免流扩展依赖；弹窗结束后删除）
        var qrFile = Path.Combine(Path.GetTempPath(), "taocat_qr_" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            using var gen = new QRCoder.QRCodeGenerator();
            var data = gen.CreateQrCode(qrText, QRCoder.QRCodeGenerator.ECCLevel.M);
            File.WriteAllBytes(qrFile, new QRCoder.PngByteQRCode(data).GetGraphic(6));
        }
        catch (Exception ex) { Logs.Log("err", $"[-] 生成二维码失败: {ex.Message}"); return; }

        var qrImage = new Image { Width = 230, Height = 230, Margin = new Thickness(0, 2, 0, 6) };
        qrImage.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(qrFile));

        var status = new TextBlock
        {
            Text = "等待手机扫码…",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
        var headRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6)
        };
        headRow.Children.Add(new ProgressRing { Width = 18, Height = 18, IsActive = true });
        headRow.Children.Add(status);

        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock
        {
            Text = "手机上打开：开发者选项 → 无线调试 → 使用二维码配对设备，对准下方二维码扫描",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        });
        panel.Children.Add(headRow);
        panel.Children.Add(qrImage);
        panel.Children.Add(new TextBlock
        {
            Text = $"配对名 {name} · 配对码 {password} · 150 秒超时\n要求：手机与电脑在同一 Wi-Fi；扫码后全程无需手动输入",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
        });

        var dlg = new ContentDialog
        {
            Title = "扫码无线配对",
            Content = panel,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        dlg.Closed += (_, _) => cts.Cancel();
        Logs.Log("info", $"[*] 扫码配对开始（配对名 {name}）");

        // 关键：配对流程必须和弹窗并行跑——ShowAsync 会阻塞到弹窗关闭为止，
        // 若先 await ShowAsync 再跑流程，扫码期间电脑根本没在发现/配对，界面只会一直转圈。
        var flowTask = RunQrPairFlowAsync(adb, name, password, status, cts.Token);
        // 流程结束（成功/失败/超时）后自动关掉弹窗
        _ = flowTask.ContinueWith(
            _ => _queue.TryEnqueue(() => { try { dlg.Hide(); } catch { } }),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        Microsoft.UI.Xaml.Controls.ContentDialogResult dlgResult;
        try { dlgResult = await dlg.ShowAsync(); }
        catch { dlgResult = ContentDialogResult.None; }

        // Close = 用户点了取消；None = 流程结束后自己 Hide 的
        var cancelled = dlgResult != ContentDialogResult.None;
        string msg;
        bool ok = false;
        try
        {
            (ok, msg) = await flowTask;
            if (cancelled) msg = "已取消";
        }
        catch (OperationCanceledException) { msg = cancelled ? "已取消" : "超时"; }
        catch (Exception ex) { msg = $"配对失败: {ErrorText.Describe(ex)}"; }

        try { File.Delete(qrFile); } catch { }

        if (ok)
        {
            Logs.Log("ok", $"[+] 扫码配对成功: {msg}");
            StatusText.Text = $"扫码配对成功：{msg}";
            try { EncryptedLogger.Log("INFO", "WiFi-扫码配对", $"result=ok, name={name}"); } catch { }
            _ = DetectDevicesAsync(false);
        }
        else
        {
            Logs.Log("warn", $"[!] 扫码配对未完成: {msg}");
            StatusText.Text = $"扫码配对未完成：{msg}";
            try { EncryptedLogger.Log("WARN", "WiFi-扫码配对", $"result=fail, msg={msg}"); } catch { }
        }
    }

    private async Task<(bool Ok, string Msg)> RunQrPairFlowAsync(
        string adb, string name, string password, TextBlock status, CancellationToken ct)
    {
        void SetStatus(string s) => _queue.TryEnqueue(() => status.Text = s);

        // 单轮发现：通道 A = Zeroconf 组播查询；通道 B = adb 服务器自带 mDNS（走 adb 自己的网络栈，
        // 不受本程序防火墙配置影响）。谁先发现用谁；实例名与配对名完全对上的优先——
        // 部分厂商广播的实例名不等于二维码里的配对名，对不上时兜底用发现的服务。
        async Task<((string ip, int port) Svc, bool Matched)?> FindPairAsync(bool withMdnsCheck)
        {
            ((string, int) Svc, bool Matched)? best = null;
            try
            {
                var hosts = await Zeroconf.ZeroconfResolver.ResolveAsync(
                    "_adb-tls-pairing._tcp.local.", TimeSpan.FromSeconds(2), retries: 1, cancellationToken: ct);
                foreach (var host in hosts)
                {
                    foreach (var svc in host.Services.Values)
                    {
                        var inst = !string.IsNullOrEmpty(host.DisplayName) ? host.DisplayName : svc.Name;
                        // Zeroconf 有时把服务类型当名字返回（如 "_adb-tls-pairing._tcp.local."），去后缀只留实例名
                        var tIdx = inst.IndexOf("._adb-tls-pairing", StringComparison.OrdinalIgnoreCase);
                        if (tIdx > 0) inst = inst[..tIdx];
                        Logs.Log("info", $"[mdns] 发现配对服务: {inst} @ {host.IPAddress}:{svc.Port}");
                        var matched = string.Equals(inst, name, StringComparison.OrdinalIgnoreCase);
                        if (best is null || (matched && !best.Value.Matched))
                            best = ((host.IPAddress, svc.Port), matched);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Logs.Log("warn", $"[!] mDNS 查询失败: {ex.Message}"); }

            try
            {
                if (withMdnsCheck)
                {
                    var check = await AndroidTools.RunToolLines(adb, "mdns check", ct, TimeSpan.FromSeconds(5), logCmd: false);
                    Logs.Log("info", $"[adb-mdns] check: {string.Join(" ", check)}");
                }
                var mdnsLines = await AndroidTools.RunToolLines(adb, "mdns services", ct, TimeSpan.FromSeconds(5), logCmd: false);
                foreach (var raw in mdnsLines)
                {
                    var line = raw.Trim();
                    if (!line.Contains("_adb-tls-pairing._tcp", StringComparison.OrdinalIgnoreCase)) continue;
                    var tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (tokens.Length < 2) continue;
                    var inst = tokens[0];
                    // adb 输出形如 "实例名._adb-tls-pairing._tcp<空白>ip:port"，去掉类型后缀再和配对名比
                    var dot = inst.IndexOf('.');
                    if (dot > 0) inst = inst[..dot];
                    var addrTok = tokens.LastOrDefault(t => t.Contains(':') && char.IsDigit(t[^1]));
                    if (addrTok is null) { Logs.Log("info", $"[adb-mdns] {line}（无地址列，跳过）"); continue; }
                    var idx = addrTok.LastIndexOf(':');
                    var ip = addrTok[..idx];
                    if (ip is "0.0.0.0" or "::")
                    {
                        Logs.Log("info", "[adb-mdns] 配对服务地址未解析（0.0.0.0），依赖通道 A 的真实地址");
                        continue;
                    }
                    if (!int.TryParse(addrTok[(idx + 1)..], out var port)) continue;
                    Logs.Log("info", $"[adb-mdns] 发现配对服务: {inst} @ {addrTok}");
                    var matched = string.Equals(inst, name, StringComparison.OrdinalIgnoreCase);
                    if (best is null || (matched && !best.Value.Matched))
                        best = ((ip, port), matched);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Logs.Log("warn", $"[!] adb mdns 查询失败: {ex.Message}"); }
            return best;
        }

        // 1) 等待手机扫码并发现配对服务
        var found = default(((string ip, int port) Svc, bool Matched)?);
        var mdnsCheckLogged = false;
        var deadline = DateTime.UtcNow.AddSeconds(75);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            SetStatus("等待手机扫码…");
            found = await FindPairAsync(!mdnsCheckLogged);
            mdnsCheckLogged = true;
            if (found is not null) break;
            if (DateTime.UtcNow >= deadline)
                return (false, "超时：未发现手机的配对服务。排查：① 手机是否在「无线调试 → 使用二维码配对设备」页面扫码（扫码后手机转圈=二维码已被识别）；" +
                    "② 若手机上还停留着上一次的配对转圈，请先退出该页面重新进入再扫；③ 手机与电脑是否同一 Wi-Fi、路由器是否开了 AP 隔离；" +
                    "④ Windows 防火墙是否放行本程序的 UDP 5353（mDNS）；⑤ 仍不行请改用「配对码配对」");
            await Task.Delay(300, ct);
        }
        if (!found.Value.Matched)
            Logs.Log("warn", "[!] 广播的实例名与二维码配对名不一致（手机可能还留着上一次的配对会话），先直接尝试配对");

        // 2) adb pair，失败自动重试 3 次（给用户重新扫码、重新生成配对会话的机会）
        var svc = found.Value.Svc;
        string? pairErr = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            SetStatus($"发现配对服务 {svc.ip}:{svc.port}，正在配对…（第 {attempt}/3 次）");
            var pairLines = await AndroidTools.RunToolLines(adb, $"pair {svc.ip}:{svc.port} {password}", ct, TimeSpan.FromSeconds(15));
            foreach (var l in pairLines) Logs.Log("info", $"[pair] {l}");
            if (pairLines.Any(l => l.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase)))
            {
                pairErr = null;
                break;
            }
            pairErr = string.Join(" ", pairLines);
            if (attempt >= 3) break;

            SetStatus("配对失败——请在手机上退出配对页面重新进入再扫码，稍后自动重试…");
            Logs.Log("warn", "[!] 配对失败，8 秒后重新发现并重试（建议在手机上退出无线调试页面后重新进入扫码）");
            var reDeadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < reDeadline)
            {
                ct.ThrowIfCancellationRequested();
                var again = await FindPairAsync(false);
                if (again is not null && (again.Value.Svc.ip != svc.ip || again.Value.Svc.port != svc.port || again.Value.Matched))
                {
                    svc = again.Value.Svc;
                    Logs.Log("info", $"[mdns] 配对服务已更新: {svc.ip}:{svc.port}");
                    break;
                }
                await Task.Delay(500, ct);
            }
        }
        if (pairErr is not null)
            return (false, $"配对被手机拒绝（{pairErr}）。最常见原因：手机端还停留在上一次的配对会话（旧凭据）。" +
                "请完全退出无线调试页面（或开关一次无线调试）后重新扫码；或改用「配对码配对」");

        // 3) 发现连接服务（连接端口 ≠ 配对端口）并 adb connect
        return await DiscoverConnectAsync(adb, svc.ip, status, ct);
    }

    /// <summary>配对成功后的连接阶段：双通道发现 _adb-tls-connect._tcp 并 adb connect。扫码配对与配对码配对共用。</summary>
    private async Task<(bool Ok, string Msg)> DiscoverConnectAsync(string adb, string? preferIp, TextBlock status, CancellationToken ct)
    {
        void SetStatus(string s) => _queue.TryEnqueue(() => status.Text = s);
        SetStatus("配对成功，正在连接…");
        var deadline2 = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = new List<(string ip, int port)>();
            try
            {
                var hosts = await Zeroconf.ZeroconfResolver.ResolveAsync(
                    "_adb-tls-connect._tcp.local.", TimeSpan.FromSeconds(2), retries: 1, cancellationToken: ct);
                candidates.AddRange(hosts
                    .SelectMany(h => h.Services.Values, (h, s) => (ip: h.IPAddress, port: s.Port)));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Logs.Log("warn", $"[!] mDNS 查询失败: {ex.Message}"); }

            // 通道 B：adb 自带 mDNS，与配对阶段保持同样的双通道策略
            try
            {
                var mdnsLines = await AndroidTools.RunToolLines(adb, "mdns services", ct, TimeSpan.FromSeconds(5), logCmd: false);
                foreach (var raw in mdnsLines)
                {
                    var line = raw.Trim();
                    if (!line.Contains("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase)) continue;
                    var tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    var addrTok = tokens.LastOrDefault(t => t.Contains(':') && char.IsDigit(t[^1]));
                    if (addrTok is null) continue;
                    var idx = addrTok.LastIndexOf(':');
                    if (!int.TryParse(addrTok[(idx + 1)..], out var p)) continue;
                    var ip = addrTok[..idx];
                    if (ip is "0.0.0.0" or "::") continue; // adb 未解析出真实地址
                    Logs.Log("info", $"[adb-mdns] 发现连接服务: {addrTok}");
                    if (!candidates.Any(c => c.ip == ip && c.port == p)) candidates.Add((ip, p));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Logs.Log("warn", $"[!] adb mdns 查询失败: {ex.Message}"); }

            var target = candidates
                .OrderByDescending(x => x.ip == preferIp)
                .FirstOrDefault();
            if (target != default)
            {
                var ipPort = $"{target.ip}:{target.port}";
                var connectLines = await AndroidTools.RunToolLines(adb, $"connect {ipPort}", ct, TimeSpan.FromSeconds(10));
                foreach (var l in connectLines) Logs.Log("info", $"[connect] {l}");
                if (connectLines.Any(l => l.Contains("connected", StringComparison.OrdinalIgnoreCase)))
                {
                    SetStatus($"已连接 {ipPort}");
                    _queue.TryEnqueue(() =>
                    {
                        WirelessIpBox.Text = target.ip;
                        WirelessPortBox.Text = target.port.ToString();
                    });
                    return (true, ipPort);
                }
            }

            if (DateTime.UtcNow >= deadline2)
                return (false, "配对已成功，但自动连接失败——请在手机无线调试主页面查看 IP:端口 手动连接（配对记录已保存，以后手动连接不用再配对）");
            await Task.Delay(300, ct);
        }
    }

    private bool _pairCodeRunning;

    /// <summary>配对码配对：手机「无线调试 → 使用配对码配对设备」直接显示 IP:端口和 6 位码，
    /// 不依赖二维码与 mDNS 发现配对端，是扫码不可用时最稳的路径。</summary>
    private void OnPairCode(object sender, RoutedEventArgs e)
    {
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { Logs.Log("err", "[-] 未找到 adb.exe（配对需要）"); return; }

        var ipBox = new TextBox { PlaceholderText = "IP，如 192.168.31.185", MinWidth = 150 };
        var portBox = new TextBox { PlaceholderText = "配对端口", MinWidth = 80 };
        var codeBox = new TextBox { PlaceholderText = "配对码", MinWidth = 80 };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(ipBox);
        row.Children.Add(portBox);
        row.Children.Add(codeBox);
        var status = new TextBlock
        {
            Text = "手机上打开：开发者选项 → 无线调试 → 使用配对码配对设备，把页面显示的 IP、端口、配对码原样填入",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(row);
        panel.Children.Add(status);

        var dlg = new ContentDialog
        {
            Title = "配对码配对",
            Content = panel,
            PrimaryButtonText = "配对并连接",
            CloseButtonText = "关闭",
            XamlRoot = XamlRoot
        };
        dlg.PrimaryButtonClick += (s, args) =>
        {
            args.Cancel = true; // 校验与异步流程完成后手动关
            if (_pairCodeRunning) return;
            var ip = ipBox.Text?.Trim() ?? "";
            var port = portBox.Text?.Trim() ?? "";
            var code = codeBox.Text?.Trim() ?? "";
            if (!IsValidWirelessTarget(ip, port))
            {
                status.Text = "IP / 端口格式不对——请照手机「使用配对码配对设备」页面显示的内容填写";
                return;
            }
            if (port == "5555")
            {
                status.Text = "5555 是无线调试的连接端口，不是配对端口——请填「使用配对码配对设备」页面显示的端口";
                return;
            }
            if (!System.Text.RegularExpressions.Regex.IsMatch(code, @"^\d{6}$"))
            {
                status.Text = "配对码是 6 位数字";
                return;
            }
            _pairCodeRunning = true;
            status.Text = "正在配对…";
            _ = RunPairCodeFlowAsync(adb, ip, int.Parse(port), code, status, dlg);
        };
        _ = dlg.ShowAsync();
    }

    private async Task RunPairCodeFlowAsync(string adb, string ip, int port, string code, TextBlock status, ContentDialog dlg)
    {
        try
        {
            Logs.Log("info", $"[*] 配对码配对: {ip}:{port}");
            try { EncryptedLogger.Log("INFO", "WiFi-配对码配对", $"ip={ip}"); } catch { }
            var pairLines = await AndroidTools.RunToolLines(adb, $"pair {ip}:{port} {code}", default, TimeSpan.FromSeconds(15));
            foreach (var l in pairLines) Logs.Log("info", $"[pair] {l}");
            if (!pairLines.Any(l => l.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase)))
            {
                status.Text = "配对失败：请核对 IP、端口、配对码是否与手机页面一致（配对码刷新后要跟着改）";
                return;
            }
            Logs.Log("ok", "[+] 配对成功，正在连接…");
            var (ok, msg) = await DiscoverConnectAsync(adb, ip, status, default);
            if (ok)
            {
                Logs.Log("ok", $"[+] 配对码配对成功: {msg}");
                StatusText.Text = $"配对码配对成功：{msg}";
                try { EncryptedLogger.Log("INFO", "WiFi-配对码配对", "result=ok"); } catch { }
                _ = DetectDevicesAsync(false);
                try { dlg.Hide(); } catch { }
            }
            else
            {
                Logs.Log("warn", $"[!] {msg}");
                status.Text = msg;
            }
        }
        catch (Exception ex)
        {
            var msg = ErrorText.Describe(ex);
            Logs.Log("err", $"[-] 配对码配对失败: {msg}");
            status.Text = $"失败: {msg}";
        }
        finally
        {
            _pairCodeRunning = false;
        }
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
            // \tdevice=已连接；无冒号=排除 ip:port 手动无线；_adb-tls=mdns 自动发现的无线端点
            //（它也不带冒号，不过滤会被当成 USB 设备拿去「有线转无线」）
            var usbLines = devices.Where(l => l.Contains("\tdevice") && !l.Contains(":") && !l.Contains("_adb-tls")).ToList();
            if (usbLines.Count == 0)
            {
                Logs.Log("err", "[-] 未检测到 USB 连接的设备，请先用 USB 线连接手机");
                StatusText.Text = "未发现 USB 设备";
                return;
            }
            // 优先全局选择器选中的 USB 设备，避免多设备时拿错机器
            var sel = MainWindow.SelectedSerial;
            var usbDev = (!string.IsNullOrEmpty(sel) ? usbLines.FirstOrDefault(l => l.StartsWith(sel + "\t", StringComparison.Ordinal)) : null)
                         ?? usbLines[0];
            var serial = usbDev.Split('\t')[0];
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
