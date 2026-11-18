using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Shell;

[StructLayout(LayoutKind.Sequential)]
public struct MARGINS {
    public int cxLeftWidth;
    public int cxRightWidth;
    public int cyTopHeight;
    public int cyBottomHeight;
}

public class LiquidGlassApp : Window {
    [DllImport("dwmapi.dll")]
    public static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS pMarInset);
    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private Border _windowBorder;
    private Slider _opacitySlider;
    private TextBlock _opacityLabel;
    private Border _consoleDrawer;
    private TextBlock _tickerText;
    private TextBlock _tickerTime;
    private Button _toggleConsoleBtn;
    private StackPanel _consoleContentPanel;
    private StackPanel _consoleLogStream;
    private StackPanel _mainContentHost;
    private bool _isConsoleExpanded = false;
    private IntPtr _hwnd;
    private int _currentBackdrop = 3; // 3 = Acrylic, 2 = Mica, 4 = Mica Alt

    public LiquidGlassApp() { System.IO.File.WriteAllText("app_init.txt", "Constructor start\n"); try {
        Width = 1260;
        Height = 840;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        WindowChrome chrome = new WindowChrome();
        chrome.CaptionHeight = 44;
        chrome.CornerRadius = new CornerRadius(22);
        chrome.GlassFrameThickness = new Thickness(-1);
        chrome.ResizeBorderThickness = new Thickness(6);
        WindowChrome.SetWindowChrome(this, chrome);

        Content = BuildRootVisual(); System.IO.File.AppendAllText("app_init.txt", "Visual built\n"); } catch (Exception ex) { System.IO.File.WriteAllText("app_err.txt", ex.ToString()); throw; }

        SourceInitialized += (s, e) => {
            _hwnd = new WindowInteropHelper(this).Handle;
            MARGINS m = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            DwmExtendFrameIntoClientArea(_hwnd, ref m);

            int darkMode = 1;
            DwmSetWindowAttribute(_hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref darkMode, sizeof(int));
            SetNativeBackdrop(_currentBackdrop);

            HwndSource src = HwndSource.FromHwnd(_hwnd);
            if (src != null && src.CompositionTarget != null) {
                src.CompositionTarget.BackgroundColor = Color.FromArgb(0, 0, 0, 0);
            }
        };
    }

    private void SetNativeBackdrop(int type) {
        _currentBackdrop = type;
        if (_hwnd != IntPtr.Zero) {
            DwmSetWindowAttribute(_hwnd, 38 /* DWMWA_SYSTEMBACKDROP_TYPE */, ref type, sizeof(int));
        }
    }

    private UIElement BuildRootVisual() {
        _windowBorder = new Border {
            CornerRadius = new CornerRadius(22),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)),
            Background = new SolidColorBrush(Color.FromArgb(115, 13, 16, 23)) // 45% 透明深底，让 DWM 亚克力桌面像素透出
        };

        Grid masterGrid = new Grid();
        masterGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) }); // 标题栏
        masterGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 主体

        // ── 标题栏 ──
        Grid titleBar = new Grid { Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)) };
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        StackPanel titleLeft = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        TextBlock logo = new TextBlock { Text = "⚡", FontSize = 16, Foreground = new SolidColorBrush(Color.FromRgb(244, 63, 94)), Margin = new Thickness(0, 0, 8, 0) };
        TextBlock appName = new TextBlock { Text = "Little Tao Cat Mi Flash Tool", FontWeight = FontWeights.Bold, FontSize = 13, Foreground = Brushes.White, Margin = new Thickness(0, 0, 8, 0) };
        Border tag = CreateBadge("DWM 真实硬件磨砂在线 · 0% GPU", Color.FromArgb(40, 16, 185, 129), Color.FromRgb(52, 211, 153));
        titleLeft.Children.Add(logo);
        titleLeft.Children.Add(appName);
        titleLeft.Children.Add(tag);
        Grid.SetColumn(titleLeft, 0);

        // 中间控制材质切换
        StackPanel titleMid = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        titleMid.Children.Add(new TextBlock { Text = "系统材质:", Foreground = new SolidColorBrush(Color.FromRgb(160, 165, 175)), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        
        Button btnAcrylic = CreateMiniPillButton("真实亚克力 (Acrylic)", true, (s, e) => SetNativeBackdrop(3));
        Button btnMica = CreateMiniPillButton("云母 (Mica)", false, (s, e) => SetNativeBackdrop(2));
        Button btnMicaAlt = CreateMiniPillButton("深邃 (Mica Alt)", false, (s, e) => SetNativeBackdrop(4));
        titleMid.Children.Add(btnAcrylic);
        titleMid.Children.Add(btnMica);
        titleMid.Children.Add(btnMicaAlt);

        titleMid.Children.Add(new TextBlock { Text = "透光底色:", Foreground = new SolidColorBrush(Color.FromRgb(160, 165, 175)), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 6, 0) });
        _opacitySlider = new Slider { Minimum = 20, Maximum = 220, Value = 115, Width = 80, VerticalAlignment = VerticalAlignment.Center };
        _opacityLabel = new TextBlock { Text = "45%", Foreground = Brushes.White, FontSize = 11, Width = 35, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _opacitySlider.ValueChanged += (s, e) => {
            byte alpha = (byte)_opacitySlider.Value;
            _windowBorder.Background = new SolidColorBrush(Color.FromArgb(alpha, 13, 16, 23));
            _opacityLabel.Text = Math.Round((alpha / 255.0) * 100) + "%";
        };
        titleMid.Children.Add(_opacitySlider);
        titleMid.Children.Add(_opacityLabel);
        Grid.SetColumn(titleMid, 1);

        // 窗口控制按钮
        StackPanel titleRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        Button btnMin = CreateSysBtn("─", (s, e) => WindowState = WindowState.Minimized);
        Button btnClose = CreateSysBtn("✕", (s, e) => Close());
        titleRight.Children.Add(btnMin);
        titleRight.Children.Add(btnClose);
        Grid.SetColumn(titleRight, 2);

        titleBar.Children.Add(titleLeft);
        titleBar.Children.Add(titleMid);
        titleBar.Children.Add(titleRight);
        Grid.SetRow(titleBar, 0);

        // ── 窗口主体（左侧侧边栏 + 右侧主工作区） ──
        Grid bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 左侧栏
        Border sidebar = new Border {
            Background = new SolidColorBrush(Color.FromArgb(60, 10, 12, 18)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(14)
        };
        sidebar.Child = BuildSidebarContent();
        Grid.SetColumn(sidebar, 0);

        // 右侧工作区 (上面内容 + 底部抽屉控制台)
        Grid rightWorkspace = new Grid();
        rightWorkspace.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rightWorkspace.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 主内容滚动区
        ScrollViewer scroller = new ScrollViewer {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(24)
        };
        _mainContentHost = new StackPanel();
        PopulateScrcpyAndFlashPage(_mainContentHost);
        scroller.Content = _mainContentHost;
        Grid.SetRow(scroller, 0);

        // 全局抽屉式日志控制台
        _consoleDrawer = BuildConsoleDrawer();
        Grid.SetRow(_consoleDrawer, 1);

        rightWorkspace.Children.Add(scroller);
        rightWorkspace.Children.Add(_consoleDrawer);
        Grid.SetColumn(rightWorkspace, 1);

        bodyGrid.Children.Add(sidebar);
        bodyGrid.Children.Add(rightWorkspace);
        Grid.SetRow(bodyGrid, 1);

        masterGrid.Children.Add(titleBar);
        masterGrid.Children.Add(bodyGrid);
        _windowBorder.Child = masterGrid;
        return _windowBorder;
    }

    private UIElement BuildSidebarContent() {
        Grid g = new Grid();
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 品牌
        StackPanel brand = new StackPanel { Margin = new Thickness(4, 4, 4, 16) };
        TextBlock brandTitle = new TextBlock { Text = "Little Tao Cat", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
        TextBlock brandSub = new TextBlock { Text = "Mi Flash Tool · Next", FontSize = 10, Foreground = new SolidColorBrush(Color.FromArgb(160, 200, 210, 220)) };
        brand.Children.Add(brandTitle);
        brand.Children.Add(brandSub);
        Grid.SetRow(brand, 0);

        // 导航按钮组
        StackPanel nav = new StackPanel();
        nav.Children.Add(CreateNavBtn("⚡ 小米刷机 (Fastboot)", true));
        nav.Children.Add(CreateNavBtn("🛡️ 9008 深度救砖 (EDL)", false));
        nav.Children.Add(CreateNavBtn("🌱 Root 专区 (Magisk/KSU)", false));
        nav.Children.Add(CreateNavBtn("📦 分区提取 (Payload/Super)", false));
        nav.Children.Add(CreateNavBtn("⬇️ 多线程下载引擎", false));
        nav.Children.Add(CreateNavBtn("📺 Scrcpy 120Hz 极速投屏", false));
        Grid.SetRow(nav, 1);

        // 底部设备状态微卡
        Border devCard = CreateLiquidGlassCard(new Thickness(12));
        StackPanel devSp = new StackPanel();
        Grid topRow = new Grid();
        topRow.Children.Add(new TextBlock { Text = "在线设备", FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)) });
        Border stTag = CreateBadge("ADB 在线", Color.FromArgb(50, 16, 185, 129), Color.FromRgb(110, 231, 183));
        stTag.HorizontalAlignment = HorizontalAlignment.Right;
        topRow.Children.Add(stTag);

        TextBlock devName = new TextBlock { Text = "Xiaomi 14 Pro (shennong)", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, Margin = new Thickness(0, 6, 0, 4) };
        TextBlock devBL = new TextBlock { Text = "BL状态: 已解锁 · 槽位: _a", FontSize = 10, Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153)) };

        devSp.Children.Add(topRow);
        devSp.Children.Add(devName);
        devSp.Children.Add(devBL);
        devCard.Child = devSp;
        Grid.SetRow(devCard, 2);

        g.Children.Add(brand);
        g.Children.Add(nav);
        g.Children.Add(devCard);
        return g;
    }

    private void PopulateScrcpyAndFlashPage(StackPanel host) {
        // 页标题
        TextBlock header = new TextBlock {
            Text = "✨ 纯原生 Windows 11 硬件磨砂 + 液态玻璃真机测试",
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 4)
        };
        TextBlock subHeader = new TextBlock {
            Text = "看背后！你的真实 Windows 桌面壁纸与图标正透在窗口底下！这是 DWM 硬件合成，GPU 占用 0%！",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(251, 146, 60)),
            Margin = new Thickness(0, 0, 0, 20)
        };
        host.Children.Add(header);
        host.Children.Add(subHeader);

        // 2 列卡片网格
        Grid grid = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 左列：Scrcpy 极速投屏控制板 (超精致液态玻璃)
        Border scrcpyCard = CreateLiquidGlassCard(new Thickness(18));
        StackPanel scrcpyPanel = new StackPanel();
        scrcpyPanel.Children.Add(new TextBlock { Text = "📺 Scrcpy 120Hz 极速投屏控制", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 6) });
        scrcpyPanel.Children.Add(new TextBlock { Text = "超低延迟 H.265/AV1 视频硬解 · 息屏控制免烧屏 · 剪贴板双向同步", FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)), Margin = new Thickness(0, 0, 0, 14) });

        // 开关行
        WrapPanel toggles = new WrapPanel { Margin = new Thickness(0, 0, 0, 16) };
        toggles.Children.Add(CreateToggleTag("息屏操作", true));
        toggles.Children.Add(CreateToggleTag("窗口置顶", true));
        toggles.Children.Add(CreateToggleTag("保持常亮", true));
        toggles.Children.Add(CreateToggleTag("120 FPS 电竞高刷", true));
        scrcpyPanel.Children.Add(toggles);

        // 启动按钮
        Button startScrcpyBtn = CreatePrimaryLiquidButton("▶ 立即启动 120Hz 无线极速投屏", (s, e) => {
            AppendLog("SCRCPY", "CMD", "scrcpy --max-fps 120 --video-bit-rate 32M --video-codec h265 --turn-screen-off");
            AppendLog("SCRCPY", "SUCCESS", "120FPS 视频流握手成功，DirectX 硬件渲染管道建立！");
            ExpandConsole();
        });
        scrcpyPanel.Children.Add(startScrcpyBtn);

        // 硬件物理按键面板
        TextBlock keyTitle = new TextBlock { Text = "🕹️ 手机实体按键远程映射:", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, Margin = new Thickness(0, 18, 0, 8) };
        scrcpyPanel.Children.Add(keyTitle);

        WrapPanel keys = new WrapPanel();
        keys.Children.Add(CreateKeyButton("⚡ 电源键", (s, e) => AppendLog("ADB", "CMD", "adb shell input keyevent 26 (POWER)")));
        keys.Children.Add(CreateKeyButton("↩️ 返回键", (s, e) => AppendLog("ADB", "CMD", "adb shell input keyevent 4 (BACK)")));
        keys.Children.Add(CreateKeyButton("🏠 桌面键", (s, e) => AppendLog("ADB", "CMD", "adb shell input keyevent 3 (HOME)")));
        keys.Children.Add(CreateKeyButton("📑 多任务", (s, e) => AppendLog("ADB", "CMD", "adb shell input keyevent 187 (APP_SWITCH)")));
        keys.Children.Add(CreateKeyButton("📸 截屏", (s, e) => AppendLog("ADB", "CMD", "adb shell screencap -p /sdcard/s.png")));
        scrcpyPanel.Children.Add(keys);

        scrcpyCard.Child = scrcpyPanel;
        Grid.SetColumn(scrcpyCard, 0);

        // 右列：线刷控制与小猫絮语
        StackPanel rightCol = new StackPanel();

        Border tipCard = CreateLiquidGlassCard(new Thickness(16));
        tipCard.Background = new SolidColorBrush(Color.FromArgb(40, 244, 63, 94)); // 玫瑰红轻雾
        StackPanel tipSp = new StackPanel();
        tipSp.Children.Add(new TextBlock { Text = "🐱 小猫的液态玻璃絮语", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 6) });
        tipSp.Children.Add(new TextBlock {
            Text = "“把窗口在屏幕上拖动走走看！是不是能清清楚楚看到桌面壁纸在底下流动模糊？而且电脑风扇完全不转，这就是原生 Acrylic 的真正威力~”",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(230, 255, 230, 235)),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18
        });
        tipCard.Child = tipSp;
        rightCol.Children.Add(tipCard);

        Border flashCard = CreateLiquidGlassCard(new Thickness(16));
        flashCard.Margin = new Thickness(0, 14, 0, 0);
        StackPanel flashSp = new StackPanel();
        flashSp.Children.Add(new TextBlock { Text = "⚡ 原厂 Fastboot 烧录管道", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 6) });
        flashSp.Children.Add(new TextBlock { Text = "固件包: shennong_images_OS2.0.1.0 (已就绪)", FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)), Margin = new Thickness(0, 0, 0, 12) });

        Button startFlashBtn = CreatePrimaryLiquidButton("🚀 模拟安全刷写 (触发抽屉控制台)", (s, e) => {
            ExpandConsole();
            AppendLog("FASTBOOT", "CMD", "fastboot getvar product");
            AppendLog("FASTBOOT", "INFO", "product: shennong (Xiaomi 14 Pro)");
            AppendLog("FASTBOOT", "SUCCESS", "unlocked: yes (BL check passed)");
            AppendLog("FASTBOOT", "CMD", "fastboot flash boot_a boot.img [0.38s OKAY]");
            AppendLog("FASTBOOT", "CMD", "fastboot flash super super.img (9.2GB) [OKAY]");
            AppendLog("SYS", "SUCCESS", "🎉 线刷完成！设备正在重启进入 HyperOS 系统！");
        });
        flashSp.Children.Add(startFlashBtn);
        flashCard.Child = flashSp;
        rightCol.Children.Add(flashCard);

        Grid.SetColumn(rightCol, 2);

        grid.Children.Add(scrcpyCard);
        grid.Children.Add(rightCol);
        host.Children.Add(grid);
    }

    private Border BuildConsoleDrawer() {
        Border drawer = new Border {
            Background = new SolidColorBrush(Color.FromArgb(210, 8, 11, 18)), // 抽屉深色毛玻璃
            BorderBrush = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Height = 38
        };

        Grid drawerLayout = new Grid();
        drawerLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) }); // 顶部栏
        drawerLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 展开流区

        // 顶部精简状态栏
        Grid bar = new Grid { Margin = new Thickness(14, 0, 14, 0), Cursor = Cursors.Hand };
        bar.MouseLeftButtonDown += (s, e) => ToggleConsole();

        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 左侧
        StackPanel barLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        barLeft.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(Color.FromRgb(52, 211, 153)), Margin = new Thickness(0, 0, 8, 0) });
        barLeft.Children.Add(new TextBlock { Text = ">_ 控制台", FontWeight = FontWeights.Bold, FontSize = 12, Foreground = Brushes.White, Margin = new Thickness(0, 0, 8, 0) });
        barLeft.Children.Add(CreateBadge("READY", Color.FromArgb(40, 255, 255, 255), Color.FromRgb(200, 205, 215)));
        Grid.SetColumn(barLeft, 0);

        // 中间单行跑马灯
        StackPanel barMid = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
        _tickerTime = new TextBlock { Text = "[13:20:00]", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(120, 130, 145)), Margin = new Thickness(0, 0, 6, 0) };
        _tickerText = new TextBlock { Text = "DWM Acrylic 硬件合成器握手成功 · 桌面背景已实时透出", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(210, 215, 225)) };
        barMid.Children.Add(_tickerTime);
        barMid.Children.Add(_tickerText);
        Grid.SetColumn(barMid, 1);

        // 右侧展开按钮
        StackPanel barRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _toggleConsoleBtn = new Button {
            Content = "▲ 展开终端",
            FontSize = 11,
            Padding = new Thickness(10, 3, 10, 3),
            Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand
        };
        _toggleConsoleBtn.Click += (s, e) => ToggleConsole();
        barRight.Children.Add(_toggleConsoleBtn);
        Grid.SetColumn(barRight, 2);

        bar.Children.Add(barLeft);
        bar.Children.Add(barMid);
        bar.Children.Add(barRight);
        Grid.SetRow(bar, 0);

        // 展开后的多通道控制台面板
        _consoleContentPanel = new StackPanel { Margin = new Thickness(14, 4, 14, 14), Visibility = Visibility.Collapsed };

        // 过滤栏
        StackPanel filterBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        filterBar.Children.Add(CreateFilterPill("全部 (6)", true));
        filterBar.Children.Add(CreateFilterPill("Fastboot (3)", false));
        filterBar.Children.Add(CreateFilterPill("ADB (2)", false));
        filterBar.Children.Add(CreateFilterPill("Scrcpy (1)", false));
        _consoleContentPanel.Children.Add(filterBar);

        // 滚动日志流
        ScrollViewer logScroll = new ScrollViewer { Height = 175, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _consoleLogStream = new StackPanel();
        logScroll.Content = _consoleLogStream;
        _consoleContentPanel.Children.Add(logScroll);

        Grid.SetRow(_consoleContentPanel, 1);

        drawerLayout.Children.Add(bar);
        drawerLayout.Children.Add(_consoleContentPanel);
        drawer.Child = drawerLayout;
        return drawer;
    }

    private void ToggleConsole() {
        if (!_isConsoleExpanded) {
            ExpandConsole();
        } else {
            CollapseConsole();
        }
    }

    private void ExpandConsole() {
        _isConsoleExpanded = true;
        _consoleDrawer.Height = 240;
        _consoleContentPanel.Visibility = Visibility.Visible;
        _toggleConsoleBtn.Content = "▼ 收起终端";
    }

    private void CollapseConsole() {
        _isConsoleExpanded = false;
        _consoleDrawer.Height = 38;
        _consoleContentPanel.Visibility = Visibility.Collapsed;
        _toggleConsoleBtn.Content = "▲ 展开终端";
    }

    private void AppendLog(string cat, string lvl, string msg) {
        string t = DateTime.Now.ToString("HH:mm:ss");
        _tickerTime.Text = "[" + t + "]";
        _tickerText.Text = "[" + cat + "] " + msg;

        TextBlock line = new TextBlock {
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 2)
        };
        line.Inlines.Add(new System.Windows.Documents.Run("[" + t + "] ") { Foreground = new SolidColorBrush(Color.FromRgb(120, 130, 145)) });
        line.Inlines.Add(new System.Windows.Documents.Run("[" + cat + "] ") { Foreground = new SolidColorBrush(Color.FromRgb(244, 63, 94)), FontWeight = FontWeights.Bold });
        line.Inlines.Add(new System.Windows.Documents.Run("<" + lvl + "> ") { Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153)) });
        line.Inlines.Add(new System.Windows.Documents.Run(msg) { Foreground = Brushes.White });

        _consoleLogStream.Children.Add(line);
    }

    // ── 液态玻璃 UI 积木构建辅助 ──
    private Border CreateLiquidGlassCard(Thickness padding) {
        Border b = new Border {
            Background = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255)), // 极通透白色反光层
            BorderBrush = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)), // 顶部高光边框
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = padding
        };
        // 柔和弥散阴影
        b.Effect = new DropShadowEffect {
            Color = Colors.Black,
            Direction = 270,
            ShadowDepth = 6,
            Opacity = 0.35,
            BlurRadius = 24
        };
        return b;
    }

    private Button CreatePrimaryLiquidButton(string text, RoutedEventHandler onClick) {
        Button btn = new Button {
            Content = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Padding = new Thickness(16, 10, 16, 10),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        LinearGradientBrush lgb = new LinearGradientBrush();
        lgb.StartPoint = new Point(0, 0);
        lgb.EndPoint = new Point(1, 1);
        lgb.GradientStops.Add(new GradientStop(Color.FromRgb(244, 63, 94), 0));
        lgb.GradientStops.Add(new GradientStop(Color.FromRgb(251, 113, 133), 1));
        btn.Background = lgb;
        btn.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255));
        btn.BorderThickness = new Thickness(1);
        btn.Click += onClick;
        return btn;
    }

    private Button CreateKeyButton(string label, RoutedEventHandler onClick) {
        Button b = new Button {
            Content = label,
            FontSize = 11,
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 0, 8, 8),
            Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand
        };
        b.Click += onClick;
        return b;
    }

    private Border CreateBadge(string text, Color bg, Color fg) {
        Border b = new Border {
            Background = new SolidColorBrush(bg),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, fg.R, fg.G, fg.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center
        };
        b.Child = new TextBlock { Text = text, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(fg) };
        return b;
    }

    private Button CreateMiniPillButton(string text, bool active, RoutedEventHandler onClick) {
        Button b = new Button {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 4, 0),
            Background = active ? new SolidColorBrush(Color.FromArgb(80, 244, 63, 94)) : new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand
        };
        b.Click += onClick;
        return b;
    }

    private Button CreateFilterPill(string text, bool active) {
        return new Button {
            Content = text,
            FontSize = 10,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 0),
            Background = active ? new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)) : new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            BorderThickness = new Thickness(1)
        };
    }

    private Border CreateToggleTag(string text, bool check) {
        Border b = new Border {
            Background = new SolidColorBrush(Color.FromArgb(25, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 8, 8)
        };
        StackPanel sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = check ? "✓ " : "○ ", Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153)), FontWeight = FontWeights.Bold, FontSize = 11 });
        sp.Children.Add(new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 11 });
        b.Child = sp;
        return b;
    }

    private Button CreateNavBtn(string text, bool active) {
        Button b = new Button {
            Content = text,
            FontSize = 12,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 4),
            Background = active ? new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)) : Brushes.Transparent,
            Foreground = active ? Brushes.White : new SolidColorBrush(Color.FromArgb(170, 200, 210, 220)),
            BorderBrush = active ? new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)) : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand
        };
        return b;
    }

    private Button CreateSysBtn(string text, RoutedEventHandler onClick) {
        Button b = new Button {
            Content = text,
            Width = 32,
            Height = 26,
            FontSize = 11,
            Background = Brushes.Transparent,
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        b.Click += onClick;
        return b;
    }

    [STAThread]
    public static void Main() { try {
        Application app = new Application();
        app.Run(new LiquidGlassApp()); } catch (Exception ex) { System.IO.File.WriteAllText("main_err.txt", ex.ToString()); }
    }
}

