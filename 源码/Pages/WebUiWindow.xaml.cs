using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using RomExtractor.Services;

namespace RomExtractor;

/// <summary>
/// 模块 WebUI 内置窗口：用 WebView2 打开设备上的 httpd 服务，并注入 ksu/apatch 桥，
/// 使 WebUI 的 root 功能（应用列表 / 执行命令等）在电脑上可用。
/// </summary>
public sealed partial class WebUiWindow : Window
{
    private readonly string _adb;
    private readonly string _serial;
    private readonly string _url;
    private readonly int _port;
    private readonly string? _moduleDirectory;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _closed;
    private long _navigationEpoch;

    /// <summary>受信来源（模块 WebUI 自身的 httpd）。JS 桥消息与页内导航都限制在这个源内，
    /// 否则页面里引用的任何第三方 JS / 用户点出去的任意网页都能通过桥拿到手机 root shell。</summary>
    private readonly string _allowedOrigin;

    public WebUiWindow(string adb, string serial, string url, int port, string? moduleId = null)
    {
        InitializeComponent();
        _adb = adb;
        _serial = serial;
        _url = url;
        _port = port;
        if (moduleId is not null && !System.Text.RegularExpressions.Regex.IsMatch(moduleId, @"\A[A-Za-z0-9_.-]+\z"))
            throw new ArgumentException("模块 ID 无效。");
        _moduleDirectory = moduleId is null ? null : "/data/adb/modules/" + moduleId;
        _allowedOrigin = Uri.TryCreate(url, UriKind.Absolute, out var u)
            ? u.GetLeftPart(UriPartial.Authority)
            : "";

        Title = $"模块 WebUI · {moduleId} · {serial}";
        UrlText.Text = url;
        BridgeStatus.Text = $"设备：{serial} · 模块：{moduleId} · 正在检查 root 命令连接…";

        // 像主窗口一样接管标题栏，保证最小化/最大化/关闭按钮颜色与应用主题一致
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        ApplyTheme();
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var id = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(id);
            appWindow.Resize(new Windows.Graphics.SizeInt32(1024, 780));
        }
        catch { }

        Activated += (_, _) => ApplyTitleBarColors();
        Closed += OnClosed;
        _ = InitAsync();
    }

    private bool _isDark;

    /// <summary>应用保存的主题到窗口内容。</summary>
    private void ApplyTheme()
    {
        try
        {
            var theme = AppSettings.GetString("Theme");
            _isDark = theme switch
            {
                "dark" => true,
                "light" => false,
                _ => IsSystemDark()
            };
            if (Content is FrameworkElement fe)
            {
                fe.RequestedTheme = theme switch
                {
                    "dark" => ElementTheme.Dark,
                    "light" => ElementTheme.Light,
                    _ => ElementTheme.Default
                };
            }
        }
        catch { _isDark = IsSystemDark(); }

        ApplyTitleBarColors();
    }

    /// <summary>设置系统标题栏按钮颜色（含失焦/hover/pressed），与自定义标题栏保持一致。</summary>
    private void ApplyTitleBarColors()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var wid = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(wid);
            var tb = appWindow.TitleBar;

            var fg = _isDark ? Windows.UI.Color.FromArgb(255, 255, 255, 255)
                             : Windows.UI.Color.FromArgb(255, 0, 0, 0);
            var fgDim = _isDark ? Windows.UI.Color.FromArgb(255, 160, 160, 160)
                                : Windows.UI.Color.FromArgb(255, 96, 96, 96);
            var transparent = Windows.UI.Color.FromArgb(0, 0, 0, 0);
            // 悬停/按下用低调的深/浅灰，避免「泛白」
            var hover = _isDark ? Windows.UI.Color.FromArgb(255, 55, 55, 55)
                                : Windows.UI.Color.FromArgb(255, 228, 228, 228);
            var pressed = _isDark ? Windows.UI.Color.FromArgb(255, 74, 74, 74)
                                  : Windows.UI.Color.FromArgb(255, 210, 210, 210);

            // 背景设为透明，透出自定义标题栏的刷子色
            tb.BackgroundColor = transparent;
            tb.InactiveBackgroundColor = transparent;
            tb.ForegroundColor = fg;
            tb.InactiveForegroundColor = fgDim;
            tb.ButtonBackgroundColor = transparent;
            tb.ButtonInactiveBackgroundColor = transparent;
            tb.ButtonForegroundColor = fg;
            tb.ButtonInactiveForegroundColor = fgDim;
            tb.ButtonHoverForegroundColor = fg;
            tb.ButtonHoverBackgroundColor = hover;
            tb.ButtonPressedForegroundColor = fg;
            tb.ButtonPressedBackgroundColor = pressed;
        }
        catch { }
    }

    private static bool IsSystemDark()
    {
        try
        {
            var bg = new Windows.UI.ViewManagement.UISettings()
                .GetColorValue(Windows.UI.ViewManagement.UIColorType.Background);
            return bg.R < 128;
        }
        catch { return false; }
    }

    private async Task InitAsync()
    {
        try
        {
            // WebView2 默认把用户数据放在 exe 同目录；安装到 Program Files 后无写权限，
            // 会「初始化失败」。用官方环境变量指定到 %LOCALAPPDATA% 下的可写目录。
            var identity = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(_serial + "\0" + _moduleDirectory)))[..24];
            var userData = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Little Tao Cat Mi Flash Tool", "WebView2", identity);
            System.IO.Directory.CreateDirectory(userData);
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, userData, null);
            if (_closed) return;
            await Web.EnsureCoreWebView2Async(environment);

            var core = Web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsWebMessageEnabled = true;
            await core.AddScriptToExecuteOnDocumentCreatedAsync(WebUiBridge.ShimScript);
            core.WebMessageReceived += OnWebMessage;
            // 跨源导航一律拦下转系统浏览器：桥注入在所有文档上，
            // 若允许在窗口内跳到任意网站，任意网页的 JS 都能调用 root exec
            core.NavigationStarting += async (_, e) =>
            {
                UrlText.Text = e.Uri;
                if (!IsAllowedOrigin(e.Uri))
                {
                    e.Cancel = true;
                    // 跨源 → 转系统浏览器打开（窗口内导航禁止）
                    await OpenInBrowserAsync(e.Uri);
                }
                else _navigationEpoch++;
            };
            core.NavigationCompleted += (_, _) => UrlText.Text = core.Source;
            await NavigateVerifiedAsync();
        }
        catch (Exception ex)
        {
            if (!_closed) UrlText.Text = $"WebView2 初始化失败: {ErrorText.Describe(ex)}";
        }
    }

    private async Task NavigateVerifiedAsync()
    {
        var result = await WebUiBridge.ExecRootAsync(_adb, _serial, "id -u", cancellationToken: _lifetime.Token);
        if (_closed) return;
        if (result.errno != 0 || result.stdout.Trim() != "0")
        {
            BridgeStatus.Text = $"设备：{_serial} · root 命令连接失败；请在手机授权 ADB shell 的 root 权限，再点刷新。" +
                (string.IsNullOrWhiteSpace(result.stderr) ? "" : "\n" + result.stderr.Trim());
            return;
        }
        BridgeStatus.Text = $"设备：{_serial} · root 已确认 · 正在加载 {_moduleDirectory}…";
        if (Web.Source is not null && IsAllowedOrigin(Web.Source.AbsoluteUri)) Web.CoreWebView2.Reload();
        else Web.Source = new Uri(_url);
    }

    /// <summary>uri 是否属于模块 WebUI 自身的来源。</summary>
    private bool IsAllowedOrigin(string uri)
    {
        if (_allowedOrigin.Length == 0) return false;
        return Uri.TryCreate(uri, UriKind.Absolute, out var u) &&
               string.Equals(u.GetLeftPart(UriPartial.Authority), _allowedOrigin, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task OpenInBrowserAsync(string uri)
    {
        try
        {
            if (Uri.TryCreate(uri, UriKind.Absolute, out var u))
                await Windows.System.Launcher.LaunchUriAsync(u);
        }
        catch { }
    }

    private async void OnWebMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        // 只有模块 WebUI 自身页面允许调用桥：第三方页面的 postMessage 一律忽略
        if (!IsAllowedOrigin(e.Source)) return;
        var epoch = _navigationEpoch;

        string raw;
        try { raw = e.TryGetWebMessageAsString(); }
        catch { return; }
        if (string.IsNullOrWhiteSpace(raw)) return;

        string id = "";
        string method = "";
        JsonElement args = default;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            id = root.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
            method = root.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
            if (root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object)
                args = a.Clone();
        }
        catch { return; }

        // 无 id = 即发即忘（toast / fullScreen / enableEdgeToEdge）
        if (string.IsNullOrEmpty(id))
        {
            HandleFireAndForget(method, args);
            return;
        }

        try
        {
            switch (method)
            {
                case "exec":
                case "spawn":
                    {
                        var cmd = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("cmd", out var c)
                            ? c.GetString() ?? "" : "";
                        if (method == "spawn") cmd = WebUiBridge.BuildSpawnCommand(cmd, args.GetProperty("argv"));
                        var options = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("opts", out var o) ? o : default;
                        var r = await WebUiBridge.ExecRootAsync(_adb, _serial, cmd, options, _moduleDirectory, _lifetime.Token);
                        if (_closed || epoch != _navigationEpoch) return;
                        if (r.errno != 0) BridgeStatus.Text = $"设备：{_serial} · 模块命令失败（{r.errno}）：{r.stderr.Trim()}";
                        PostResult(id, new { errno = r.errno, stdout = r.stdout, stderr = r.stderr });
                        break;
                    }
                default:
                    PostResult(id, new { errno = -1, stdout = "", stderr = $"unsupported method: {method}" });
                    break;
            }
        }
        catch (Exception ex)
        {
            if (_closed || epoch != _navigationEpoch) return;
            BridgeStatus.Text = $"设备：{_serial} · 模块命令桥失败：{ex.Message}";
            PostResult(id, new { errno = -1, stdout = "", stderr = ex.Message });
        }
    }

    private void HandleFireAndForget(string method, JsonElement args)
    {
        switch (method)
        {
            case "bridgeReady":
                BridgeStatus.Text = $"设备：{_serial} · root 命令桥已连接 · {_moduleDirectory}";
                break;
            case "fullScreen":
                {
                    var on = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("value", out var v) && v.GetBoolean();
                    try
                    {
                        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                        var wid = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
                        var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(wid);
                        if (on) appWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen);
                        else appWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
                    }
                    catch { }
                    break;
                }
            case "toast":
            case "enableEdgeToEdge":
            default:
                break;
        }
    }

    private void PostResult(string id, object result)
    {
        try
        {
            var json = JsonSerializer.Serialize(new { id, result });
            Web.CoreWebView2?.PostWebMessageAsJson(json);
        }
        catch { }
    }

    private async void OnReload(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Web.CoreWebView2 is not null) await NavigateVerifiedAsync();
        }
        catch (Exception ex) { if (!_closed) BridgeStatus.Text = ex.Message; }
    }

    private void OnOpenExternal(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo { FileName = _url, UseShellExecute = true }); } catch { }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _lifetime.Cancel();
        try { Web.Close(); } catch { }
        // 移除端口转发，避免残留
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _adb,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(_serial);
            psi.ArgumentList.Add("forward");
            psi.ArgumentList.Add("--remove");
            psi.ArgumentList.Add($"tcp:{_port}");
            Process.Start(psi);
        }
        catch { }
    }
}
