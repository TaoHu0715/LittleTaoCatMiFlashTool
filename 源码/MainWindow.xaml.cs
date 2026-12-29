using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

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
        ["logcat"] = typeof(LogcatPage),
        ["links"] = typeof(LinksPage),
        ["extract"] = typeof(ExtractPage),
        ["patch"] = typeof(PatchPage),
        ["downloads"] = typeof(DownloadPage),
        ["flash"] = typeof(FlashPage),
#if !HIDE_EDL_FLASHING
        ["edl"] = typeof(EdlPage),
#endif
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
        ApplyLightControlResources(IsSavedLightTheme());
        InitializeComponent();
#if HIDE_EDL_FLASHING
        EdlNavigationItem.Visibility = Visibility.Collapsed;
#endif
        GlobalLogs = GlobalLogBox;
        Title = "Little TaoCat Mi Flash Tool";
        SystemBackdrop = _acrylicBackdrop; // 唯一材质：亚克力（原 Mica 初始背板已随材质选项移除）

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // 全局登录通道：任何页面登录/退出都广播到这里刷标题栏按钮（事件可能来自后台线程）
        GitHubAuth.StateChanged += () => DispatcherQueue.TryEnqueue(RefreshGithubAuthUi);
        RefreshGithubAuthUi();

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

            // 兜底最小宽度：XAML 根 MinWidth 管常规拖拽；AppWindow/贴靠/SetWindowPos 走物理像素绕过 XAML 时在这里钳回。
            // AppWindow.Size 是物理像素（本机 150% → 1 DIP = 1.5px），按当前窗口 DPI 实时换算。
            var clampGuard = false;
            appWindow.Changed += (s, e) =>
            {
                if (!e.DidSizeChange || clampGuard) return;
                try
                {
                    var scale = GetDpiForWindow(hwnd) / 96.0;
                    var minPx = (int)System.Math.Ceiling(720 * scale);
                    var size = s.Size;
                    if (size.Width > 0 && size.Width < minPx)
                    {
                        clampGuard = true;
                        try { s.Resize(new Windows.Graphics.SizeInt32(minPx, size.Height)); }
                        finally { clampGuard = false; }
                    }
                }
                catch (System.Exception ex) { CrashLog.WriteException("WinMinClamp", ex); }
            };
        }

        Nav.SelectionChanged += (_, e) =>
        {
            if (e.SelectedItem is not NavigationViewItem nvi) return;
            NavigateToTag(nvi.Tag?.ToString(), nvi.Content?.ToString());
        };
        ContentFrame.NavigationFailed += (_, e) =>
        {
            try { CrashLog.WriteException("NavFailed", e.Exception); } catch { }
            e.Handled = true;
        };
        // 菜单已分组，MenuItems[0] 可能是分组标题，按设备详情页标签选择默认页。
        var initialItem = Nav.MenuItems.OfType<NavigationViewItem>()
            .FirstOrDefault(x => x.Tag?.ToString() == "deviceinfo")
            ?? Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault();
        if (initialItem is not null) Nav.SelectedItem = initialItem;
        else ContentFrame.Navigate(typeof(DeviceInfoPage), null, new EntranceNavigationTransitionInfo());

        LoadSavedTheme();
        StartSystemThemeListener();
        ApplyAccent(AppSettings.GetString("AccentMode"));
        // 强调色文本刷随主题重算（浅色压深/深色提亮）；底色 Border 也要重取（none 模式切主题换底色）。
        // 必须切出主题变更的同步过程再执行——在 ActualThemeChanged 里同步换 SystemBackdrop 会
        // 访问违例闪退、壁纸解码会卡死 UI（都实证过），全部排到 Dispatcher 下一轮
        if (Content is FrameworkElement feAccent)
        {
            feAccent.ActualThemeChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                // 各自兜底：任何一个抛异常都不能挡住另一个（实证：背板回调炸断后切换整体失灵）
                try { ApplyAccent(AppSettings.GetString("AccentMode")); } catch { }
                try { ApplyBackdrop(AppSettings.GetString("Backdrop")); } catch { }
            });
        }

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

        // StartDeviceWatch 由 App.xaml.cs 在 StartSession 之后调用：这里调用会早于会话开启，
        // 通道日志被 EncryptedLogger 丢弃，且重入保护会让 App 那次调用早退、永远写不出日志
        DeviceMonitor.DevicesChanged += () =>
        {
            try { DispatcherQueue.TryEnqueue(() => { RefreshGlobalDeviceBox(); UpdateSidebarFromMonitor(); }); } catch { }
        };
        RefreshGlobalDeviceBox();
        SelectedSerialChanged += OnSuDeviceSelectionChanged;
        AndroidTools.SuPathChanged += OnSuPathChanged;
        Closed += (_, _) =>
        {
            SelectedSerialChanged -= OnSuDeviceSelectionChanged;
            AndroidTools.SuPathChanged -= OnSuPathChanged;
        };
        RefreshTemporarySuPathStatus();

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

    /// <summary>窗口底色刷注入主题字典（运行时注入；写在 App.xaml 的 ThemeDictionaries 会让
    /// XamlCompiler 静默崩——实证）。浅 #F3F3F3 / 深 #202020，随元素主题自动解析。
    /// 在 App.OnLaunched 创建窗口之前调用，保证 XAML 首次解析即命中。</summary>
    internal static void EnsureWindowBaseBrush()
    {
        try
        {
            var dicts = Application.Current.Resources.ThemeDictionaries;
            SetBaseBrush(dicts, "Light", 243, 243, 243);
            SetBaseBrush(dicts, "Dark", 32, 32, 32);
            SetBaseBrush(dicts, "HighContrast", 32, 32, 32);
        }
        catch { }

        static void SetBaseBrush(System.Collections.Generic.IDictionary<object, object> dicts, string key, byte r, byte g, byte b)
        {
            if (!dicts.TryGetValue(key, out var v) || v is not Microsoft.UI.Xaml.ResourceDictionary d)
            {
                d = new Microsoft.UI.Xaml.ResourceDictionary();
                dicts[key] = d;
            }
            if (!d.ContainsKey("AppWindowBaseBrush"))
                d["AppWindowBaseBrush"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, r, g, b));
        }
    }

    private static bool IsSavedLightTheme()
    {
        try
        {
            return AppSettings.GetString("Theme") switch
            {
                "dark" => false,
                "light" => true,
                _ => ResolveSystemTheme() == ElementTheme.Light,
            };
        }
        catch { return false; }
    }

    internal static void ApplyLightControlResources(bool light)
    {
        try
        {
            var res = Application.Current.Resources;
            var keys = new[]
            {
                "TextControlBackground", "TextControlBackgroundPointerOver",
                "TextControlBackgroundFocused", "TextControlBackgroundDisabled",
                "TextControlButtonBackground", "TextControlButtonBackgroundPointerOver",
                "TextControlButtonBackgroundPressed",
                "ComboBoxBackground", "ComboBoxBackgroundPointerOver",
                "ComboBoxBackgroundPressed", "ComboBoxBackgroundDisabled",
                "ComboBoxBackgroundUnfocused", "ComboBoxBackgroundFocused",
                "CardBackgroundFillColorDefaultBrush", "CardBackgroundFillColorSecondaryBrush",
            };
            if (!light)
            {
                foreach (var key in keys) res.Remove(key);
                return;
            }

            SolidColorBrush B(byte a) => new(Color.FromArgb(a, 255, 255, 255));
            res["TextControlBackground"] = B(0x3C);
            res["TextControlBackgroundPointerOver"] = B(0x50);
            res["TextControlBackgroundFocused"] = B(0x68);
            res["TextControlBackgroundDisabled"] = B(0x22);
            res["TextControlButtonBackground"] = B(0x22);
            res["TextControlButtonBackgroundPointerOver"] = B(0x38);
            res["TextControlButtonBackgroundPressed"] = B(0x50);
            res["ComboBoxBackground"] = B(0x3C);
            res["ComboBoxBackgroundPointerOver"] = B(0x50);
            res["ComboBoxBackgroundPressed"] = B(0x60);
            res["ComboBoxBackgroundDisabled"] = B(0x22);
            res["ComboBoxBackgroundUnfocused"] = B(0x3C);
            res["ComboBoxBackgroundFocused"] = B(0x68);
            res["CardBackgroundFillColorDefaultBrush"] = B(0x30);
            res["CardBackgroundFillColorSecondaryBrush"] = B(0x24);
        }
        catch { }
    }

    /// <summary>可调透明度的亚克力：系统默认 TintOpacity 0.5 偏闷，降到 0.35 让壁纸模糊透出更多，
    /// 更接近"磨砂玻璃/液态玻璃"的通透感。主题（深/浅）监听根元素 ActualTheme 手动同步。</summary>
    internal sealed class FrostedAcrylicBackdrop : Microsoft.UI.Xaml.Media.SystemBackdrop
    {
        private readonly Microsoft.UI.Composition.SystemBackdrops.SystemBackdropConfiguration _configuration = new();
        private Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController? _controller;

        protected override void OnTargetConnected(Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop connectedTarget, Microsoft.UI.Xaml.XamlRoot xamlRoot)
        {
            base.OnTargetConnected(connectedTarget, xamlRoot);
            _configuration.IsInputActive = true;
            if (_controller is null)
            {
                _controller = new Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController();
                if (xamlRoot.Content is Microsoft.UI.Xaml.FrameworkElement fe)
                {
                    SyncTheme(fe);
                    fe.ActualThemeChanged += (_, _) => SyncTheme(fe);
                }
                else
                {
                    ApplyTint(dark: true); // 拿不到根元素主题时的兜底（SyncTheme 在拿到 fe 后会覆盖）
                }
            }
            _controller.AddSystemBackdropTarget(connectedTarget);
            _controller.SetSystemBackdropConfiguration(_configuration);
        }

        private void SyncTheme(Microsoft.UI.Xaml.FrameworkElement fe)
        {
            // ⚠️ 材质配方恒为深色（SystemBackdropTheme.Dark）：浅色配方的白亮度层是"奶白死灰"
            // 元凶（2026-11-19 复现实证——Theme=Light 时 TintOpacity 压到 0.08 窗口仍是一块
            // 不透的死灰），深色配方的亮度层弱、壁纸真透；浅色主题只影响 XAML 内容层
            // （卡片由 ApplyBackdrop 注入加白）。整体 try/catch：绝不让异常逃进
            // ActualThemeChanged 事件链——一旦炸断，MainWindow 的切换处理器就不执行，主题永远切不动
            try
            {
                _configuration.Theme = Microsoft.UI.Composition.SystemBackdrops.SystemBackdropTheme.Dark;
                ApplyTint(fe.ActualTheme == ElementTheme.Dark);
            }
            catch { }
        }

        /// <summary>框架在激活/主题状态变化时回调 base 实现去刷新配置，但对话框/焦点流转后
        /// base 会抛 E_INVALIDARG("target")（crash.log 23:52:36 实证）并炸断 ActualThemeChanged
        /// 事件链。本应用 IsInputActive 常驻 true、tint 全部自管，这里直接吞掉回调不调 base。</summary>
        protected override void OnDefaultSystemBackdropConfigurationChanged(
            Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop target,
            Microsoft.UI.Xaml.XamlRoot xamlRoot)
        {
            try { _configuration.IsInputActive = true; } catch { }
        }

        /// <summary>液态玻璃材质：恒为 Thin 配方 + 深色材质主题（浅色配方的白亮度层会奶白），
        /// 深色主题恒为近黑烟熏。浅色主题的色调由隐藏配置 GlassTint 切换：
        /// frost12(默认白霜 0.12) / frost22(浓白霜 0.22) / smoke(近黑烟熏) / accent(莫奈强调色玻璃)。</summary>
        private void ApplyTint(bool dark)
        {
            if (_controller is null) return;
            try
            {
                _controller.Kind = Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicKind.Thin;
                if (dark)
                {
                    _controller.TintColor = Windows.UI.Color.FromArgb(255, 13, 16, 23);
                    _controller.TintOpacity = 0.08f;
                    _controller.FallbackColor = Windows.UI.Color.FromArgb(180, 13, 16, 23);
                    return;
                }
                switch (AppSettings.GetString("GlassTint"))
                {
                    case "frost22":
                        _controller.TintColor = Windows.UI.Color.FromArgb(255, 250, 250, 252);
                        _controller.TintOpacity = 0.22f;
                        _controller.FallbackColor = Windows.UI.Color.FromArgb(170, 250, 250, 252);
                        break;
                    case "smoke":
                        _controller.TintColor = Windows.UI.Color.FromArgb(255, 13, 16, 23);
                        _controller.TintOpacity = 0.08f;
                        _controller.FallbackColor = Windows.UI.Color.FromArgb(180, 13, 16, 23);
                        break;
                    case "accent":
                        var accent = new Windows.UI.ViewManagement.UISettings()
                            .GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);
                        _controller.TintColor = accent;
                        _controller.TintOpacity = 0.05f; // 最透配方：壁纸透到极致
                        _controller.FallbackColor = Windows.UI.Color.FromArgb(100, accent.R, accent.G, accent.B);
                        break;
                    default: // frost12
                        _controller.TintColor = Windows.UI.Color.FromArgb(255, 250, 250, 252);
                        _controller.TintOpacity = 0.12f;
                        _controller.FallbackColor = Windows.UI.Color.FromArgb(140, 250, 250, 252);
                        break;
                }
            }
            catch { }
        }

        /// <summary>主题切换时同步亚克力控制器着色（同实例复用不会重连，必须手动同步——实证：
        /// 不同步的话深色配置会留在浅色应用上，整窗泛灰）。</summary>
        public void ApplyTheme(bool dark)
        {
            ApplyTint(dark); // 主题只换 tint 色（白霜/近黑），材质配方恒为 Thin 深色主题
        }

        protected override void OnTargetDisconnected(Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop disconnectedTarget)
        {
            base.OnTargetDisconnected(disconnectedTarget);
            // 必须释放：ApplyBackdrop 每次切主题/材质都会替换 SystemBackdrop 实例，
            // 旧控制器不 Dispose 就泄漏合成层——多层磨砂叠加 = 全窗泛灰的"纱"（实证）
            if (_controller is not null)
            {
                _controller.RemoveAllSystemBackdropTargets();
                _controller.Dispose();
                _controller = null;
            }
        }
    }

    /// <summary>强调色来源：system=跟随系统 / monet=从桌面壁纸取色（莫奈）。设置页切换，主题变化时重算文本刷。
    /// 壁纸解码放后台线程——同步解码在 UI 线程上会卡死主题切换（实证）。</summary>
    public void ApplyAccent(string? mode)
    {
        var isDark = (Content as FrameworkElement)?.ActualTheme != ElementTheme.Light;
        if (mode == "monet")
        {
            var themeDark = isDark;
            Task.Run(() =>
            {
                var c = MonetAccent.ExtractFromWallpaper();
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (c is not null) MonetAccent.Apply(c.Value, themeDark);
                    else { MonetAccent.LastStatus = MonetAccent.LastStatus is "" ? "取色失败，已用系统强调色" : MonetAccent.LastStatus; MonetAccent.Clear(); }
                });
            });
            return;
        }
        MonetAccent.LastStatus = "使用系统强调色";
        MonetAccent.Clear();
    }

    private void LoadSavedTheme()
    {
        try
        {
            var theme = AppSettings.GetString("Theme");
            if (Content is FrameworkElement fe)
            {
                // "跟随系统"立即落成明确的浅/深（模糊的 Default 态会让材质层/内容主题混搭成糊）
                fe.RequestedTheme = theme switch
                {
                    "light" => ElementTheme.Light,
                    "dark" => ElementTheme.Dark,
                    _ => ResolveSystemTheme()
                };
            }
        }
        catch { }
        // 首次 ApplyBackdrop 不在这里：构造期窗口未 Activate，合成器背衬连接会静默失败
        // （亚克力不画 → 裸黑全露出来）。挪到 App.OnLaunched 的 Activate 之后（实证）
    }

    /// <summary>
    /// 窗口背景材质：none=不透明（默认，Windows 11 标准底色）/ mica=云母（采样桌面壁纸，最省 GPU）/
    /// acrylic=亚克力磨砂（低着色不透明度，壁纸模糊透出更多）。随设置页切换并持久化。
    /// 液态玻璃没有系统级等价物——亚克力 + 半透明卡片是最接近的观感。
    /// </summary>
    // 背景材质实例单例复用：每次 ApplyBackdrop 都 new 会泄漏旧的合成控制器
    // （旧磨砂层叠在窗口上越切越灰——实证）；同实例重赋值不触发重连
    private readonly FrostedAcrylicBackdrop _acrylicBackdrop = new();

    public void ApplyBackdrop(string? mode)
    {
        try
        {
            mode = "acrylic"; // 材质只剩亚克力：旧配置里的 none/mica 一律归一，避免回退到不透明底色
            EnsureWindowBaseBrush();
            SystemBackdrop = _acrylicBackdrop;
            try { EncryptedLogger.Log("INFO", "外观-背景材质", $"mode={mode}, rootTheme={(Content as FrameworkElement)?.ActualTheme}"); } catch { }
            // 材质模式清掉底色 Border 透出合成器背景。
            // 不能靠 XAML ThemeResource：启动时主题字典尚未注入（后来新增资源不触发重解析）——实证
            if (WindowBaseBorder is { } border)
            {
                border.Background = null;
            }

            // 侧栏只用轻薄的亚克力色罩，与透明内容区自然衔接，避免形成一整块突兀的深色矩形。
            // 浅色主题同样降低白霜浓度；卡片和选中项继续负责提供局部层次与对比度。
            var res = Application.Current.Resources;
            var darkTheme = (Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark;
            Brush B(byte a, byte r, byte g, byte b) => new SolidColorBrush(Color.FromArgb(a, r, g, b));
            if (AppTitleBar is { } titleBar)
            {
                titleBar.Background = darkTheme ? null : B(80, 243, 244, 248);
            }
            res["NavigationViewContentBackground"] = darkTheme ? B(0, 0, 0, 0) : B(20, 255, 255, 255);
            res["NavigationViewExpandedPaneBackground"] = darkTheme ? B(64, 10, 12, 18) : B(56, 243, 244, 248);
            // 设备框只叠一层薄底色，不再使用接近不透明的系统卡片填充。
            SidebarDeviceCard.Background = darkTheme ? B(48, 8, 11, 18) : B(32, 255, 255, 255);
            // 浅色卡片约 33% 白底，内层进一步减薄，保留文字可读性与背景透出。
            // 页面里引用的是 ThemeResource，注入后切主题即重解析
            res["LiquidCardBg"] = darkTheme ? B(0x0D, 255, 255, 255) : B(0x54, 255, 255, 255);
            res["LiquidItemBg"] = darkTheme ? B(0x0A, 255, 255, 255) : B(0x38, 255, 255, 255);
            res["LiquidSubBg"] = darkTheme ? B(0x12, 255, 255, 255) : B(0x40, 255, 255, 255);
            res["LiquidToolBg"] = darkTheme ? B(0x18, 255, 255, 255) : B(0x28, 255, 255, 255);
            res["LiquidButtonBg"] = darkTheme ? B(0x18, 255, 255, 255) : B(0x28, 255, 255, 255);

            // WinUI 默认输入控件和部分旧页面仍引用系统卡片刷，浅色主题下会变成整块白底。
            // 只覆盖常规状态；弹出列表继续使用系统 Acrylic，保证选项文字有足够对比度。
            ApplyLightControlResources(!darkTheme);
            // 状态层叠加而不替换底色，强调按钮悬停不会丢失莫奈色。
            res["LiquidButtonHoverOverlay"] = darkTheme ? B(0x18, 255, 255, 255) : B(0x0A, 0, 0, 0);
            res["LiquidButtonPressedOverlay"] = darkTheme ? B(0x20, 0, 0, 0) : B(0x16, 0, 0, 0);

            // 应用级资源覆盖不会触发 NavigationView 已解析的模板刷重算——重设它的 RequestedTheme
            // 强制重解析。注意必须镜像根的实际主题：切回 Default 会跟随系统主题，
            // 系统深+应用浅 = 整棵导航子树解析成深色主题而表面是浅色刷——混搭成糊（实证）
            if (Nav is { } nav && (Content as FrameworkElement) is { } feRoot)
            {
                nav.RequestedTheme = feRoot.ActualTheme;
                _acrylicBackdrop.ApplyTheme(feRoot.ActualTheme == ElementTheme.Dark);
            }
        }
        catch (Exception ex)
        {
            // 主题管线此前整段被 try/catch 吞掉（切深色无反应却查无此错）——必须留痕
            try { EncryptedLogger.Log("ERROR", "外观-背景材质", $"ApplyBackdrop 异常: {ex}"); } catch { }
        }
    }

    /// <summary>解析当前系统主题（跟随系统时立即落成明确的浅/深——模糊的 Default 态会让
    /// 亚克力层/内容主题在切换瞬间混搭成"糊"）。</summary>
    public static ElementTheme ResolveSystemTheme()
    {
        try
        {
            var bg = new Windows.UI.ViewManagement.UISettings()
                .GetColorValue(Windows.UI.ViewManagement.UIColorType.Background);
            var luma = (0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B) / 255.0;
            return luma > 0.5 ? ElementTheme.Light : ElementTheme.Dark;
        }
        catch { return ElementTheme.Dark; }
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
                            // 跟随系统也落成明确的浅/深（Default 模糊态会混搭材质层——实证）
                            fe.RequestedTheme = ResolveSystemTheme();
                            ApplyBackdrop(AppSettings.GetString("Backdrop"));
                            ApplyAccent(AppSettings.GetString("AccentMode"));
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

    private void CollapsePaneButtonHolder(object? sender, object e)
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

    public void GoToExtract() => Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(x => x.Tag?.ToString() == "extract");
    public void GoToDownloads() => Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(x => x.Tag?.ToString() == "downloads");
    public void GoToAbk() => Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(x => x.Tag?.ToString() == "abk");

    /// <summary>
    /// 发送文件到修补：如果 PatchPage 已缓存，直接在当前页切标签并接收文件；
    /// 如果尚未创建，则由 PatchPage.OnNavigatedTo / OnLoaded 完成同样的动作。
    /// </summary>
    public void GoToPatch()
    {
        var item = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(x => x.Tag?.ToString() == "patch");
        if (item is not null && !ReferenceEquals(Nav.SelectedItem, item))
            Nav.SelectedItem = item;
        if (ContentFrame.Content is PatchPage page)
            page.OpenRootPatchTab();
    }

    public void UpdateSidebarDevice(string status, string codename, string blStatus, string abSlot)
    {
        SidebarStatus.Text = string.IsNullOrEmpty(status) ? "-" : status;
        SidebarCodename.Text = string.IsNullOrEmpty(codename) ? "-" : codename;
        SidebarBlStatus.Text = string.IsNullOrEmpty(blStatus) ? "-" : blStatus;
        SidebarAbSlot.Text = string.IsNullOrEmpty(abSlot) ? "-" : abSlot;
        // 状态灯：灰=未连接，橙=Fastboot 模式，绿=ADB 已连接
        if (DeviceStatusDot is { } dot)
        {
            var color = status is null || status.Contains("未连接")
                ? Microsoft.UI.Colors.Gray
                : status.Contains("Fastboot")
                    ? Windows.UI.Color.FromArgb(255, 240, 150, 40)
                    : Windows.UI.Color.FromArgb(255, 46, 204, 113);
            dot.Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(color);
        }
    }

    private string? _lastDeviceKey;
    private bool _suppressDeviceSelection;
    private void RefreshGlobalDeviceBox()
    {
        var devices = DeviceMonitor.Devices;
        RefreshTemporarySuPathStatus();
        var currentKey = string.Join(",", devices.Select(d => $"{d.Serial}:{d.Mode}"));
        var displayedSerials = GlobalDeviceBox.Items
            .OfType<ComboBoxItem>()
            .Select(item => item.Tag as string)
            .Where(serial => !string.IsNullOrEmpty(serial))
            .ToHashSet();
        var deviceSerials = devices.Select(d => d.Serial).ToHashSet();

        // 设备快照未变化时仍校验 UI，避免条目被清空或绑定丢失后永远不再刷新。
        if (currentKey == _lastDeviceKey && displayedSerials.SetEquals(deviceSerials)) return;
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
                Content = DeviceMonitor.GetDisplayName(serial, mode),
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
                    item.Content = DeviceMonitor.GetDisplayName(serial, dev.Mode);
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
        else if (mode is "9008" or "MTK")
        {
            // 串口设备（QDLoader/VCOM）：读不了品牌/代号，只显示连接状态与端口。
            // serial 非 COM 开头 = 缺驱动（DetectUsbDevices 退化成实例 ID），提示装驱动
            var hint = serial.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ? serial : "未装驱动";
            UpdateSidebarDevice($"{mode} 已连接（{hint}）", "-", "-", "-");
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

            // 只有至少一个属性读到有效值时才更新 DeviceMonitor 缓存
            // 全部都是 "-" 说明设备已断开或未授权，保留上一次有效值
            if (codename != "-" || bl != "-" || ab != "-")
            {
                DeviceMonitor.SetInfo(codename, bl, ab);
                DeviceMonitor.SetDeviceName(serial, brand, model, codename);
            }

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

    private static bool IsAdbError(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return true;
        var l = line.Trim();
        if (l.StartsWith("adb", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("not found", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.StartsWith("error", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("failed to", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("no devices", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("offline", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private async Task<string> ReadPropAsync(string adb, string serial, string prop, CancellationToken ct)
    {
        try
        {
            var lines = await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop {prop}", ct, TimeSpan.FromSeconds(3));
            var val = lines.FirstOrDefault(l => !IsAdbError(l))?.Trim() ?? "";
            return string.IsNullOrEmpty(val) ? "-" : val;
        }
        catch { return "-"; }
    }

    private async Task<string> ReadBlStatusForSidebarAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            string result;
            // 小米系：ro.boot.flash.locked 1=已锁 0=已解锁
            var locked = (await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop ro.boot.flash.locked", ct, TimeSpan.FromSeconds(3)))
                .FirstOrDefault(l => !IsAdbError(l))?.Trim();
            if (!string.IsNullOrEmpty(locked))
            {
                result = locked == "1" ? "已上锁" : "已解锁";
            }
            else
            {
                // 通用：ro.boot.vbmeta.device_state
                var state = (await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop ro.boot.vbmeta.device_state", ct, TimeSpan.FromSeconds(3)))
                    .FirstOrDefault(l => !IsAdbError(l))?.Trim();
                if (!string.IsNullOrEmpty(state))
                {
                    result = state == "locked" ? "已上锁" : "已解锁";
                }
                else
                {
                    // 兜底：ro.boot.verifiedbootstate（green=锁定校验通过 / orange=解锁；原实现比对 "locked" 永假，已修正）
                    var vbs = (await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop ro.boot.verifiedbootstate", ct, TimeSpan.FromSeconds(3)))
                        .FirstOrDefault(l => !IsAdbError(l))?.Trim();
                    result = !string.IsNullOrEmpty(vbs)
                        ? (vbs.Equals("green", StringComparison.OrdinalIgnoreCase) ? "已上锁" : "已解锁")
                        : "-";
                }
            }

            // 侧栏只做属性级展示，不自动提权：这里曾经挂了 CrossCheckBlFromBootParamsAsync
            // （su 读 /proc/cmdline 交叉复核），导致无论在哪个页面、一插设备就自动 su 读手机
            // 文件、手机端反复弹 root 授权。防伪造的内核参数复核留给用户主动的检查点——
            // 设备信息页「读信息」与 Root 修补前的校验（两处都是显式操作）。
            return result;
        }
        catch { return "-"; }
    }

    private async Task<string> ReadAbSlotForSidebarAsync(string adb, string serial, CancellationToken ct)
    {
        try
        {
            var slot = (await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop ro.boot.slot_suffix", ct, TimeSpan.FromSeconds(3)))
                .FirstOrDefault(l => !IsAdbError(l))?.Trim();
            if (!string.IsNullOrEmpty(slot))
                return slot;

            var ab = (await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop ro.build.ab_update", ct, TimeSpan.FromSeconds(3)))
                .FirstOrDefault(l => !IsAdbError(l))?.Trim();
            if (ab == "true")
                return "A/B";

            return "-";
        }
        catch { return "-"; }
    }

    /// <summary>导航到 tag 对应页面（导航项点击与底部「设置」按钮共用）。</summary>
    private void NavigateToTag(string? tag, string? label)
    {
        try { EncryptedLogger.Log("INFO", "NavChanged", $"tag={tag}, item={label}"); } catch { }
        if (tag != null && Pages.TryGetValue(tag, out var page) && ContentFrame.CurrentSourcePageType != page)
        {
            try { EncryptedLogger.Log("INFO", "Navigate", $"page={page.Name}"); } catch { }
            ContentFrame.Navigate(page, null, new EntranceNavigationTransitionInfo());
        }
        // 设置页面隐藏日志框
        GlobalLogBox.Visibility = tag == "settings" ? Visibility.Collapsed : Visibility.Visible;
    }

    public void NavigateFromUpdatePrompt()
    {
        Nav.SelectedItem = null;
        NavigateToTag("settings", "设置");
    }

    private void OnSidebarAdbCmd(object sender, RoutedEventArgs e) => OpenAdbCmd();

    // ==================== 全局 GitHub 登录（标题栏入口） ====================

    // 登录弹窗/按钮复用同一份状态；图标字形由 RefreshGithubAuthUi 按登录态切换
    private bool _authBusy;

    private void RefreshGithubAuthUi()
    {
        // 侧栏按钮只有图标：未登录访客头像（E77B）、已登录联系人（E779）；状态/用户名看点击后的弹层
        GithubAuthIcon.Glyph = GitHubAuth.HasToken ? ((char)0xE779).ToString() : ((char)0xE77B).ToString();
        ToolTipService.SetToolTip(GithubAuthBtn, GitHubAuth.HasToken
            ? (GitHubAuth.LoginName is { } n ? $"已登录 GitHub：{n}" : "已登录 GitHub")
            : "登录 GitHub（全局一份令牌）：组件更新查询 60 → 5000 次/小时、内核编译工作流");
    }

    /// <summary>
    /// 侧栏登录按钮：未登录 → 弹模态对话框显示设备码（大号居中，状态实时刷新，成功自动关）；
    /// 已登录 → 弹对话框显示用户名 + 退出按钮（用户名点击时才读，1 次 API，不烧启动配额）。
    /// 弹窗期间 _authBusy 防重入；浏览器授权由用户在后台完成，关闭弹窗不打断轮询。
    /// </summary>
    private async void OnGithubAuthClick(object sender, RoutedEventArgs e)
    {
        if (_authBusy) return; // 已有一次登录/读取在跑：不叠加第二个模态框
        _authBusy = true;
        try
        {
            if (GitHubAuth.HasToken) await ShowAuthInfoDialogAsync();
            else await RunDeviceLoginDialogAsync();
        }
        finally { _authBusy = false; }
        RefreshGithubAuthUi();
    }

    /// <summary>已登录：显示用户名（懒加载）+ 退出按钮。</summary>
    private async Task ShowAuthInfoDialogAsync()
    {
        var status = new TextBlock
        {
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Text = GitHubAuth.LoginName is { } n ? $"已登录：{n}" : "已登录 GitHub（读取用户名中…）",
            Margin = new Thickness(0, 0, 0, 4)
        };
        var logoutBtn = new Button { Content = "退出登录", HorizontalAlignment = HorizontalAlignment.Left };
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(status);
        panel.Children.Add(logoutBtn);

        var dialog = new ContentDialog
        {
            Title = "GitHub 账号",
            Content = panel,
            CloseButtonText = "关闭",
            XamlRoot = Content.XamlRoot
        };
        // 退出按钮点了先刷新文字再收起弹窗
        logoutBtn.Click += (_, _) =>
        {
            GitHubAuth.Logout(); // 广播 → 各页面按钮同步
            status.Text = "已退出登录（查询配额回到 60 次/小时）";
            dialog.Hide();
        };
        _ = dialog.ShowAsync();

        if (GitHubAuth.LoginName is null)
        {
            var name = await GitHubAuth.FetchLoginNameAsync(
                msg => DispatcherQueue.TryEnqueue(() => status.Text = msg), CancellationToken.None);
            if (name is not null)
                DispatcherQueue.TryEnqueue(() => status.Text = $"已登录：{name}");
        }
    }

    /// <summary>未登录：模态对话框跑完整个设备码流程，设备码大号显示、状态实时刷新、成功自动关。</summary>
    private async Task RunDeviceLoginDialogAsync()
    {
        // 码用超大字号居中高亮，状态行放在下面实时更新——全程锁在这个模态框里，不会被任何东西覆盖
        var codeText = new TextBlock
        {
            FontSize = 40,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Text = "正在获取设备码…",
            Margin = new Thickness(0, 4, 0, 4)
        };
        var statusText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Text = "正在连接 GitHub…",
            Margin = new Thickness(0, 2, 0, 0)
        };
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(codeText);
        stack.Children.Add(statusText);

        var dialog = new ContentDialog
        {
            Title = "登录 GitHub",
            Content = stack,
            CloseButtonText = "关闭",
            XamlRoot = Content.XamlRoot
        };
        _ = dialog.ShowAsync(); // 不 await：让登录流程在弹窗打开的同时推进

        var cts = new CancellationTokenSource();
        // 用户手动关掉弹窗 → 取消后台登录（否则轮询会一直挂着）
        dialog.CloseButtonClick += (_, _) => cts.Cancel();

        try
        {
            var ok = await GitHubAuth.LoginWithDeviceFlowAsync(msg =>
                DispatcherQueue.TryEnqueue(() =>
                {
                    // 带「设备码 XXXX-XXXX」的行把码抽出来放大显示，其余作为状态小字
                    var m = System.Text.RegularExpressions.Regex.Match(msg, "设备码\\s*([A-Za-z0-9\\-]+)");
                    if (m.Success)
                    {
                        codeText.FontSize = 40;
                        codeText.Text = m.Groups[1].Value.ToUpperInvariant();
                        statusText.Text = msg.Replace(m.Value, "").Trim('：', ' ', '，', '。');
                    }
                    else
                    {
                        statusText.Text = msg;
                    }
                }), cts.Token);

            if (ok)
            {
                // 成功即刻关窗：侧栏图标切到联系人、悬停显示用户名就是成功反馈。
                // 不做「即将关闭」倒计时——延迟关窗一卡就像假的
                DispatcherQueue.TryEnqueue(dialog.Hide);
            }
            // 失败/取消：弹窗保持打开，状态行已显示原因，用户可自行关闭
        }
        catch (OperationCanceledException)
        {
            DispatcherQueue.TryEnqueue(() => statusText.Text = "已取消登录");
        }
    }

    private void OnSuDeviceSelectionChanged(string? serial) => RefreshTemporarySuPathStatus();

    private void OnSuPathChanged() => DispatcherQueue.TryEnqueue(RefreshTemporarySuPathStatus);

    private static bool CanSetTemporarySuPath(string? serial) =>
        !string.IsNullOrWhiteSpace(serial) && DeviceMonitor.Devices.Any(d =>
            d.Serial == serial && d.Mode == "ADB");

    private void RefreshTemporarySuPathStatus()
    {
        if (TemporarySuPathStatus is null) return;
        var serial = SelectedSerial;
        var temporary = string.IsNullOrEmpty(serial) ? null : AndroidTools.GetTemporarySuPath(serial);
        var saved = AppSettings.GetString("SuPath")?.Trim();
        var available = CanSetTemporarySuPath(serial);
        TemporarySuPathStatus.Text = !string.IsNullOrEmpty(temporary) ? $"临时：{temporary}"
            : !string.IsNullOrEmpty(saved) ? $"默认：{saved}" : "自动 su（设备 PATH）";
        ToolTipService.SetToolTip(TemporarySuPathStatus,
            $"{TemporarySuPathStatus.Text}\n仅本次启动有效，按设备隔离。" +
            (available ? "" : "\n连接并选择 ADB 设备后可设置临时路径。"));
    }

    private async void OnTemporarySuPathClick(object sender, RoutedEventArgs e)
    {
        var serial = SelectedSerial;
        var available = CanSetTemporarySuPath(serial);
        var saved = AppSettings.GetString("SuPath")?.Trim();
        var input = new TextBox
        {
            Text = string.IsNullOrEmpty(serial) ? "" : AndroidTools.GetTemporarySuPath(serial) ?? "",
            PlaceholderText = "例如 /data/adb/ksu/bin/su",
            Header = "本次临时 su 绝对路径",
            IsEnabled = available,
            MinWidth = 320
        };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = available ? $"当前设备：{serial}" : "请先连接并选择可用的 ADB 设备。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"全局默认：{(string.IsNullOrEmpty(saved) ? "自动 su（设备 PATH）" : saved)}\n" +
                   "临时路径只用于这台设备，重启工具后清除；留空应用或点恢复默认可撤销覆盖。\n" +
                   "应用仅切换路径，不会自动执行 Root 命令或验证权限。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(input);
        panel.Children.Add(error);
        var settings = new Button { Content = "打开全局默认设置" };
        panel.Children.Add(settings);
        var dialog = new ContentDialog
        {
            Title = "临时 su 路径（仅本次启动）",
            Content = panel,
            PrimaryButtonText = "应用临时路径",
            SecondaryButtonText = "恢复默认",
            CloseButtonText = "关闭",
            IsPrimaryButtonEnabled = available,
            IsSecondaryButtonEnabled = available && !string.IsNullOrEmpty(AndroidTools.GetTemporarySuPath(serial!)),
            XamlRoot = Content.XamlRoot
        };
        bool TargetUnchanged() => SelectedSerial == serial && CanSetTemporarySuPath(serial);
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            // 点击主按钮默认会关闭 ContentDialog；验证是异步的，先取消关闭，等结果再决定。
            args.Cancel = true;
            if (!TargetUnchanged())
            {
                error.Text = "设备已切换或断开，请关闭后重新打开，未修改任何路径。";
                return;
            }
            var path = input.Text;
            if (!AndroidTools.TryValidateSuPath(path, out var message))
            {
                error.Text = message;
                return;
            }
            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is null)
            {
                error.Text = "未找到 adb.exe，无法验证临时 su 路径。";
                return;
            }
            if (string.IsNullOrWhiteSpace(path))
            {
                error.Text = "临时 su 路径不能为空；清除覆盖请点“恢复默认”。";
                return;
            }

            input.IsEnabled = false;
            error.Text = "正在验证临时 su（请留意手机上的 root 授权提示）…";
            var (ok, detail) = await AndroidTools.VerifyTemporarySuAsync(adb, serial!, path);
            input.IsEnabled = true;
            if (!ok)
            {
                error.Text = $"验证失败：{detail}\n路径未应用。请检查文件是否可执行、su 风格及授权状态。";
                try { EncryptedLogger.Log("WARN", "TemporarySuPath", $"verify=false, serial={serial}, path={path}, detail={detail}"); } catch { }
                return;
            }

            AndroidTools.SetTemporarySuPath(serial!, path);
            RefreshTemporarySuPathStatus();
            error.Text = $"验证通过（{detail}），已应用临时路径。";
            dialog.Hide();
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            if (!TargetUnchanged())
            {
                args.Cancel = true;
                error.Text = "设备已切换或断开，未修改任何路径。";
                return;
            }
            AndroidTools.SetTemporarySuPath(serial!, null);
            RefreshTemporarySuPathStatus();
        };
        settings.Click += (_, _) =>
        {
            dialog.Hide();
            Nav.SelectedItem = null;
            NavigateToTag("settings", "设置");
        };
        try { await dialog.ShowAsync(); }
        catch (Exception ex) { CrashLog.WriteException("TemporarySuPath", ex); }
    }

    private void OnSidebarSettings(object sender, RoutedEventArgs e)
    {
        // 按钮导航 NavigationView 不知情，先清掉选中，避免高亮错停在上一个页面
        Nav.SelectedItem = null;
        NavigateToTag("settings", "设置");
    }

    private void OnSidebarDeviceManager(object sender, RoutedEventArgs e)
    {
        try
        {
            var systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = System.IO.Path.Combine(systemDir, "mmc.exe"),
                Arguments = $"\"{System.IO.Path.Combine(systemDir, "devmgmt.msc")}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            CrashLog.WriteException("DeviceManager", ex);
            GlobalLogBox.Log("err", $"[-] 无法打开设备管理器: {ErrorText.Describe(ex)}");
        }
    }

    /// <summary>在内置 MeowArch platform-tools 目录打开命令行。</summary>
    private void OpenAdbCmd()
    {
        try
        {
            var adb = AndroidTools.ToolPath("adb.exe");
            var dir = System.IO.Path.GetDirectoryName(adb ?? "");
            if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir))
            {
                try { EncryptedLogger.Log("ERROR", "AdbCmd", "未找到内置 platform-tools"); } catch { }
                return;
            }
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/D /K",
                WorkingDirectory = dir,
                UseShellExecute = true,
            };
            System.Diagnostics.Process.Start(psi);
            try { EncryptedLogger.Log("INFO", "AdbCmd", $"dir={dir}"); } catch { }
        }
        catch (System.Exception ex) { CrashLog.WriteException("AdbCmd", ex); }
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
            Text = "Little TaoCat Mi Flash Tool",
            FontSize = 24,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 2)
        });
        stack.Children.Add(new TextBlock
        {
            Text = "Little TaoCat Mi Flash Tool — RomExtractor",
            FontSize = 14,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"版本 {GetAppVersionText()} — {DateTime.Now.Year}",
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
        AddText(stack, $"· {RuntimeInformation.FrameworkDescription} (Self-Contained)");
        AddText(stack, "· C# + XAML");
        AddText(stack, "· Inno Setup 安装打包");

        AddSeparator(stack);

        // 核心功能
        AddHeader(stack, "核心功能");
        var features = new[]
        {
            ("设备检测", "ADB 检测设备、设备信息、驱动安装等在线工具集成"),
            ("投屏控制", "scrcpy 投屏/录制投屏、支持按键映射"),
            ("小米 ROM 搜索", "小米固件 ROM 搜索 + 直链解析"),
            ("分区提取", "payload/super 解析 · 免整包下载按需提取"),
            ("Root 专区", "boot/init_boot 修补注入 Magisk/KernelSU"),
            ("断点下载", "多线程断点续传 + 全速下载"),
            ("小米线刷", "fastboot 刷机 (镜像版/增量版 sideload)"),
            ("9008 深度刷机", "Qualcomm EDL 救砖（fh_loader 串口直刷）"),
            ("分区读取", "fastboot 分区回读 + root dd 读写"),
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
        AddCredit(stack, "Android Platform Tools v36.0.0-meowarch (AOSP / MeowArchMobile)", "https://developer.android.com/tools/releases/platform-tools");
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
        AddCredit(stack, "SukiSU Nova (GPLv3) — KernelSU susfs 扩展支持", "https://github.com/SukiSU-Nova/SukiSU-Nova");
        AddCredit(stack, "BakaSU（GPLv3）", "https://github.com/Baka-SU/BakaSU");
        AddCredit(stack, "KernelPatch / APatch (GPLv2) — bmax121", "https://github.com/bmax121/KernelPatch");
        AddCredit(stack, "APatch — kptools 内核集成支持", "https://github.com/bmax121/APatch");
        AddText(stack, "");
        AddText(stack, "其他项目：");
        AddCredit(stack, "AnyBase Kernel (GPL-3.0) — xingguangcuican6666", "https://github.com/xingguangcuican6666/ABK_repo");
        AddCredit(stack, "AnyKernel3 (GPL-2.0) — osm0sis", "https://github.com/osm0sis/AnyKernel3");
        AddCredit(stack, "AB Download Manager (Apache-2.0) — amir1376", "https://github.com/amir1376/ab-download-manager");
        AddCredit(stack, "BoringSSL (ISC) — Google", "https://boringssl.googlesource.com/boringssl");
        AddCredit(stack, "Expat XML Parser (MIT)", "https://github.com/libexpat/libexpat");
        AddCredit(stack, "Brotli (MIT) — Brotli Authors", "https://github.com/google/brotli");
        AddCredit(stack, "ICU (Unicode License V3) — Unicode / IBM", "https://icu.unicode.org");

        AddSeparator(stack);

        // 许可证
        AddHeader(stack, "许可证");
        AddText(stack, "主程序采用项目专用使用许可，不是开源许可证；仅限非营利使用。");
        AddText(stack, "严禁售卖、转售、付费下载或以其他方式盈利。");
        AddText(stack, "GitHub 平台内浏览、Fork 与协作功能按 GitHub 服务条款执行；其他平台转载须经作者书面许可。");
        AddText(stack, "使用本项目内的第三方工具须遵循原始许可证。");
        AddText(stack, "完整许可条款见随附的 LICENSE 文件。");

        AddSeparator(stack);

        // 免责声明
        AddHeader(stack, "免责声明");
        AddText(stack, "刷机有风险，请先备份重要数据，谨慎操作。");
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
            Text = $"© {DateTime.Now.Year} Little TaoCat Mi Flash Tool — All Rights Reserved",
            FontSize = 11,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
            Margin = new Thickness(0, 4, 0, 0)
        });

        scroll.Content = stack;

        var dialog = new ContentDialog
        {
            Title = "关于 Little TaoCat Mi Flash Tool",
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

    /// <summary>应用版本文本：优先 InformationalVersion（0.0.1Beta），AssemblyVersion 会丢 Beta 标。</summary>
    private static string GetAppVersionText()
    {
        try
        {
            var path = System.Reflection.Assembly.GetEntryAssembly()?.Location;
            var ver = !string.IsNullOrEmpty(path) ? System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductVersion : null;
            if (!string.IsNullOrWhiteSpace(ver)) return ver;
        }
        catch { }
        return System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0";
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
