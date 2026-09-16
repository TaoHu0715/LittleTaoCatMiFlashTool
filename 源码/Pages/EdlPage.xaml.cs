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
    private CancellationTokenSource? _cts;

    public EdlPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        EdlDeviceBox.ItemsSource = _devices;
        PartList.ItemsSource = _parts;

        // 自动检测 9008 串口（进页面即找 + 每 2 秒刷新，无需手动点）
        _pollTimer = _queue.CreateTimer();
        _pollTimer.Interval = TimeSpan.FromSeconds(2);
        _pollTimer.Tick += (_, _) => RefreshEdlDevices(false);
        _pollTimer.Start();
        RefreshEdlDevices(false);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        RefreshEdlDevices(false);
    }

    private int SectorSize => (SectorSizeBox.SelectedItem as ComboBoxItem)?.Tag is string t && int.TryParse(t, out var v) ? v : 4096;

    private string MemoryType() =>
        (ProgrammerBox.Text ?? "").Contains("emmc", StringComparison.OrdinalIgnoreCase) ? "eMMC" : "UFS";

    private EdlDeviceInfo? SelectedDevice() => EdlDeviceBox.SelectedItem as EdlDeviceInfo;

    private bool Validate(out EdlDeviceInfo device)
    {
        device = SelectedDevice()!;
        if (device is null) { FlashStatusText.Text = "请先检测并选择 9008 设备"; return false; }
        if (string.IsNullOrWhiteSpace(ProgrammerBox.Text) || !File.Exists(ProgrammerBox.Text))
        { FlashStatusText.Text = "找不到 firehose 引导程序"; return false; }
        return true;
    }

    // ==================== 检测 / 选择 ====================

    private void OnDetectEdl(object sender, RoutedEventArgs e) => RefreshEdlDevices(true);

    /// <summary>检测/刷新 9008 串口设备（自动轮询 + 手动按钮共用；无变化则不刷新 UI）。</summary>
    private bool _edlPolling;

    private async void RefreshEdlDevices(bool log)
    {
        if (_edlPolling) return;
        _edlPolling = true;
        try
        {
            // WMI 枚举串口可能很慢甚至阻塞，放后台线程，避免卡死 UI（进页面/每 2 秒轮询都会调）
            var coms = await Task.Run(() => EdlComTools.ListEdlComPorts());
            var ports = coms.Select(c => c.Port).ToList();
            var current = _devices.Select(d => d.ComPort ?? "").ToList();
            if (ports.SequenceEqual(current)) return; // 无变化

            if (log) Flog("检测", $"串口={coms.Count} [{string.Join(",", ports)}]");

            var keepPort = (EdlDeviceBox.SelectedItem as EdlDeviceInfo)?.ComPort;
            _devices.Clear();
            foreach (var (port, _) in coms) _devices.Add(new EdlDeviceInfo { ComPort = port });

            if (_devices.Count > 0)
            {
                var idx = keepPort is not null ? _devices.ToList().FindIndex(d => d.ComPort == keepPort) : -1;
                EdlDeviceBox.SelectedIndex = idx >= 0 ? idx : 0;
                EdlStatusText.Text = $"{_devices[EdlDeviceBox.SelectedIndex].Display}";
                if (log) Logs.Log("ok", $"[+] 检测到 9008 串口设备 {_devices.Count} 台");
            }
            else
            {
                EdlStatusText.Text = "未检测到 9008 串口设备（等待设备进入 EDL…）";
                if (log) Logs.Log("warn", "[!] 未检测到 9008 串口设备");
            }
        }
        catch (Exception ex)
        {
            if (log) Logs.Log("err", $"[-] 检测 9008 失败: {ex.Message}");
        }
        finally { _edlPolling = false; }
    }

    private async void OnPickFwDir(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var folder = await PickerHelper.NewFolderPicker(window, "选择固件目录").PickSingleFolderAsync();
        if (folder is null) return;
        FwDirBox.Text = folder.Path;

        var prog = EdlFlasher.FindProgrammer(folder.Path);
        if (prog is not null) ProgrammerBox.Text = prog;
        else Logs.Log("warn", "[!] 未找到 firehose 引导程序（prog_firehose_*.elf）");

        var rps = EdlFlasher.FindRawPrograms(folder.Path);
        if (rps.Count > 0) LoadXml(rps);
        else Logs.Log("warn", "[!] 未找到 rawprogram*.xml");

        Logs.Log("info", $"[*] 固件目录: {folder.Path}");
    }

    private async void OnPickXml(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var files = await PickerHelper
            .NewFilePicker(window, "选择分区表 XML（可多选，如 rawprogram0~4.xml）", new[] { ".xml" })
            .PickMultipleFilesAsync();
        if (files is null || files.Count == 0) return;
        LoadXml(files.Select(f => f.Path).ToList());
    }

    /// <summary>解析一个或多个 rawprogram XML 并填充分区预览（厂商精确扇区，无需读设备）。</summary>
    private void LoadXml(IReadOnlyList<string> xmlPaths)
    {
        try
        {
            RawXmlBox.Text = xmlPaths.Count == 1
                ? xmlPaths[0]
                : string.Join(" ; ", xmlPaths.Select(p => Path.GetFileName(p)));

            var items = EdlFlasher.LoadFromRawPrograms(xmlPaths);
            PopulateParts(items);
            var matched = items.Count(i => i.HasFile);
            if (string.IsNullOrEmpty(FwDirBox.Text))
                FwDirBox.Text = Path.GetDirectoryName(xmlPaths[0]) ?? "";

            FlashStatusText.Text = $"已加载 {xmlPaths.Count} 个 XML、{items.Count} 个分区，匹配到 {matched} 个镜像";
            Logs.Log("ok", $"[+] 已加载 {xmlPaths.Count} 个分区表：共 {items.Count} 项，{matched} 个镜像");
        }
        catch (Exception ex)
        {
            FlashStatusText.Text = $"解析 XML 失败: {ex.Message}";
            Logs.Log("err", $"[-] 解析 XML 失败: {ex.Message}");
        }
    }

    /// <summary>单独为某个分区选择/更换镜像文件路径。</summary>
    private async void OnPickPartFile(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not EdlPartitionItem item) return;
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper
            .NewFilePicker(window, $"为「{item.Name}」选择镜像文件", new[] { ".img", ".bin", ".mbn", ".elf" })
            .PickSingleFileAsync();
        if (file is null) return;
        item.FilePath = file.Path;
        if (!item.IsSelected) item.IsSelected = true;
        UpdatePreviewSummary();
        Logs.Log("info", $"[*] {item.Name} → {file.Path}");
    }

    /// <summary>填充分区预览表，并订阅勾选变化以更新统计。</summary>
    private void PopulateParts(IEnumerable<EdlPartitionItem> items)
    {
        foreach (var p in _allParts) p.PropertyChanged -= OnPartChanged;
        _allParts.Clear();
        foreach (var it in items)
        {
            if (it.IsHeader) continue;
            it.PropertyChanged += OnPartChanged;
            _allParts.Add(it);
        }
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
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper
            .NewFilePicker(window, "选择 firehose 引导程序", new[] { ".elf", ".mbn", ".melf", ".bin" })
            .PickSingleFileAsync();
        if (file is not null) ProgrammerBox.Text = file.Path;
    }

    // ==================== 读取字库类型 ====================

    private async void OnReadStorage(object sender, RoutedEventArgs e)
    {
        if (!Validate(out var device)) return;
        Flog("读字库", $"设备={device.Display} IsSerial={device.IsSerial} 引导={ProgrammerBox.Text}");

        string type = "";
        string detail = "";
        await RunOperation(async ct =>
        {
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text; // UI 线程取值，避免后台线程访问控件
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            var info = await Task.Run(() =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct);
                return EdlComTools.ReadStorageInfo(com, log, ct)
                       ?? throw new Exception("读取字库信息失败");
            }, ct);

            type = info.Type;
            MemText.Text = $"字库: {info.Type}";
            CapText.Text = info.TotalBytes > 0 ? $"容量: {EdlPartitionItem.Fmt(info.TotalBytes)}" : "容量: -";
            EdlStatusText.Text = $"{device.Display} · 字库 {info.Type}";
            FlashStatusText.Text = $"字库: {info.Display}";
            detail = $"类型: {info.Type}\n厂商: {(string.IsNullOrEmpty(info.Vendor) ? "未知" : info.Vendor)}\n" +
                     $"型号: {(string.IsNullOrEmpty(info.Model) ? "未知" : info.Model)}\n" +
                     $"容量: {(info.TotalBytes > 0 ? $"{info.TotalBytes / 1073741824.0:0.##} GB" : "未知")}\n" +
                     $"序列号: {(string.IsNullOrEmpty(info.Serial) ? "未知" : info.Serial)}\n" +
                     $"物理分区(LUN): {info.PhysicalPartitions}";
        });

        if (detail.Length > 0)
            await ShowInfoDialogAsync($"字库信息 · {type}", detail);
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

        ReadInfoBtn.IsEnabled = false;
        FlashStatusText.Text = "读取设备信息…";
        _cts = new CancellationTokenSource();
        Logs.Clear();
        var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
        var com = device.ComPort!;
        var programmer = ProgrammerBox.Text; // UI 线程取值
        var imageDir = Directory.Exists(FwDirBox.Text) ? FwDirBox.Text : Path.GetDirectoryName(programmer) ?? "";
        try
        {
            var (info, parts) = await Task.Run(() =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, _cts.Token);
                var si = EdlComTools.ReadStorageInfo(com, log, _cts.Token);
                var gp = EdlComTools.ReadGpt(com, log, _cts.Token);
                return (si, gp);
            }, _cts.Token);

            if (info is not null)
            {
                MemText.Text = $"字库: {info.Type}";
                CapText.Text = info.TotalBytes > 0 ? $"容量: {EdlPartitionItem.Fmt(info.TotalBytes)}" : "容量: -";
            }
            foreach (var it in parts) { it.FilePath = FindImage(imageDir, it.Name); it.IsSelected = it.HasFile; }
            PopulateParts(parts);

            EdlStatusText.Text = $"{device.Display} · 已读取";
            FlashStatusText.Text = parts.Count == 0 ? "未读到分区" : $"读取完成：{parts.Count} 个分区，匹配到 {_parts.Count(p => p.HasFile)} 个镜像";
            Logs.Log("ok", $"[+] 读取完成：{parts.Count} 个分区");
        }
        catch (OperationCanceledException) { FlashStatusText.Text = "已取消"; }
        catch (Exception ex)
        {
            FlashStatusText.Text = $"读取失败: {ex.Message}";
            Logs.Log("err", $"[-] 读取信息失败: {ex.Message}");
        }
        finally { ReadInfoBtn.IsEnabled = true; }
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
        var picked = _allParts.Where(p => p.IsSelected).ToList();
        if (picked.Count == 0) { FlashStatusText.Text = "没有勾选分区"; return; }

        var window = App.MainWindowInstance;
        if (window is null) return;
        var folder = await PickerHelper.NewFolderPicker(window, "选择回读保存目录").PickSingleFolderAsync();
        if (folder is null) return;
        var outDir = folder.Path;

        await RunOperation(async ct =>
        {
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text;
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            var progress = new Action<int, int, string>((done, total, name) => _queue.TryEnqueue(() =>
            {
                FlashProgress.Value = total > 0 ? done * 100.0 / total : 0;
                FlashStatusText.Text = $"回读 ({done}/{total}) {name}";
            }));
            await Task.Run(() =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct);
                EdlComTools.ReadSelected(com, _allParts, outDir, progress, log, ct);
            }, ct);
            FlashProgress.Value = 100;
            FlashStatusText.Text = $"回读完成 → {outDir}";
        });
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
        var picked = _allParts.Where(p => p.IsSelected && p.HasFile).ToList();
        if (picked.Count == 0) { FlashStatusText.Text = "没有勾选可刷的分区（需有匹配镜像）"; return; }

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

        await RunOperation(async ct =>
        {
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text;
            var imageDir = Directory.Exists(FwDirBox.Text) ? FwDirBox.Text : Path.GetDirectoryName(programmer) ?? "";
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            var progress = new Action<int, int, string>((done, total, name) => _queue.TryEnqueue(() =>
            {
                FlashProgress.Value = total > 0 ? done * 100.0 / total : 0;
                FlashStatusText.Text = $"刷入 ({done}/{total}) {name}";
            }));
            await Task.Run(() =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct);
                EdlComTools.FlashSelected(com, _allParts, imageDir, progress, log, ct);
            }, ct);
            FlashProgress.Value = 100;
            FlashStatusText.Text = "刷入完成 ✓";
        });
    }

    private async void OnEraseSelected(object sender, RoutedEventArgs e)
    {
        if (!Validate(out var device)) return;
        var picked = _allParts.Where(p => p.IsSelected).ToList();
        if (picked.Count == 0) { FlashStatusText.Text = "没有勾选分区"; return; }

        var dlg = new ContentDialog
        {
            Title = "确认擦除",
            Content = $"将擦除 {picked.Count} 个分区（数据不可恢复！）：\n" +
                      string.Join("、", picked.Take(12).Select(p => p.Name)) +
                      (picked.Count > 12 ? $" 等 {picked.Count} 个" : ""),
            PrimaryButtonText = "擦除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        await RunOperation(async ct =>
        {
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text;
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            var progress = new Action<int, int, string>((done, total, name) => _queue.TryEnqueue(() =>
            {
                FlashProgress.Value = total > 0 ? done * 100.0 / total : 0;
                FlashStatusText.Text = $"擦除 ({done}/{total}) {name}";
            }));
            await Task.Run(() =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct);
                EdlComTools.EraseSelected(com, _allParts, progress, log, ct);
            }, ct);
            FlashProgress.Value = 100;
            FlashStatusText.Text = "擦除完成 ✓";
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
        await RunOperation(async ct =>
        {
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text;
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            await Task.Run(() =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct);
                EdlComTools.RebootTo(com, mode, log, ct);
            }, ct);
            FlashStatusText.Text = $"已发送重启命令（{mode}）";
        });
    }

    /// <summary>统一跑一个 EDL 操作：禁用按钮、接管取消、异常处理。</summary>
    private async Task RunOperation(Func<CancellationToken, Task> action)
    {
        _cts = new CancellationTokenSource();
        SetBusy(true);
        FlashProgress.Value = 0;
        try
        {
            await action(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            FlashStatusText.Text = "已取消";
            Logs.Log("warn", "[!] 操作已取消");
        }
        catch (Exception ex)
        {
            FlashStatusText.Text = $"失败: {ex.Message}";
            Logs.Log("err", $"[-] 操作失败: {ex.Message}");
            Flog("操作异常", ex.ToString());
        }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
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
