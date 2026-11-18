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
        // 清掉上次应用异常退出（崩溃/强杀）遗留、占着串口的 qdl 工具进程；正常操作期间不再无差别杀。
        // 放后台执行：每个进程 WaitForExit(3000)，同步跑最坏阻塞 UI 约 9 秒
        _ = Task.Run(() =>
        {
            try { EdlComTools.KillStrayTools(); }
            catch { }
        });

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
        _pollTimer.Start();
        RefreshEdlDevices(false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _pollTimer.Stop(); // 离开页面停止 WMI 轮询，别让 2 秒一次的查询常驻
    }

    /// <summary>当前生效的字库类型与扇区大小（仅 UFS）。</summary>
    private string _memoryName = "ufs";
    private int _sectorSize = 4096;
    private string? _lastReadOutDir;

    private EdlDeviceInfo? SelectedDevice() => EdlDeviceBox.SelectedItem as EdlDeviceInfo;

    private bool Validate(out EdlDeviceInfo device)
    {
        device = SelectedDevice()!;
        if (device is null) { FlashStatusText.Text = "请先检测并选择 9008 设备"; return false; }
        if (device.NeedsDriver)
        { FlashStatusText.Text = "该 9008 设备未安装驱动，请先点「安装驱动」"; return false; }
        // 引导文件不强制：firehose 一旦加载会一直在设备上（本 app 或别的工具发过都算），
        // 此时读信息/刷写只需要 COM 口；没选引导就跳过下发直接对话，见 LoadProgrammer。
        return true;
    }

    /// <summary>启动内置的 9008 驱动安装包（OPLUS 套装含高通 QDLoader；装完轮询会自动检出 COM 口）。</summary>
    private void OnInstallDriver(object sender, RoutedEventArgs e)
    {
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
            _devices.Clear();
            foreach (var d in devices) _devices.Add(d);

            // 缺驱动的 9008 设备在场 → 显示一键装驱动
            InstallDriverBtn.Visibility = _devices.Any(d => d.NeedsDriver)
                ? Visibility.Visible : Visibility.Collapsed;

            if (_devices.Count > 0)
            {
                var idx = keepPort is not null ? _devices.ToList().FindIndex(d => d.ComPort == keepPort) : -1;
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
            FlashStatusText.Text = $"解析 XML 失败: {ErrorText.Describe(ex)}";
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
            // 注入 UI 队列：刷写循环在后台线程回写 FilePath/IsSelected，x:Bind 不跨线程调度
            it.UiQueue = _queue;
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
            RefreshMemoryParams();
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            var info = await Task.Run(() =>
            {
                var si = EdlComTools.ReadStorageInfo(com, _memoryName, programmer, log, ct);
                if (si is null)
                    throw new Exception(File.Exists(programmer)
                        ? "读取字库信息失败"
                        : "未读到字库信息：设备可能不在 firehose 模式——请选择引导文件后重试");
                return si;
            }, ct);

            type = info.Type;
            RememberMemoryParams(info.Type);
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

    /// <summary>每次操作开始时刷新字库参数：仅支持 UFS，固定 4096。</summary>
    private void RefreshMemoryParams()
    {
        _memoryName = "ufs";
        _sectorSize = 4096;
    }

    /// <summary>探测成功后仅确认 UFS（eMMC 不支持，忽略）。</summary>
    private void RememberMemoryParams(string memType)
    {
        var t = (memType ?? "").Trim().ToLowerInvariant();
        if (t.Contains("ufs")) { _memoryName = "ufs"; _sectorSize = 4096; }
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
        await RunOperation(async ct =>
        {
            FlashStatusText.Text = "读取设备信息…";
            Logs.Clear();
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text; // UI 线程取值
            var imageDir = Directory.Exists(FwDirBox.Text) ? FwDirBox.Text : Path.GetDirectoryName(programmer) ?? "";
            RefreshMemoryParams();

            var (info, parts) = await Task.Run(() =>
            {
                var si = EdlComTools.ReadStorageInfo(com, _memoryName, programmer, log, ct);
                // 按设备回报的物理分区数读 GPT（UFS 6 个 LUN 就别去戳 7/8，只会刷一屏吓人的报错）；
                // 串口探测拿不到 LUN 数时按 8 兜底（ReadGpt 读到无 GPT 的 LUN 会自动停）
                var gp = EdlComTools.ReadGpt(com, _memoryName, _sectorSize, log, ct,
                    si is { PhysicalPartitions: > 0 } ? si.PhysicalPartitions : 8);
                return (si, gp);
            }, ct);

            if (info is not null) RememberMemoryParams(info.Type);

            if (info is not null)
            {
                MemText.Text = $"字库: {info.Type}";
                CapText.Text = info.TotalBytes > 0 ? $"容量: {EdlPartitionItem.Fmt(info.TotalBytes)}" : "容量: -";
            }
            // FindImage 是「全目录递归扫描 × 分区数」，大固件目录能扫几十秒，必须放后台
            await Task.Run(() =>
            {
                foreach (var it in parts) { it.FilePath = FindImage(imageDir, it.Name); it.IsSelected = it.HasFile; }
            }, ct);
            PopulateParts(parts);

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
        var picked = _allParts.Where(p => p.IsSelected).ToList();
        if (picked.Count == 0) { FlashStatusText.Text = "没有勾选分区"; return; }

        var window = App.MainWindowInstance;
        if (window is null) return;
        var folder = await PickerHelper.NewFolderPicker(window, "选择回读保存目录").PickSingleFolderAsync();
        if (folder is null) return;
        var outDir = folder.Path;

        Flog("回读选中", $"count={picked.Count}, dir={outDir}");
        FlashOpenBtn.Visibility = Visibility.Collapsed;
        _lastReadOutDir = null;
        await RunOperation(async ct =>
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
            RefreshMemoryParams();
            await Task.Run(async () =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct);
                await EdlComTools.ReadSelected(com, _allParts, outDir, progress, log, _memoryName, ct, live);
            }, ct);
            FlashProgress.Value = 100;
            FlashStatusText.Text = $"回读完成 → {outDir}";
            _lastReadOutDir = outDir;
            FlashOpenBtn.Visibility = Visibility.Visible;
            try { EncryptedLogger.Log("INFO", "EDL-回读结果", $"ok=true, dir={outDir}"); } catch { }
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

        Flog("刷入选中", $"分区数={picked.Count}, com={device.ComPort}, parts={string.Join(",", picked.Take(8).Select(p => p.Name))}");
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
            // live：qcedlcmdhelper 若输出百分比行则给真值（-1 = 工具没报，进度条保持分区计数不造假）
            var live = new Action<int, int, string, double>((done, total, name, pct) => _queue.TryEnqueue(() =>
            {
                if (pct < 0 || total <= 0) return;
                FlashProgress.Value = Math.Min(99.9, (done + Math.Clamp(pct, 0, 99.9) / 100.0) * 100.0 / total);
                FlashStatusText.Text = $"刷入 {name} {pct:0.#}%（{done + 1}/{total}）";
            }));
            var flashed = 0;
            await Task.Run(() =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct);
                flashed = EdlComTools.FlashSelected(com, _allParts, imageDir, progress, log, ct, live).Result;
            }, ct);
            FlashProgress.Value = 100;
            // 跳过（镜像缺失等）的分区不能装进度：如实报「刷入 N/M」，部分跳过时在状态里点名
            FlashStatusText.Text = flashed == picked.Count
                ? "刷入完成 ✓"
                : $"刷入完成：{flashed}/{picked.Count} 个分区（其余跳过，见日志）";
            try { EncryptedLogger.Log(flashed == picked.Count ? "INFO" : "ERROR", "EDL-刷入结果",
                $"ok={flashed == picked.Count}, flashed={flashed}, picked={picked.Count}"); } catch { }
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

    private async void OnEraseSelected(object sender, RoutedEventArgs e)
    {
        if (!Validate(out var device)) return;
        var picked = _allParts.Where(p => p.IsSelected).ToList();
        if (picked.Count == 0) { FlashStatusText.Text = "没有勾选分区"; return; }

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

        Flog("擦除选中", $"分区数={picked.Count}, sensitive={sensitive.Count}, com={device.ComPort}");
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
            RefreshMemoryParams();
            await Task.Run(() =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct);
                EdlComTools.EraseSelected(com, _allParts, progress, log, _memoryName, ct);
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

        await RunOperation(async ct =>
        {
            var com = device.ComPort!;
            var programmer = ProgrammerBox.Text;
            var log = new Action<string>(line => _queue.TryEnqueue(() => Logs.Log("info", line)));
            RefreshMemoryParams();
            await Task.Run(() =>
            {
                EdlComTools.LoadProgrammer(com, programmer, log, ct);
                EdlComTools.RebootTo(com, mode, _memoryName, _sectorSize, log, ct);
            }, ct);
            FlashStatusText.Text = $"已发送重启命令（{mode}）";
            try { EncryptedLogger.Log("INFO", "EDL-重启结果", $"mode={mode}, ok=true"); } catch { }
        });
    }

    /// <summary>统一跑一个 EDL 操作：禁用按钮、接管取消、异常处理、清理临时目录。</summary>
    private async Task RunOperation(Func<CancellationToken, Task> action)
    {
        // 旧 CTS 只 Cancel 不 Dispose（token 仍在飞行中的操作手里），新操作换新实例
        var cts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _cts, cts);
        try { oldCts?.Cancel(); } catch { }
        SetBusy(true);
        FlashProgress.Value = 0;
        try
        {
            await action(cts.Token);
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
            SetBusy(false);
            EdlComTools.CleanupWorkDirs(); // 回读/写入的临时目录与中间产物统一清理
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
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
