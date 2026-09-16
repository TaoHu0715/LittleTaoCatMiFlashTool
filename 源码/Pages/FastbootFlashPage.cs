using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RomExtractor.Services;
using System.Text.RegularExpressions;

namespace RomExtractor.Pages;

public sealed partial class FastbootFlashPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private readonly List<FbPartVm> _parts = new();
    private readonly List<FbPartVm> _presetFlashParts = new()
    {
        new() { Name = "boot", Label = "boot" },
        new() { Name = "init_boot", Label = "init_boot" },
        new() { Name = "recovery", Label = "recovery" },
        new() { Name = "vendor_boot", Label = "vendor_boot" },
        new() { Name = "dtbo", Label = "dtbo" },
        new() { Name = "vbmeta", Label = "vbmeta" },
        new() { Name = "modem", Label = "modem" },
        new() { Name = "super", Label = "super" },
    };
    private readonly List<FbPartVm> _flashParts = new();
    private string? _serial;
    private bool _adbMode;
    private string _filter = "";
    private readonly DispatcherTimer _autoTimer;
    private bool _pageActive;
    private bool _busy;
    private ProgressRing? _busyRing;

    public FastbootFlashPage()
    {
        InitializeComponent();
        FlashLoadAllBtn.Click += OnFlashLoadAll;
        FlashSelectAllBtn.Click += (_, _) => { foreach (var p in VisibleParts()) p.IsSelected = true; BuildFlashList(); };
        FlashUnselectBtn.Click += (_, _) => { foreach (var p in VisibleParts()) p.IsSelected = false; BuildFlashList(); };
        FlashBatchBtn.Click += OnFlashBatch;
        FlashEraseBtn.Click += OnFlashErase;
        RebootBtn.Click += OnReboot;
        CustomPartFileBtn.Click += OnCustomPartFile;
        CustomPartFlashBtn.Click += OnCustomPartFlash;
        _flashParts.AddRange(_presetFlashParts);
        BuildFlashList();
        _autoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _autoTimer.Tick += async (_, _) =>
        {
            if (!_pageActive || _busy) return;
            try { await RefreshDeviceListAsync(); } catch { }
        };
        _autoTimer.Start();
    }

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _pageActive = true;
        if (!_autoTimer.IsEnabled) _autoTimer.Start();
        _ = RefreshDeviceListAsync();
    }

    protected override void OnNavigatedFrom(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _pageActive = false;
        _autoTimer.Stop();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        EnsureBusyRing();
        if (_busyRing is not null)
            _busyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        FlashLoadAllBtn.IsEnabled = !busy;
        FlashSelectAllBtn.IsEnabled = !busy;
        FlashUnselectBtn.IsEnabled = !busy;
        FlashBatchBtn.IsEnabled = !busy;
        FlashEraseBtn.IsEnabled = !busy;
        RebootBtn.IsEnabled = !busy;
        CustomPartFileBtn.IsEnabled = !busy;
        CustomPartFlashBtn.IsEnabled = !busy;
    }

    private void EnsureBusyRing()
    {
        if (_busyRing is not null) return;
        _busyRing = new ProgressRing { IsIndeterminate = true, Width = 16, Height = 16, Visibility = Visibility.Collapsed };
        var toolbar = FlashStatusText.Parent as StackPanel;
        if (toolbar is not null)
        {
            var idx = toolbar.Children.IndexOf(FlashStatusText);
            if (idx >= 0) toolbar.Children.Insert(idx, _busyRing);
        }
    }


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
                UpdateModeUi();
            }
            return Task.CompletedTask;
        }

        var dev = devices.FirstOrDefault(d => d.Serial == globalSerial);
        if (dev.Serial is null) return Task.CompletedTask;

        var newAdb = DeviceMonitor.IsAdbMode(dev.Mode);
        var modeChanged = _adbMode != newAdb;
        var serialChanged = _serial != dev.Serial;
        _serial = dev.Serial;
        _adbMode = newAdb;

        if (modeChanged || serialChanged)
        {
            UpdateModeUi();
            BuildFlashList();
        }
        return Task.CompletedTask;
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        _filter = FlashSearchBox.Text.Trim();
        BuildFlashList();
    }

    private IEnumerable<FbPartVm> VisibleParts()
    {
        if (_filter.Length == 0) return _flashParts;
        return _flashParts.Where(p =>
            p.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase) ||
            p.Label.Contains(_filter, StringComparison.OrdinalIgnoreCase));
    }

    private void BuildFlashList()
    {
        FlashPartGrid.Children.Clear();
        FlashPartGrid.ColumnDefinitions.Clear();
        FlashPartGrid.RowDefinitions.Clear();
        FlashPartGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        FlashPartGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var parts = VisibleParts().ToList();
        int rows = (parts.Count + 1) / 2;
        for (int i = 0; i < rows; i++)
            FlashPartGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int idx = 0; idx < parts.Count; idx++)
        {
            var p = parts[idx];
            int col = idx % 2;
            int row = idx / 2;

            var cell = new Grid { Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(0, 2, 0, 2) };
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });

            var cb = new CheckBox { IsChecked = p.IsSelected, VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Tag = p };
            cb.Checked += (_, _) => { p.IsSelected = true; UpdateFlashCount(); };
            cb.Unchecked += (_, _) => { p.IsSelected = false; UpdateFlashCount(); };
            Grid.SetColumn(cb, 0);

            var name = new TextBlock
            {
                Text = p.SizeText.Length > 0 ? $"{p.Name}（{p.SizeText}）" : p.Name,
                FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = Microsoft.UI.Xaml.TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(name, 1);

            var filePath = new TextBox { IsReadOnly = true, FontSize = 10, VerticalAlignment = VerticalAlignment.Center,
                PlaceholderText = "未选择文件", Margin = new Thickness(0, 0, 6, 0) };
            Grid.SetColumn(filePath, 2);

            var part = p;
            var tb = filePath;

            var fileBtn = new Button { Content = "文件", FontSize = 10, MinWidth = 42, Padding = new Thickness(4, 2, 4, 2),
                Margin = new Thickness(0, 0, 4, 0) };
            fileBtn.Click += async (_, _) =>
            {
                var window = App.MainWindowInstance;
                if (window is null) return;
                var file = await PickerHelper.NewFilePicker(window, $"选择 {part.Name} 镜像", new[] { ".img", ".bin", ".elf" }).PickSingleFileAsync();
                if (file != null)
                {
                    part.FilePath = file.Path;
                    tb.Text = file.Path;
                    if (!part.IsSelected) { part.IsSelected = true; cb.IsChecked = true; }
                    UpdateFlashCount();
                }
            };
            Grid.SetColumn(fileBtn, 3);

            var flashBtn = new Button { Content = "刷入", FontSize = 10, MinWidth = 42, Padding = new Thickness(4, 2, 4, 2) };
            flashBtn.Click += async (_, _) =>
            {
                if (_busy) return;
                await FlashOneAsync(part);
            };
            Grid.SetColumn(flashBtn, 4);

            cell.Children.Add(cb); cell.Children.Add(name); cell.Children.Add(filePath); cell.Children.Add(fileBtn); cell.Children.Add(flashBtn);
            Grid.SetRow(cell, row);
            Grid.SetColumn(cell, col);
            FlashPartGrid.Children.Add(cell);
        }

        UpdateFlashCount();
        if (_filter.Length > 0 && parts.Count == 0)
            FlashStatusText.Text = $"没有匹配 \"{_filter}\" 的分区";
    }

    private async Task FlashOneAsync(FbPartVm part)
    {
        if (_serial is null) { FlashStatusText.Text = "请先选择设备"; return; }
        if (string.IsNullOrEmpty(part.FilePath)) { FlashStatusText.Text = $"请先选择 {part.Name} 文件"; return; }
        var dlg = new ContentDialog { Title = "确认刷入", Content = $"刷入 {part.Name} 分区？",
            PrimaryButtonText = "刷入", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        SetBusy(true);
        try
        {
            if (_adbMode)
            {
                var adb = AndroidTools.ToolPath("adb.exe"); if (adb is null) return;
                var pfx = $"-s {_serial} ";
                FlashStatusText.Text = $"adb dd 刷入 {part.Name}...";
                Logs.Log("info", $"> adb {pfx}push \"{part.FilePath}\" /data/local/tmp/{part.Name}.img");
                var pushOut = await AndroidTools.RunToolLines(adb, $"{pfx}push \"{part.FilePath}\" /data/local/tmp/{part.Name}.img", timeout: TimeSpan.FromMinutes(3));
                LogLines($"push {part.Name}", pushOut);
                if (!pushOut.Any(l => l.Contains("pushed", StringComparison.OrdinalIgnoreCase) || l.Contains("1 file", StringComparison.OrdinalIgnoreCase)))
                {
                    FlashStatusText.Text = $"{part.Name} push 失败";
                    Logs.Log("err", $"[!] {part.Name} push 失败");
                    return;
                }
                if (!await HasSuAsync(adb, pfx))
                {
                    FlashStatusText.Text = $"{part.Name} 刷入需要 root（未检测到 su）";
                    Logs.Log("err", $"[!] {part.Name} 无 root，拒绝刷入");
                    return;
                }
                var ddCmd = AndroidTools.SuCommand(pfx, $"dd if=/data/local/tmp/{part.Name}.img of=/dev/block/by-name/{part.Name}");
                Logs.Log("info", $"> adb {pfx}shell {ddCmd.TrimStart()}");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var lines = await AndroidTools.RunToolLines(adb, ddCmd, timeout: TimeSpan.FromMinutes(5));
                sw.Stop();
                LogLines($"adb dd {part.Name}", lines);
                try { EncryptedLogger.LogCommand(ddCmd, string.Join("\n", lines), 0, sw.Elapsed); } catch { }
                if (IsDdOk(lines))
                {
                    FlashStatusText.Text = $"{part.Name} 成功";
                    Logs.Log("ok", $"[+] {part.Name} 刷入成功");
                }
                else
                {
                    FlashStatusText.Text = $"{part.Name} 失败";
                    Logs.Log("err", $"[!] {part.Name} 刷入失败");
                }
            }
            else
            {
                var fb = AndroidTools.ToolPath("fastboot.exe"); if (fb is null) return;
                var pfx = $"-s {_serial} ";
                FlashStatusText.Text = $"fastboot 刷入 {part.Name}...";
                Logs.Log("info", $"> fastboot {pfx}flash {part.Name}");
                var lines = await AndroidTools.RunToolLines(fb, $"{pfx}flash {part.Name} \"{part.FilePath}\"", timeout: TimeSpan.FromMinutes(5));
                LogLines($"flash {part.Name}", lines);
                FlashStatusText.Text = HasOkay(lines) ? $"{part.Name} 成功" : $"{part.Name} 失败";
            }
        }
        catch (Exception ex)
        {
            FlashStatusText.Text = $"刷入失败: {ex.Message}";
            Logs.Log("err", $"[-] 刷入失败: {ex.Message}");
        }
        finally { SetBusy(false); }
    }

    private void UpdateFlashCount()
    {
        var selected = _flashParts.Count(p => p.IsSelected);
        if (_filter.Length > 0)
        {
            var shown = VisibleParts().Count();
            FlashCountText.Text = $"已选择: {selected} / 显示 {shown} / 共 {_flashParts.Count}";
        }
        else
        {
            FlashCountText.Text = $"已选择: {selected} / 共 {_flashParts.Count}";
        }
    }

    private void UpdateModeUi()
    {
        FlashStatusText.Text = _serial is null ? "请先选择设备" : (_adbMode ? $"adb: {_serial}（支持 dd 刷入）" : $"fastboot: {_serial}（支持 flash 刷入）");
        FlashLoadAllBtn.Content = _adbMode ? "列出 adb 分区" : "读取全部分区";
    }

    private async void OnFlashLoadAll(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        FlashStatusText.Text = _adbMode ? "列出 adb 分区..." : "读取分区...";
        try
        {
            if (_adbMode)
            {
                var adb = AndroidTools.ToolPath("adb.exe");
                if (adb is null) { FlashStatusText.Text = "缺少 adb"; return; }
                var serial = await EnsureSerialAsync(probe: true);
                if (serial is null) { FlashStatusText.Text = "未检测到设备"; return; }
                var spfx = $"-s {serial} ";
                var names = new List<string>();
                var phy = await AndroidTools.RunToolLines(adb, $"{spfx}shell ls /dev/block/by-name", timeout: TimeSpan.FromSeconds(20));
                LogLines("adb ls by-name", phy);
                names.AddRange(phy.Where(n => n.Length > 0 && !n.StartsWith(".")));
                var virt = await AndroidTools.RunToolLines(adb, $"{spfx}shell ls /dev/block/mapper", timeout: TimeSpan.FromSeconds(20));
                LogLines("adb ls mapper", virt);
                names.AddRange(virt.Where(n => n.Length > 0 && !n.StartsWith(".")));
                var presetNames = new HashSet<string>(_presetFlashParts.Select(x => x.Name));
                var replacement = new List<FbPartVm>();
                foreach (var n in names.Distinct())
                {
                    if (presetNames.Contains(n)) continue;
                    replacement.Add(new FbPartVm { Name = n, Label = n });
                }
                _flashParts.Clear();
                _flashParts.AddRange(_presetFlashParts);
                _flashParts.AddRange(replacement);
                BuildFlashList();
                FlashStatusText.Text = $"已加载 {replacement.Count} 个 adb 分区（共 {_flashParts.Count} 个）";
            }
            else
            {
                var fb = AndroidTools.ToolPath("fastboot.exe");
                if (fb is null) { FlashStatusText.Text = "缺少 fastboot"; return; }
                var serial = await EnsureSerialAsync(probe: true);
                if (serial is null) { FlashStatusText.Text = "未检测到设备"; return; }
                var pfx = $"-s {serial} ";
                var lines = await ReadGetvarAllAsync(fb, pfx);
                var count = ParseParts(lines);
                if (count > 0)
                {
                    var presetNames = new HashSet<string>(_presetFlashParts.Select(x => x.Name));
                    var replacement = new List<FbPartVm>();
                    foreach (var p in _parts)
                    {
                        if (presetNames.Contains(p.Name)) continue;
                        p.Label = p.Name;
                        replacement.Add(p);
                    }
                    _flashParts.Clear();
                    _flashParts.AddRange(_presetFlashParts);
                    _flashParts.AddRange(replacement);
                    BuildFlashList();
                    FlashStatusText.Text = $"已加载 {replacement.Count} 个设备分区（共 {_flashParts.Count} 个）";
                }
                else
                {
                    FlashStatusText.Text = "未读取到分区";
                }
            }
        }
        catch (Exception ex) { FlashStatusText.Text = $"失败: {ex.Message}"; Logs.Log("err", $"[-] 读取失败: {ex.Message}"); }
        finally { SetBusy(false); }
    }

    private async void OnFlashBatch(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_serial is null) { FlashStatusText.Text = "请先选择设备"; return; }

        var sel = _flashParts.Where(p => p.IsSelected && !string.IsNullOrEmpty(p.FilePath)).ToList();
        if (sel.Count == 0)
        {
            var missing = _flashParts.Count(p => p.IsSelected && string.IsNullOrEmpty(p.FilePath));
            FlashStatusText.Text = missing > 0 ? $"有 {missing} 个勾选分区未指定文件" : "请先勾选分区并选择镜像文件";
            return;
        }
        var skipped = _flashParts.Count(p => p.IsSelected && string.IsNullOrEmpty(p.FilePath));
        var dlgContent = skipped > 0 ? $"刷入 {sel.Count} 个分区？（另有 {skipped} 个勾选但未指定文件的分区将被跳过）" : $"刷入 {sel.Count} 个分区？";
        var dlg = new ContentDialog { Title = "确认刷入", Content = dlgContent, PrimaryButtonText = "刷入", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var ok = 0;
        SetBusy(true);
        try
        {
            foreach (var p in sel)
            {
                FlashStatusText.Text = $"刷入 {p.Name}...";
                if (_adbMode)
                {
                    var adb = AndroidTools.ToolPath("adb.exe"); if (adb is null) return;
                    var pfx = $"-s {_serial} ";
                    Logs.Log("info", $"> adb {pfx}push \"{p.FilePath}\" /data/local/tmp/{p.Name}.img");
                    var pushOut = await AndroidTools.RunToolLines(adb, $"{pfx}push \"{p.FilePath}\" /data/local/tmp/{p.Name}.img", timeout: TimeSpan.FromMinutes(3));
                    LogLines($"push {p.Name}", pushOut);
                    if (!pushOut.Any(l => l.Contains("pushed", StringComparison.OrdinalIgnoreCase) || l.Contains("1 file", StringComparison.OrdinalIgnoreCase)))
                    {
                        Logs.Log("err", $"[!] {p.Name} push 失败，跳过");
                        continue;
                    }
                    if (!await HasSuAsync(adb, pfx))
                    {
                        Logs.Log("err", $"[!] {p.Name} 无 root（未检测到 su），跳过");
                        continue;
                    }
                    var ddCmd = AndroidTools.SuCommand(pfx, $"dd if=/data/local/tmp/{p.Name}.img of=/dev/block/by-name/{p.Name}");
                    Logs.Log("info", $"> adb {pfx}shell {ddCmd.TrimStart()}");
                    var lines = await AndroidTools.RunToolLines(adb, ddCmd, timeout: TimeSpan.FromMinutes(5));
                    LogLines($"adb dd {p.Name}", lines);
                    if (IsDdOk(lines)) ok++;
                    else Logs.Log("err", $"[!] {p.Name} 刷入失败");
                }
                else
                {
                    var fb = AndroidTools.ToolPath("fastboot.exe"); if (fb is null) return;
                    var pfx = $"-s {_serial} ";
                    Logs.Log("info", $"> fastboot {pfx}flash {p.Name}");
                    var lines = await AndroidTools.RunToolLines(fb, $"{pfx}flash {p.Name} \"{p.FilePath}\"", timeout: TimeSpan.FromMinutes(5));
                    LogLines($"flash {p.Name}", lines);
                    if (HasOkay(lines)) ok++;
                    else Logs.Log("err", $"[!] {p.Name} 刷入失败");
                }
            }
            FlashStatusText.Text = $"完成: {ok}/{sel.Count}";
            Logs.Log(ok == sel.Count ? "ok" : "warn", $"[*] 刷入完成: {ok}/{sel.Count}");
        }
        catch (Exception ex)
        {
            FlashStatusText.Text = $"刷入失败: {ex.Message}";
            Logs.Log("err", $"[-] 刷入失败: {ex.Message}");
        }
        finally { SetBusy(false); }
    }

    private async void OnFlashErase(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_serial is null) { FlashStatusText.Text = "请先选择设备"; return; }
        if (_adbMode) { FlashStatusText.Text = "adb 模式不支持擦除"; return; }

        var sel = _flashParts.Where(p => p.IsSelected).ToList();
        if (sel.Count == 0) { FlashStatusText.Text = "请先勾选分区"; return; }
        var dlg = new ContentDialog { Title = "确认擦除", Content = $"擦除 {sel.Count} 个分区？不可恢复！", PrimaryButtonText = "擦除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var fb = AndroidTools.ToolPath("fastboot.exe"); if (fb is null) return;
        var pfx = $"-s {_serial} "; var ok = 0;
        SetBusy(true);
        try
        {
            foreach (var p in sel)
            {
                FlashStatusText.Text = $"擦除 {p.Name}...";
                Logs.Log("info", $"> fastboot {pfx}erase {p.Name}");
                var lines = await AndroidTools.RunToolLines(fb, $"{pfx}erase {p.Name}", timeout: TimeSpan.FromSeconds(30));
                LogLines($"erase {p.Name}", lines);
                if (HasOkay(lines)) ok++;
                else Logs.Log("err", $"[!] {p.Name} 擦除失败");
            }
            FlashStatusText.Text = $"完成: {ok}/{sel.Count}";
            Logs.Log(ok == sel.Count ? "ok" : "warn", $"[*] 擦除完成: {ok}/{sel.Count}");
        }
        catch (Exception ex)
        {
            FlashStatusText.Text = $"擦除失败: {ex.Message}";
            Logs.Log("err", $"[-] 擦除失败: {ex.Message}");
        }
        finally { SetBusy(false); }
    }

    private async Task<string?> EnsureSerialAsync(bool probe = false)
    {
        if (_serial is not null) return _serial;
        if (!probe) return null;
        await RefreshDeviceListAsync();
        return _serial;
    }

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

    private static bool HasOkay(List<string> lines) => lines.Any(l => l.Contains("OKAY", StringComparison.OrdinalIgnoreCase));

    private string? _customPartFile;
    private bool _hasSu;
    private string? _suSerial;

    private async Task<bool> HasSuAsync(string adb, string spfx)
    {
        if (_suSerial == _serial) return _hasSu;
        _suSerial = _serial;
        var su = await AndroidTools.DetectSuPrefix(adb, spfx);
        var lines = await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}id", timeout: TimeSpan.FromSeconds(10));
        _hasSu = lines.Any(l =>
            l.Contains("uid=0", StringComparison.OrdinalIgnoreCase) ||
            (l.Contains("uid=", StringComparison.OrdinalIgnoreCase) && l.Contains("root", StringComparison.OrdinalIgnoreCase)));
        Logs.Log(_hasSu ? "ok" : "warn", _hasSu
            ? "[+] 检测到 su（root），将以 root 权限刷入"
            : "[!] 未检测到 su（无 root），adb dd 刷入不可用");
        try { EncryptedLogger.Log("INFO", "su检测(FlashPage)", $"hasSu={_hasSu}, serial={_serial}"); } catch { }
        return _hasSu;
    }

    private static bool IsDdOk(List<string> lines) => lines.Any(l => l.Contains("records", StringComparison.OrdinalIgnoreCase));

    private async void OnCustomPartFile(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择镜像文件", new[] { ".img", ".bin", ".elf" }).PickSingleFileAsync();
        if (file != null)
        {
            _customPartFile = file.Path;
            CustomPartFileText.Text = file.Name;
        }
    }

    private async void OnCustomPartFlash(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var partName = CustomPartNameBox.Text.Trim();
        if (string.IsNullOrEmpty(partName)) { FlashStatusText.Text = "请输入分区名"; return; }
        if (!Regex.IsMatch(partName, @"^[a-zA-Z0-9_\-]+$"))
        {
            FlashStatusText.Text = "分区名只允许字母、数字、下划线、连字符";
            Logs.Log("warn", $"[!] 非法分区名: {partName}");
            return;
        }
        if (string.IsNullOrEmpty(_customPartFile)) { FlashStatusText.Text = "请选择镜像文件"; return; }
        if (_serial is null) { FlashStatusText.Text = "请先选择设备"; return; }
        if (_adbMode) { FlashStatusText.Text = "自定义分区仅支持 fastboot 模式"; return; }

        var dlg = new ContentDialog { Title = "确认刷入", Content = $"刷入 {partName} 分区？",
            PrimaryButtonText = "刷入", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        SetBusy(true);
        try
        {
            var fb = AndroidTools.ToolPath("fastboot.exe"); if (fb is null) return;
            var pfx = $"-s {_serial} ";
            FlashStatusText.Text = $"刷入 {partName}...";
            Logs.Log("info", $"> fastboot {pfx}flash {partName} \"{_customPartFile}\"");
            var lines = await AndroidTools.RunToolLines(fb, $"{pfx}flash {partName} \"{_customPartFile}\"", timeout: TimeSpan.FromMinutes(5));
            LogLines($"flash {partName}", lines);
            FlashStatusText.Text = HasOkay(lines) ? $"{partName} 成功" : $"{partName} 失败";
        }
        catch (Exception ex)
        {
            FlashStatusText.Text = $"刷入失败: {ex.Message}";
            Logs.Log("err", $"[-] 刷入失败: {ex.Message}");
        }
        finally { SetBusy(false); }
    }

    private async void OnReboot(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_serial is null) { FlashStatusText.Text = "请先选择设备"; return; }
        var tag = (RebootBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "system";
        var targetName = tag switch { "recovery" => "Recovery", "bootloader" => "Bootloader", "fastboot" => "Fastbootd", _ => "System" };
        var dlg = new ContentDialog { Title = "确认重启", Content = $"重启到 {targetName}？", PrimaryButtonText = "重启", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        SetBusy(true);
        try
        {
            if (_adbMode)
            {
                var adb = AndroidTools.ToolPath("adb.exe"); if (adb is null) return;
                var pfx = $"-s {_serial} ";
                FlashStatusText.Text = $"重启至 {targetName}...";
                Logs.Log("info", $"> adb {pfx}reboot {(tag == "system" ? "" : tag)}");
                var rLines = await AndroidTools.RunToolLines(adb, $"{pfx}reboot {(tag == "system" ? "" : tag)}", timeout: TimeSpan.FromSeconds(15));
                LogLines($"adb reboot {tag}", rLines);
            }
            else
            {
                var fb = AndroidTools.ToolPath("fastboot.exe"); if (fb is null) return;
                var pfx = $"-s {_serial} ";
                FlashStatusText.Text = $"重启至 {targetName}...";
                Logs.Log("info", $"> fastboot {pfx}reboot {(tag == "system" ? "" : tag)}");
                var rLines = await AndroidTools.RunToolLines(fb, $"{pfx}reboot {(tag == "system" ? "" : tag)}", timeout: TimeSpan.FromSeconds(15));
                LogLines($"reboot {tag}", rLines);
            }
            FlashStatusText.Text = "已发送";
            Logs.Log("ok", "[+] 重启命令已发送");
        }
        catch (Exception ex)
        {
            FlashStatusText.Text = $"重启失败: {ex.Message}";
            Logs.Log("err", $"[-] 重启失败: {ex.Message}");
        }
        finally { SetBusy(false); }
    }

    private static string FmtSize(long b) => b < 1024 ? $"{b} B" : b < 1048576 ? $"{b / 1024.0:F1} KB" : b < 1073741824 ? $"{b / 1048576.0:F1} MB" : $"{b / 1073741824.0:F1} GB";

    private void LogLines(string command, List<string> lines)
    {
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
}
