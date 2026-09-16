using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using RomExtractor.Services;
using Windows.ApplicationModel.DataTransfer;

namespace RomExtractor.Pages;

public sealed partial class LinksPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private CancellationTokenSource? _cts;
    private string? _currentDlUrl;
    private readonly DispatcherQueue _queue;
    private List<RomExtractor.Services.RomVersion> _versionItems = new();
    private bool _suppressVersionSelect;

    public List<RomExtractor.Services.RomVersion> VersionItems => _versionItems;

    public LinksPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        foreach (var item in RegionBox.Items)
        {
            if ((item as ComboBoxItem)?.Tag as string == "china")
            {
                RegionBox.SelectedItem = item;
                break;
            }
        }
        if (RegionBox.SelectedIndex < 0) RegionBox.SelectedIndex = 1;
        TypeBox.SelectedIndex = 0;
        _ = AutoDetectDeviceAsync();
    }

    private void SelectType(string tag)
    {
        for (var i = 0; i < TypeBox.Items.Count; i++)
        {
            if ((TypeBox.Items[i] as ComboBoxItem)?.Tag as string == tag)
            {
                TypeBox.SelectedIndex = i;
                break;
            }
        }
    }

    private async Task<string?> DetectDeviceTypeAsync()
    {
        try
        {
            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is not null)
            {
                var lines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(30));
                // 只有真正处于 recovery/sideload 状态才切卡刷包，正常开机的 "device" 状态不算
                if (lines.Any(l => l.Contains('\t') &&
                    (l.Contains("recovery", StringComparison.OrdinalIgnoreCase) ||
                     l.Contains("sideload", StringComparison.OrdinalIgnoreCase))))
                {
                    return "recovery";
                }
            }
            var fb = AndroidTools.ToolPath("fastboot.exe");
            if (fb is not null)
            {
                var lines = await AndroidTools.RunToolLines(fb, "devices", timeout: TimeSpan.FromSeconds(30));
                if (lines.Any(l => l.Contains("fastboot", StringComparison.OrdinalIgnoreCase) &&
                    !l.StartsWith("List", StringComparison.OrdinalIgnoreCase)))
                {
                    return "fastboot";
                }
            }
        }
        catch
        {
            // 工具缺失/无法运行时静默，保持手动选择
        }
        return null;
    }

    private async Task AutoDetectDeviceAsync()
    {
        var t = await DetectDeviceTypeAsync();
        if (t is null)
        {
            StatusText.Text = "未检测到设备 · 连接手机（recovery/fastboot）后会自动切换包类型";
            return;
        }
        SelectType(t);
        StatusText.Text = t == "recovery"
            ? "已自动检测到 ADB 设备（recovery）· 已切换为卡刷包"
            : "已自动检测到 fastboot 设备 · 已切换为线刷包";
    }

    private void OnFieldChanged(object sender, RoutedEventArgs e)
    {
        if (GoButton is null) return;
        GoButton.IsEnabled = !string.IsNullOrWhiteSpace(DeviceBox.Text);
    }

    private void OnComboFieldChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GoButton is null) return;
        GoButton.IsEnabled = !string.IsNullOrWhiteSpace(DeviceBox.Text);
    }

    private async void OnGo(object sender, RoutedEventArgs e)
    {
        var device = DeviceBox.Text.Trim();
        if (device.Length == 0) return;

        var region = (RegionBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "global";
        var type = (TypeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "recovery";

        StatusText.Text = "正在匹配机型…";
        GoButton.IsEnabled = false;
        try
        {
            var (similarModels, selectedDevice) = await QuickSearchAsync(device, region, type);

            // 没匹配到任何机型时，别弹空选择框，直接给出提示
            if (string.IsNullOrWhiteSpace(selectedDevice) && similarModels.Count == 0)
            {
                StatusText.Text = $"未找到机型「{device}」· 请尝试机型代号（如 zorn / k60）、完整型号，或粘贴 xiaomirom.com 的 ROM 页面 URL";
                Logs.Log("warn", $"[!] 未匹配到机型: {device}");
                return;
            }

            var chosen = await ShowDevicePickerAsync(device, similarModels, selectedDevice, region, type);
            if (chosen is null) return;

            await SearchDeviceAsync(chosen, region, type);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"错误: {ex.Message}";
            Logs.Log("err", $"[-] {ex.Message}");
        }
        finally
        {
            GoButton.IsEnabled = true;
        }
    }

    private async Task<(List<string> similarModels, string selectedDevice)> QuickSearchAsync(string device, string region, string type)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        var (pool, selected) = await XiaomiSearch.QuickSearchAsync(device, region, type,
            msg => Logs.Log("info", msg), ct);

        // 纯数字关键词（如 "15"）做二次校验，剔除误匹配（Pad 5 / Redmi 10x 等）
        var filtered = pool.Where(m => XiaomiSearch.ModelMatches(m, device)).Distinct().Take(12).ToList();
        if (filtered.Count == 0) filtered = pool.Take(12).ToList(); // 校验失败则保持原样，避免误伤
        if (filtered.Count == 0 && !string.IsNullOrWhiteSpace(selected))
            filtered = new List<string> { selected };

        var chosen = filtered.Count > 0 ? filtered[0] : selected;
        return (filtered, chosen);
    }

    private async Task SearchDeviceAsync(string device, string region, string type)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        GoButton.IsEnabled = false;
        MirrorPlaceholder.Visibility = Visibility.Visible;
        MirrorList.Items.Clear();
        MirrorList.Visibility = Visibility.Collapsed;
        SendBtn.Visibility = Visibility.Collapsed;
        DlBtn.Visibility = Visibility.Collapsed;
        CopyMirrorBtn.Visibility = Visibility.Collapsed;
        StatusText.Text = "搜索中…";
        Logs.Clear();
        Logs.Log("info", "[*] 开始解析…");

        try
        {
            var versions = await XiaomiSearch.GetVersionsAsync(device, region, type,
                msg => Logs.Log("info", msg), ct);

            _versionItems.Clear();
            foreach (var v in versions)
                _versionItems.Add(v);
            _suppressVersionSelect = true;
            VersionList.ItemsSource = _versionItems.ToList();
            VersionList.SelectedItem = null;
            _suppressVersionSelect = false;

            if (versions.Count == 0)
            {
                StatusText.Text = "未找到版本";
                Logs.Log("warn", "[!] 未找到版本");
            }
            else
            {
                StatusText.Text = $"共 {versions.Count} 个版本，点击版本加载直链";
                Logs.Log("ok", $"[+] 共 {versions.Count} 个版本");
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消";
            Logs.Log("warn", "[!] 已取消");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"错误: {ex.Message}";
            Logs.Log("err", $"[-] {ex.Message}");
        }
        finally
        {
            GoButton.IsEnabled = true;
        }
    }

    private static string FormatModelName(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;

        var (main, extraCount) = SplitMultiModel(raw);
        if (extraCount == 0) return main;

        var parts = raw.Split('-', StringSplitOptions.RemoveEmptyEntries);
        var codename = parts.Length > 0 ? FormatParts(new[] { parts[^1] }) : "";
        return string.IsNullOrEmpty(codename)
            ? $"{main} 等{extraCount + 1}款"
            : $"{main} 等{extraCount + 1}款 ({codename})";
    }

    private static string FormatParts(IEnumerable<string> parts) =>
        string.Join(" ", parts.Select(p => p.Length > 0 ? char.ToUpper(p[0]) + p[1..] : p));

    private static readonly HashSet<string> BrandKeywords = new(StringComparer.OrdinalIgnoreCase)
        { "xiaomi", "redmi", "poco", "blackshark", "redmii" };

    /// <summary>
    /// 把 slug 拆成 (主型号名, 额外机型数)。
    /// 多型号 slug 只显示第一个型号 + 「等N款」，不把所有型号名堆在一起。
    ///
    /// 拆分规则（token 对判断）：
    ///   - 第二个品牌关键词（poco/xiaomi 等）→ 从品牌处拆
    ///   - token[i] 以数字开头 且 token[i+1] 以字母开头 → 新型号边界
    ///     例：15c → 5g（同型号）,  15r → 5g（新型号）,  15 → 5g（同型号）
    ///
    ///   redmi-15c-5g-15r-5g-tornado → ("Redmi 15c", 1)  → 显示 "Redmi 15c 等2款 (Tornado)"
    ///   redmi-note-14-pro-5g-poco-x7-malachite → ("Redmi Note 14 Pro 5g", 1)
    ///   redmi-note-15-5g-kunzite → ("Redmi Note 15 5g (Kunzite)", 0)
    /// </summary>
    /// <summary>网络后缀（4g/5g/4gf…），不算型号。</summary>
    private static bool IsNetworkSuffix(string t) =>
        Regex.IsMatch(t, @"^[45]g", RegexOptions.IgnoreCase);

    /// <summary>型号 token：含数字且非网络后缀（如 15c、15r、r70m、a7、m7）。
    /// 纯单个数字（如 Pad 5 Pro 中的 "5"、Note 9 中的 "9"）视为代际/尺寸，不算独立型号。</summary>
    private static bool IsModelToken(string t)
    {
        if (IsNetworkSuffix(t)) return false;
        if (!t.Any(char.IsDigit)) return false;
        if (t.Length == 1 && char.IsDigit(t[0])) return false;
        return true;
    }

    private static (string main, int extraCount) SplitMultiModel(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return (raw, 0);
        var parts = raw.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1) return (raw, 0);

        var codename = parts[^1];
        var nameParts = parts[..^1];
        if (nameParts.Length == 0) return (raw, 0);

        int firstBrand = Array.FindIndex(nameParts, p => BrandKeywords.Contains(p));
        if (firstBrand < 0) firstBrand = 0;

        // 收集型号 token 下标
        var modelIdxs = new List<int>();
        for (int i = firstBrand; i < nameParts.Length; i++)
            if (IsModelToken(nameParts[i])) modelIdxs.Add(i);

        if (modelIdxs.Count <= 1)
        {
            // 单型号：完整名称 + 代号
            var main = FormatParts(nameParts);
            if (!string.IsNullOrEmpty(codename))
                main += $" ({FormatParts(new[] { codename })})";
            return (main, 0);
        }

        // 第二个品牌（作为分界，避免把 poco 归入主型号）
        int secondBrand = -1;
        for (int i = firstBrand + 1; i < nameParts.Length; i++)
        {
            if (BrandKeywords.Contains(nameParts[i])) { secondBrand = i; break; }
        }

        // 分界点 = 第二个型号 token；若中间出现别的品牌则提前到品牌处
        int boundary = modelIdxs[1];
        if (secondBrand >= 0 && secondBrand < boundary) boundary = secondBrand;

        var mainName = FormatParts(nameParts[..boundary]);
        int extraCount = modelIdxs.Count - 1;
        return (mainName, extraCount);
    }

    private static FrameworkElement BuildModelContent(string? model, bool isCurrent)
    {
        var prefix = isCurrent ? "✓  " : "";
        return new TextBlock { Text = prefix + FormatModelName(model ?? "") };
    }

    private async Task<string?> ShowDevicePickerAsync(string query, List<string> similarModels, string currentDevice, string region, string type)
    {
        var stackPanel = new StackPanel { Spacing = 8 };

        var infoText = new TextBlock
        {
            Text = $"即将搜索「{FormatModelName(currentDevice)}」的 {type} 固件（{region}）",
            FontSize = 14,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        };
        stackPanel.Children.Add(infoText);

        var allModels = new List<string> { currentDevice };
        allModels.AddRange(similarModels.Where(m => m != currentDevice));

        if (allModels.Count > 1)
        {
            var selectText = new TextBlock
            {
                Text = $"找到 {allModels.Count} 个相关机型，请选择：",
                FontSize = 13,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            };
            stackPanel.Children.Add(selectText);
        }

        var modelButtons = new List<Button>();
        string? selectedModel = currentDevice;

        foreach (var model in allModels)
        {
            var isCurrent = model == currentDevice;
            var btn = new Button
            {
                Content = BuildModelContent(model, isCurrent),
                Tag = model,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 8, 12, 8)
            };
            if (isCurrent)
            {
                btn.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            }
            btn.Click += (s, e) =>
            {
                selectedModel = model;
                foreach (var otherBtn in modelButtons)
                {
                    var otherModel = otherBtn.Tag as string;
                    var isSel = otherModel == model;
                    otherBtn.Style = (Style)Application.Current.Resources[
                        isSel ? "AccentButtonStyle" : "DefaultButtonStyle"];
                    otherBtn.Content = BuildModelContent(otherModel, isSel);
                }
            };
            modelButtons.Add(btn);
            stackPanel.Children.Add(btn);
        }

        var dialog = new ContentDialog
        {
            Title = "选择机型",
            Content = stackPanel,
            CloseButtonText = "取消",
            PrimaryButtonText = "确认搜索",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
            return selectedModel;
        return null;
    }

    private async void OnVersionSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressVersionSelect) return;
        if (VersionList.SelectedItem is not RomVersion item) return;
        _currentDlUrl = item.DlUrl;
        MirrorPlaceholder.Visibility = Visibility.Collapsed;
        MirrorList.Visibility = Visibility.Visible;
        MirrorList.Items.Clear();
        SendBtn.Visibility = Visibility.Collapsed;
        DlBtn.Visibility = Visibility.Collapsed;
        CopyMirrorBtn.Visibility = Visibility.Collapsed;
        StatusText.Text = $"加载 {item.Version} 的直链…";
        Logs.Log("info", $"[*] 加载直链: {item.Version}");

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            var mirrors = await RomUrlTools.ResolveMirrorsAsync(_currentDlUrl!,
                msg => Logs.Log("info", msg), ct, item.IsRecovery);
            foreach (var m in mirrors) MirrorList.Items.Add(m);
            var isFastboot = item.Kind == "fastboot";
            SendBtn.Visibility = mirrors.Count > 0 && !isFastboot ? Visibility.Visible : Visibility.Collapsed;
            DlBtn.Visibility = mirrors.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            CopyMirrorBtn.Visibility = DlBtn.Visibility;
            StatusText.Text = mirrors.Count > 0
                ? (isFastboot
                    ? $"共 {mirrors.Count} 个镜像（线刷包不可提取），点选一个后复制/下载"
                    : $"共 {mirrors.Count} 个镜像，点选一个后发送/复制/下载")
                : "未找到直链";
            Logs.Log("ok", $"[+] 共 {mirrors.Count} 个镜像");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"错误: {ex.Message}";
            Logs.Log("err", $"[-] {ex.Message}");
        }
    }

    private void OnMirrorSelected(object sender, SelectionChangedEventArgs e)
    {
        var has = MirrorList.SelectedItem is not null;
        SendBtn.IsEnabled = has;
        CopyMirrorBtn.IsEnabled = has;
    }

    private void OnSendToExtract(object sender, RoutedEventArgs e)
    {
        if (MirrorList.SelectedItem is not string url || url.Trim().Length == 0) return;
        App.PendingUrl = url.Trim();
        (App.MainWindowInstance as MainWindow)?.GoToExtract();
    }

    private async void OnAddDownload(object sender, RoutedEventArgs e)
    {
        if (MirrorList.SelectedItem is not string url || url.Trim().Length == 0) return;
        var added = await DownloadManager.ShowAddDialogAsync(XamlRoot, url.Trim(), _queue);
        if (!added)
        {
            StatusText.Text = "该链接已在下载管理中";
            return;
        }
        StatusText.Text = "已添加到下载管理";
        (App.MainWindowInstance as MainWindow)?.GoToDownloads();
    }

    private static void CopyToClipboard(string text)
    {
        var dp = new DataPackage();
        dp.SetText(text);
        Clipboard.SetContent(dp);
    }

    private void OnCopyMirror(object sender, RoutedEventArgs e)
    {
        if (MirrorList.SelectedItem is not string url || url.Trim().Length == 0) return;
        CopyToClipboard(url.Trim());
        StatusText.Text = "已复制直链";
        Logs.Log("ok", $"[+] 已复制直链: {url.Trim()}");
    }

    private void OnVersionFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VersionList is null) return;
        if (VersionFilterBox.SelectedItem is not ComboBoxItem item) return;
        var filter = item.Tag as string;

        IEnumerable<RomExtractor.Services.RomVersion> filtered = _versionItems;
        if (filter == "Stable")
            filtered = _versionItems.Where(v => v.Type == RomExtractor.Services.VersionType.Stable);
        else if (filter == "Dev")
            filtered = _versionItems.Where(v => v.Type == RomExtractor.Services.VersionType.Dev);

        _suppressVersionSelect = true;
        VersionList.ItemsSource = filtered.ToList();
        VersionList.SelectedItem = null;
        _suppressVersionSelect = false;
    }
}
