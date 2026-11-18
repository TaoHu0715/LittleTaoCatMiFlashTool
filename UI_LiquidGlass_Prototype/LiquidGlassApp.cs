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

// ═══════════════════════════════════════════════════════════
// 真正的双层液态玻璃控件 (True Dual-Layer Liquid Glass Panel)
// 包含：3D斜角外反光框 + 物理厚度内透镜刃 + 曲面镜面反射 + 悬浮动态光泽
// ═══════════════════════════════════════════════════════════
public class LiquidGlassPanel : Border {
    private Border _innerLens;
    private LinearGradientBrush _rimBrush;
    private LinearGradientBrush _surfaceBrush;
    private Border _specularGlare;

    public LiquidGlassPanel(Thickness padding, Color? causticTint = null) {
        CornerRadius = new CornerRadius(20);
        BorderThickness = new Thickness(1.2);

        // 1. 外斜角切面反光描边（左上钻石高光，右下折射暗角）
        _rimBrush = new LinearGradientBrush {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1)
        };
        _rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(245, 255, 255, 255), 0.0)); // 96% 极光银白高光
        _rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(130, 255, 255, 255), 0.22));
        _rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(40, 255, 255, 255), 0.65));
        _rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(50, 0, 0, 0), 1.0)); // 底角暗部折射阴影
        BorderBrush = _rimBrush;

        // 弥散玻璃柔和光影
        Effect = new DropShadowEffect {
            Color = Colors.Black,
            Direction = 270,
            ShadowDepth = 10,
            Opacity = 0.50,
            BlurRadius = 32
        };

        // 2. 内部透镜高光内胆（制造出 8mm 弧形玻璃的物理厚度感）
        _innerLens = new Border {
            CornerRadius = new CornerRadius(19),
            BorderThickness = new Thickness(1.2, 1.2, 0, 0), // 顶部与左侧极光内倒角刃！
            Padding = padding
        };

        LinearGradientBrush lipBrush = new LinearGradientBrush {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        lipBrush.GradientStops.Add(new GradientStop(Color.FromArgb(170, 255, 255, 255), 0.0)); // 67% 白色透镜内刃！
        lipBrush.GradientStops.Add(new GradientStop(Color.FromArgb(30, 255, 255, 255), 0.25));
        lipBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0));
        _innerLens.BorderBrush = lipBrush;

        // 3. 玻璃材质主体渐变折射层
        _surfaceBrush = new LinearGradientBrush {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0.85, 1)
        };
        _surfaceBrush.GradientStops.Add(new GradientStop(Color.FromArgb(58, 255, 255, 255), 0.0)); // 镜面流光
        _surfaceBrush.GradientStops.Add(new GradientStop(Color.FromArgb(24, 255, 255, 255), 0.22));
        _surfaceBrush.GradientStops.Add(new GradientStop(Color.FromArgb(10, 255, 255, 255), 0.55));
        if (causticTint.HasValue) {
            Color ct = causticTint.Value;
            _surfaceBrush.GradientStops.Add(new GradientStop(Color.FromArgb(55, ct.R, ct.G, ct.B), 1.0));
        } else {
            _surfaceBrush.GradientStops.Add(new GradientStop(Color.FromArgb(36, 15, 22, 34), 1.0)); // 深色水晶底色
        }
        _innerLens.Background = _surfaceBrush;

        // 4. 顶部曲面镜面反光流光弧（Top Curved Glare）
        Grid innerGrid = new Grid();
        _specularGlare = new Border {
            Height = 44,
            VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(19, 19, 0, 0),
            IsHitTestVisible = false
        };
        LinearGradientBrush glareBrush = new LinearGradientBrush {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1)
        };
        glareBrush.GradientStops.Add(new GradientStop(Color.FromArgb(48, 255, 255, 255), 0.0));
        glareBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0));
        _specularGlare.Background = glareBrush;

        innerGrid.Children.Add(_specularGlare);

        ContentControl slot = new ContentControl { IsTabStop = false };
        innerGrid.Children.Add(slot);

        _innerLens.Child = innerGrid;
        base.Child = _innerLens;

        // 5. 交互动态光泽：鼠标悬停时高光更亮、玻璃更润
        MouseEnter += (s, e) => {
            _rimBrush.GradientStops[0].Color = Color.FromArgb(255, 255, 255, 255);
            _surfaceBrush.GradientStops[0].Color = Color.FromArgb(88, 255, 255, 255);
            _specularGlare.Opacity = 1.3;
        };
        MouseLeave += (s, e) => {
            _rimBrush.GradientStops[0].Color = Color.FromArgb(245, 255, 255, 255);
            _surfaceBrush.GradientStops[0].Color = Color.FromArgb(58, 255, 255, 255);
            _specularGlare.Opacity = 1.0;
        };
    }

    public new UIElement Child {
        get {
            Grid g = (Grid)_innerLens.Child;
            ContentControl slot = (ContentControl)g.Children[1];
            return (UIElement)slot.Content;
        }
        set {
            Grid g = (Grid)_innerLens.Child;
            ContentControl slot = (ContentControl)g.Children[1];
            slot.Content = value;
        }
    }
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

    public LiquidGlassApp() {
        Width = 1260;
        Height = 840;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true; // 确保直接置顶显示在屏幕最前方！

        WindowChrome chrome = new WindowChrome();
        chrome.CaptionHeight = 44;
        chrome.CornerRadius = new CornerRadius(22);
        chrome.GlassFrameThickness = new Thickness(-1);
        chrome.ResizeBorderThickness = new Thickness(6);
        WindowChrome.SetWindowChrome(this, chrome);

        Content = BuildRootVisual();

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
        Grid rootLayout = new Grid();

        // ── 底层极光彩色光晕层（散发液态折射彩晕） ──
        Canvas auroraCanvas = new Canvas { IsHitTestVisible = false };
        Ellipse aurora1 = new Ellipse {
            Width = 460,
            Height = 360,
            Fill = new RadialGradientBrush {
                GradientStops = new GradientStopCollection {
                    new GradientStop(Color.FromArgb(55, 244, 63, 94), 0.0), // 胡桃赤红微光
                    new GradientStop(Color.FromArgb(0, 244, 63, 94), 1.0)
                }
            }
        };
        Canvas.SetLeft(aurora1, -80);
        Canvas.SetTop(aurora1, -80);

        Ellipse aurora2 = new Ellipse {
            Width = 420,
            Height = 320,
            Fill = new RadialGradientBrush {
                GradientStops = new GradientStopCollection {
                    new GradientStop(Color.FromArgb(45, 6, 182, 212), 0.0), // 极光冰蓝微光
                    new GradientStop(Color.FromArgb(0, 6, 182, 212), 1.0)
                }
            }
        };
        Canvas.SetRight(aurora2, -60);
        Canvas.SetBottom(aurora2, 30);

        auroraCanvas.Children.Add(aurora1);
        auroraCanvas.Children.Add(aurora2);
        rootLayout.Children.Add(auroraCanvas);

        // ── 窗口双层玻璃主体外框 ──
        _windowBorder = new Border {
            CornerRadius = new CornerRadius(22),
            BorderThickness = new Thickness(1.2),
            BorderBrush = new LinearGradientBrush {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops = new GradientStopCollection {
                    new GradientStop(Color.FromArgb(210, 255, 255, 255), 0.0), // 窗口外框高光
                    new GradientStop(Color.FromArgb(60, 255, 255, 255), 0.3),
                    new GradientStop(Color.FromArgb(20, 255, 255, 255), 0.7),
                    new GradientStop(Color.FromArgb(40, 0, 0, 0), 1.0)
                }
            },
            Background = new SolidColorBrush(Color.FromArgb(85, 13, 16, 23)) // 33% 默认透明度，让桌面透视感更加强烈！
        };

        Grid masterGrid = new Grid();
        masterGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) }); // 标题栏
        masterGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 主体

        // ── 标题栏 ──
        Grid titleBar = new Grid {
            Background = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255))
        };
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        StackPanel titleLeft = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        TextBlock logo = new TextBlock { Text = "⚡", FontSize = 16, Foreground = new SolidColorBrush(Color.FromRgb(244, 63, 94)), Margin = new Thickness(0, 0, 8, 0) };
        TextBlock appName = new TextBlock { Text = "Little Tao Cat Mi Flash Tool", FontWeight = FontWeights.Bold, FontSize = 13, Foreground = Brushes.White, Margin = new Thickness(0, 0, 8, 0) };
        Border tag = CreateBadge("Apple visionOS 级双层液态玻璃", Color.FromArgb(50, 244, 63, 94), Color.FromRgb(251, 113, 133));
        titleLeft.Children.Add(logo);
        titleLeft.Children.Add(appName);
        titleLeft.Children.Add(tag);
        Grid.SetColumn(titleLeft, 0);

        // 中间控制材质切换
        StackPanel titleMid = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        titleMid.Children.Add(new TextBlock { Text = "系统材质:", Foreground = new SolidColorBrush(Color.FromRgb(170, 175, 185)), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        
        Button btnAcrylic = CreateMiniPillButton("真实亚克力 (Acrylic)", true, (s, e) => SetNativeBackdrop(3));
        Button btnMica = CreateMiniPillButton("云母 (Mica)", false, (s, e) => SetNativeBackdrop(2));
        Button btnMicaAlt = CreateMiniPillButton("深邃 (Mica Alt)", false, (s, e) => SetNativeBackdrop(4));
        titleMid.Children.Add(btnAcrylic);
        titleMid.Children.Add(btnMica);
        titleMid.Children.Add(btnMicaAlt);

        titleMid.Children.Add(new TextBlock { Text = "透光底色:", Foreground = new SolidColorBrush(Color.FromRgb(170, 175, 185)), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 6, 0) });
        _opacitySlider = new Slider { Minimum = 20, Maximum = 220, Value = 85, Width = 80, VerticalAlignment = VerticalAlignment.Center };
        _opacityLabel = new TextBlock { Text = "33%", Foreground = Brushes.White, FontSize = 11, Width = 35, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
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

        WindowChrome.SetIsHitTestVisibleInChrome(titleMid, true);
        WindowChrome.SetIsHitTestVisibleInChrome(titleRight, true);
        titleBar.MouseLeftButtonDown += (s, e) => {
            if (e.ClickCount == 1 && e.LeftButton == MouseButtonState.Pressed) DragMove();
        };

        titleBar.Children.Add(titleLeft);
        titleBar.Children.Add(titleMid);
        titleBar.Children.Add(titleRight);
        Grid.SetRow(titleBar, 0);

        // ── 窗口主体（左侧侧边栏 + 右侧主工作区） ──
        Grid bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 左侧栏（深色液态玻璃侧栏）
        Border sidebar = new Border {
            Background = new SolidColorBrush(Color.FromArgb(70, 10, 12, 18)),
            BorderBrush = new LinearGradientBrush {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops = new GradientStopCollection {
                    new GradientStop(Color.FromArgb(70, 255, 255, 255), 0),
                    new GradientStop(Color.FromArgb(15, 255, 255, 255), 1)
                }
            },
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

        rootLayout.Children.Add(_windowBorder);
        return rootLayout;
    }

    private UIElement BuildSidebarContent() {
        Grid g = new Grid();
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 品牌
        StackPanel brand = new StackPanel { Margin = new Thickness(4, 4, 4, 18) };
        TextBlock brandTitle = new TextBlock { Text = "Little Tao Cat", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
        TextBlock brandSub = new TextBlock { Text = "Mi Flash Tool · Next", FontSize = 10, Foreground = new SolidColorBrush(Color.FromArgb(160, 200, 210, 220)) };
        brand.Children.Add(brandTitle);
        brand.Children.Add(brandSub);
        Grid.SetRow(brand, 0);

        // 导航按钮组（带液态玻璃药丸胶囊）
        StackPanel nav = new StackPanel();
        nav.Children.Add(CreateNavBtn("⚡ 小米刷机 (Fastboot)", true));
        nav.Children.Add(CreateNavBtn("🛡️ 9008 深度救砖 (EDL)", false));
        nav.Children.Add(CreateNavBtn("🌱 Root 专区 (Magisk/KSU)", false));
        nav.Children.Add(CreateNavBtn("📦 分区提取 (Payload/Super)", false));
        nav.Children.Add(CreateNavBtn("⬇️ 多线程下载引擎", false));
        nav.Children.Add(CreateNavBtn("📺 Scrcpy 120Hz 极速投屏", false));
        Grid.SetRow(nav, 1);

        // 底部设备状态微卡 (双层液态玻璃卡)
        LiquidGlassPanel devCard = new LiquidGlassPanel(new Thickness(12), Color.FromRgb(16, 185, 129));
        StackPanel devSp = new StackPanel();
        Grid topRow = new Grid();
        topRow.Children.Add(new TextBlock { Text = "在线设备", FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)) });
        Border stTag = CreateBadge("ADB 在线", Color.FromArgb(60, 16, 185, 129), Color.FromRgb(110, 231, 183));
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
            Text = "✨ 双层液态玻璃（Liquid Glass）视觉系统",
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 4)
        };
        TextBlock subHeader = new TextBlock {
            Text = "3D 钻石斜角外框 + 物理厚度透镜内刃 + 曲面镜面反射 + 悬浮动态光泽！鼠标移上去看液态反光！",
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

        // 左列：Scrcpy 极速投屏控制板 (超精致真液态玻璃)
        LiquidGlassPanel scrcpyCard = new LiquidGlassPanel(new Thickness(18));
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

        // 启动按钮 (果冻高光液态按钮)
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

        // 带赤红光晕的液态玻璃卡
        LiquidGlassPanel tipCard = new LiquidGlassPanel(new Thickness(16), Color.FromRgb(244, 63, 94));
        StackPanel tipSp = new StackPanel();
        tipSp.Children.Add(new TextBlock { Text = "🐱 小猫的液态玻璃絮语", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 6) });
        tipSp.Children.Add(new TextBlock {
            Text = "“看卡片边缘！顶部有一道极细致的钻石高光倒角，卡片内胆还有透镜折射反光，鼠标移上来还会泛起液态光泽，像不像一块悬浮的融化玻璃水晶？”",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(240, 255, 235, 240)),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18
        });
        tipCard.Child = tipSp;
        rightCol.Children.Add(tipCard);

        LiquidGlassPanel flashCard = new LiquidGlassPanel(new Thickness(16));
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
            Background = new SolidColorBrush(Color.FromArgb(220, 8, 11, 18)), // 抽屉深色毛玻璃
            BorderBrush = new LinearGradientBrush {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0),
                GradientStops = new GradientStopCollection {
                    new GradientStop(Color.FromArgb(120, 255, 255, 255), 0),
                    new GradientStop(Color.FromArgb(30, 255, 255, 255), 1)
                }
            },
            BorderThickness = new Thickness(0, 1.2, 0, 0),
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
        _tickerTime = new TextBlock { Text = "[14:20:00]", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(120, 130, 145)), Margin = new Thickness(0, 0, 6, 0) };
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

    private static LinearGradientBrush CreateLinearBrush(Point start, Point end) {
        return new LinearGradientBrush { StartPoint = start, EndPoint = end };
    }

    // ── 液态玻璃果冻按钮 ──
    private Button CreatePrimaryLiquidButton(string text, RoutedEventHandler onClick) {
        Button btn = new Button {
            Content = text,
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            Padding = new Thickness(20, 11, 20, 11),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        LinearGradientBrush lgb = CreateLinearBrush(new Point(0, 0), new Point(1, 1));
        lgb.GradientStops.Add(new GradientStop(Color.FromRgb(244, 63, 94), 0));
        lgb.GradientStops.Add(new GradientStop(Color.FromRgb(251, 113, 133), 0.5));
        lgb.GradientStops.Add(new GradientStop(Color.FromRgb(225, 29, 72), 1));
        btn.Background = lgb;

        LinearGradientBrush bBorder = CreateLinearBrush(new Point(0, 0), new Point(0, 1));
        bBorder.GradientStops.Add(new GradientStop(Color.FromArgb(220, 255, 255, 255), 0));
        bBorder.GradientStops.Add(new GradientStop(Color.FromArgb(60, 255, 255, 255), 1));
        btn.BorderBrush = bBorder;
        btn.BorderThickness = new Thickness(1.2);

        btn.Effect = new DropShadowEffect {
            Color = Color.FromRgb(244, 63, 94),
            Direction = 270,
            ShadowDepth = 6,
            Opacity = 0.65,
            BlurRadius = 22
        };
        btn.Click += onClick;
        return btn;
    }

    // ── 3D 液态玻璃实体按键 ──
    private Button CreateKeyButton(string label, RoutedEventHandler onClick) {
        Button b = new Button {
            Content = label,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Padding = new Thickness(13, 8, 13, 8),
            Margin = new Thickness(0, 0, 8, 8),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(1.2, 1.2, 0, 0),
            Cursor = Cursors.Hand
        };
        LinearGradientBrush bg = CreateLinearBrush(new Point(0, 0), new Point(0, 1));
        bg.GradientStops.Add(new GradientStop(Color.FromArgb(50, 255, 255, 255), 0));
        bg.GradientStops.Add(new GradientStop(Color.FromArgb(15, 255, 255, 255), 1));
        b.Background = bg;

        LinearGradientBrush border = CreateLinearBrush(new Point(0, 0), new Point(0, 1));
        border.GradientStops.Add(new GradientStop(Color.FromArgb(180, 255, 255, 255), 0));
        border.GradientStops.Add(new GradientStop(Color.FromArgb(30, 255, 255, 255), 1));
        b.BorderBrush = border;

        b.Click += onClick;
        return b;
    }

    private Border CreateBadge(string text, Color bg, Color fg) {
        Border b = new Border {
            Background = new SolidColorBrush(bg),
            BorderBrush = new LinearGradientBrush {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops = new GradientStopCollection {
                    new GradientStop(Color.FromArgb(160, 255, 255, 255), 0),
                    new GradientStop(Color.FromArgb(40, fg.R, fg.G, fg.B), 1)
                }
            },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 3, 10, 3),
            VerticalAlignment = VerticalAlignment.Center
        };
        b.Child = new TextBlock { Text = text, FontSize = 10, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(fg) };
        return b;
    }

    private Button CreateMiniPillButton(string text, bool active, RoutedEventHandler onClick) {
        Button b = new Button {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 0, 5, 0),
            Background = active ? new SolidColorBrush(Color.FromArgb(100, 244, 63, 94)) : new SolidColorBrush(Color.FromArgb(35, 255, 255, 255)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(1.2, 1.2, 0, 0),
            Cursor = Cursors.Hand
        };
        LinearGradientBrush border = CreateLinearBrush(new Point(0, 0), new Point(0, 1));
        border.GradientStops.Add(new GradientStop(Color.FromArgb(180, 255, 255, 255), 0));
        border.GradientStops.Add(new GradientStop(Color.FromArgb(40, 255, 255, 255), 1));
        b.BorderBrush = border;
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
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1.2, 1.2, 0, 0),
            Padding = new Thickness(11, 6, 11, 6),
            Margin = new Thickness(0, 0, 8, 8)
        };
        LinearGradientBrush border = CreateLinearBrush(new Point(0, 0), new Point(0, 1));
        border.GradientStops.Add(new GradientStop(Color.FromArgb(170, 255, 255, 255), 0));
        border.GradientStops.Add(new GradientStop(Color.FromArgb(20, 255, 255, 255), 1));
        b.BorderBrush = border;

        LinearGradientBrush bg = CreateLinearBrush(new Point(0, 0), new Point(0.5, 1));
        bg.GradientStops.Add(new GradientStop(Color.FromArgb(45, 255, 255, 255), 0));
        bg.GradientStops.Add(new GradientStop(Color.FromArgb(14, 255, 255, 255), 1));
        b.Background = bg;

        StackPanel sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new Ellipse {
            Width = 6,
            Height = 6,
            Fill = new SolidColorBrush(Color.FromRgb(52, 211, 153)),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        sp.Children.Add(new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.Medium });
        b.Child = sp;
        return b;
    }

    private Button CreateNavBtn(string text, bool active) {
        Button b = new Button {
            Content = text,
            FontSize = 12,
            FontWeight = active ? FontWeights.Bold : FontWeights.Normal,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand
        };
        if (active) {
            LinearGradientBrush activeBg = CreateLinearBrush(new Point(0, 0), new Point(1, 1));
            activeBg.GradientStops.Add(new GradientStop(Color.FromArgb(70, 255, 255, 255), 0));
            activeBg.GradientStops.Add(new GradientStop(Color.FromArgb(25, 255, 255, 255), 1));
            b.Background = activeBg;

            LinearGradientBrush activeBorder = CreateLinearBrush(new Point(0, 0), new Point(0, 1));
            activeBorder.GradientStops.Add(new GradientStop(Color.FromArgb(220, 255, 255, 255), 0));
            activeBorder.GradientStops.Add(new GradientStop(Color.FromArgb(50, 255, 255, 255), 1));
            b.BorderBrush = activeBorder;
            b.BorderThickness = new Thickness(1.2, 1.2, 0, 0);
            b.Foreground = Brushes.White;
        } else {
            b.Background = Brushes.Transparent;
            b.BorderThickness = new Thickness(0);
            b.Foreground = new SolidColorBrush(Color.FromArgb(170, 210, 220, 235));
        }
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
    public static void Main() {
        Application app = new Application();
        app.Run(new LiquidGlassApp());
    }
}
