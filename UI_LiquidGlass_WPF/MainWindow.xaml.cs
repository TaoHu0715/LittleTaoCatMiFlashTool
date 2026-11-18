using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace LiquidGlass;

public partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public WindowCompositionAttribute Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    private enum WindowCompositionAttribute { WCA_ACCENT_POLICY = 19 }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public AccentState AccentState;
        public int AccentFlags;
        public int GradientColor; // ABGR
        public int AnimationId;
    }

    private enum AccentState
    {
        ACCENT_DISABLED = 0,
        ACCENT_ENABLE_ACRYLICBLURBEHIND = 4
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private bool _isDark = true;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            // ═══ 关键：WPF 渲染目标透明——没有这行 DWM blur 会被 WPF 黑色底遮住 ═══
            var hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            if (hwndSource != null)
                hwndSource.CompositionTarget.BackgroundColor = System.Windows.Media.Colors.Transparent;
            ApplyAcrylicBlur();
            ApplyRoundedCorners();
        };
        Loaded += (_, _) => ApplyTheme();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category == Microsoft.Win32.UserPreferenceCategory.General)
                Dispatcher.BeginInvoke(() => ApplyTheme());
        };
    }

    private static bool IsSystemDark()
    {
        var v = Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1);
        return v is 0;
    }

    private void ApplyAcrylicBlur()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var accent = new AccentPolicy
        {
            AccentState = AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND,
            AccentFlags = 2,
            GradientColor = 0x01000000 // 极浅 tint，让桌面充分透出
        };
        var size = Marshal.SizeOf(accent);
        var ptr = Marshal.AllocHGlobal(size);
        Marshal.StructureToPtr(accent, ptr, false);
        var data = new WindowCompositionAttributeData
        {
            Attribute = WindowCompositionAttribute.WCA_ACCENT_POLICY,
            SizeOfData = size,
            Data = ptr
        };
        SetWindowCompositionAttribute(hwnd, ref data);
        Marshal.FreeHGlobal(ptr);
    }

    private void ApplyRoundedCorners()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int round = 2; // DWMWCP_ROUND（Win11 圆角；Win10 自动忽略）
        DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
    }

    private void ApplyTheme()
    {
        _isDark = IsSystemDark();
        var fg = _isDark ? Color.FromRgb(240, 242, 245) : Color.FromRgb(26, 30, 36);
        TitleText.Foreground = new SolidColorBrush(fg);
        ModeText.Foreground = new SolidColorBrush(fg);
        ThemeToggle.Foreground = new SolidColorBrush(fg);
        TitleTheme.Text = _isDark ? "· 深色" : "· 浅色";
        ModeText.Text = _isDark ? "深色模式" : "浅色模式";
    }

    private void OnToggleTheme(object sender, RoutedEventArgs e)
    {
        var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: true);
        var cur = key?.GetValue("AppsUseLightTheme");
        if (cur is int i) key?.SetValue("AppsUseLightTheme", i == 1 ? 0 : 1);
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
