using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using RomExtractor.Pages;
using RomExtractor.Services;
using System.Runtime.InteropServices;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace RomExtractor;

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetClassLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private const uint WM_SETICON = 0x0080;
    private const int ICON_SMALL = 0;
    private const int ICON_BIG = 1;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const int GCLP_HICON = -14;
    private const int GCLP_HICONSM = -34;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_FRAMECHANGED = 0x0020;

    private static readonly Dictionary<string, Type> Pages = new()
    {
        ["deviceinfo"] = typeof(DeviceInfoPage),
        ["scrcpy"] = typeof(ScrcpyPage),
        ["links"] = typeof(LinksPage),
        ["extract"] = typeof(ExtractPage),
        ["patch"] = typeof(PatchPage),
        ["downloads"] = typeof(DownloadPage),
        ["flash"] = typeof(FlashPage),
        ["edl"] = typeof(EdlPage),
        ["fastboot_flash"] = typeof(FastbootFlashPage),
        ["fastboot_read"] = typeof(FastbootReadPage),
        ["apps"] = typeof(AppsPage),
        ["filemanager"] = typeof(FileManagerPage),
        ["abk"] = typeof(AbkPage),
        ["settings"] = typeof(SettingsPage),
    };

    public static string? SelectedSerial { get; private set; }
    public static event Action<string?>? SelectedSerialChanged;
    public static RomExtractor.Controls.LogView? GlobalLogs { get; private set; }

    public MainWindow()
    {
        InitializeComponent();
        GlobalLogs = GlobalLogBox;
        Title = "Little Tao Cat Mi Flash Tool";
        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        SetWindowIcon();

        Nav.IsPaneOpen = true;
        Nav.PaneClosing += (_, e) => e.Cancel = true;

        // NavigationView 模板实例化时机不定（冷启动可能晚于 Loaded+延迟），挂 LayoutUpdated 持续重试；
        // _paneHolderCollapsed 短路后每次布局事件只剩一个 bool 判断，无开销
        Nav.LayoutUpdated += CollapsePaneButtonHolder;

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
        if (appWindow is not null)
        {
            appWindow.TitleBar.ButtonHoverBackgroundColor = ColorHelper.FromArgb(80, 255, 255, 255);
            try
            {
                var iconPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));
                if (System.IO.File.Exists(iconPath))
                {
                    appWindow.SetIcon(iconPath);
                }
            }
            catch { }
        }

        Nav.SelectionChanged += (_, e) =>
        {
            if (e.SelectedItem is not NavigationViewItem nvi) return;
            var tag = nvi.Tag?.ToString();
            try { EncryptedLogger.Log("INFO", "NavChanged", $"tag={tag}, item={nvi.Content}"); } catch { }
            if (_prewarming) _userNavigating = true; // 预热进行中用户点了侧边栏 → 中止预热让位
            if (tag != null && Pages.TryGetValue(tag, out var page))
            {
                try { EncryptedLogger.Log("INFO", "Navigate", $"page={page.Name}"); } catch { }
                ContentFrame.Navigate(page, null, new EntranceNavigationTransitionInfo());
            }
            // 设置页面隐藏日志框
            GlobalLogBox.Visibility = tag == "settings" ? Visibility.Collapsed : Visibility.Visible;
        };
        ContentFrame.NavigationFailed += (_, e) =>
        {
            try { CrashLog.WriteException("NavFailed", e.Exception); } catch { }
            e.Handled = true;
        };
        // 菜单已分组，MenuItems[0] 不再是 NavigationViewItem（可能是分组标题），必须按类型取
        var initialItem = Nav.MenuItems.OfType<NavigationViewItem>()
            .FirstOrDefault(x => x.Tag?.ToString() == "deviceinfo")
            ?? Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault();
        Nav.SelectedItem = initialItem;
        if (initialItem is null)
        {
            ContentFrame.Navigate(typeof(DeviceInfoPage), null, new EntranceNavigationTransitionInfo());
        }

        LoadSavedTheme();
        StartSystemThemeListener();

        ContentFrame.Navigated += (_, _) =>
        {
        };

        ContentFrame.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.F5)
            {
                RefreshGlobalDeviceBox();
            }
                else if (e.Key == Windows.System.VirtualKey.Escape)
                {
                    if (ContentFrame.CanGoBack)
                    {
                        ContentFrame.GoBack(new EntranceNavigationTransitionInfo());
                    }
                }
        };

        DeviceMonitor.StartAutoPolling();
        DeviceMonitor.DevicesChanged += () =>
        {
            try { DispatcherQueue.TryEnqueue(() => { RefreshGlobalDeviceBox(); UpdateSidebarFromMonitor(); }); } catch { }
        };
        RefreshGlobalDeviceBox();
    }

    private void SetWindowIcon()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
            if (appWindow is null) return;

            var iconPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));
            if (!System.IO.File.Exists(iconPath)) return;

            appWindow.SetIcon(iconPath);

            var hIcon = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 0, 0, LR_LOADFROMFILE);
            if (hIcon != IntPtr.Zero)
            {
                SetClassLongPtr(hwnd, GCLP_HICON, hIcon);
                SetClassLongPtr(hwnd, GCLP_HICONSM, hIcon);
                SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_BIG, hIcon);
                SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_SMALL, hIcon);
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
            }
        }
        catch { }
    }

    private void LoadSavedTheme()
    {
        try
        {
            var theme = AppSettings.GetString("Theme");
            if (theme is null) return;
            if (Content is FrameworkElement fe)
            {
                fe.RequestedTheme = theme switch
                {
                    "light" => ElementTheme.Light,
                    "dark" => ElementTheme.Dark,
                    _ => ElementTheme.Default
                };
            }
        }
        catch { }
    }

    private void StartSystemThemeListener()
    {
        try
        {
            var uiSettings = new UISettings();
            uiSettings.ColorValuesChanged += (_, _) =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        var theme = AppSettings.GetString("Theme");
                        if (theme != "default") return;

                        if (Content is FrameworkElement fe)
                        {
                            fe.RequestedTheme = ElementTheme.Default;
                        }
                    }
                    catch { }
                });
            };
        }
        catch { }
    }

    private static FrameworkElement? FindElement(DependencyObject parent, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement fe && fe.Name == name) return fe;
            var result = FindElement(child, name);
            if (result != null) return result;
        }
        return null;
    }

    /// <summary>
    /// 压缩 NavigationView 窗格顶部：折叠返回/汉堡按钮占位行（ButtonHolderGrid）及其父行
    /// （PaneToggleButtonGrid，40px），清各容器顶部 margin/padding——否则品牌与菜单之间隔着空白。
    /// 模板各部分实例化时机不定，按元素各自重试（各自标志短路），全部完成后再停。
    /// </summary>
    private bool _holderCollapsed, _paneMarginCleared, _menuPaddingCleared;
    private Microsoft.UI.Xaml.Controls.Grid? _paneContentGridCache;

    /// <summary>LayoutUpdated 每次布局都会来（列表滚动时频率很高），缓存窗格 Grid 避免每次全树 FindElement；
    /// 模板重实例化时旧元素 Parent 会变 null，那时再重找。</summary>
    private Microsoft.UI.Xaml.Controls.Grid? PaneContentGrid()
    {
        var g = _paneContentGridCache;
        if (g is not null && g.Parent is not null) return g;
        g = FindElement(Nav, "PaneContentGrid") as Microsoft.UI.Xaml.Controls.Grid;
        _paneContentGridCache = g;
        return g;
    }

    private void CollapsePaneButtonHolder(object sender, object e)
    {
        try
        {
            // 真凶：PaneContentGrid 第 2 行定义 MinHeight=40（= PaneToggleButtonHeight），
            // 行内按钮全部折叠后它仍把行撑在 40px。NavigationView 内部（模板应用、显示模式
            // 更新）会反复把它写回，只清一次会被打回——挂在 LayoutUpdated 上每次布局事件
            // 重新压平，稳定后只是两个属性读，开销可忽略。
            var paneContent = PaneContentGrid();
            if (paneContent is not null && paneContent.RowDefinitions.Count > 2 &&
                (paneContent.RowDefinitions[2].MinHeight != 0 || paneContent.RowDefinitions[2].Height.Value != 0))
            {
                paneContent.RowDefinitions[2].Height = new GridLength(0);
                paneContent.RowDefinitions[2].MinHeight = 0;
            }

            if (!_holderCollapsed)
            {
                var holder = FindElement(Nav, "ButtonHolderGrid");
                if (holder is not null)
                {
                    if (holder.Visibility is not Visibility.Collapsed)
                        holder.Visibility = Visibility.Collapsed;
                    if (holder.Parent is FrameworkElement parentGrid &&
                        parentGrid.Visibility is not Visibility.Collapsed)
                        parentGrid.Visibility = Visibility.Collapsed;

                    // 行 2 里还有个模板无名 Grid 包着按钮们，一并折叠（视觉状态按名字定位，够不着无名元素）
                    if (paneContent is not null)
                    {
                        foreach (var child in paneContent.Children.OfType<FrameworkElement>())
                        {
                            if (child is Microsoft.UI.Xaml.Controls.Grid g &&
                                string.IsNullOrEmpty(child.GetValue(Microsoft.UI.Xaml.FrameworkElement.NameProperty) as string) &&
                                Microsoft.UI.Xaml.Controls.Grid.GetRow(g) == 2)
                            {
                                g.Visibility = Visibility.Collapsed;
                                g.Height = 0;
                            }
                        }
                    }
                    _holderCollapsed = true;
                }
            }

            if (!_paneMarginCleared && paneContent is not null)
            {
                var m = paneContent.Margin;
                paneContent.Margin = new Thickness(m.Left, 0, m.Right, m.Bottom);
                _paneMarginCleared = true;
            }

            // 菜单宿主及其外层 ScrollViewer 的顶部内边距都可能晚于首次布局才就绪，各自持续重试
            if (!_menuPaddingCleared)
            {
                var menu = FindElement(Nav, "MenuItemsHost") as ListView;
                if (menu is not null)
                {
                    menu.Padding = new Thickness(menu.Padding.Left, 0, menu.Padding.Right, Math.Max(menu.Padding.Bottom, 4));
                    if (menu.Parent is FrameworkElement sv)
                    {
                        var sm = sv.Margin;
                        if (sm.Top > 0) sv.Margin = new Thickness(sm.Left, 0, sm.Right, sm.Bottom);
                        if (sv is Microsoft.UI.Xaml.Controls.Control sc && sc.Padding.Top > 0)
                            sc.Padding = new Thickness(sc.Padding.Left, 0, sc.Padding.Right, sc.Padding.Bottom);
                    }
                    _menuPaddingCleared = true;
                }
            }
        }
        catch { }
    }

    private void OnNavLoaded(object sender, RoutedEventArgs e)
    {
        PrewarmPages();
    }

    private static bool _prewarming;
    private bool _userNavigating;

    /// <summary>预热进行中：页面被构造/导航但用户在别处，页面内的"自动动作"应跳过（如 ABK 自动登录）。</summary>
    public static bool IsPrewarming => _prewarming;

    /// <summary>
    /// 页面预热：NavigationCacheMode=Required 只缓存"访问过"的页面，每个页面第一次点进去
    /// 才构造 XAML 树 + 跑加载逻辑——首次进每页必卡一下，切换动画叠在构造卡顿上就一顿一顿。
    /// 启动稳定后把内容区临时透明，悄悄把全部页面构造一遍塞进缓存，之后随便切都是即时响应。
    /// 逐页间隔 60ms 分摊 UI 线程；用户点侧边栏立即让位；结束后清空返回栈（Esc 不受污染）。
    /// </summary>
    private async void PrewarmPages()
    {
        await Task.Delay(1500); // 先让首屏稳定（设备检测、主题加载）
        if (_userNavigating) return;
        _prewarming = true;
        try
        {
            var currentTag = (Nav.SelectedItem as NavigationViewItem)?.Tag?.ToString();
            var currentType = currentTag is not null && Pages.TryGetValue(currentTag, out var t) ? t : null;

            ContentFrame.Opacity = 0;
            ContentFrame.IsHitTestVisible = false;
            foreach (var page in Pages.Values.Distinct())
            {
                if (_userNavigating) break;
                if (page == currentType) continue;
                ContentFrame.Navigate(page, null, new SuppressNavigationTransitionInfo());
                await Task.Delay(60);
            }
            if (!_userNavigating && currentType is not null)
                ContentFrame.Navigate(currentType, null, new SuppressNavigationTransitionInfo());
        }
        catch { }
        finally
        {
            _prewarming = false;
            ContentFrame.Opacity = 1;
            ContentFrame.IsHitTestVisible = true;
            try { ContentFrame.BackStack.Clear(); } catch { }
            try { EncryptedLogger.Log("INFO", "Prewarm", "pages cached"); } catch { }
        }
    }

    public void GoToExtract() => Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(x => x.Tag?.ToString() == "extract");
    public void GoToDownloads() => Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(x => x.Tag?.ToString() == "downloads");
    public void GoToAbk() => Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(x => x.Tag?.ToString() == "abk");
    public void GoToPatch() => Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(x => x.Tag?.ToString() == "patch");

    public void UpdateSidebarDevice(string status, string codename, string blStatus, string abSlot)
    {
        SidebarStatus.Text = string.IsNullOrEmpty(status) ? "-" : status;
        SidebarCodename.Text = string.IsNullOrEmpty(codename) ? "-" : codename;
        SidebarBlStatus.Text = string.IsNullOrEmpty(blStatus) ? "-" : blStatus;
        SidebarAbSlot.Text = string.IsNullOrEmpty(abSlot) ? "-" : abSlot;
    }

    private string? _lastDeviceKey;
    private bool _suppressDeviceSelection;
    private void RefreshGlobalDeviceBox()
    {
        var devices = DeviceMonitor.Devices;
        var currentKey = string.Join(",", devices.Select(d => d.Serial));

        if (currentKey == _lastDeviceKey) return;
        _lastDeviceKey = currentKey;
        try { EncryptedLogger.Log("INFO", "设备列表更新", $"devices={devices.Count}, selected={SelectedSerial}"); } catch { }

        _suppressDeviceSelection = true;

        // 增量更新：只添加新设备、移除断开的设备，不整体清空重建
        var existingSerials = new HashSet<string>();
        for (int i = GlobalDeviceBox.Items.Count - 1; i >= 0; i--)
        {
            if (GlobalDeviceBox.Items[i] is ComboBoxItem ci && ci.Tag is string s)
            {
                if (devices.Any(d => d.Serial == s))
                    existingSerials.Add(s);
                else
                    GlobalDeviceBox.Items.RemoveAt(i);
            }
        }

        foreach (var (serial, mode) in devices)
        {
            if (existingSerials.Contains(serial)) continue;
            var item = new ComboBoxItem
            {
                Content = $"{DeviceMonitor.GetDisplayName(serial, mode)} · {mode}",
                Tag = serial,
                FontSize = 12
            };
            GlobalDeviceBox.Items.Add(item);
        }

        if (devices.Count == 0)
        {
            GlobalDeviceStatus.Text = "未连接";
            GlobalDeviceBox.SelectedIndex = -1;
            var changed = SelectedSerial != null;
            SelectedSerial = null;
            _suppressDeviceSelection = false;
            if (changed) SelectedSerialChanged?.Invoke(null);
            return;
        }

        GlobalDeviceStatus.Text = $"已连接 {devices.Count} 台设备";

        // 保持当前选中（如果还在列表中），否则选第一个
        var currentSel = GlobalDeviceBox.SelectedItem as ComboBoxItem;
        var currentTag = currentSel?.Tag as string;
        var target = devices.Any(d => d.Serial == currentTag) ? currentTag : devices[0].Serial;

        for (int i = 0; i < GlobalDeviceBox.Items.Count; i++)
        {
            if (GlobalDeviceBox.Items[i] is ComboBoxItem ci && ci.Tag as string == target)
            {
                GlobalDeviceBox.SelectedIndex = i;
                var prev = SelectedSerial;
                SelectedSerial = target;
                _suppressDeviceSelection = false;
                if (prev != target) SelectedSerialChanged?.Invoke(target);
                return;
            }
        }
        GlobalDeviceBox.SelectedIndex = 0;
        var prev2 = SelectedSerial;
        SelectedSerial = devices[0].Serial;
        _suppressDeviceSelection = false;
        if (prev2 != devices[0].Serial) SelectedSerialChanged?.Invoke(devices[0].Serial);
    }

    private void RefreshGlobalDeviceBoxDisplay()
    {
        foreach (var item in GlobalDeviceBox.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is string serial)
            {
                var devices = DeviceMonitor.Devices;
                var dev = devices.FirstOrDefault(d => d.Serial == serial);
                if (!string.IsNullOrEmpty(dev.Mode))
                    item.Content = $"{DeviceMonitor.GetDisplayName(serial, dev.Mode)} · {dev.Mode}";
            }
        }
    }

    private void UpdateSidebarFromMonitor()
    {
        var serial = DeviceMonitor.ActiveSerial;
        var mode = DeviceMonitor.ActiveMode;
        if (string.IsNullOrEmpty(serial) && DeviceMonitor.Devices.Count > 0)
        {
            serial = DeviceMonitor.Devices[0].Serial;
            mode = DeviceMonitor.Devices[0].Mode;
        }
        if (string.IsNullOrEmpty(serial))
        {
            UpdateSidebarDevice("未连接", "-", "-", "-");
        }
        else if (DeviceMonitor.IsFastbootMode(mode))
        {
            UpdateSidebarDevice(mode == "FastbootD" ? "FastbootD 已连接" : "Fastboot 已连接",
                DeviceMonitor.Codename, DeviceMonitor.BlStatus, DeviceMonitor.AbSlot);
            RefreshGlobalDeviceBoxDisplay();
        }
        else if (DeviceMonitor.Codename == "-")
        {
            // 缓存为空，先显示连接状态，再异步读取详情
            UpdateSidebarDevice("ADB 已连接", "-", "-", "-");
            _ = ReadSidebarDeviceInfoAsync(serial);
        }
        else
        {
            UpdateSidebarDevice("ADB 已连接", DeviceMonitor.Codename, DeviceMonitor.BlStatus, DeviceMonitor.AbSlot);
        }
    }

    private async Task ReadSidebarDeviceInfoAsync(string serial)
    {
        try
        {
            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is null) return;
            var ct = CancellationToken.None;

            // 并行读取品牌、型号、代号、BL状态、A/B槽位
            var brandTask = ReadPropAsync(adb, serial, "ro.product.brand", ct);
            var modelTask = ReadPropAsync(adb, serial, "ro.product.model", ct);
            var codenameTask = ReadPropAsync(adb, serial, "ro.product.device", ct);
            var blTask = ReadBlStatusForSidebarAsync(adb, serial, ct);
            var abTask = ReadAbSlotForSidebarAsync(adb, serial, ct);

            await Task.WhenAll(brandTask, modelTask, codenameTask, blTask, abTask);

            var brand = brandTask.Result;
            var model = modelTask.Result;
            var codename = codenameTask.Result;
            var bl = blTask.Result;
            var ab = abTask.Result;

            // 更新 DeviceMonitor 缓存
            DeviceMonitor.SetInfo(codename, bl, ab);
            DeviceMonitor.SetDeviceName(serial, brand, model, codename);

            // 更新设备选择器显示名
            DispatcherQueue.TryEnqueue(() => RefreshGlobalDeviceBoxDisplay());

            // 更新侧边栏
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateSidebarDevice("ADB 已连接", codename, bl, ab);
            });
        }
        catch { }
    }

    private async Task<string> ReadPropAsync(string adb, string serial, string prop, CancellationToken ct)
    {
        try
        {
            var lines = await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop {prop}", ct, TimeSpan.FromSeconds(3));
            var val = lines.FirstOrDefault()?.Trim() ?? "";
            return string.IsNullOrEmpty(val) ? "-" : val;
        }
        catch { return "-"; }
    }

    private async Task<string> ReadBlStatusForSidebarAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            // 小米系：ro.boot.flash.locked 1=已锁 0=已解锁
            var locked = (await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop ro.boot.flash.locked", ct, TimeSpan.FromSeconds(3)))
                .FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(locked))
                return locked == "1" ? "已上锁" : "已解锁";

            // 通用：ro.boot.vbmeta.device_state
            var state = (await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop ro.boot.vbmeta.device_state", ct, TimeSpan.FromSeconds(3)))
                .FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(state))
                return state == "locked" ? "已上锁" : "已解锁";

            // 兜底：ro.boot.verifiedbootstate
            var vbs = (await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop ro.boot.verifiedbootstate", ct, TimeSpan.FromSeconds(3)))
                .FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(vbs))
                return vbs == "locked" ? "已上锁" : "已解锁";

            return "-";
        }
        catch { return "-"; }
    }

    private async Task<string> ReadAbSlotForSidebarAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            var slot = (await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop ro.boot.slot_suffix", ct, TimeSpan.FromSeconds(3)))
                .FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(slot))
                return slot;

            var ab = (await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop ro.build.ab_update", ct, TimeSpan.FromSeconds(3)))
                .FirstOrDefault()?.Trim();
            if (ab == "true")
                return "A/B";

            return "-";
        }
        catch { return "-"; }
    }

    private void OnGlobalDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDeviceSelection) return;
        if (GlobalDeviceBox.SelectedItem is ComboBoxItem ci)
        {
            SelectedSerial = ci.Tag as string;
        }
        else if (GlobalDeviceBox.SelectedValue is string sv)
        {
            SelectedSerial = sv;
        }
        else
        {
            SelectedSerial = DeviceMonitor.Devices.FirstOrDefault().Serial;
        }
        try { EncryptedLogger.Log("INFO", "用户切换设备", $"serial={SelectedSerial}"); } catch { }
        SelectedSerialChanged?.Invoke(SelectedSerial);
    }

    private async void AboutBtn_Click(object sender, RoutedEventArgs e)
    {
        var scroll = new ScrollViewer { MaxHeight = 500 };
        var stack = new StackPanel { Spacing = 6 };

        // 标题
        stack.Children.Add(new TextBlock
        {
            Text = "Little Tao Cat Mi Flash Tool",
            FontSize = 24,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 2)
        });
        stack.Children.Add(new TextBlock
        {
            Text = "Little Tao Cat Mi Flash Tool — RomExtractor",
            FontSize = 14,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"版本 {System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0"} — {DateTime.Now.Year}",
            FontSize = 12,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
        });

        AddSeparator(stack);

        // 项目简介
        AddHeader(stack, "项目简介");
        AddText(stack, "一个面向小米手机用户的 WinUI 3 安卓工具箱，集成 ADB/Fastboot/scrcpy 等工具，");
        AddText(stack, "提供设备检测、固件刷写、分区读取、Root 专区、投屏控制、文件管理等实用功能。");
        AddText(stack, "便携版随带版本自身无需安装 .NET 运行时即可使用。");

        AddSeparator(stack);

        // 技术栈
        AddHeader(stack, "技术栈");
        AddText(stack, $"· WinUI 3 + Windows App SDK {WindowsAppSdkVersion()}");
        AddText(stack, "· .NET 8 (Self-Contained)");
        AddText(stack, "· C# + XAML");
        AddText(stack, "· Inno Setup 安装打包");

        AddSeparator(stack);

        // 核心功能
        AddHeader(stack, "核心功能");
        var features = new[]
        {
            ("设备检测", "ADB 检测设备、设备信息、驱动安装等在线工具集成"),
            ("投屏控制", "scrcpy 投屏/录制投屏、支持按键映射"),
            ("链接解析", "小米固件直链解析"),
            ("取包工具", "云端获取分区工具 (boot/system 等)"),
            ("Root 专区", "boot/init_boot 修补注入 Magisk/KernelSU"),
            ("断点下载", "多线程断点续传 + 全速下载"),
            ("小米线刷", "fastboot 刷机 (镜像版/增量版 sideload)"),
            ("Fastboot 分区读写", "自定义 fastboot 分区执行擦除/刷写/读取"),
            ("应用管理", "APK 安装/卸载/提取/悬浮"),
            ("文件管理", "适配内上传/下载手机文件"),
            ("超级提取", "payload.bin / super.img 提取内核"),
            ("AnyBase Kernel", "云端构建内核"),
        };
        foreach (var (name, desc) in features)
        {
            AddText(stack, $"— {name}：{desc}");
        }

        AddSeparator(stack);

        // 内置工具
        AddHeader(stack, "内置工具");
        AddText(stack, "· scrcpy — Android 屏幕投屏工具");
        AddText(stack, "· fastboot — Android 刷机工具");

        AddSeparator(stack);

        // 开源致谢
        AddHeader(stack, "开源致谢");
        AddText(stack, "NuGet 依赖：");
        AddCredit(stack, "Microsoft.WindowsAppSDK (MIT) — Microsoft", "https://github.com/microsoft/WindowsAppSDK");
        AddCredit(stack, "System.Security.Cryptography.ProtectedData (MIT) — .NET", "https://github.com/dotnet/runtime");
        AddText(stack, "");
        AddText(stack, "下载引擎：");
        AddText(stack, "断点下载逻辑参考并移植 AB Download Manager (Apache-2.0)");
        AddCredit(stack, "AB Download Manager — amir1376", "https://github.com/amir1376/ab-download-manager");
        AddText(stack, "· 多请求分片逻辑 (PartSplitSupport) 适配多请求 Range 连接方式");
        AddText(stack, "");
        AddText(stack, "内置组件：");
        AddCredit(stack, "Android SDK Platform Tools v36.0.0 (Apache 2.0) — Google", "https://developer.android.com/tools/releases/platform-tools");
        AddCredit(stack, "scrcpy (Apache 2.0) — Genymobile", "https://github.com/Genymobile/scrcpy");
        AddCredit(stack, "FFmpeg (LGPL/GPL) — FFmpeg Project", "https://ffmpeg.org");
        AddCredit(stack, "SDL2 (zlib) — Sam Lantinga / SDL Team", "https://github.com/libsdl-org/SDL");
        AddCredit(stack, "SQLite3 (Public Domain) — D. Richard Hipp", "https://www.sqlite.org");
        AddCredit(stack, "e2fsprogs / mke2fs (GPLv2+) — Theodore Ts'o", "https://github.com/tytso/e2fsprogs");
        AddCredit(stack, "F2FS tools / make_f2fs (GPLv2) — Samsung Electronics", "https://android.googlesource.com/platform/external/f2fs-tools");
        AddCredit(stack, "libusb (LGPLv2.1)", "https://github.com/libusb/libusb");
        AddCredit(stack, "libwinpthread (LGPL) — MinGW", "https://sourceforge.net/projects/mingw-w64");
        AddText(stack, "");
        AddText(stack, "Root 相关：");
        AddCredit(stack, "Magisk / magiskboot (GPLv3) — topjohnwu", "https://github.com/topjohnwu/Magisk");
        AddText(stack, "· Magisk Alpha — 稳定性优化");
        AddCredit(stack, "Magisk Delta / KitsuneMagisk — 功能增强", "https://github.com/HuskyDG/MagiskDelta");
        AddCredit(stack, "KernelSU (GPLv3) — tiann", "https://github.com/tiann/KernelSU");
        AddCredit(stack, "SukiSU-Ultra (GPLv3) — KernelSU susfs 扩展支持", "https://github.com/SukiSU-Ultra/SukiSU-Ultra");
        AddCredit(stack, "ReSukiSU (GPLv3) — SukiSU 的 GKI 分支", "https://github.com/ReSukiSU/ReSukiSU");
        AddCredit(stack, "KernelPatch / APatch (GPLv2) — bmax121", "https://github.com/bmax121/KernelPatch");
        AddCredit(stack, "APatch — kptools 内核集成支持", "https://github.com/bmax121/APatch");
        AddText(stack, "");
        AddText(stack, "其他项目：");
        AddCredit(stack, "AnyBase Kernel (GPL-3.0) — xingguangcuican6666", "https://github.com/xingguangcuican6666/ABK_repo");
        AddCredit(stack, "AnyKernel3 (GPL-2.0) — osm0sis", "https://github.com/osm0sis/AnyKernel3");
        AddCredit(stack, "BoringSSL (ISC) — Google", "https://boringssl.googlesource.com/boringssl");
        AddCredit(stack, "Expat XML Parser (MIT)", "https://github.com/libexpat/libexpat");
        AddCredit(stack, "Brotli (MIT) — Brotli Authors", "https://github.com/google/brotli");
        AddCredit(stack, "ICU (Unicode License V3) — Unicode / IBM", "https://icu.unicode.org");

        AddSeparator(stack);

        // 许可证
        AddHeader(stack, "许可证");
        AddText(stack, "本项目以 MIT License 开源。");
        AddText(stack, "使用本项目内的第三方工具须遵循原始许可证。");
        AddText(stack, "完整项目见 LICENSE 文件。");

        AddSeparator(stack);

        // 免责声明
        AddHeader(stack, "免责声明");
        AddText(stack, "本工具仅供学习、研究使用。刷机有风险，操作请谨慎。");
        AddText(stack, "使用本工具造成的任何后果开发者不承担责任。");

        AddSeparator(stack);

        // 关于
        AddHeader(stack, "关于");
        AddText(stack, "胡桃小猫 — 一只猫化的往生堂堂主，古灵精怪，嘴硬心软。");
        AddText(stack, "原本是璃月港那位有个性的胡桃堂主，某天被自己炼的药变成了猫咪形态。");
        AddText(stack, "虽然外表是软萌小猫，但内心依然是那个爱说俏皮话的胡桃。");

        AddSeparator(stack);

        stack.Children.Add(new TextBlock
        {
            Text = $"© {DateTime.Now.Year} Little Tao Cat Mi Flash Tool — All Rights Reserved",
            FontSize = 11,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
            Margin = new Thickness(0, 4, 0, 0)
        });

        scroll.Content = stack;

        var dialog = new ContentDialog
        {
            Title = "关于 Little Tao Cat Mi Flash Tool",
            Content = scroll,
            CloseButtonText = "关闭",
            XamlRoot = Content.XamlRoot
        };

        await dialog.ShowAsync();
    }

    private static void AddHeader(StackPanel stack, string text)
    {
        stack.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, 2, 0, 2)
        });
    }

    private static void AddText(StackPanel stack, string text)
    {
        stack.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
    }

    /// <summary>读取实际随程序部署的 Windows App SDK 运行时版本，避免关于页写死版本号说谎。</summary>
    private static string WindowsAppSdkVersion()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Microsoft.WindowsAppRuntime.Bootstrap.dll");
            if (File.Exists(path))
            {
                var ver = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion;
                if (!string.IsNullOrWhiteSpace(ver))
                {
                    var parts = ver.Split('.');
                    return parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : ver;
                }
            }
        }
        catch { }
        return "1.6";
    }

    private static void AddSeparator(StackPanel stack)
    {
        stack.Children.Add(new Border
        {
            Height = 1,
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Margin = new Thickness(0, 6, 0, 6)
        });
    }

    private static void AddCredit(StackPanel stack, string name, string url)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(12, 1, 0, 1) };
        panel.Children.Add(new TextBlock
        {
            Text = "· " + name,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        var link = new HyperlinkButton
        {
            Content = url,
            NavigateUri = new Uri(url),
            FontSize = 11,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(link);
        stack.Children.Add(panel);
    }
}
