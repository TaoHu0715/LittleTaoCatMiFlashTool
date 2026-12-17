using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using RomExtractor.Services;
using WinRT;

namespace RomExtractor;

[ComImport]
[Guid("912b34a7-d10b-49c4-af18-7cb7e604e01a")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICoreWebView2Interop
{
    void AddHostObjectToScript(
        [In, MarshalAs(UnmanagedType.LPWStr)] string name,
        [In, MarshalAs(UnmanagedType.Struct)] ref object hostObject);
}

/// <summary>
/// 模块 WebUI 内置窗口：用 WebView2 打开设备上的 httpd 服务，并注入 ksu/apatch 桥，
/// 使 WebUI 的 root 功能（应用列表 / 执行命令等）在电脑上可用。
/// </summary>
public sealed partial class WebUiWindow : Window
{
    private static readonly HttpClient WebUiClient = new(new HttpClientHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(30) };
    private const string KernelSuWebOrigin = "https://mui.kernelsu.org";
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher =
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private readonly string _adb;
    private readonly string _serial;
    private readonly string _url;
    private readonly int _port;
    private readonly string? _moduleDirectory;
    private readonly CancellationTokenSource _lifetime = new();
    private WebUiSyncBridge? _syncBridge;
    private bool _closed;
    private bool _initStarted;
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
        _allowedOrigin = KernelSuWebOrigin;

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
        // WebView2 must be initialized after the XAML control has been loaded.
        // Starting EnsureCoreWebView2Async from the Window constructor races the
        // control's own Loaded initialization on some WinUI/Windows App SDK builds.
        Web.Loaded += OnWebLoaded;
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

            // Give the user a useful diagnostic before the COM loader reports the
            // much less helpful "initialization failed" message.
            string runtimeVersion;
            try
            {
                runtimeVersion = CoreWebView2Environment.GetAvailableBrowserVersionString(null);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "未检测到 Microsoft Edge WebView2 Runtime，请先安装 WebView2 Runtime。",
                    ex);
            }

            CoreWebView2Environment environment;
            try
            {
                environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, userData, null);
            }
            catch (Exception first)
            {
                // A previous crashed process can leave the per-module profile
                // locked or corrupt. Retry once with a fresh writable profile.
                var recoveryData = userData + "-recovery-" + Guid.NewGuid().ToString("N");
                try
                {
                    Directory.CreateDirectory(recoveryData);
                    environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, recoveryData, null);
                    MainWindow.GlobalLogs?.Log("warn",
                        $"[WebUI:{_moduleDirectory}] WebView2 使用恢复用户数据目录；首次失败：{DescribeWebView2Exception(first)}");
                }
                catch (Exception second)
                {
                    throw new InvalidOperationException(
                        $"WebView2 Runtime {runtimeVersion} 无法创建用户数据目录。",
                        new AggregateException(first, second));
                }
            }
            if (_closed) return;
            await Web.EnsureCoreWebView2Async(environment);

            var core = Web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsWebMessageEnabled = true;
            _syncBridge = new WebUiSyncBridge(_adb, _serial, _moduleDirectory);
            try
            {
                // The WinUI CoreWebView2 projection needs the interop entry point to pass
                // the COM IDispatch object as a VARIANT. If this is unavailable, keep the
                // page usable through the asynchronous WebMessage bridge below.
                object hostObject = _syncBridge;
                core.As<ICoreWebView2Interop>().AddHostObjectToScript("littleTaoCat", ref hostObject);
            }
            catch (Exception ex)
            {
                _syncBridge.Dispose();
                _syncBridge = null;
                MainWindow.GlobalLogs?.Log("warn",
                    $"[WebUI:{_moduleDirectory}] 同步主机对象不可用，改用异步命令桥：{DescribeWebView2Exception(ex)}");
            }
            await core.AddScriptToExecuteOnDocumentCreatedAsync(WebUiBridge.ShimScript);
            // KernelSU WebUIs use mui.kernelsu.org as their virtual origin. The Android
            // manager maps that origin to the module webroot and supplies internal CSS;
            // proxy it through our ADB forward so root-relative/absolute SDK assets resolve
            // to the device's complete webroot instead of the public website.
            core.AddWebResourceRequestedFilter("https://mui.kernelsu.org/*", CoreWebView2WebResourceContext.All);
            core.AddWebResourceRequestedFilter("https://blob-download.kernelsu.internal/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.DownloadStarting += OnDownloadStarting;
            core.WebMessageReceived += OnWebMessage;
            core.WebResourceResponseReceived += (_, e) =>
            {
                if (!IsAllowedOrigin(e.Request.Uri) || e.Response.StatusCode < 400) return;
                MainWindow.GlobalLogs?.Log("warn",
                    $"[WebUI:{_moduleDirectory}] HTTP {e.Response.StatusCode}: {e.Request.Uri}");
            };
            core.ScriptDialogOpening += OnScriptDialogOpening;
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
            core.NavigationCompleted += (_, e) =>
            {
                UrlText.Text = core.Source;
                if (!e.IsSuccess)
                {
                    var detail = $"WebUI 页面加载失败：{e.WebErrorStatus}";
                    BridgeStatus.Text = $"设备：{_serial} · {detail}";
                    MainWindow.GlobalLogs?.Log("warn", $"[WebUI:{_moduleDirectory}] {detail}");
                }
            };
            core.ProcessFailed += (_, e) =>
            {
                var detail = $"WebView2 页面进程异常：{e.ProcessFailedKind}";
                BridgeStatus.Text = $"设备：{_serial} · {detail}";
                MainWindow.GlobalLogs?.Log("warn", $"[WebUI:{_moduleDirectory}] {detail}");
            };
            await NavigateVerifiedAsync();
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                var detail = DescribeWebView2Exception(ex);
                UrlText.Text = "WebView2 初始化失败";
                BridgeStatus.Text = $"设备：{_serial} · {detail}\n可点击右上角「浏览器打开」继续使用页面。";
                MainWindow.GlobalLogs?.Log("warn",
                    $"[WebUI:{_moduleDirectory}] WebView2 初始化失败：{ex}");
            }
        }
    }

    private void OnWebLoaded(object sender, RoutedEventArgs e)
    {
        if (_closed || _initStarted) return;
        _initStarted = true;
        _ = InitAsync();
    }

    private static string DescribeWebView2Exception(Exception ex)
    {
        var detail = ErrorText.Describe(ex);
        var hresult = $"0x{ex.HResult:X8}";
        if (string.IsNullOrWhiteSpace(detail))
            detail = "未知错误";
        return $"{detail}（{ex.GetType().Name}, HRESULT {hresult}）";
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
        var bridgeMode = _syncBridge is null ? " · 同步接口不可用，使用异步命令桥" : "";
        BridgeStatus.Text = $"设备：{_serial} · root 已确认{bridgeMode} · 正在加载 {_moduleDirectory}…";
        var moduleOriginUrl = new Uri(KernelSuWebOrigin + "/index.html");
        if (Web.Source is not null && IsAllowedOrigin(Web.Source.AbsoluteUri)) Web.CoreWebView2.Reload();
        else Web.Source = moduleOriginUrl;
    }

    /// <summary>uri 是否属于模块 WebUI 自身的来源。</summary>
    private bool IsAllowedOrigin(string uri)
    {
        if (!string.Equals(_allowedOrigin, KernelSuWebOrigin, StringComparison.OrdinalIgnoreCase)) return false;
        return Uri.TryCreate(uri, UriKind.Absolute, out var u) &&
               string.Equals(u.GetLeftPart(UriPartial.Authority), _allowedOrigin, StringComparison.OrdinalIgnoreCase);
    }

    private async void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var requested)) return;
        var isChunkedDownload = requested.Host.Equals(
            "blob-download.kernelsu.internal", StringComparison.OrdinalIgnoreCase);
        if (!isChunkedDownload && !IsAllowedOrigin(requested.AbsoluteUri)) return;

        var deferral = e.GetDeferral();
        try
        {
            if (isChunkedDownload)
            {
                if (_syncBridge is null ||
                    !_syncBridge.TryGetDownloadForUrl(requested.AbsoluteUri, out var downloadId, out var filePath, out var fileName))
                {
                    e.Response = await CreateWebResponseAsync(sender, "Download expired or not found.",
                        "text/plain; charset=utf-8", 404, "Not Found");
                    return;
                }

                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(filePath);
                var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.Read);
                var mimeType = _syncBridge.GetChunkedDownloadMimeType(downloadId) ?? "application/octet-stream";
                e.Response = sender.Environment.CreateWebResourceResponse(
                    stream, 200, "OK",
                    $"Content-Type: {mimeType}\r\nContent-Length: {new FileInfo(filePath).Length}\r\nContent-Disposition: attachment; filename*=UTF-8''{Uri.EscapeDataString(fileName)}");
                return;
            }

            if (requested.AbsolutePath.Equals("/internal/insets.css", StringComparison.OrdinalIgnoreCase))
            {
                const string insetsCss = """
                    :root {
                      --safe-area-inset-top: 0px;
                      --safe-area-inset-right: 0px;
                      --safe-area-inset-bottom: 0px;
                      --safe-area-inset-left: 0px;
                      --window-inset-top: var(--safe-area-inset-top, 0px);
                      --window-inset-bottom: var(--safe-area-inset-bottom, 0px);
                      --window-inset-left: var(--safe-area-inset-left, 0px);
                      --window-inset-right: var(--safe-area-inset-right, 0px);
                      --f7-safe-area-top: var(--window-inset-top, 0px) !important;
                      --f7-safe-area-bottom: var(--window-inset-bottom, 0px) !important;
                      --f7-safe-area-left: var(--window-inset-left, 0px) !important;
                      --f7-safe-area-right: var(--window-inset-right, 0px) !important;
                    }
                    """;
                e.Response = await CreateWebResponseAsync(sender, insetsCss, "text/css; charset=utf-8", 200, "OK");
                return;
            }

            if (requested.AbsolutePath.Equals("/internal/colors.css", StringComparison.OrdinalIgnoreCase))
            {
                const string colorsCss = """
                    :root {
                      --primary:#6750a4; --onPrimary:#ffffff; --primaryContainer:#eaddff;
                      --onPrimaryContainer:#21005d; --secondary:#625b71; --onSecondary:#ffffff;
                      --secondaryContainer:#e8def8; --onSecondaryContainer:#1d192b;
                      --tertiary:#7d5260; --onTertiary:#ffffff; --tertiaryContainer:#ffd8e4;
                      --background:#fffbfe; --onBackground:#1c1b1f; --surface:#fffbfe;
                      --onSurface:#1c1b1f; --surfaceVariant:#e7e0ec; --onSurfaceVariant:#49454f;
                      --error:#b3261e; --onError:#ffffff; --outline:#79747e;
                    }
                    """;
                e.Response = await CreateWebResponseAsync(sender, colorsCss, "text/css; charset=utf-8", 200, "OK");
                return;
            }

            var localUrl = new Uri($"http://127.0.0.1:{_port}{requested.PathAndQuery}");
            using var response = await WebUiClient.GetAsync(localUrl, _lifetime.Token);
            var body = await response.Content.ReadAsByteArrayAsync(_lifetime.Token);
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            e.Response = sender.Environment.CreateWebResourceResponse(
                await CreateRandomAccessStreamAsync(body), (int)response.StatusCode, response.ReasonPhrase ?? "",
                $"Content-Type: {contentType}\r\nCache-Control: no-store");
            if (!response.IsSuccessStatusCode)
                MainWindow.GlobalLogs?.Log("warn",
                    $"[WebUI:{_moduleDirectory}] HTTP {(int)response.StatusCode}: {requested}");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            e.Response = await CreateWebResponseAsync(sender, "WebUI window closed.", "text/plain; charset=utf-8", 503, "Closed");
        }
        catch (Exception ex)
        {
            e.Response = await CreateWebResponseAsync(sender, ErrorText.Describe(ex), "text/plain; charset=utf-8", 502, "Proxy Error");
            MainWindow.GlobalLogs?.Log("warn",
                $"[WebUI:{_moduleDirectory}] Webroot proxy failed for {requested}: {ErrorText.Describe(ex)}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnDownloadStarting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs e)
    {
        if (_syncBridge is null) return;

        string id;
        string destination;
        if (_syncBridge.TryGetDownloadForUrl(e.DownloadOperation.Uri, out id, out _, out _))
        {
            destination = _syncBridge.GetSuggestedDownloadPath(id) ?? "";
        }
        else
        {
            id = "";
            var name = Uri.TryCreate(e.DownloadOperation.Uri, UriKind.Absolute, out var uri)
                ? Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath))
                : "";
            destination = _syncBridge.CreateExternalDownloadPath(name);
        }
        if (string.IsNullOrWhiteSpace(destination))
        {
            e.Cancel = true;
            if (id.Length > 0) _syncBridge.FinishChunkedDownload(id, keepCompletedFile: false);
            return;
        }

        try { Directory.CreateDirectory(Path.GetDirectoryName(destination)!); }
        catch
        {
            e.Cancel = true;
            if (id.Length > 0) _syncBridge.FinishChunkedDownload(id, keepCompletedFile: false);
            return;
        }

        e.ResultFilePath = destination;
        if (id.Length == 0) return;
        e.DownloadOperation.StateChanged += (_, _) =>
        {
            var state = e.DownloadOperation.State;
            if (state is CoreWebView2DownloadState.Completed or CoreWebView2DownloadState.Interrupted)
                _syncBridge?.FinishChunkedDownload(id, keepCompletedFile: false);
        };
    }

    private async void OnScriptDialogOpening(
        CoreWebView2 sender, CoreWebView2ScriptDialogOpeningEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            var dialog = new ContentDialog
            {
                Title = $"模块 WebUI · {Path.GetFileName(_moduleDirectory ?? "")}",
                XamlRoot = (Content as FrameworkElement)?.XamlRoot
            };
            switch (e.Kind)
            {
                case CoreWebView2ScriptDialogKind.Alert:
                    dialog.Content = e.Message;
                    dialog.CloseButtonText = "确定";
                    await dialog.ShowAsync();
                    e.Accept();
                    break;
                case CoreWebView2ScriptDialogKind.Confirm:
                    dialog.Content = e.Message;
                    dialog.PrimaryButtonText = "确定";
                    dialog.CloseButtonText = "取消";
                    if (await dialog.ShowAsync() == ContentDialogResult.Primary) e.Accept();
                    break;
                case CoreWebView2ScriptDialogKind.Prompt:
                    var input = new TextBox { Text = e.DefaultText, MinWidth = 280 };
                    dialog.Content = new StackPanel
                    {
                        Spacing = 8,
                        Children = { new TextBlock { Text = e.Message, TextWrapping = TextWrapping.Wrap }, input }
                    };
                    dialog.PrimaryButtonText = "确定";
                    dialog.CloseButtonText = "取消";
                    if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                    {
                        e.ResultText = input.Text;
                        e.Accept();
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            MainWindow.GlobalLogs?.Log("warn",
                $"[WebUI:{_moduleDirectory}] JS 对话框无法显示：{ErrorText.Describe(ex)}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private static async Task<CoreWebView2WebResourceResponse> CreateWebResponseAsync(
        CoreWebView2 core, string body, string contentType, int statusCode, string reason)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(body);
        return core.Environment.CreateWebResourceResponse(
            await CreateRandomAccessStreamAsync(bytes), statusCode, reason,
            $"Content-Type: {contentType}\r\nCache-Control: no-store");
    }

    private static async Task<Windows.Storage.Streams.InMemoryRandomAccessStream> CreateRandomAccessStreamAsync(byte[] bytes)
    {
        var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        using (var writer = new Windows.Storage.Streams.DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        return stream;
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
                        var elapsed = Stopwatch.StartNew();
                        var r = await WebUiBridge.ExecRootStreamingAsync(
                            _adb, _serial, cmd, options, _moduleDirectory,
                            method == "spawn" ? chunk => PostSpawnData(id, "stdout", chunk) : null,
                            method == "spawn" ? chunk => PostSpawnData(id, "stderr", chunk) : null,
                            _lifetime.Token);
                        elapsed.Stop();
                        if (_closed || epoch != _navigationEpoch) return;
                        if (r.errno != 0)
                        {
                            var detail = r.stderr.Trim();
                            BridgeStatus.Text = $"设备：{_serial} · 模块命令失败（{r.errno}）：{detail}";
                            MainWindow.GlobalLogs?.Log("warn",
                                $"[WebUI:{_moduleDirectory}] {method} 失败，耗时 {elapsed.ElapsedMilliseconds} ms：{detail}");
                        }
                        else if (elapsed.Elapsed >= TimeSpan.FromSeconds(3))
                        {
                            MainWindow.GlobalLogs?.Log("info",
                                $"[WebUI:{_moduleDirectory}] {method} 完成，耗时 {elapsed.ElapsedMilliseconds} ms");
                        }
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
            case "console":
                {
                    var level = args.ValueKind == JsonValueKind.Object &&
                                args.TryGetProperty("level", out var l) ? l.GetString() ?? "error" : "error";
                    var message = args.ValueKind == JsonValueKind.Object &&
                                  args.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                    var source = args.ValueKind == JsonValueKind.Object &&
                                 args.TryGetProperty("source", out var s) ? s.GetString() ?? "" : "";
                    var line = args.ValueKind == JsonValueKind.Object &&
                               args.TryGetProperty("line", out var n) ? n.GetInt32() : 0;
                    MainWindow.GlobalLogs?.Log(level == "error" ? "warn" : "info",
                        $"[WebUI:{_moduleDirectory}] JS {level}: {message} {source}:{line}");
                    if (level == "error")
                        BridgeStatus.Text = $"设备：{_serial} · WebUI 脚本错误：{message}";
                    break;
                }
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
                {
                    var message = args.ValueKind == JsonValueKind.Object &&
                                  args.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
                    BridgeStatus.Text = $"设备：{_serial} · {message}";
                    break;
                }
            case "exit":
                Close();
                break;
            case "openExternal":
                {
                    var uri = args.ValueKind == JsonValueKind.Object &&
                              args.TryGetProperty("url", out var u) ? u.GetString() : null;
                    if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) &&
                        parsed.Scheme is "http" or "https")
                    {
                        try { Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true }); }
                        catch (Exception ex)
                        {
                            MainWindow.GlobalLogs?.Log("warn",
                                $"[WebUI:{_moduleDirectory}] 外部链接打开失败：{ErrorText.Describe(ex)}");
                        }
                    }
                    break;
                }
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

    private void PostSpawnData(string id, string stream, string data)
    {
        void Send()
        {
            try
            {
                if (_closed || Web.CoreWebView2 is null) return;
                Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
                {
                    id,
                    method = "spawnData",
                    args = new { stream, data }
                }));
            }
            catch { }
        }

        if (_dispatcher.HasThreadAccess) Send();
        else _dispatcher.TryEnqueue(Send);
    }

    private async void OnReload(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Web.CoreWebView2 is not null) await NavigateVerifiedAsync();
            else
            {
                // Initialization can fail before CoreWebView2 exists (for
                // example because a stale profile is locked). Allow the
                // toolbar button to retry instead of becoming a no-op.
                _initStarted = true;
                await InitAsync();
            }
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
        Web.Loaded -= OnWebLoaded;
        _syncBridge?.Dispose();
        _syncBridge = null;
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
