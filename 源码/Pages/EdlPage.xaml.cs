using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using RomExtractor.Services;
using RomExtractor.Services.Edl;

namespace RomExtractor.Pages;

public sealed partial class EdlPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private static void Flog(string step, string msg)
    {
        try { EncryptedLogger.Log("INFO", "EDL-" + step, msg); } catch { }
    }
    private readonly DispatcherQueue _queue;
    private readonly ObservableCollection<EdlDeviceInfo> _devices = new();
    private readonly ObservableCollection<EdlPartitionItem> _parts = new();
    private readonly List<EdlPartitionItem> _allParts = new();
    private readonly DispatcherQueueTimer _pollTimer;
    private static readonly SemaphoreSlim OperationGate = new(1, 1);
    private readonly Dictionary<string, (string MemoryName, int SectorSize)> _memoryParamsByPort =
        new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private string? _operationComPort;
    private bool _expectDisconnect;
    private bool _refreshingDevices;
    private string? _selectedComPort;
    private string? _gptComPort;
    private long _deviceSelectionVersion;
    private long _partitionVersion;

    public EdlPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        EdlDeviceBox.ItemsSource = _devices;
        PartList.ItemsSource = _parts;
        EdlDeviceBox.SelectionChanged += (_, _) =>
        {
            if (!_refreshingDevices) OnSelectedDeviceChanged();
        };
        RefreshMemoryParams(null);

        // 自动检测 9008 串口（进页面即找 + 每 2 秒刷新，无需手动点）
        _pollTimer = _queue.CreateTimer();
        _pollTimer.Interval = TimeSpan.FromSeconds(2);
        _pollTimer.Tick += (_, _) => RefreshEdlDevices(false);

        // 引导路径持久化：重启后无需重选（Box 只读，TextChanged 只由选文件/固件目录自动发现触发）
        try
        {
            var savedProg = AppSettings.GetString("EdlProgrammerPath");
            if (!string.IsNullOrEmpty(savedProg) && File.Exists(savedProg)) ProgrammerBox.Text = savedProg;
        }
        catch { }
        ProgrammerBox.TextChanged += (_, _) =>
        {
            try { AppSettings.Set("EdlProgrammerPath", ProgrammerBox.Text); } catch { }
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        // 9008 插拔经由 DeviceMonitor 的 CM/WMI 插拔事件即时刷新（2 秒定时器仅作兜底）
        DeviceMonitor.DevicesChanged += OnMonitorDevicesChanged;
        _pollTimer.Start();
        RefreshEdlDevices(false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        DeviceMonitor.DevicesChanged -= OnMonitorDevicesChanged;
        _pollTimer.Stop(); // 离开页面停止 WMI 轮询，别让 2 秒一次的查询常驻
    }

    private void OnMonitorDevicesChanged()
    {
        // DevicesChanged 可能从后台线程触发：RefreshEdlDevices 是 async void，
        // await 续延依赖启动时的 UI 上下文，必须先回到 UI 线程再跑
        if (_queue.HasThreadAccess) RefreshEdlDevices(false);
        else _queue.TryEnqueue(() => { try { RefreshEdlDevices(false); } catch { } });
    }

    /// <summary>当前 COM 已探测的字库类型与扇区大小；未探测时使用 UFS 默认值。</summary>
    private string _memoryName = "ufs";
    private int _sectorSize = 4096;
    private string? _lastReadOutDir;

    private EdlDeviceInfo? SelectedDevice() => EdlDeviceBox.SelectedItem as EdlDeviceInfo;

    private void OnSelectedDeviceChanged()
    {
        var comPort = SelectedDevice()?.ComPort;
        if (!string.Equals(_selectedComPort, comPort, StringComparison.OrdinalIgnoreCase))
        {
            _selectedComPort = comPort;
            _deviceSelectionVersion++;
            if (_gptComPort is not null && !string.Equals(_gptComPort, comPort, StringComparison.OrdinalIgnoreCase))
                ClearDeviceGpt();
        }
        if (!_busy) RefreshMemoryParams(comPort);
    }

    private void ClearDeviceGpt()
    {
        if (_gptComPort is null) return;
        var previousPort = _gptComPort;
        PopulateParts(_allParts.Where(p => !string.Equals(p.Source, "gpt", StringComparison.OrdinalIgnoreCase)).ToList());
        FlashStatusText.Text = $"{previousPort} 的分区表已失效，请重新读取当前设备的分区表";
        Logs.Log("warn", $"[!] 已清除 {previousPort} 的 GPT 分区表，避免在其他设备上使用旧偏移");
    }

    private bool ValidateActionTarget(string comPort, long deviceVersion, long? partitionVersion = null)
    {
        if (_deviceSelectionVersion != deviceVersion ||
            !string.Equals(SelectedDevice()?.ComPort, comPort, StringComparison.OrdinalIgnoreCase))
        {
            FlashStatusText.Text = "所选设备已变更，请重新确认操作";
            return false;
        }
        if (partitionVersion.HasValue &&
            (_partitionVersion != partitionVersion.Value ||
             (_allParts.Any(p => string.Equals(p.Source, "gpt", StringComparison.OrdinalIgnoreCase)) &&
              !string.Equals(_gptComPort, comPort, StringComparison.OrdinalIgnoreCase))))
        {
            FlashStatusText.Text = "分区表已变更或失效，请重新选择分区并确认操作";
            return false;
        }
        return true;
    }

    private bool Validate(out EdlDeviceInfo device)
    {
        device = SelectedDevice()!;
        if (_busy) { FlashStatusText.Text = "当前 9008 操作尚未结束，请等待或取消"; return false; }
        if (device is null) { FlashStatusText.Text = "请先检测并选择 9008 设备"; return false; }
        if (device.NeedsDriver)
        { FlashStatusText.Text = "该 9008 设备未安装驱动，请先点「安装驱动」"; return false; }
        // 引导文件不强制：LoadProgrammer 会先探测当前协议状态，
        // 已在 firehose 模式时直接操作，只有确认 Sahara 模式才下发引导。
        return true;
    }

    /// <summary>启动内置的 9008 驱动安装包（OPLUS 套装含高通 QDLoader；装完轮询会自动检出 COM 口）。</summary>
    private void OnInstallDriver(object sender, RoutedEventArgs e)
    {
        if (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64)
        {
            FlashStatusText.Text = "ARM64 电脑请先安装设备厂商提供的 ARM64 9008 驱动，当前内置驱动包不适用。";
            Logs.Log("warn", "[!] ARM64 系统无法使用 x86/x64 内核驱动；请安装签名的 ARM64 Qualcomm 9008 串口驱动后重新检测。");
            return;
        }
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "tools", "drivers", "OPLUS_Driver_4.0.1.6.exe");
            if (!File.Exists(path))
            {
                FlashStatusText.Text = "找不到驱动安装包（tools\\drivers\\OPLUS_Driver_4.0.1.6.exe）";
                return;
            }
            // 装驱动要管理员权限，弹 UAC；安装器是图形界面，用户点完即生效
            var psi = new System.Diagnostics.ProcessStartInfo(path)
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            System.Diagnostics.Process.Start(psi);
            Logs.Log("info", "[*] 已启动 9008 驱动安装程序（OPLUS 套装，含高通 QDLoader 9008 串口驱动）");
            Logs.Log("info", "[*] 安装完成后无需重启，这里几秒内会自动检测到 COM 口");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            FlashStatusText.Text = "驱动安装需要管理员权限（UAC 被取消）";
        }
        catch (Exception ex)
        {
            FlashStatusText.Text = $"启动驱动安装失败：{ErrorText.Describe(ex)}";
        }
    }

    // ==================== 检测 / 选择 ====================

    private void OnDetectEdl(object sender, RoutedEventArgs e) => RefreshEdlDevices(true);

    /// <summary>检测/刷新 9008 串口设备（自动轮询 + 手动按钮共用；无变化则不刷新 UI）。</summary>
    private bool _edlPolling;
    private bool _busy;

    private async void RefreshEdlDevices(bool log)
    {
        if (_edlPolling) return;
        _edlPolling = true;
        try
        {
            // WMI 枚举串口可能很慢甚至阻塞，放后台线程，避免卡死 UI（进页面/每 2 秒轮询都会调）
            var devices = await Task.Run(EdlComTools.ListEdlDevices);
            var ports = devices.Select(d => d.ComPort ?? "(缺驱动)").ToList();
            var current = _devices.Select(d => d.ComPort ?? "(缺驱动)").ToList();
            if (ports.SequenceEqual(current)) return; // 无变化

            if (log) Flog("检测", $"设备={devices.Count} [{string.Join(",", ports)}]");

            var keepPort = (EdlDeviceBox.SelectedItem as EdlDeviceInfo)?.ComPort;
            foreach (var oldPort in _devices.Select(d => d.ComPort).OfType<string>())
            {
                if (devices.Any(d => string.Equals(d.ComPort, oldPort, StringComparison.OrdinalIgnoreCase))) continue;
                _memoryParamsByPort.Remove(oldPort);
                if (!_expectDisconnect && string.Equals(_operationComPort, oldPort, StringComparison.OrdinalIgnoreCase))
                    _cts?.Cancel();
                if (string.Equals(_gptComPort, oldPort, StringComparison.OrdinalIgnoreCase))
                    ClearDeviceGpt();
            }
            _refreshingDevices = true;
            _devices.Clear();
            foreach (var d in devices) _devices.Add(d);

            // 缺驱动的 9008 设备在场 → 显示一键装驱动
            InstallDriverBtn.Visibility = _devices.Any(d => d.NeedsDriver)
                ? Visibility.Visible : Visibility.Collapsed;

            if (_devices.Count > 0)
            {
                var idx = keepPort is not null
                    ? _devices.ToList().FindIndex(d => string.Equals(d.ComPort, keepPort, StringComparison.OrdinalIgnoreCase))
                    : -1;
                EdlDeviceBox.SelectedIndex = idx >= 0 ? idx : 0;
                // 操作进行中不覆盖状态文本（那是当前操作的进度/结果）
                if (!_busy) EdlStatusText.Text = $"{_devices[EdlDeviceBox.SelectedIndex].Display}";
                if (log) Logs.Log("ok", $"[+] 检测到 9008 设备 {_devices.Count} 台");
            }
            else
            {
                if (!_busy) EdlStatusText.Text = "未检测到 9008 串口设备（等待设备进入 EDL…）";
                if (log) Logs.Log("warn", "[!] 未检测到 9008 串口设备");
            }
        }
        catch (Exception ex)
        {
            // Keep the last successful device list when enumeration fails.
            if (log) Logs.Log("err", $"[-] 检测 9008 失败: {ex.Message}");
        }
        finally
        {
            _refreshingDevices = false;
            _edlPolling = false;
            OnSelectedDeviceChanged();
        }
    }

    private async void OnPickFwDir(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var window = App.MainWindowInstance;
        if (window is null) return;
        var folder = await PickerHelper.NewFolderPicker(window, "选择固件目录").PickSingleFolderAsync();
        if (folder is null || _busy) return;
        FwDirBox.Text = folder.Path;

        var prog = EdlFlasher.FindProgrammer(folder.Path);
        ProgrammerBox.Text = prog ?? "";
        if (prog is null) Logs.Log("warn", "[!] 未找到 firehose 引导程序（prog_firehose_*.elf）");

        var rps = EdlFlasher.FindRawPrograms(folder.Path);
        if (rps.Count > 0) LoadXml(rps);
        else
        {
            RawXmlBox.Text = "";
            PopulateParts(Array.Empty<EdlPartitionItem>());
            FlashStatusText.Text = "未找到 rawprogram*.xml";
            Logs.Log("warn", "[!] 未找到 rawprogram*.xml");
        }

        Logs.Log("info", $"[*] 固件目录: {folder.Path}");
    }

    private async void OnPickXml(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var window = App.MainWindowInstance;
        if (window is null) return;
        var files = await PickerHelper
            .NewFilePicker(window, "选择分区表 XML（可多选，如 rawprogram0~4.xml）", new[] { ".xml" })
            .PickMultipleFilesAsync();
        if (files is null || files.Count == 0 || _busy) return;
        LoadXml(files.Select(f => f.Path).ToList());
    }

    /// <summary>解析一个或多个 rawprogram XML 并填充分区预览（厂商精确扇区，无需读设备）。</summary>
    private void LoadXml(IReadOnlyList<string> xmlPaths)
    {
        try
        {
            var items = EdlFlasher.LoadFromRawPrograms(xmlPaths);
            RawXmlBox.Text = xmlPaths.Count == 1
                ? xmlPaths[0]
                : string.Join(" ; ", xmlPaths.Select(p => Path.GetFileName(p)));

            PopulateParts(items);
            var matched = items.Count(i => i.HasFile);
            if (string.IsNullOrEmpty(FwDirBox.Text))
                FwDirBox.Text = Path.GetDirectoryName(xmlPaths[0]) ?? "";

            FlashStatusText.Text = $"已加载 {xmlPaths.Count} 个 XML、{items.Count} 个分区，匹配到 {matched} 个镜像";
            Logs.Log("ok", $"[+] 已加载 {xmlPaths.Count} 个分区表：共 {items.Count} 项，{matched} 个镜像");
            var slices = items.Count(i => i.FileSectorOffset != 0);
            if (slices > 0)
            {
                FlashStatusText.Text += $"；{slices} 项使用镜像内偏移，暂不能刷入";
                Logs.Log("warn", $"[!] {slices} 项使用 file_sector_offset，当前版本无法刷写这些条目，已取消默认勾选。");
            }
        }
        catch (Exception ex)
        {
            RawXmlBox.Text = "";
            PopulateParts(Array.Empty<EdlPartitionItem>());
            FlashStatusText.Text = $"解析 XML 失败: {ex.Message}";
            Logs.Log("err", $"[-] 解析 XML 失败: {ex.Message}");
        }
    }

    /// <summary>单独为某个分区选择/更换镜像文件路径。</summary>
    private async void OnPickPartFile(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if ((sender as FrameworkElement)?.DataContext is not EdlPartitionItem item) return;
        var deviceVersion = _deviceSelectionVersion;
        var partitionVersion = _partitionVersion;
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper
            .NewFilePicker(window, $"为「{item.Name}」选择镜像文件", new[] { ".img", ".bin", ".mbn", ".elf" })
            .PickSingleFileAsync();
        if (file is null || _busy) return;
        if (_deviceSelectionVersion != deviceVersion || _partitionVersion != partitionVersion || !_allParts.Contains(item))
        {
            FlashStatusText.Text = "设备或分区表已变更，请重新选择镜像";
            return;
        }
        item.FilePath = file.Path;
        if (!item.IsSelected) item.IsSelected = true;
        UpdatePreviewSummary();
        Logs.Log("info", $"[*] {item.Name} → {file.Path}");
    }

    /// <summary>填充分区预览表，并订阅勾选变化以更新统计。</summary>
    private void PopulateParts(IEnumerable<EdlPartitionItem> items, string? gptComPort = null)
    {
        foreach (var p in _allParts) p.PropertyChanged -= OnPartChanged;
        _allParts.Clear();
        foreach (var it in items)
        {
            if (it.IsHeader) continue;
            // 注入 UI 队列：刷写循环在后台线程回写 FilePath/IsSelected，x:Bind 不跨线程调度
            it.UiQueue = _queue;
            it.PropertyChanged += OnPartChanged;
            _allParts.Add(it);
        }
        _gptComPort = _allParts.Any(p => string.Equals(p.Source, "gpt", StringComparison.OrdinalIgnoreCase))
            ? gptComPort : null;
        _partitionVersion++;
        ApplyFilter();
    }

    /// <summary>按搜索框内容过滤分区（重建显示集合，含 LUN 标题）。</summary>
    private void ApplyFilter()
    {
        var q = (SearchBox.Text ?? "").Trim();
        _parts.Clear();
        int? lastLun = null;
        foreach (var it in _allParts)
        {
            if (q.Length > 0 && it.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (lastLun != it.PhysicalPartition)
            {
                lastLun = it.PhysicalPartition;
                _parts.Add(new EdlPartitionItem
                {
                    IsHeader = true,
                    HeaderText = $"LUN {it.PhysicalPartition}",
                    PhysicalPartition = it.PhysicalPartition,
                });
            }
            _parts.Add(it);
        }
        UpdatePreviewSummary();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnPartChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EdlPartitionItem.IsSelected)) UpdatePreviewSummary();
    }

    private void UpdatePreviewSummary()
    {
        if (_allParts.Count == 0) { PreviewText.Text = "未加载分区表"; return; }
        var sel = _allParts.Where(p => p.IsSelected).ToList();
        var withFile = sel.Count(p => p.HasFile);
        var totalBytes = sel.Where(p => p.HasFile).Sum(p => p.NumSectors * (long)p.FlashSectorSize);
        PreviewText.Text = $"已选 {withFile}/{_allParts.Count} 个 · 共 {EdlPartitionItem.Fmt(totalBytes)}";
    }

    private async void OnPickProgrammer(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper
            .NewFilePicker(window, "选择 firehose 引导程序", new[] { ".elf", ".mbn", ".melf", ".bin" })
            .PickSingleFileAsync();
        if (file is not null && !_busy) ProgrammerBox.Text = file.Path;
    }

    // ==================== 读取字库类型 ====================

    private async void OnReadStorage(object sender, RoutedEventArgs e)
    {
        if (!Validate(out var device)) return;
        Flog("读字库", $"设备={device.Display} IsSerial={device.IsSerial} 引导={ProgrammerBox.Text}");

        string type = "";
        string detail = "";
        await RunOperation(device.ComPort!, async ct =>
        {
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text; // UI 线程取值，避免后台线程访问控件
            RefreshMemoryParams(com);
            var memoryName = _memoryName;
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            var info = await Task.Run(() =>
            {
                var si = EdlComTools.ReadStorageInfo(com, memoryName, programmer, log, ct);
                if (si is null)
                    throw new Exception(File.Exists(programmer)
                        ? "读取字库信息失败"
                        : "未读到字库信息：设备可能不在 firehose 模式——请选择引导文件后重试");
                return si;
            }, ct);

            ct.ThrowIfCancellationRequested();
            type = info.Type;
            RememberMemoryParams(com, info.Type, info.SectorSize);
            Logs.Log("info", $"[*] {com} 字库 {info.Type}，容量 {info.TotalBytes} 字节，逻辑扇区 {_sectorSize} 字节");
            MemText.Text = $"字库: {info.Type}";
            CapText.Text = info.TotalBytes > 0 ? $"容量: {EdlPartitionItem.Fmt(info.TotalBytes)}" : "容量: -";
            EdlStatusText.Text = $"{device.Display} · 字库 {info.Type}";
            FlashStatusText.Text = $"字库: {info.Display}";
            detail = $"类型: {info.Type}\n厂商: {(string.IsNullOrEmpty(info.Vendor) ? "未知" : info.Vendor)}\n" +
                     $"型号: {(string.IsNullOrEmpty(info.Model) ? "未知" : info.Model)}\n" +
                     $"容量: {(info.TotalBytes > 0 ? $"{info.TotalBytes / 1073741824.0:0.##} GB" : "未知")}\n" +
                     $"逻辑扇区: {_sectorSize} 字节\n" +
                     $"序列号: {(string.IsNullOrEmpty(info.Serial) ? "未知" : info.Serial)}\n" +
                     $"物理分区(LUN): {info.PhysicalPartitions}";
        });

        if (detail.Length > 0)
            await ShowInfoDialogAsync($"字库信息 · {type}", detail);
    }

    /// <summary>恢复所选 COM 的探测结果；不同设备之间不复用字库参数。</summary>
    private void RefreshMemoryParams(string? comPort)
    {
        var parameters = comPort is not null && _memoryParamsByPort.TryGetValue(comPort, out var saved)
            ? saved : (MemoryName: "ufs", SectorSize: 4096);
        _memoryName = parameters.MemoryName;
        _sectorSize = parameters.SectorSize;
        UpdateMemoryParamsDisplay();
    }

    private void RememberMemoryParams(string comPort, string memType, int sectorSize = 0)
    {
        var t = (memType ?? "").Trim().ToLowerInvariant();
        var previous = _memoryParamsByPort.TryGetValue(comPort, out var saved)
            ? saved : (MemoryName: "ufs", SectorSize: 4096);
        var memoryName = t.Contains("ufs") ? "ufs"
            : t.Contains("mmc") ? "emmc" : previous.MemoryName;
        var detectedSectorSize = sectorSize > 0 ? sectorSize
            : memoryName == previous.MemoryName ? previous.SectorSize
            : memoryName == "emmc" ? 512 : 4096;
        _memoryParamsByPort[comPort] = (memoryName, detectedSectorSize);
        _memoryName = memoryName;
        _sectorSize = detectedSectorSize;
        UpdateMemoryParamsDisplay();
    }

    private void UpdateMemoryParamsDisplay()
    {
        if (SectorSizeBox.Items.Count == 0 || SectorSizeBox.Items[0] is not ComboBoxItem item) return;
        item.Content = $"{(_memoryName == "emmc" ? "eMMC" : "UFS")} · {_sectorSize} 字节";
        item.Tag = _sectorSize;
        SectorSizeBox.SelectedIndex = 0;
    }

    private void RememberGptSectorSize(string comPort, IReadOnlyList<EdlPartitionItem> parts)
    {
        var sectorSizes = parts.Select(p => p.FlashSectorSize).Where(s => s > 0).Distinct().ToList();
        if (sectorSizes.Count == 1) RememberMemoryParams(comPort, _memoryName, sectorSizes[0]);
        foreach (var lun in parts.GroupBy(p => p.PhysicalPartition))
        {
            var sizes = string.Join(" / ", lun.Select(p => p.FlashSectorSize).Distinct());
            var bytes = lun.Sum(p => p.NumSectors * (long)p.FlashSectorSize);
            Logs.Log("info", $"[*] {comPort} LUN {lun.Key}: {lun.Count()} 个分区，共 {bytes} 字节，逻辑扇区 {sizes} 字节");
        }
    }

    private async Task ShowInfoDialogAsync(string title, string detail)
    {
        try
        {
            var dlg = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = 14 },
                CloseButtonText = "好",
                XamlRoot = XamlRoot
            };
            await dlg.ShowAsync();
        }
        catch { }
    }

    // ==================== 读取信息（字库信息 + 分区表）====================

    private async void OnReadInfo(object sender, RoutedEventArgs e)
    {
        if (!Validate(out var device)) return;
        await RunOperation(device.ComPort!, async ct =>
        {
            FlashStatusText.Text = "读取设备信息…";
            Logs.Clear();
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text; // UI 线程取值
            var imageDir = Directory.Exists(FwDirBox.Text) ? FwDirBox.Text : Path.GetDirectoryName(programmer) ?? "";
            RefreshMemoryParams(com);
            var memoryName = _memoryName;
            var info = await Task.Run(() =>
                EdlComTools.ReadStorageInfo(com, memoryName, programmer, log, ct), ct);
            ct.ThrowIfCancellationRequested();

            if (info is not null)
            {
                RememberMemoryParams(com, info.Type, info.SectorSize);
                Logs.Log("info", $"[*] {com} 字库 {info.Type}，容量 {info.TotalBytes} 字节，逻辑扇区 {_sectorSize} 字节");
                MemText.Text = $"字库: {info.Type}";
                CapText.Text = info.TotalBytes > 0 ? $"容量: {EdlPartitionItem.Fmt(info.TotalBytes)}" : "容量: -";
            }
            memoryName = _memoryName;
            var sectorSize = _sectorSize;
            var lunCount = info is { PhysicalPartitions: > 0 } ? info.PhysicalPartitions : 8;
            var parts = await Task.Run(() =>
                EdlComTools.ReadGpt(com, memoryName, sectorSize, log, ct, lunCount), ct);
            ct.ThrowIfCancellationRequested();
            RememberGptSectorSize(com, parts);
            // FindImage 是「全目录递归扫描 × 分区数」，大固件目录能扫几十秒，必须放后台
            await Task.Run(() =>
            {
                foreach (var it in parts)
                {
                    ct.ThrowIfCancellationRequested();
                    it.FilePath = FindImage(imageDir, it.Name);
                    it.IsSelected = it.HasFile;
                }
            }, ct);
            ct.ThrowIfCancellationRequested();
            PopulateParts(parts, com);

            EdlStatusText.Text = $"{device.Display} · 已读取";
            FlashStatusText.Text = parts.Count == 0
                ? (File.Exists(programmer)
                    ? "未读到分区"
                    : "未读到分区：设备可能不在 firehose 模式——请选择引导文件后重试")
                : $"读取完成：{parts.Count} 个分区，匹配到 {_parts.Count(p => p.HasFile)} 个镜像";
            Logs.Log("ok", $"[+] 读取完成：{parts.Count} 个分区");
            try { EncryptedLogger.Log(parts.Count > 0 ? "INFO" : "ERROR", "EDL-读取信息结果", $"parts={parts.Count}, matched={_parts.Count(p => p.HasFile)}, mem={(info is null ? "-" : info.Type)}"); } catch { }
        });
    }

    /// <summary>在固件目录里按分区名找镜像文件（.img / .bin，忽略大小写）。</summary>
    private static string? FindImage(string dir, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !Directory.Exists(dir)) return null;
        foreach (var ext in new[] { ".img", ".bin" })
        {
            var hit = Directory.GetFiles(dir, name + ext, SearchOption.AllDirectories).FirstOrDefault();
            if (hit is not null) return hit;
        }
        return null;
    }

    // ==================== 操作栏 ====================

    private async void OnReadBack(object sender, RoutedEventArgs e)
    {
        if (!Validate(out var device)) return;
        var deviceVersion = _deviceSelectionVersion;
        var partitionVersion = _partitionVersion;
        var picked = _allParts.Where(p => p.IsSelected).ToList();
        if (picked.Count == 0) { FlashStatusText.Text = "没有勾选分区"; return; }
        if (!RequireAbsoluteSectors(picked)) return;
        if (!ValidateActionTarget(device.ComPort!, deviceVersion, partitionVersion)) return;

        var window = App.MainWindowInstance;
        if (window is null) return;
        var folder = await PickerHelper.NewFolderPicker(window, "选择回读保存目录").PickSingleFolderAsync();
        if (folder is null) return;
        if (!ValidateActionTarget(device.ComPort!, deviceVersion, partitionVersion)) return;
        var outDir = folder.Path;

        var xmlCheck = new CheckBox
        {
            Content = "同时生成 rawprogram XML（可再次刷入）",
            IsChecked = true
        };
        var options = new StackPanel { Spacing = 8, MaxWidth = 420 };
        options.Children.Add(new TextBlock
        {
            Text = $"将回读 {picked.Count} 个分区到：\n{outDir}",
            TextWrapping = TextWrapping.Wrap
        });
        options.Children.Add(xmlCheck);
        var optionsDialog = new ContentDialog
        {
            Title = "确认回读",
            Content = options,
            PrimaryButtonText = "开始回读",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await optionsDialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (!ValidateActionTarget(device.ComPort!, deviceVersion, partitionVersion)) return;
        var generateXml = xmlCheck.IsChecked == true;

        Flog("回读选中", $"count={picked.Count}, dir={outDir}, xml={generateXml}");
        FlashOpenBtn.Visibility = Visibility.Collapsed;
        _lastReadOutDir = null;
        await RunOperation(device.ComPort!, async ct =>
        {
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text;
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            // live：分区计数 + 当前分区真百分比（回读=输出文件长大的实测值）合成总进度
            var progress = new Action<int, int, string>((done, total, name) => _queue.TryEnqueue(() =>
            {
                FlashProgress.Value = total > 0 ? done * 100.0 / total : 0;
                FlashStatusText.Text = $"回读 ({done}/{total}) {name}";
            }));
            var live = new Action<int, int, string, double>((done, total, status, pct) => _queue.TryEnqueue(() =>
            {
                if (total > 0) FlashProgress.Value = Math.Min(99.9, (done + Math.Clamp(pct, 0, 99.9) / 100.0) * 100.0 / total);
                FlashStatusText.Text = $"回读 {status}";
            }));
            RefreshMemoryParams(com);
            var memoryName = _memoryName;
            await Task.Run(async () =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct, memoryName);
                await EdlComTools.ReadSelected(com, picked, outDir, progress, log, memoryName, ct, live, generateXml);
            }, ct);
            FlashProgress.Value = 100;
            FlashStatusText.Text = generateXml
                ? $"回读完成（含 rawprogram XML）→ {outDir}"
                : $"回读完成 → {outDir}";
            _lastReadOutDir = outDir;
            FlashOpenBtn.Visibility = Visibility.Visible;
            try { EncryptedLogger.Log("INFO", "EDL-回读结果", $"ok=true, dir={outDir}, xml={generateXml}"); } catch { }
        });
    }

    private void OnFlashOpenOut(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastReadOutDir)) Shell.OpenDirectory(_lastReadOutDir);
    }

    private void OnPartRowTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        // 点在 CheckBox / Button 上时不处理（交给控件自己），否则会与复选框双向绑定叠加导致“要点两次”
        if (e.OriginalSource is DependencyObject src)
        {
            for (var cur = src; cur is not null; cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(cur))
            {
                if (cur is CheckBox or Button) return;
                if (ReferenceEquals(cur, sender)) break;
            }
        }
        if ((sender as FrameworkElement)?.DataContext is EdlPartitionItem item && !item.IsHeader)
            item.IsSelected = !item.IsSelected;
    }

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        if (_allParts.Count == 0) return;
        var allOn = _allParts.All(p => p.IsSelected);
        foreach (var p in _allParts) p.IsSelected = !allOn;
    }

    private async void OnFlashSelected(object sender, RoutedEventArgs e)
    {
        if (!Validate(out var device)) return;
        var deviceVersion = _deviceSelectionVersion;
        var partitionVersion = _partitionVersion;
        var picked = _allParts.Where(p => p.IsSelected && p.HasFile).ToList();
        if (picked.Count == 0) { FlashStatusText.Text = "没有勾选可刷的分区（需有匹配镜像）"; return; }
        if (picked.FirstOrDefault(p => p.FileSectorOffset != 0) is { } slice)
        {
            FlashStatusText.Text = $"「{slice.Name}」使用镜像内偏移，暂不能刷入。请取消该项勾选。";
            return;
        }
        if (!ValidateActionTarget(device.ComPort!, deviceVersion, partitionVersion)) return;

        var dlg = new ContentDialog
        {
            Title = "确认刷入",
            Content = $"将向 {device.Display} 刷入 {picked.Count} 个分区：\n" +
                      string.Join("\n", picked.Take(12).Select(p => $"· {p.Name} ← {p.FileName}")) +
                      (picked.Count > 12 ? $"\n… 等共 {picked.Count} 个" : "") +
                      "\n\n刷机途中切勿断开 USB 或断电！",
            PrimaryButtonText = "开始刷入",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        if (!ValidateActionTarget(device.ComPort!, deviceVersion, partitionVersion)) return;

        Flog("刷入选中", $"分区数={picked.Count}, com={device.ComPort}, parts={string.Join(",", picked.Take(8).Select(p => p.Name))}");
        await RunOperation(device.ComPort!, async ct =>
        {
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text;
            var imageDir = Directory.Exists(FwDirBox.Text) ? FwDirBox.Text : Path.GetDirectoryName(programmer) ?? "";
            RefreshMemoryParams(com);
            var memoryName = _memoryName;
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            var progress = new Action<int, int, string>((done, total, name) => _queue.TryEnqueue(() =>
            {
                FlashProgress.Value = total > 0 ? done * 100.0 / total : 0;
                FlashStatusText.Text = $"刷入 ({done}/{total}) {name}";
            }));
            // live：当前分区百分比、当前已处理字节、当前分区总字节、瞬时速度，并合成总进度
            var live = new Action<int, int, string, double, long, long, double>((done, total, name, pct, bytes, partTotal, speed) => _queue.TryEnqueue(() =>
            {
                if (total > 0 && pct >= 0)
                    FlashProgress.Value = Math.Min(99.9, (done + Math.Clamp(pct, 0, 99.9) / 100.0) * 100.0 / total);
                else if (total > 0)
                    FlashProgress.Value = done * 100.0 / total;
                var detail = bytes >= 0 && partTotal > 0
                    ? $" · {EdlPartitionItem.Fmt(bytes)}/{EdlPartitionItem.Fmt(partTotal)}"
                    : " · 当前分区等待工具进度";
                var rate = speed >= 0
                    ? speed >= 1024 * 1024 ? $" · {speed / 1024 / 1024:0.0} MB/s" : $" · {speed / 1024:0} KB/s"
                    : " · 速度等待工具进度";
                FlashStatusText.Text = pct >= 0
                    ? $"刷入 {name} {pct:0.#}%{detail}{rate}（{done + 1}/{total}）"
                    : $"刷入 {name}{detail}{rate}（{done + 1}/{total}）";
            }));
            var flashed = await Task.Run(async () =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct, memoryName);
                return await EdlComTools.FlashSelected(
                    com, picked, imageDir, progress, log, ct, live, memoryName).ConfigureAwait(false);
            }, ct);
            FlashProgress.Value = 100.0 * flashed / picked.Count;
            FlashStatusText.Text = flashed == picked.Count
                ? "刷入完成，刷写进程已退出"
                : $"已确认刷入 {flashed}/{picked.Count} 个分区（见日志）";
            try
            {
                EncryptedLogger.Log(flashed == picked.Count ? "INFO" : "ERROR", "EDL-刷入结果",
                $"ok={flashed == picked.Count}, flashed={flashed}, picked={picked.Count}");
            }
            catch { }
        });
    }

    /// <summary>擦了会变砖/掉功能的关键分区（大小写不敏感子串匹配）。</summary>
    private static readonly string[] SensitivePartNames =
    {
        "xbl", "abl", "aboot", "sbl", "rpm", "tz", "hyp", "cmnlib", "keymaster", "keystore",
        "modem", "modemst", "fsg", "fsc", "efs", "persist", "misc", "frp", "devinfo",
        "apdp", "msadp", "storsec", "switch", "ssd", "secdata", "secinfo", "logfs",
        "logdump", "minidump", "splash", "metadata", "vbmeta", "boot", "dtbo", "vendor_boot",
        "init_boot", "recovery", "multiimgoem", "qupfw", "uefisecapp", "imagefv", "shrm", "cpucp"
    };

    private static bool IsSensitivePart(string name) => SensitivePartNames.Any(
        s => name.Contains(s, StringComparison.OrdinalIgnoreCase));

    private bool RequireAbsoluteSectors(IEnumerable<EdlPartitionItem> items)
    {
        if (items.FirstOrDefault(i => i.StartSector < 0) is not { } relative) return true;
        FlashStatusText.Text = $"「{relative.Name}」使用磁盘末尾相对地址，请先读取设备分区表定位该分区。";
        return false;
    }

    private async void OnEraseSelected(object sender, RoutedEventArgs e)
    {
        if (!Validate(out var device)) return;
        var deviceVersion = _deviceSelectionVersion;
        var partitionVersion = _partitionVersion;
        var picked = _allParts.Where(p => p.IsSelected).ToList();
        if (picked.Count == 0) { FlashStatusText.Text = "没有勾选分区"; return; }
        if (!RequireAbsoluteSectors(picked)) return;
        if (!ValidateActionTarget(device.ComPort!, deviceVersion, partitionVersion)) return;

        // 勾了关键分区（xbl/modem/misc/frp…）→ 必须手动输入「擦除」才能继续；普通分区走普通确认
        var sensitive = picked.Where(p => IsSensitivePart(p.Name)).Select(p => p.Name).ToList();
        var stack = new StackPanel { Spacing = 10, MaxWidth = 420 };
        stack.Children.Add(new TextBlock
        {
            Text = $"将擦除 {picked.Count} 个分区（数据不可恢复！）：\n" +
                   string.Join("、", picked.Take(12).Select(p => p.Name)) +
                   (picked.Count > 12 ? $" 等 {picked.Count} 个" : ""),
            TextWrapping = TextWrapping.Wrap
        });
        var needTypedConfirm = sensitive.Count > 0;
        if (needTypedConfirm)
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"⚠ 其中包含关键分区：{string.Join("、", sensitive.Take(8))}（擦错会变砖/掉功能）。\n" +
                       "要继续请在下框输入「擦除」两个字：",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed)
            });
            stack.Children.Add(new TextBox());
        }
        var dlg = new ContentDialog
        {
            Title = "确认擦除",
            Content = stack,
            PrimaryButtonText = "擦除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = !needTypedConfirm, // 有敏感分区时需先输入「擦除」
            XamlRoot = XamlRoot
        };
        if (needTypedConfirm)
        {
            var input = (TextBox)stack.Children[^1];
            input.TextChanged += (_, _) =>
                dlg.IsPrimaryButtonEnabled = input.Text.Trim() == "擦除";
        }
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        if (!ValidateActionTarget(device.ComPort!, deviceVersion, partitionVersion)) return;

        Flog("擦除选中", $"分区数={picked.Count}, sensitive={sensitive.Count}, com={device.ComPort}");
        await RunOperation(device.ComPort!, async ct =>
        {
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text;
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            var progress = new Action<int, int, string>((done, total, name) => _queue.TryEnqueue(() =>
            {
                FlashProgress.Value = total > 0 ? done * 100.0 / total : 0;
                FlashStatusText.Text = $"擦除 ({done}/{total}) {name}";
            }));
            RefreshMemoryParams(com);
            var memoryName = _memoryName;
            await Task.Run(() =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct, memoryName);
                EdlComTools.EraseSelected(com, picked, progress, log, memoryName, ct);
            }, ct);
            FlashProgress.Value = 100;
            FlashStatusText.Text = "擦除完成 ✓";
            try { EncryptedLogger.Log("INFO", "EDL-擦除结果", $"ok=true, count={picked.Count}"); } catch { }
        });
    }

    private void OnReboot(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var menu = new MenuFlyout();
        void Add(string text, string mode)
        {
            var it = new MenuFlyoutItem { Text = text };
            it.Click += async (_, _) => await DoReboot(mode);
            menu.Items.Add(it);
        }
        Add("重启到系统", "reset");
        Add("重启到 Recovery", "recovery");
        Add("重启到 Fastboot", "fastboot");
        Add("重启到 Fastbootd", "fastbootd");
        Add("重启到 EDL（9008）", "reset_to_edl");
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("关机", "off");
        menu.ShowAt(fe);
    }

    private async Task DoReboot(string mode)
    {
        if (!Validate(out var device)) return;
        var deviceVersion = _deviceSelectionVersion;
        Flog("重启", $"mode={mode}, com={device.ComPort}");
        // recovery/fastboot/fastbootd 需要先写 misc 的 BCB 命令再复位，写错 misc 会影响 OTA 与重启行为，加一道确认
        if (mode is "recovery" or "fastboot" or "fastbootd")
        {
            var dlg = new ContentDialog
            {
                Title = "确认重启",
                Content = $"将写入 misc 分区（BCB: {mode}）后复位设备。\n写 misc 前会先读取分区表，请确认设备与引导程序就绪。",
                PrimaryButtonText = "继续",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        }
        if (!ValidateActionTarget(device.ComPort!, deviceVersion)) return;

        await RunOperation(device.ComPort!, async ct =>
        {
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text;
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            RefreshMemoryParams(com);
            var memoryName = _memoryName;
            var sectorSize = _sectorSize;
            await Task.Run(() =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct, memoryName);
                EdlComTools.RebootTo(com, mode, memoryName, sectorSize, log, ct);
            }, ct);
            FlashStatusText.Text = $"设备已确认重启请求（{mode}）";
            try { EncryptedLogger.Log("INFO", "EDL-重启结果", $"mode={mode}, ok=true"); } catch { }
        }, expectDisconnect: true);
    }

    /// <summary>统一跑一个 EDL 操作：禁用按钮、接管取消、异常处理、清理临时目录。</summary>
    private async Task RunOperation(string comPort, Func<CancellationToken, Task> action, bool expectDisconnect = false)
    {
        if (_busy)
        {
            FlashStatusText.Text = "当前 9008 操作尚未结束，请等待或取消";
            return;
        }
        if (!string.Equals(SelectedDevice()?.ComPort, comPort, StringComparison.OrdinalIgnoreCase))
        {
            FlashStatusText.Text = "所选设备已变更，请重新确认操作";
            return;
        }
        if (!_devices.Any(d => !d.NeedsDriver && string.Equals(d.ComPort, comPort, StringComparison.OrdinalIgnoreCase)))
        {
            FlashStatusText.Text = $"{comPort} 已断开，请重新检测设备";
            return;
        }
        if (!await OperationGate.WaitAsync(0))
        {
            FlashStatusText.Text = "另一个 9008 操作尚未退出，请等待其完成";
            return;
        }

        var cts = new CancellationTokenSource();
        _cts = cts;
        _operationComPort = comPort;
        _expectDisconnect = expectDisconnect;
        try
        {
            SetBusy(true);
            RefreshMemoryParams(comPort);
            FlashProgress.Value = 0;
            Flog("操作参数", $"COM={comPort}, memory={_memoryName}, sectorBytes={_sectorSize}");
            await action(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            FlashStatusText.Text = "已取消";
            Logs.Log("warn", "[!] 操作已取消");
        }
        catch (Exception ex)
        {
            FlashStatusText.Text = $"失败: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 操作失败: {ex.Message}");
            Flog("操作异常", ex.ToString());
        }
        finally
        {
            // 先等待 action 的进程/串口清理结束，再清临时目录并释放全局操作锁。
            try { EdlComTools.CleanupWorkDirs(); }
            catch (Exception ex) { Flog("清理临时目录", ex.Message); }
            finally
            {
                _cts = null;
                _operationComPort = null;
                _expectDisconnect = false;
                cts.Dispose();
                try
                {
                    SetBusy(false);
                    RefreshMemoryParams(SelectedDevice()?.ComPort);
                }
                finally { OperationGate.Release(); }
            }
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        EdlDeviceBox.IsEnabled = !busy;
        PartList.IsEnabled = !busy;
        ReadInfoBtn.IsEnabled = !busy;
        ReadStorageBtn.IsEnabled = !busy;
        SelectAllBtn.IsEnabled = !busy;
        FlashBtn.IsEnabled = !busy;
        EraseBtn.IsEnabled = !busy;
        ReadBackBtn.IsEnabled = !busy;
        RebootBtn.IsEnabled = !busy;
        CancelBtn.IsEnabled = busy;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
    }
}
