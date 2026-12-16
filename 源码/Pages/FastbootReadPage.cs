using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using RomExtractor.Services;
using System.Text.RegularExpressions;
using Windows.Storage.Pickers;

namespace RomExtractor.Pages;

public sealed partial class FastbootReadPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private readonly List<FbPartVm> _parts = new();
    private string? _serial;
    private bool _adbMode;
    private string? _autoLoadedSerial;
    private int _autoReadFails;

    /// <summary>自动读取失败处理：设备刚进 fastboot/adb 未就绪时常见，1 秒定时器会自动重试；
    /// 连续 5 次仍失败则停止重试（避免无限刷），交还给用户手动点「重新读取」。</summary>
    private void AutoReadFailed()
    {
        _autoReadFails++;
        if (_autoReadFails < 5)
        {
            _autoLoadedSerial = null; // 允许下个周期重试
            return;
        }
        ReadStatusText.Text += "（自动重试多次未成功，请手动点「重新读取」）";
    }
    private string _filter = "";
    private bool _pageActive;
    private string? _suSerial;
    private string? _suPath;
    private bool _hasSu;
    private readonly DispatcherTimer _autoTimer;

    private ProgressRing? _busyRing;

    /// <summary>进度快照从 fastboot 泵线程来，UI 更新必须过这里。</summary>
    private readonly DispatcherQueue _queue;

    public FastbootReadPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        ReadInfoBtn.Click += OnReadInfo;
        ReadSelectAllBtn.Click += (_, _) => { foreach (var p in VisibleParts()) p.IsSelected = true; BuildReadList(); };
        ReadUnselectBtn.Click += (_, _) => { foreach (var p in VisibleParts()) p.IsSelected = false; BuildReadList(); };
        ReadActionBtn.Click += OnBatchAction;
        ReadBackBatchBtn.Click += OnBatchReadBack;
        ReadEraseBatchBtn.Click += OnBatchErase;
        ReadRebootBtn.Click += OnReboot;
        BuildReadList();
        _autoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _autoTimer.Tick += async (_, _) =>
        {
            if (!_pageActive || _busy) return;
            try
            {
                // 纯内存读共享缓存：设备管理器每 2s 全局探测，拔插/模式切换 2s 内自动同步
                await RefreshDeviceListAsync();
            }
            catch { /* 静默 */ }
        };
        _autoTimer.Start();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _pageActive = true;
        if (!_autoTimer.IsEnabled) _autoTimer.Start();
        _autoLoadedSerial = null;
        _ = RefreshDeviceListAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _pageActive = false;
        _autoTimer.Stop();
    }

    private bool _busy;
    private string? _lastReadOut;
    private void SetBusy(bool busy)
    {
        _busy = busy;
        EnsureBusyRing();
        if (_busyRing is not null)
            _busyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!busy) ReadFlashBar.Visibility = Visibility.Collapsed;
        ReadDetectBtn.IsEnabled = !busy;
        ReadInfoBtn.IsEnabled = !busy;
        ReadSelectAllBtn.IsEnabled = !busy;
        ReadUnselectBtn.IsEnabled = !busy;
        ReadActionBtn.IsEnabled = !busy;
        ReadBackBatchBtn.IsEnabled = !busy && _adbMode;
        UpdateEraseAvailability();
        ReadRebootBtn.IsEnabled = !busy;
        ReadRebootBox.IsEnabled = !busy;
    }

    /// <summary>设备选项：序列号 + 所属模式（adb/fastboot）。</summary>
    private sealed record DeviceItem(string Serial, bool IsAdb);

    private bool IsEraseTargetCurrent(string serial) => !_adbMode && _serial == serial &&
        MainWindow.SelectedSerial == serial && DeviceMonitor.Devices.Any(d =>
            d.Serial == serial && DeviceMonitor.IsFastbootMode(d.Mode));

    private void UpdateEraseAvailability() => ReadEraseBatchBtn.IsEnabled =
        !_busy && _serial is { } serial && IsEraseTargetCurrent(serial) && _parts.Any(p => p.IsSelected);

    private void EnsureBusyRing()
    {
        if (_busyRing is not null) return;
        _busyRing = new ProgressRing { IsIndeterminate = true, Width = 16, Height = 16, Visibility = Visibility.Collapsed };
        var toolbar = ReadStatusText.Parent as StackPanel;
        if (toolbar is not null)
        {
            var idx = toolbar.Children.IndexOf(ReadStatusText);
            if (idx >= 0) toolbar.Children.Insert(idx, _busyRing);
        }
    }

    /// <summary>从全局设备选择器同步当前设备。</summary>
    private Task RefreshDeviceListAsync()
    {
        var devices = DeviceMonitor.Devices.ToList();
        var globalSerial = MainWindow.SelectedSerial;

        if (string.IsNullOrEmpty(globalSerial) || devices.Count == 0)
        {
            if (_serial is not null)
            {
                _serial = null;
                _adbMode = false;
                _autoLoadedSerial = null;
                UpdateModeUi();
                UpdateDeviceStatusText();
            }
            return Task.CompletedTask;
        }

        var dev = devices.FirstOrDefault(d => d.Serial == globalSerial);
        if (dev.Serial is null) return Task.CompletedTask;

        var newAdb = DeviceMonitor.IsAdbMode(dev.Mode);
        var modeChanged = _adbMode != newAdb;
        var serialChanged = _serial != dev.Serial;
        _adbMode = newAdb;
        _serial = dev.Serial;

        if (modeChanged || serialChanged)
        {
            _autoLoadedSerial = null;
            _autoReadFails = 0;
            _suSerial = null;
            UpdateModeUi();
            UpdateDeviceStatusText();
        }

        // 自动读取自愈：设备刚进 fastboot 时常未就绪，首次自动读取可能失败——
        // 只要还没成功读到（_autoLoadedSerial != _serial），每秒定时器就重试，直到成功
        if (_serial is not null && _autoLoadedSerial != _serial)
            _ = TryAutoReadAsync();

        return Task.CompletedTask;
    }
    /// <summary>按当前选中设备更新实时连接状态文本，并联动全局侧边栏（型号码/BL/A-B 槽位用设备详情页读到的真实值）。
    /// 无设备时必须传 "-"，否则侧边栏会显示「状态=未连接 但代号/BL/A-B 还是旧值」的矛盾信息。</summary>
    private void UpdateDeviceStatusText()
    {
        if (_serial is null)
        {
            RefreshSidebar("未连接", "-", "-", "-");
        }
        else
        {
            RefreshSidebar(
                $"{(_adbMode ? "ADB" : "Fastboot")} 已连接",
                DeviceMonitor.Codename,
                DeviceMonitor.BlStatus,
                DeviceMonitor.AbSlot);
        }
    }

    private void RefreshSidebar(string status, string codename, string bl, string ab)
    {
        try { (App.MainWindowInstance as MainWindow)?.UpdateSidebarDevice(status, codename, bl, ab); } catch { }
    }

    private async void OnReadDetect(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_serial is null) { ReadStatusText.Text = "请先在顶部选择设备"; return; }
        _autoLoadedSerial = null;
        ReadStatusText.Text = _adbMode ? $"已连接 (adb): {_serial}" : $"已连接 (fastboot): {_serial}";
        await LoadReadAsync();
    }

    private void UpdateModeUi()
    {
        _parts.Clear();
        BuildReadList();
        ReadActionBtn.Content = _adbMode ? "刷入勾选分区（adb dd）" : "刷入勾选分区";
        ReadBackBatchBtn.IsEnabled = !_busy && _adbMode;
        UpdateEraseAvailability();
        ReadActionHintText.Text = _adbMode
            ? "刷写：push 镜像到设备后以 dd 写入分区（需 root）；回读：将分区镜像导出到电脑（默认 下载/TaoCat/分区回读/）；擦除需切换到 Fastboot/Fastbootd 模式。"
            : "刷写：为勾选的分区选择镜像文件后批量 fastboot 刷入；擦除：勾选后批量擦除，或右键分区单项擦除。擦除不可撤销，请先备份。";
        ReadStatusText.Text = _serial is null ? "请选择设备" : (_adbMode ? "adb 设备：支持刷写（dd）与回读" : "fastboot 设备：支持刷写与擦除（右键分区可单项擦除）");
        ReadInfoBtn.Content = "重新读取";
    }

    private async void OnReadInfo(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_serial is null) { ReadStatusText.Text = "请先选择设备"; return; }
        _autoLoadedSerial = null;
        await LoadReadAsync();
    }

    /// <summary>自动读取入口：设备在线且未自动读取过该设备时自动读分区。</summary>
    private async Task TryAutoReadAsync()
    {
        if (_busy) return;
        if (_serial is null) return;
        if (_autoLoadedSerial == _serial) return;
        _autoLoadedSerial = _serial;
        await LoadReadAsync();
    }

    private async Task LoadReadAsync()
    {
        SetBusy(true);
        ReadStatusText.Text = _adbMode ? "列出 adb 分区..." : "读取分区...";
        try
        {
            try { EncryptedLogger.Log("INFO", "读取分区列表", $"serial={_serial}, mode={(_adbMode ? "adb" : "fastboot")}"); } catch { }
            if (_adbMode)
            {
                var adb = AndroidTools.ToolPath("adb.exe");
                if (adb is null) { ReadStatusText.Text = "缺少 adb"; return; }
                var serial = await EnsureSerialAsync(probe: false);
                if (serial is null) { ReadStatusText.Text = "未检测到设备"; return; }
                var spfx = $"-s {serial} ";
                _parts.Clear();
                var phy = await AndroidTools.RunToolLines(adb, $"{spfx}shell ls /dev/block/by-name", timeout: TimeSpan.FromSeconds(20));
                LogLines("adb ls by-name", phy);
                foreach (var n in phy.Where(x => x.Length > 0 && !x.StartsWith(".")))
                    _parts.Add(new FbPartVm { Name = n, SizeText = "物理分区" });
                var virt = await AndroidTools.RunToolLines(adb, $"{spfx}shell ls /dev/block/mapper", timeout: TimeSpan.FromSeconds(20));
                LogLines("adb ls mapper", virt);
                foreach (var n in virt.Where(x => x.Length > 0 && !x.StartsWith(".")))
                    _parts.Add(new FbPartVm { Name = n, SizeText = "虚拟分区" });
                BuildReadList();
                ReadStatusText.Text = $"共 {_parts.Count} 个分区（物理 + 虚拟）";
                if (_parts.Count == 0) AutoReadFailed(); else _autoReadFails = 0;
                try { EncryptedLogger.Log("INFO", "读取分区列表结果", $"count={_parts.Count}"); } catch { }
            }
            else
            {
                var fb = AndroidTools.ToolPath("fastboot.exe");
                if (fb is null) { ReadStatusText.Text = "缺少 fastboot"; return; }
                var serial = await EnsureSerialAsync(probe: false);
                if (serial is null) { ReadStatusText.Text = "未检测到设备"; return; }
                var pfx = $"-s {serial} ";
                var lines = await ReadGetvarAllAsync(fb, pfx);
                var count = ParseParts(lines);
                BuildReadList();
                ReadStatusText.Text = count > 0 ? $"共 {count} 个分区" : $"已连接 {serial}，但未读取到分区（共 {lines.Count} 行输出）";
                if (count == 0) AutoReadFailed(); else _autoReadFails = 0;
            }
        }
        catch (Exception ex)
        {
            ReadStatusText.Text = $"失败: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 读取失败: {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "读取分区列表", ex.ToString()); } catch { }
            AutoReadFailed(); // 自动读取中途出错（设备未就绪等）：允许定时器重试
        }
        finally { SetBusy(false); }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        _filter = ReadSearchBox.Text.Trim();
        BuildReadList();
    }

    private IEnumerable<FbPartVm> VisibleParts()
    {
        if (_filter.Length == 0) return _parts;
        return _parts.Where(p =>
            p.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase));
    }

    private void BuildReadList()
    {
        ReadPartGrid.Children.Clear();
        ReadPartGrid.ColumnDefinitions.Clear();
        ReadPartGrid.RowDefinitions.Clear();
        ReadPartGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ReadPartGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var parts = VisibleParts().ToList();
        int rows = (parts.Count + 1) / 2;
        for (int i = 0; i < rows; i++)
            ReadPartGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int idx = 0; idx < parts.Count; idx++)
        {
            var p = parts[idx];
            int col = idx % 2;
            int row = idx / 2;

            // 行容器：圆角 + 悬停变色（笔刷走 App.xaml 的 ThemeResource，亮暗主题自动切换）
            var hover = new Microsoft.UI.Xaml.Media.Brush[] {
                (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["RowBaseBrush"],
                (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["RowHoverBrush"],
            };
            var rowWrap = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Background = hover[0],
            };
            rowWrap.PointerEntered += (_, _) => rowWrap.Background = hover[1];
            rowWrap.PointerExited += (_, _) => rowWrap.Background = hover[0];

            var cell = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 1, 0, 1) };
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });

            var cb = new CheckBox { IsChecked = p.IsSelected, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0, Tag = p };
            cb.Checked += (_, _) => { p.IsSelected = true; UpdateReadCount(); };
            cb.Unchecked += (_, _) => { p.IsSelected = false; UpdateReadCount(); };
            Grid.SetColumn(cb, 0);

            // 分区名 + 类型/容量同一行：名字 14px 主体，元信息 12px 次要色，不再挤占名字截断
            var name = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = Microsoft.UI.Xaml.TextTrimming.CharacterEllipsis };
            name.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = p.Name, FontSize = 14 });
            if (p.SizeText.Length > 0)
                name.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
                {
                    Text = "  " + p.SizeText,
                    FontSize = 12,
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
                });
            Grid.SetColumn(name, 1);

            var part = p;
            var eraseItem = new MenuFlyoutItem { Text = "擦除此分区" };
            eraseItem.Click += async (_, _) => await ErasePartitionsAsync(new[] { part.Name });
            var partitionMenu = new MenuFlyout();
            partitionMenu.Items.Add(eraseItem);
            partitionMenu.Opening += (_, _) => eraseItem.IsEnabled =
                !_busy && _serial is { } serial && IsEraseTargetCurrent(serial);
            rowWrap.ContextFlyout = partitionMenu;

            // 镜像选择改为轻量文件芯片：不再每行一个大 TextBox——百行输入框是列表视觉噪音的根源。
            // 未选时占位提示；选中后显示文件名（强调色，tooltip 完整路径）；点芯片即选文件
            var chipTb = new TextBlock
            {
                FontSize = 12,
                TextTrimming = Microsoft.UI.Xaml.TextTrimming.CharacterEllipsis,
                Text = "点击选择镜像文件",
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
            };
            var chip = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 7, 12, 7),
                VerticalAlignment = VerticalAlignment.Center,
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["RowHoverBrush"],
                Child = chipTb,
            };
            chip.PointerEntered += (_, _) => chip.Opacity = 0.8f;
            chip.PointerExited += (_, _) => chip.Opacity = 1f;
            Grid.SetColumn(chip, 2);

            // 行会因过滤/重新检测重建：已选过文件的分区回显芯片状态
            if (part.FilePath.Length > 0)
            {
                chipTb.Text = System.IO.Path.GetFileName(part.FilePath);
                chipTb.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
                ToolTipService.SetToolTip(chip, part.FilePath);
            }

            var flashBtn = new Button { Content = "刷入", FontSize = 12, MinWidth = 56, MinHeight = 32, Padding = new Thickness(10, 5, 10, 5), IsEnabled = part.FilePath.Length > 0 };
            flashBtn.Click += async (_, _) =>
            {
                if (_busy) return;
                await FlashOneAsync(part);
            };
            Grid.SetColumn(flashBtn, 3);

            chip.Tapped += async (_, _) =>
            {
                var window = App.MainWindowInstance;
                if (window is null) return;
                var file = await PickerHelper.NewFilePicker(window, $"选择 {part.Name} 镜像", new[] { ".img", ".bin", ".elf" }).PickSingleFileAsync();
                if (file != null)
                {
                    part.FilePath = file.Path;
                    chipTb.Text = file.Name;
                    chipTb.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
                    ToolTipService.SetToolTip(chip, file.Path);
                    flashBtn.IsEnabled = true;
                    if (!part.IsSelected) { part.IsSelected = true; cb.IsChecked = true; }
                    UpdateReadCount();
                }
            };

            cell.Children.Add(cb); cell.Children.Add(name); cell.Children.Add(chip); cell.Children.Add(flashBtn);
            rowWrap.Child = cell;
            Grid.SetRow(rowWrap, row);
            Grid.SetColumn(rowWrap, col);
            ReadPartGrid.Children.Add(rowWrap);
        }

        UpdateReadCount();
        if (_filter.Length > 0 && parts.Count == 0)
            ReadStatusText.Text = $"没有匹配 \"{_filter}\" 的分区";
    }

    private void UpdateReadCount()
    {
        UpdateEraseAvailability();
        var selected = _parts.Count(p => p.IsSelected);
        if (_filter.Length > 0)
        {
            var shown = VisibleParts().Count();
            ReadCountText.Text = $"已选择: {selected} / 显示 {shown} / 共 {_parts.Count}";
        }
        else
        {
            ReadCountText.Text = $"已选择: {selected} / 共 {_parts.Count}";
        }
    }

    private async Task FlashOneAsync(FbPartVm part)
    {
        var serial = await EnsureSerialAsync(probe: false);
        if (serial is null) { ReadStatusText.Text = "请先选择设备"; return; }
        if (string.IsNullOrEmpty(part.FilePath)) { ReadStatusText.Text = $"请先选择 {part.Name} 文件"; return; }
        var isAdb = _adbMode; // 锁定模式：确认框期间设备模式切换不再影响本次操作
        var dlg = new ContentDialog
        {
            Title = "确认刷入",
            Content = $"刷入 {part.Name} 分区？",
            PrimaryButtonText = "刷入",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        SetBusy(true);
        try
        {
            try { EncryptedLogger.Log("INFO", "分区读取-单刷", $"part={part.Name}, file={part.FilePath}, serial={serial}, mode={(isAdb ? "adb" : "fastboot")}"); } catch { }
            if (isAdb)
            {
                var adb = AndroidTools.ToolPath("adb.exe"); if (adb is null) return;
                var pfx = $"-s {serial} ";
                ReadStatusText.Text = $"刷入 {part.Name} (adb dd)...";
                // 1) push 镜像到设备临时目录
                Logs.Log("info", $"> adb {pfx}push {part.FilePath} → /data/local/tmp/{part.Name}.img");
                var pushOut = await AndroidTools.RunToolLines(adb, $"{pfx}push \"{part.FilePath}\" /data/local/tmp/{part.Name}.img",
                    timeout: TimeSpan.FromMinutes(5));
                LogLines($"push {part.Name}", pushOut);
                var pushed = pushOut.Any(l => l.Contains("pushed", StringComparison.OrdinalIgnoreCase) || l.Contains("1 file", StringComparison.OrdinalIgnoreCase));
                if (!pushed) { ReadStatusText.Text = $"{part.Name} push 失败，无法刷入"; return; }
                // 2) su dd 写入分区（需 root）
                if (!await HasSuAsync(adb, pfx, serial)) { ReadStatusText.Text = $"{part.Name} 刷入需要 root（未检测到 su）"; return; }
                var su = await AndroidTools.DetectSuPrefix(adb, pfx);
                // 3) 大小校验：镜像 > 分区 = 越界写穿相邻分区，必须拒绝
                var sizeErr = await ValidateFlashSizeAsync(adb, pfx, su, part, isAdb: true);
                if (sizeErr is not null) { ReadStatusText.Text = sizeErr; return; }
                var partLen = part.SizeBytes;
                // dd 加 count 上限（分区容量向下取整到块），即使镜像校验后被调包也不会写越界；
                // 分区不足 1M 时降级 4K 块，保证 count ≥ 1
                var bs = partLen >= 1 << 20 ? (1 << 20) : 4096;
                var count = partLen / bs;
                var ddCmd = AndroidTools.SuCommand(pfx,
                    $"dd if=/data/local/tmp/{part.Name}.img of=/dev/block/by-name/{part.Name} bs={bs} count={count}");
                Logs.Log("info", $"> adb {pfx}shell {ddCmd.TrimStart()}");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var ddOut = await AndroidTools.RunToolLines(adb, ddCmd, timeout: TimeSpan.FromMinutes(5));
                sw.Stop();
                LogLines($"dd write {part.Name}", ddOut);
                // 4) 清理设备临时文件
                await AndroidTools.RunToolLines(adb, $"{pfx}shell rm -f /data/local/tmp/{part.Name}.img", timeout: TimeSpan.FromSeconds(15));
                var ok = IsDdOk(ddOut);
                ReadStatusText.Text = ok ? $"{part.Name} 成功" : $"{part.Name} 失败";
                if (ok) Logs.Log("ok", $"[+] {part.Name} 刷写完成（adb dd）");
                try { EncryptedLogger.Log(ok ? "INFO" : "ERROR", "分区读取-单刷结果", $"part={part.Name}, ok={ok}"); } catch { }
            }
            else
            {
                var fb = AndroidTools.ToolPath("fastboot.exe"); if (fb is null) return;
                // 大小校验（fastboot 已知分区大小时；镜像 > 分区同样拒绝）
                if (part.SizeBytes > 0 && new FileInfo(part.FilePath).Length > part.SizeBytes)
                {
                    ReadStatusText.Text = $"{part.Name} 镜像大于分区容量，已中止";
                    Logs.Log("err", $"[!] 镜像 {FmtSize(new FileInfo(part.FilePath).Length)} 大于分区 {part.Name} 容量 {FmtSize(part.SizeBytes)}，已中止");
                    return;
                }
                var pfx = $"-s {serial} ";
                ReadStatusText.Text = $"刷入 {part.Name}...";
                Logs.Log("info", $"> fastboot {pfx}flash {part.Name}");
                // 流式 + 实时进度：单镜像总量已知，分母精确
                var imgLen = FileLen(part.FilePath);
                var progress = new FastbootProgress();
                progress.SetKnownTotal(imgLen);
                progress.BeginFile(part.Name, imgLen);
                progress.Updated += s => _queue.TryEnqueue(() => ApplyBatchProgress(s));
                ReadFlashBar.Value = 0;
                ReadFlashBar.IsIndeterminate = false;
                ReadFlashBar.Visibility = Visibility.Visible;
                var lineBuf = new List<string>();
                var flashExitCode = await AndroidTools.RunToolStreaming(fb, $"{pfx}flash {part.Name} \"{part.FilePath}\"",
                    l =>
                    {
                        lock (lineBuf) lineBuf.Add(l);
                        progress.OnLine(l);
                        _queue.TryEnqueue(() => Logs.Log("info", l)); // 实时进日志（原先刷完才倒出来）
                    },
                    timeout: TimeSpan.FromMinutes(5));
                List<string> lines;
                lock (lineBuf) lines = lineBuf.ToList();
                var fbOk = flashExitCode == 0 && HasOkay(lines);
                progress.End(fbOk);
                ReadStatusText.Text = fbOk ? $"{part.Name} 成功" : $"{part.Name} 失败";
                try { EncryptedLogger.Log(fbOk ? "INFO" : "ERROR", "分区读取-单刷结果", $"part={part.Name}, ok={fbOk}"); } catch { }
            }
        }
        finally { SetBusy(false); }
    }

    private async Task ReadBackOneAsync(FbPartVm part)
    {
        var serial = await EnsureSerialAsync(probe: false);
        if (serial is null) { ReadStatusText.Text = "请先选择设备"; return; }
        var adb = AndroidTools.ToolPath("adb.exe"); if (adb is null) { ReadStatusText.Text = "缺少 adb"; return; }
        var spfx = $"-s {serial} ";
        var dlg = new ContentDialog
        {
            Title = "确认回读",
            Content = $"回读 {part.Name} 分区镜像到电脑？",
            PrimaryButtonText = "回读",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var savePath = await PickSavePathAsync(serial, part.Name);
        if (savePath is null) return;

        SetBusy(true);
        try
        {
            try { EncryptedLogger.Log("INFO", "分区回读-单个", $"part={part.Name}, serial={serial}, save={savePath}"); } catch { }
            ReadOpenBtn.Visibility = Visibility.Collapsed;
            ReadStatusText.Text = $"回读 {part.Name}...";
            var dump = await DumpToDeviceAsync(adb, spfx, serial, part.Name);
            if (!dump.Ok)
            {
                ReadStatusText.Text = $"{part.Name} 读取失败：{dump.Err}";
                Logs.Log("err", $"[-] {part.Name} 回读失败：{dump.Err}");
                return;
            }
            var ok = await PullReadbackAsync(adb, spfx, part.Name, savePath);
            ReadStatusText.Text = ok ? $"{part.Name} 回读完成" : $"{part.Name} 回读失败（见日志）";
            if (ok)
            {
                Logs.Log("ok", $"[+] 已保存: {savePath}");
                _lastReadOut = savePath;
                ReadOpenBtn.Visibility = Visibility.Visible;
            }
            try { EncryptedLogger.Log(ok ? "INFO" : "ERROR", "分区回读-单个结果", $"part={part.Name}, ok={ok}, save={savePath}"); } catch { }
        }
        finally { SetBusy(false); }
    }

    private async Task<bool> PullReadbackAsync(string adb, string spfx, string partName, string savePath)
    {
        var remotePath = $"/data/local/tmp/{partName}.img";
        try
        {
            Logs.Log("info", $"> adb {spfx}pull {remotePath} → {savePath}");
            var output = await AndroidTools.RunToolLines(adb, $"{spfx}pull {remotePath} \"{savePath}\"",
                timeout: TimeSpan.FromMinutes(5));
            LogLines($"pull {partName}", output);
            if (!AdbReadbackFiles.TryValidatePull(savePath, output, out var error))
            {
                Logs.Log("err", $"[!] {partName} 保存失败：{error} 设备镜像已保留：{remotePath}");
                return false;
            }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[!] {partName} 拉取失败：{ex.Message} 设备镜像已保留：{remotePath}");
            return false;
        }
        try
        {
            await AndroidTools.RunToolLines(adb, $"{spfx}shell rm -f {remotePath}", timeout: TimeSpan.FromSeconds(15));
        }
        catch (Exception ex)
        {
            Logs.Log("warn", $"[!] 本地镜像已保存，但设备临时文件清理失败：{ex.Message}");
        }
        return true;
    }

    /// <summary>探测 su 是否可用（root）；成功结果按设备与路径缓存，风格重置后重新探测。</summary>
    private async Task<bool> HasSuAsync(string adb, string spfx, string serial)
    {
        var path = AndroidTools.SuBin(spfx);
        if (_suSerial == serial && _suPath == path && _hasSu
            && AndroidTools.CachedSuStyle(spfx) is not null) return true;
        var su = await AndroidTools.DetectSuPrefix(adb, spfx);
        var lines = await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"id"), timeout: TimeSpan.FromSeconds(10));
        _suSerial = serial;
        _suPath = path;
        _hasSu = lines.Any(l =>
            l.Contains("uid=0", StringComparison.OrdinalIgnoreCase) ||
            (l.Contains("uid=", StringComparison.OrdinalIgnoreCase) && l.Contains("root", StringComparison.OrdinalIgnoreCase)));
        Logs.Log(_hasSu ? "ok" : "warn", _hasSu
            ? "[+] 检测到 su（root），将以 root 权限读取分区"
            : "[!] 未检测到 su（无 root），将以普通 shell 尝试读取（部分分区可能权限不足）");
        try { EncryptedLogger.Log("INFO", "su检测(ReadPage)", $"hasSu={_hasSu}, serial={serial}"); } catch { }
        return _hasSu;
    }

    /// <summary>
    /// 查询设备端分区实际容量（blockdev --getsize64，优先 by-name、mapper 兜底），结果缓存进 vm。
    /// 返回 -1 表示查询失败（此时绝不能盲目刷入）。
    /// </summary>
    private async Task<long> GetPartitionBytesAsync(string adb, string spfx, string suPrefix, FbPartVm part)
    {
        if (part.SizeBytes > 0) return part.SizeBytes;
        var lines = await AndroidTools.RunToolLines(adb,
            AndroidTools.Sh(spfx, suPrefix,
                $"blockdev --getsize64 /dev/block/by-name/{part.Name} 2>/dev/null || blockdev --getsize64 /dev/block/mapper/{part.Name}"),
            timeout: TimeSpan.FromSeconds(10));
        var val = lines.FirstOrDefault(l => long.TryParse(l.Trim(), out var n) && n > 0)?.Trim();
        if (!long.TryParse(val, out var size) || size <= 0) return -1;
        part.SizeBytes = size;
        part.SizeText = FmtSize(size);
        return size;
    }

    /// <summary>
    /// 刷写前最后防线：镜像大于分区会越界写穿相邻分区（变砖级），必须拒绝。
    /// partitionBytes &lt;= 0（查询失败）同样拒绝——无法确认容量的分区不刷。
    /// 返回 null = 校验通过；否则返回已写好的失败提示文本。
    /// </summary>
    private async Task<string?> ValidateFlashSizeAsync(
        string adb, string spfx, string suPrefix, FbPartVm part, bool isAdb)
    {
        var imgLen = new FileInfo(part.FilePath).Length;
        var partLen = part.SizeBytes;
        if (isAdb)
            partLen = await GetPartitionBytesAsync(adb, spfx, suPrefix, part);
        if (partLen <= 0)
        {
            Logs.Log("err", $"[!] {part.Name} 无法确认分区容量（blockdev 查询失败），为避免越界写入已中止");
            return $"{part.Name} 无法确认分区容量，已中止刷入";
        }
        if (imgLen > partLen)
        {
            Logs.Log("err", $"[!] 镜像 {FmtSize(imgLen)} 大于分区 {part.Name} 容量 {FmtSize(partLen)}，" +
                            "继续会写穿相邻分区，已中止");
            return $"{part.Name} 镜像（{FmtSize(imgLen)}）大于分区容量（{FmtSize(partLen)}），已中止";
        }
        return null;
    }

    /// <summary>将设备分区 dd 到 /data/local/tmp/xxx.img。优先 su，失败自动降级普通 shell。返回是否成功。</summary>
    private async Task<(bool Ok, string Err)> DumpToDeviceAsync(string adb, string spfx, string serial, string partName)
    {
        // 1) 有 root：su <style> "dd ..."
        if (await HasSuAsync(adb, spfx, serial))
        {
            var ddCmd = AndroidTools.SuCommand(spfx, $"dd if=/dev/block/by-name/{partName} of=/data/local/tmp/{partName}.img bs=1M");
            Logs.Log("info", $"> adb {ddCmd.TrimStart()}");
            var ddOut = await AndroidTools.RunToolLines(adb, ddCmd, timeout: TimeSpan.FromMinutes(3));
            LogLines($"dd {partName} (su)", ddOut);
            if (IsDdOk(ddOut)) return (true, "");
            if (ddOut.Any(l => l.Contains("denied", StringComparison.OrdinalIgnoreCase) || l.Contains("not found", StringComparison.OrdinalIgnoreCase)))
            {
                return (false, string.Join(" ", ddOut.Take(3)));
            }
            // su 有输出但没 records（可能仍失败）→ 继续普通 shell 兜底
        }

        // 2) 无 root / su 失败兜底：普通 shell dd
        Logs.Log("info", $"> adb {spfx}shell dd ... {partName}（普通 shell）");
        var ddOut2 = await AndroidTools.RunToolLines(adb,
            $"{spfx}shell dd if=/dev/block/by-name/{partName} of=/data/local/tmp/{partName}.img bs=1M",
            timeout: TimeSpan.FromMinutes(3));
        LogLines($"dd {partName} (shell)", ddOut2);
        if (IsDdOk(ddOut2)) return (true, "");
        return (false, string.Join(" ", ddOut2.Take(3)));
    }

    private static bool IsDdOk(List<string> lines) => lines.Any(l => l.Contains("records", StringComparison.OrdinalIgnoreCase));

    /// <summary>选择保存位置；取消/失败时回退到默认目录（下载/TaoCat/分区回读/）。</summary>
    private async Task<string?> PickSavePathAsync(string serial, string partName)
    {
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = $"{partName}.img" };
            picker.FileTypeChoices.Add("镜像文件", new List<string> { ".img" });
            var window = App.MainWindowInstance;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var file = await picker.PickSaveFileAsync();
            if (file is not null) return file.Path;
        }
        catch { /* 用户取消或 API 异常 */ }

        var downloads = Windows.Storage.UserDataPaths.GetDefault().Downloads;
        var dir = System.IO.Path.Combine(downloads, "TaoCat", "分区回读");
        Directory.CreateDirectory(dir);
        return System.IO.Path.Combine(dir, AdbReadbackFiles.CreateFileName(serial, partName));
    }

    private async void OnBatchAction(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var serial = await EnsureSerialAsync(probe: false);
        if (serial is null) { ReadStatusText.Text = "请先选择设备"; Logs.Log("warn", "[!] 未选择设备"); return; }

        var sel = _parts.Where(p => p.IsSelected).ToList();
        if (sel.Count == 0) { ReadStatusText.Text = "请先勾选分区"; Logs.Log("warn", "[!] 未勾选任何分区"); return; }

        await BatchFlashAsync(serial, sel);
    }

    private async void OnBatchReadBack(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!_adbMode) { ReadStatusText.Text = "回读仅 adb 设备可用"; return; }
        var serial = await EnsureSerialAsync(probe: false);
        if (serial is null) { ReadStatusText.Text = "请先选择设备"; Logs.Log("warn", "[!] 未选择设备"); return; }

        var sel = _parts.Where(p => p.IsSelected).ToList();
        if (sel.Count == 0) { ReadStatusText.Text = "请先勾选分区"; Logs.Log("warn", "[!] 未勾选任何分区"); return; }

        await BatchReadBackAsync(serial, sel);
    }

    private async void OnBatchErase(object sender, RoutedEventArgs e) =>
        await ErasePartitionsAsync(_parts.Where(p => p.IsSelected).Select(p => p.Name));

    private async Task ErasePartitionsAsync(IEnumerable<string> partitions)
    {
        if (_busy) return;
        var serial = _serial;
        if (serial is null || !IsEraseTargetCurrent(serial))
        {
            ReadStatusText.Text = "请先选择 Fastboot/Fastbootd 设备并读取分区列表";
            return;
        }
        string[] targets;
        try { targets = FastbootPartitionEraser.ValidateTargets(serial, partitions); }
        catch (ArgumentException ex) { ReadStatusText.Text = ex.Message; return; }
        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (fb is null) { ReadStatusText.Text = "缺少 fastboot"; return; }

        // Own the busy state before opening the dialog so a second click/timer cannot replace its target.
        SetBusy(true);
        var completed = 0;
        string? current = null;
        try
        {
            var content = new StackPanel { Spacing = 10, MaxWidth = 420 };
            content.Children.Add(new TextBlock
            {
                Text = $"设备：{serial}\n将擦除以下 {targets.Length} 个分区：",
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(new ScrollViewer
            {
                MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = string.Join("\n", targets), TextWrapping = TextWrapping.Wrap }
            });
            content.Children.Add(new TextBlock
            {
                Text = "擦除将删除所选分区内容，无法撤销；擦除启动或系统分区可能导致设备无法启动，请先备份。\n批量操作遇到失败即停止。",
                TextWrapping = TextWrapping.Wrap
            });
            var dialog = new ContentDialog
            {
                Title = "确认擦除分区", Content = content,
                PrimaryButtonText = "擦除", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                ReadStatusText.Text = "已取消擦除";
                return;
            }
            foreach (var partition in targets)
            {
                if (!IsEraseTargetCurrent(serial))
                {
                    ReadStatusText.Text = $"擦除已停止：设备选择或连接状态已变化；已完成 {completed}/{targets.Length}，其余未执行";
                    Logs.Log("warn", "[!] 擦除目标已变化，已停止后续操作");
                    return;
                }
                current = partition;
                ReadStatusText.Text = $"擦除（{completed + 1}/{targets.Length}）：{partition}…";
                ReadFlashBar.IsIndeterminate = true;
                ReadFlashBar.Visibility = Visibility.Visible;
                Logs.Log("info", $"> fastboot -s {serial} erase {partition}");
                var result = await FastbootPartitionEraser.EraseAsync(fb, serial, partition,
                    line => _queue.TryEnqueue(() => Logs.Log("info", line)));
                try { EncryptedLogger.Log(result.Success ? "INFO" : "ERROR", "分区擦除结果", $"serial={serial}, part={partition}, ok={result.Success}, exitCode={result.ExitCode}"); } catch { }
                if (!result.Success)
                {
                    ReadStatusText.Text = $"擦除失败：{partition}（退出码 {result.ExitCode} / 未确认 OKAY）；成功 {completed}/{targets.Length}，后续 {targets.Length - completed - 1} 个未执行";
                    Logs.Log("err", $"[-] {ReadStatusText.Text}");
                    return;
                }
                completed++;
                Logs.Log("ok", $"[+] 已擦除 {partition}");
            }
            ReadStatusText.Text = $"擦除完成：{completed}/{targets.Length} 个分区（设备 {serial}）";
            Logs.Log("ok", $"[+] {ReadStatusText.Text}");
        }
        catch (Exception ex)
        {
            ReadStatusText.Text = $"擦除已停止{(current is null ? "" : $"（{current}）")}：{ErrorText.Describe(ex)}；已确认成功 {completed}/{targets.Length}，其余状态请检查日志";
            Logs.Log("err", $"[-] {ReadStatusText.Text}");
            try { EncryptedLogger.Log("ERROR", "分区擦除", $"serial={serial}, part={current}, completed={completed}, error={ex}"); } catch { }
        }
        finally { SetBusy(false); }
    }

    /// <summary>重启当前设备到所选目标（adb/fastboot 按当前模式调用）。</summary>
    private async void OnReboot(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var tag = (ReadRebootBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "system";
        var targetName = tag switch { "recovery" => "Recovery", "bootloader" => "Bootloader", "fastboot" => "Fastbootd", _ => "System" };
        var dlg = new ContentDialog { Title = "确认重启", Content = $"重启到 {targetName}？", PrimaryButtonText = "重启", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var serial = await EnsureSerialAsync(probe: true);
        if (serial is null) { ReadStatusText.Text = "请先选择设备"; Logs.Log("warn", "[!] 未检测到设备"); return; }
        SetBusy(true);
        var rebooted = false;
        try
        {
            try { EncryptedLogger.Log("INFO", "重启", $"target={targetName}({tag}), serial={serial}, mode={(_adbMode ? "adb" : "fastboot")}"); } catch { }
            if (_adbMode)
            {
                var adb = AndroidTools.ToolPath("adb.exe"); if (adb is null) return;
                var pfx = $"-s {serial} ";
                ReadStatusText.Text = $"重启至 {targetName}...";
                Logs.Log("info", $"> adb {pfx}reboot {(tag == "system" ? "" : tag)}");
                var rLines = await AndroidTools.RunToolLines(adb, $"{pfx}reboot {(tag == "system" ? "" : tag)}", timeout: TimeSpan.FromSeconds(15));
                LogLines($"adb reboot {tag}", rLines);
                // adb reboot 成功时无输出（退出码 0）；出现 error/failed 字样才算失败
                rebooted = !rLines.Any(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)
                                         || l.Contains("failed", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                var fb = AndroidTools.ToolPath("fastboot.exe"); if (fb is null) return;
                var pfx = $"-s {serial} ";
                ReadStatusText.Text = $"重启至 {targetName}...";
                Logs.Log("info", $"> fastboot {pfx}reboot {(tag == "system" ? "" : tag)}");
                var rLines = await AndroidTools.RunToolLines(fb, $"{pfx}reboot {(tag == "system" ? "" : tag)}", timeout: TimeSpan.FromSeconds(15));
                LogLines($"reboot {tag}", rLines);
                // fastboot 重启执行成功会输出 OKAY；FAILED/无输出 = 未生效
                rebooted = rLines.Any(l => l.Contains("OKAY", StringComparison.OrdinalIgnoreCase))
                        && !rLines.Any(l => l.Contains("FAILED", StringComparison.OrdinalIgnoreCase));
            }
            if (rebooted)
            {
                ReadStatusText.Text = $"已重启 → {targetName}";
                Logs.Log("ok", $"[+] 重启指令执行成功（{(_adbMode ? "adb" : "fastboot")} OKAY）");
                try { EncryptedLogger.Log("INFO", "重启结果", $"target={targetName}, ok=true"); } catch { }
            }
            else
            {
                ReadStatusText.Text = "重启指令未生效——长按电源键强制重启，或重新执行";
                Logs.Log("err", "[!] 重启未确认（无 OKAY / 输出报错），请长按电源键强制重启后重试");
                try { EncryptedLogger.Log("WARN", "重启结果", $"target={targetName}, ok=false"); } catch { }
            }
        }
        catch (Exception ex)
        {
            ReadStatusText.Text = $"重启失败: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 重启失败: {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "重启", ex.ToString()); } catch { }
        }
        finally { SetBusy(false); }
    }

    /// <param name="serial">确认弹窗时锁定的目标设备。全程使用该值，杜绝确认期间设备列表刷新导致的「刷错手机」竞态。</param>
    private async Task BatchFlashAsync(string serial, List<FbPartVm> sel)
    {
        var isAdb = _adbMode; // 锁定模式
        var withFile = sel.Where(p => !string.IsNullOrEmpty(p.FilePath)).ToList();
        if (withFile.Count == 0)
        {
            var missing = sel.Count(p => string.IsNullOrEmpty(p.FilePath));
            ReadStatusText.Text = missing > 0 ? $"有 {missing} 个勾选分区未指定文件" : "请先勾选分区并选择镜像文件";
            return;
        }
        // 确认框前先做一轮大小预检（fastboot 模式已知分区大小时），失败项直接剔除并提示
        var preErr = new List<string>();
        foreach (var p in withFile.ToList())
        {
            var imgLen = new FileInfo(p.FilePath).Length;
            if (p.SizeBytes > 0 && imgLen > p.SizeBytes)
            {
                preErr.Add($"{p.Name}（镜像 {FmtSize(imgLen)} > 分区 {FmtSize(p.SizeBytes)}）");
                withFile.Remove(p);
            }
        }
        if (withFile.Count == 0)
        {
            ReadStatusText.Text = "所选镜像全部大于对应分区容量，已中止";
            Logs.Log("err", $"[!] 大小校验失败，已中止：{string.Join("；", preErr)}");
            return;
        }
        var skipped = sel.Count - withFile.Count;
        // 确认框列出分区名（对齐 9008 页做法）——刷错分区的代价太高，只给个数不够
        var partList = string.Join("、", withFile.Select(p => p.Name).Take(12)) + (withFile.Count > 12 ? " 等" : "");
        var dlgContent = skipped > 0
            ? $"将刷入 {withFile.Count} 个分区：\n{partList}\n\n（另有 {skipped} 个勾选但未指定文件的分区将被跳过）"
            : $"将刷入 {withFile.Count} 个分区：\n{partList}";
        var dlg = new ContentDialog { Title = "确认刷入", Content = dlgContent, PrimaryButtonText = "刷入", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var pfx = $"-s {serial} "; var ok = 0;
        SetBusy(true);
        try
        {
            try { EncryptedLogger.Log("INFO", "分区批量刷入", $"count={withFile.Count}, serial={serial}, mode={(isAdb ? "adb" : "fastboot")}, parts={string.Join(",", withFile.Select(p => p.Name))}"); } catch { }
            if (isAdb)
            {
                var adb = AndroidTools.ToolPath("adb.exe"); if (adb is null) return;
                // dd 写入分区必须 root：先门禁，避免白 push 一遍再失败（与单分区刷入路径保持一致）
                if (!await HasSuAsync(adb, pfx, serial))
                {
                    Logs.Log("err", "[!] adb dd 模式刷入需要 root（未检测到 su），已取消");
                    ReadStatusText.Text = "批量刷入需要 root（未检测到 su）";
                    return;
                }
                var su = await AndroidTools.DetectSuPrefix(adb, pfx);
                foreach (var p in withFile)
                {
                    // 每个分区刷前都做容量校验（结果缓存，不重复查询）
                    var sizeErr = await ValidateFlashSizeAsync(adb, pfx, su, p, isAdb: true);
                    if (sizeErr is not null)
                    {
                        Logs.Log("err", $"[!] {p.Name} 大小校验失败，跳过");
                        continue;
                    }
                    var partLen = p.SizeBytes;
                    var bs = partLen >= 1 << 20 ? (1 << 20) : 4096;
                    var count = partLen / bs;

                    ReadStatusText.Text = $"刷入 {p.Name} (adb dd)...";
                    Logs.Log("info", $"> adb {pfx}push {p.FilePath} → /data/local/tmp/{p.Name}.img");
                    var pushOut = await AndroidTools.RunToolLines(adb, $"{pfx}push \"{p.FilePath}\" /data/local/tmp/{p.Name}.img",
                        timeout: TimeSpan.FromMinutes(5));
                    LogLines($"push {p.Name}", pushOut);
                    if (!pushOut.Any(l => l.Contains("pushed", StringComparison.OrdinalIgnoreCase) || l.Contains("1 file", StringComparison.OrdinalIgnoreCase)))
                    {
                        Logs.Log("err", $"[!] {p.Name} push 失败，跳过");
                        continue;
                    }
                    var ddCmd = AndroidTools.SuCommand(pfx,
                        $"dd if=/data/local/tmp/{p.Name}.img of=/dev/block/by-name/{p.Name} bs={bs} count={count}");
                    Logs.Log("info", $"> adb {pfx}shell {ddCmd.TrimStart()}");
                    var ddOut = await AndroidTools.RunToolLines(adb, ddCmd, timeout: TimeSpan.FromMinutes(5));
                    LogLines($"dd write {p.Name}", ddOut);
                    await AndroidTools.RunToolLines(adb, $"{pfx}shell rm -f /data/local/tmp/{p.Name}.img", timeout: TimeSpan.FromSeconds(15));
                    if (IsDdOk(ddOut)) ok++;
                    else Logs.Log("err", $"[!] {p.Name} 刷入失败");
                }
            }
            else
            {
                var fb = AndroidTools.ToolPath("fastboot.exe"); if (fb is null) return;
                // 实时进度：总量 = 所选镜像字节和（精确分母），逐分区流式喂 fastboot 输出
                var progress = new FastbootProgress();
                progress.SetKnownTotal(withFile.Sum(p => FileLen(p.FilePath)));
                progress.Updated += s => _queue.TryEnqueue(() => ApplyBatchProgress(s));
                ReadFlashBar.Value = 0;
                ReadFlashBar.IsIndeterminate = false;
                ReadFlashBar.Visibility = Visibility.Visible;
                foreach (var p in withFile)
                {
                    ReadStatusText.Text = $"刷入 {p.Name}...";
                    Logs.Log("info", $"> fastboot {pfx}flash {p.Name}");
                    progress.BeginFile(p.Name, FileLen(p.FilePath));
                    var lineBuf = new List<string>();
                    var flashExitCode = await AndroidTools.RunToolStreaming(fb, $"{pfx}flash {p.Name} \"{p.FilePath}\"",
                        l =>
                        {
                            lock (lineBuf) lineBuf.Add(l);
                            progress.OnLine(l);
                            _queue.TryEnqueue(() => Logs.Log("info", l)); // 实时进日志
                        },
                        timeout: TimeSpan.FromMinutes(5));
                    List<string> lines;
                    lock (lineBuf) lines = lineBuf.ToList();
                    if (flashExitCode == 0 && HasOkay(lines)) ok++;
                    else Logs.Log("err", $"[!] {p.Name} 刷入失败");
                }
                progress.End(ok == withFile.Count);
            }
            ReadStatusText.Text = $"完成: {ok}/{withFile.Count}";
            Logs.Log(ok == withFile.Count ? "ok" : "warn", $"[*] 刷入完成: {ok}/{withFile.Count}");
            try { EncryptedLogger.Log(ok == withFile.Count ? "INFO" : "WARN", "分区批量刷入结果", $"ok={ok}, total={withFile.Count}"); } catch { }
            // 完成弹窗（用户要求）：刷写结束后明确告知结果
            var doneDlg = new ContentDialog
            {
                Title = "刷入完成",
                Content = $"已刷入 {ok}/{withFile.Count} 个分区。",
                CloseButtonText = "知道了",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            await doneDlg.ShowAsync();
        }
        catch (Exception ex)
        {
            ReadStatusText.Text = $"刷入失败: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 刷入失败: {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "分区批量刷入", ex.ToString()); } catch { }
        }
        finally { SetBusy(false); }
    }

    private async Task BatchReadBackAsync(string serial, List<FbPartVm> sel)
    {
        // 确认框里直接给出保存目录并可改：之前"可自定义"要等点了回读才弹选择器，等于看不见
        var downloads = Windows.Storage.UserDataPaths.GetDefault().Downloads;
        var defaultDir = System.IO.Path.Combine(downloads, "TaoCat", "分区回读");
        var dirBox = new TextBox { Text = defaultDir, FontSize = 12, Margin = new Thickness(0, 8, 0, 0) };
        var pickBtn = new Button { Content = "更改…", FontSize = 12, Margin = new Thickness(0, 8, 0, 0) };
        var dirRow = new Grid { ColumnSpacing = 8 };
        dirRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dirRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
        Grid.SetColumn(dirBox, 0);
        Grid.SetColumn(pickBtn, 1);
        dirRow.Children.Add(dirBox);
        dirRow.Children.Add(pickBtn);
        pickBtn.Click += async (_, _) =>
        {
            // 选了就用；取消保持当前输入不变
            try
            {
                var picker = new Windows.Storage.Pickers.FolderPicker();
                picker.FileTypeFilter.Add("*");
                var window = App.MainWindowInstance;
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                var folder = await picker.PickSingleFolderAsync();
                if (folder is not null) dirBox.Text = folder.Path;
            }
            catch { }
        };
        var stack = new StackPanel { Spacing = 0 };
        stack.Children.Add(new TextBlock
        {
            Text = $"将回读 {sel.Count} 个分区镜像到电脑，保存目录：",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        });
        stack.Children.Add(dirRow);

        var dlg = new ContentDialog
        {
            Title = "确认回读",
            Content = stack,
            PrimaryButtonText = "回读",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var saveDir = dirBox.Text.Trim();
        if (saveDir.Length == 0) saveDir = defaultDir;
        Directory.CreateDirectory(saveDir);

        var adb = AndroidTools.ToolPath("adb.exe"); if (adb is null) return;
        var pfx = $"-s {serial} "; var ok = 0;
        SetBusy(true);
        try
        {
            ReadOpenBtn.Visibility = Visibility.Collapsed;
            try { EncryptedLogger.Log("INFO", "分区批量回读", $"count={sel.Count}, serial={serial}, dir={saveDir}"); } catch { }
            foreach (var p in sel)
            {
                var savePath = System.IO.Path.Combine(saveDir, AdbReadbackFiles.CreateFileName(serial, p.Name));
                ReadStatusText.Text = $"回读 {p.Name}...";
                var dump = await DumpToDeviceAsync(adb, pfx, serial, p.Name);
                if (!dump.Ok)
                {
                    Logs.Log("err", $"[!] {p.Name} 读取失败：{dump.Err}");
                    continue;
                }
                if (await PullReadbackAsync(adb, pfx, p.Name, savePath)) { ok++; Logs.Log("ok", $"[+] {p.Name} → {savePath}"); }
                else Logs.Log("err", $"[!] {p.Name} 回读失败（见日志）");
            }
            ReadStatusText.Text = $"回读完成: {ok}/{sel.Count}";
            Logs.Log(ok == sel.Count ? "ok" : "warn", $"[*] 回读完成: {ok}/{sel.Count}");
            if (ok > 0)
            {
                _lastReadOut = saveDir;
                ReadOpenBtn.Visibility = Visibility.Visible;
            }
            try { EncryptedLogger.Log(ok == sel.Count ? "INFO" : "WARN", "分区批量回读结果", $"ok={ok}, total={sel.Count}, dir={saveDir}"); } catch { }
        }
        finally { SetBusy(false); }
    }

    /// <summary>选择保存目录；取消时回退默认目录。返回 null 仅表示用户明确取消且回退也失败。</summary>
    private async Task<string?> PickSaveDirAsync()
    {
        var downloads = Windows.Storage.UserDataPaths.GetDefault().Downloads;
        var defDir = System.IO.Path.Combine(downloads, "TaoCat", "分区回读");
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            var window = App.MainWindowInstance;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null) return folder.Path;
            return defDir;
        }
        catch { return defDir; }
    }

    /// <summary>确保已有 serial；没有则按当前模式探测设备。返回 null 表示无设备。</summary>
    private async Task<string?> EnsureSerialAsync(bool probe = false)
    {
        if (_serial is not null) return _serial;
        if (!probe) return null;
        if (_adbMode)
        {
            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is null) { Logs.Log("err", "[-] 未找到 adb"); return null; }
            var devLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(10));
            LogLines("adb devices", devLines);
            var dev = devLines.FirstOrDefault(l => l.Contains('\t') && !l.StartsWith("List", StringComparison.OrdinalIgnoreCase));
            var sn = dev?.Split('\t')[0].Split(' ')[0].Trim();
            _serial = string.IsNullOrEmpty(sn) ? null : sn;
            return _serial;
        }
        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (fb is null) { Logs.Log("err", "[-] 未找到 fastboot"); return null; }
        var devLines2 = await AndroidTools.RunToolLines(fb, "devices", timeout: TimeSpan.FromSeconds(10));
        LogLines("fastboot devices", devLines2);
        var dev2 = devLines2.FirstOrDefault(l => l.Contains("fastboot", StringComparison.OrdinalIgnoreCase)
                                             && !l.StartsWith("List", StringComparison.OrdinalIgnoreCase));
        var sn2 = dev2?.Split('\t')[0].Split(' ')[0].Trim();
        _serial = string.IsNullOrEmpty(sn2) ? null : sn2;
        return _serial;
    }

    /// <summary>读取分区列表（getvar all）。返回分区行；读取失败返回空。</summary>
    private async Task<List<string>> ReadGetvarAllAsync(string fb, string pfx)
    {
        var pLines = await AndroidTools.RunToolLines(fb, $"{pfx}getvar all", timeout: TimeSpan.FromSeconds(30));
        LogLines($"{pfx}getvar all", pLines);
        return pLines;
    }

    private int ParseParts(List<string> pLines)
    {
        _parts.Clear();
        foreach (var line in pLines)
        {
            var m = Regex.Match(line, @"partition-size:([\w\-]+):\s*(0x[\da-fA-F]+|\d+)");
            if (m.Success)
            {
                var name = m.Groups[1].Value.Trim();
                var sizeStr = m.Groups[2].Value.Trim();
                long sz = sizeStr.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? Convert.ToInt64(sizeStr, 16) : long.Parse(sizeStr);
                _parts.Add(new FbPartVm { Name = name, SizeBytes = sz, SizeText = FmtSize(sz) });
            }
        }
        return _parts.Count;
    }

    private static string FmtSize(long b) => b < 1024 ? $"{b} B" : b < 1048576 ? $"{b / 1024.0:F1} KB" : b < 1073741824 ? $"{b / 1048576.0:F1} MB" : $"{b / 1073741824.0:F1} GB";

    private static bool HasOkay(List<string> lines) => lines.Any(l => l.Contains("OKAY", StringComparison.OrdinalIgnoreCase));

    /// <summary>把 fastboot 进度快照贴到状态文字+进度条（调用方已用 _queue 包好）。
    /// 进度条以「当前分区刷写了多少」为主，全局百分比放进文字作辅助。
    /// Finished/Failed 的最终文字（「完成: n/n」等）由流程代码写，进度事件不抢写。</summary>
    private void ApplyBatchProgress(FastbootProgress.Snapshot s)
    {
        if (ReadFlashBar.Visibility == Visibility.Visible)
        {
            var v = s.PartPercent >= 0 ? s.PartPercent : s.Percent;
            if (v >= 0)
            {
                ReadFlashBar.IsIndeterminate = false;
                ReadFlashBar.Value = s.Finished ? 100 : v;
            }
            else ReadFlashBar.IsIndeterminate = true;
        }
        if (!s.Finished && !s.Failed)
            ReadStatusText.Text = FastbootProgress.FormatLine(s);
    }

    private static long FileLen(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private void LogLines(string command, List<string> lines)
    {
        var exitCode = lines.Any(l => l.Contains("FAILED", StringComparison.OrdinalIgnoreCase)
                                   || l.Contains("ERROR", StringComparison.OrdinalIgnoreCase)) ? 1 : 0;
        try { EncryptedLogger.LogCommand(command, string.Join("\n", lines), exitCode, TimeSpan.Zero); } catch { }
        if (lines.Count == 0)
        {
            Logs.Log("info", $"({command}) 无输出");
            return;
        }
        Logs.Log("info", $"({command})");
        foreach (var l in lines.Take(40))
        {
            var trimmed = l.Trim();
            if (trimmed.Length == 0) continue;
            var level = trimmed.Contains("OKAY", StringComparison.OrdinalIgnoreCase) ? "ok"
                : trimmed.Contains("FAILED", StringComparison.OrdinalIgnoreCase) ? "err" : "info";
            Logs.Log(level, $"   {trimmed}");
        }
        if (lines.Count > 40) Logs.Log("info", $"   ... 共 {lines.Count} 行");
    }

    private void OnReadOpenOut(object sender, RoutedEventArgs e)
    {
        var p = _lastReadOut;
        if (string.IsNullOrWhiteSpace(p)) return;
        if (Directory.Exists(p)) Shell.OpenDirectory(p);
        else Shell.OpenDirectory(Path.GetDirectoryName(p), p);
    }
}
