using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using RomExtractor.Services;
using RomExtractor.Models;

namespace RomExtractor.Pages;

public sealed partial class AbkPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private sealed class KmiEntry
    {
        public string Android { get; set; } = "";
        public string Kernel { get; set; } = "";
        public string Sub { get; set; } = "";
        public string Patch { get; set; } = "";
        public string Revision { get; set; } = "";
    }

    private static readonly string AbkSettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RomExtractor", "abk_settings.json");
    private static readonly string AbkModulesCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RomExtractor", "abk_modules_cache.json");
    private static readonly string AbkArtifactsCacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RomExtractor", "abk_artifacts");

    private bool _loadingSettings;
    // 加载完成前禁写设置文件：构造/Loaded 里的默认赋值都会触发保存，会把用户上次保存的设置覆盖成默认值
    private bool _settingsLoaded;
    /// <summary>模块缓存恢复/刷新重建进行中：此期间的勾选回调不允许写缓存（_modules 尚不完整，写入=截断缓存）。</summary>
    private bool _restoringModules;
    private bool _kernelTouched;
    private bool _syncing;

    private readonly DispatcherQueue _queue;
    private readonly DispatcherQueueTimer _timer;
    private HttpClient? _client;
    private string _login = "";
    private GhRun? _currentRun;
    // 产物上下文：「构建产物」页选中的已完成构建（与运行页跟踪的 _currentRun 分开）
    private GhRun? _artifactRun;
    // 上次刷新运行列表的时间（切页签 15 秒内不重复拉）
    private DateTimeOffset _lastRunsRefresh;
    /// <summary>产物操作（加载产物/产物目录/产物页日志）的目标 run：优先产物页选中；轮询完成时指向刚完成的 run。</summary>
    private GhRun? ArtifactRun => _artifactRun ?? (_currentRun is { Status: "completed" } ? _currentRun : null);
    private string _artifactsDir = "";
    private string _liveJobUrl = "";
    private readonly List<KmiEntry> _kmiDb = new();
    private const string OfficialModuleCatalogUrl = "https://github.com/xingguangcuican6666/ABK_repo";
    private readonly List<ModuleVm> _modules = new();
    // 运行/产物源列表（ItemsSource 兼容，避免依赖 Items 集合）
    private readonly List<GhRun> _runs = new();
    private readonly List<GhArtifact> _artifacts = new();
    // 轮询取消用：切换运行/页面卸载时 cancel，避免旧轮询拖住 UI
    private CancellationTokenSource? _pollCts;
    private int _runSeq;
    // 加载详情专用取消源：切换运行/卸载时取消旧请求，避免其 continuation
    // 在 UI 线程上把大文本塞进已切换的 StepsText/ArtifactsList 触发 DirectUI 布局崩溃
    private CancellationTokenSource? _detailCts;

    // UI 卡死探测器：后台每 1.5s 探测 UI 线程，>4s 未响应即写 crash.log（定位卡死用）
    private System.Threading.Timer? _hangWatchdog;
    private readonly object _hangLock = new();
    private bool _hangPending;

    private CancellationTokenSource NewPollCts()
    {
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        var c = new CancellationTokenSource();
        _pollCts = c;
        return c;
    }

    private void CancelPoll() => _pollCts?.Cancel();
    private void CancelDetail() => _detailCts?.Cancel();

    private void StartHangWatchdog()
    {
        _hangWatchdog?.Dispose();
        _hangWatchdog = new System.Threading.Timer(_ =>
        {
            lock (_hangLock)
            {
                if (_hangPending) return; // 上一次探测还没被处理 → UI 已卡
                _hangPending = true;
            }
            var ok = _queue.TryEnqueue(() =>
            {
                lock (_hangLock) _hangPending = false;
            });
            if (!ok)
            {
                lock (_hangLock) _hangPending = false;
                return;
            }
            // 等 4s 看 UI 是否处理了探测
            System.Threading.Thread.Sleep(4000);
            lock (_hangLock)
            {
                if (_hangPending)
                {
                    RomExtractor.Services.CrashLog.Write("UIDETECT",
                        "ABK 页 UI 线程可能卡死超过 4 秒（被某同步操作占满）");
                    _hangPending = false;
                }
            }
        }, null, 2000, 1500);
    }

    private void StopHangWatchdog()
    {
        _hangWatchdog?.Dispose();
        _hangWatchdog = null;
    }

    public AbkPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        StartHangWatchdog();
        _timer = _queue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(30);
        _timer.IsRepeating = true;
        _timer.Tick += async (_, _) =>
        {
            try
            {
                // 每次 tick 用独立 token，切换运行后旧 polling 会被 cancel，不再拖 UI
                var cts = NewPollCts();
                await PollRunAsync(cts.Token);
            }
            catch { }
        };
        Unloaded += OnUnloaded;
        LoadKmiDatabase();
        AndroidBox.SelectedIndex = 0;
        ModuleCatalogUrl.Text = OfficialModuleCatalogUrl;
        var saved = TaoCatPaths.LoadAbkRoot();
        if (!string.IsNullOrEmpty(saved)) AbkDirBox.Text = saved;
    }

    private bool _autoLoginStarted;

    /// <summary>
    /// 自动登录只在用户真正进入 ABK 页面时触发。启动后的页面预热会把本页也构造并导航一遍
    /// （ContentFrame 透明、用户并未在看），此时触发就会出现"工具箱一打开就自动登录 GitHub"。
    /// </summary>
    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        // 看门狗与轮询定时器在 Unloaded 时停了；切回来必须重启，否则切页一次后全部永久失效
        if (_hangWatchdog is null) StartHangWatchdog();
        if (!_timerRunning)
        {
            _timerRunning = true;
            _timer.Start();
        }
        if (_autoLoginStarted) return;
        _autoLoginStarted = true;
        _ = AutoLoginAsync();
    }

    private bool _timerRunning;

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        CancelPoll();
        // 卸载同样要取消详情请求：它的 continuation 会把大文本塞进已切换/卸载的控件，触发 DirectUI 布局崩溃
        CancelDetail();
        _timer.Stop();
        _timerRunning = false;
        StopHangWatchdog();
    }

    private async void OnPickAbkDir(object sender, RoutedEventArgs e)
    {
        try
        {
            if (App.MainWindowInstance is not Window window) return;
            var folder = await PickerHelper.NewFolderPicker(window, "选择 ABK 产物保存目录").PickSingleFolderAsync();
            if (folder is null) return;
            TaoCatPaths.CustomAbkRoot = folder.Path;
            TaoCatPaths.SaveAbkRoot(folder.Path);
            AbkDirBox.Text = folder.Path;
            Logs.Log("info", $"[*] ABK 产物目录已设为: {folder.Path}（产物将保存到其下的 run{{编号}} 子目录）");
        }
        catch { }
    }

    private void OnResetAbkDir(object sender, RoutedEventArgs e)
    {
        TaoCatPaths.CustomAbkRoot = null;
        TaoCatPaths.SaveAbkRoot(null);
        AbkDirBox.Text = "";
        Logs.Log("info", "[*] 已恢复默认产物目录: 下载文件夹\\TaoCat\\ABK\\");
    }

    // ---------- KMI 数据库（来自 ABK 内核支持表） ----------

    private void LoadKmiDatabase()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "abk_kmi.json");
            if (!File.Exists(path))
            {
                Logs.Log("warn", "[!] 未找到 abk_kmi.json，子版本回退为 X/lts");
                return;
            }
            var opts = new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            };
            var list = System.Text.Json.JsonSerializer.Deserialize<List<KmiEntry>>(File.ReadAllText(path), opts);
            if (list is not null)
            {
                _kmiDb.AddRange(list);
                Logs.Log("info", $"[*] KMI 数据库已加载（{_kmiDb.Count} 条）");
            }
        }
        catch (Exception ex)
        {
            Logs.Log("warn", $"[!] KMI 数据库加载失败: {ex.Message}");
        }
    }

    private List<string> SubsForLine(string branch, string kernel)
    {
        var subs = _kmiDb.Where(e => e.Android == branch && e.Kernel == kernel)
                         .Select(e => e.Sub).Where(s => s != "X").Distinct()
                         .OrderBy(s => int.TryParse(s, out var n) ? n : int.MaxValue)
                         .ToList();
        subs.Add("X");
        return subs;
    }

    private List<string> PatchesForLine(string branch, string kernel, string sub)
    {
        // 与 ABK 一致：sub=X（自动最新）时补丁固定 lts；选具体子版本才列出该子版本的补丁
        if (sub == "X") return new List<string> { "lts" };
        return _kmiDb.Where(e => e.Android == branch && e.Kernel == kernel && e.Sub == sub)
                     .Select(e => e.Patch).Distinct()
                     .OrderBy(p => p).ToList();
    }

    private static void FillCombo(ComboBox box, List<string> options, string keepValue, string fallback)
    {
        var selected = keepValue.Length > 0 && options.Contains(keepValue) ? keepValue
            : options.Contains(fallback) ? fallback
            : options.FirstOrDefault() ?? "";
        box.Items.Clear();
        foreach (var o in options)
        {
            box.Items.Add(new ComboBoxItem { Content = o, Tag = o });
        }
        if (selected.Length > 0) SelectByTag(box, selected);
        else box.SelectedIndex = -1;
    }

    private void RefreshSubLevelOptions()
    {
        var branch = SelTag(AndroidBox);
        var kernel = SelTag(KernelBox);
        var cur = SelTag(SubLevelBox);
        var subs = SubsForLine(branch, kernel);
        // 默认选该线最新的具体子版本（X=自动最新作为兜底选项）
        var latest = subs.LastOrDefault(s => s != "X") ?? "X";
        FillCombo(SubLevelBox, subs, cur, latest);
    }

    private void RefreshPatchOptions()
    {
        var branch = SelTag(AndroidBox);
        var kernel = SelTag(KernelBox);
        var sub = SelTag(SubLevelBox);
        var cur = SelTag(PatchBox);
        FillCombo(PatchBox, PatchesForLine(branch, kernel, sub), cur, "lts");
    }

    // ---------- 授权 ----------

    private HttpClient? NewClient()
    {
        var token = AbkStore.Token;
        return string.IsNullOrEmpty(token) ? null : GitHubService.NewClient(token);
    }

    private async Task AutoLoginAsync()
    {
        var token = AbkStore.Load();
        if (string.IsNullOrEmpty(token))
        {
            LoginText.Text = "点击「登录 GitHub」开始设备码登录";
            return;
        }
        TokenBox.Password = token;
        LoginText.Text = "发现已保存的登录，验证中…";
        await LoginFlowAsync(token);
    }

    private void UpdateAuthUi()
    {
        var loggedIn = _login.Length > 0;
        LoginBtn.Content = loggedIn ? "退出登录" : "登录 GitHub";
        CheckForkBtn.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;
        if (!loggedIn)
        {
            ForkBtn.Visibility = Visibility.Collapsed;
            SyncBtn.Visibility = Visibility.Collapsed;
            if (WorkflowText is not null)
                WorkflowText.Text = $"工作流 {CurrentWorkflowFile()}：登录后校验";
        }
    }

    private async Task LoginFlowAsync(string token)
    {
        try
        {
            _client = GitHubService.NewClient(token);
            var user = await GitHubService.GetUserAsync(_client, CancellationToken.None);
            if (user is null) throw new Exception("令牌无效");
            _login = user.Login;
            GitHubAuth.ReportLoggedIn(user.Login); // 同步给全局登录通道（标题栏/更新卡片按钮）
            LoginText.Text = $"已登录: {user.Login}";
            Logs.Log("ok", $"[+] GitHub 登录成功: {user.Login}");
            try { EncryptedLogger.Log("INFO", "ABK-登录", $"成功: {user.Login}"); } catch { }
            UpdateAuthUi();
            // 自动：检查 fork → 无则创建 → 落后则同步
            _ = AutoForkAndSyncAsync();
            _ = RefreshWorkflowStateAsync();
            // 登录后自动拉一次运行列表：进 ABK 页不必手动点「刷新运行」
            _ = RefreshRunsAsync();
        }
        catch (Exception ex)
        {
            LogCrash("登录验证", ex);
            _client = null;
            _login = "";
            LoginText.Text = $"登录失败: {DescribeLoginError(ex)}";
            ForkText.Text = "";
            Logs.Log("err", $"[-] GitHub 登录失败: {DescribeLoginError(ex)}");
            try { EncryptedLogger.Log("ERROR", "ABK-登录", $"失败: {DescribeLoginError(ex)}"); } catch { }
            UpdateAuthUi();
        }
        finally
        {
            LoginBtn.IsEnabled = true;
        }
    }

    // ---------- Device Flow ----------

    private CancellationTokenSource? _deviceCts;

    /// <summary>把登录/网络异常整理成可读信息：解包内层 SSL/证书原因，并给出解决提示。</summary>
    private static string DescribeLoginError(Exception ex)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(ex.Message);
        var cur = ex;
        var depth = 0;
        while (cur.InnerException is not null && depth < 6)
        {
            cur = cur.InnerException;
            depth++;
            var m = cur.Message;
            if (string.IsNullOrWhiteSpace(m)) continue;
            sb.Append(" | ").Append(m);
            if (m.Contains("SSL", StringComparison.OrdinalIgnoreCase)
                || m.Contains("certificate", StringComparison.OrdinalIgnoreCase)
                || m.Contains("证书", StringComparison.OrdinalIgnoreCase)
                || m.Contains("TLS", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append("。如为证书/SSL 报错：请检查系统时间是否正确，或在「网络」里打开「忽略证书」、填好代理后重试（代理/抓包环境常见）");
                break;
            }
        }
        return sb.ToString();
    }

    /// <summary>把异常完整（含内层）追加到 crash.log，方便离线排查。</summary>
    private static void LogCrash(string tag, Exception ex)
        => RomExtractor.Services.CrashLog.WriteException(tag, ex);

    /// <summary>UI 关键操作打点：卡死时 crash.log 能看出「卡在哪一步之前」。</summary>
    private static void Trace(string msg)
        => RomExtractor.Services.CrashLog.Write("TRACE", msg);

    /// <summary>把界面上的网络设置真正应用到 GitHubService（自定义代理 + 忽略证书）。</summary>
    /// <param name="quiet">恢复已保存设置时用静默模式，不刷屏日志。</param>
    private void ApplyNetworkSettings(bool quiet)
    {
        if (NetStateText is null || ProxyBox is null || IgnoreCertSw is null) return;
        var err = GitHubService.ConfigureNetwork(ProxyBox.Text, IgnoreCertSw.IsOn);
        if (err.Length > 0)
        {
            NetStateText.Text = "✗ " + err;
            Logs.Log("err", $"[-] {err}");
            return;
        }
        NetStateText.Text = "✓ " + GitHubService.NetworkDescription;
        if (!quiet)
        {
            Logs.Log("info", $"[*] 网络已更新: {GitHubService.NetworkDescription}");
            try { EncryptedLogger.Log("INFO", "ABK-网络设置", GitHubService.NetworkDescription); } catch { }
        }
    }

    private void OnIgnoreCertToggled(object sender, RoutedEventArgs e)
        => ApplyNetworkSettings(quiet: true);

    private void OnApplyProxy(object sender, RoutedEventArgs e)
        => ApplyNetworkSettings(quiet: false);

    private async void OnLoginDeviceFlow(object sender, RoutedEventArgs e)
    {
        if (_login.Length > 0)
        {
            // 已登录时该按钮语义为退出登录
            OnClearToken(sender, e);
            return;
        }
        _deviceCts?.Cancel();
        _deviceCts = new CancellationTokenSource();
        var ct = _deviceCts.Token;
        try
        {
            LoginBtn.IsEnabled = false;
            UserCodeText.Text = "";
            OpenVerifyBtn.Visibility = Visibility.Collapsed;
            LoginText.Text = "正在请求设备码…";
            Logs.Log("info", "[*] 请求 GitHub 设备码…");
            var dc = await GitHubService.RequestDeviceCodeAsync(ct);
            UserCodeText.Text = dc.UserCode;
            OpenVerifyBtn.Visibility = Visibility.Visible;
            LoginText.Text = $"浏览器打开 {dc.VerifyUri}，输入上方设备码并确认（{dc.ExpiresIn / 60} 分钟内有效），授权后自动登录";
            Logs.Log("info", $"[*] 设备码 {dc.UserCode}，有效期 {dc.ExpiresIn / 60} 分钟");
            try
            {
                Process.Start(new ProcessStartInfo(dc.VerifyUri) { UseShellExecute = true });
            }
            catch { }
            await PollDeviceLoopAsync(dc.DeviceCode, dc.ExpiresIn, dc.Interval, ct);
        }
        catch (OperationCanceledException)
        {
            UserCodeText.Text = "";
            OpenVerifyBtn.Visibility = Visibility.Collapsed;
            LoginText.Text = "已取消登录";
            LoginBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            LogCrash("请求设备码", ex);
            LoginText.Text = $"请求设备码失败: {DescribeLoginError(ex)}";
            Logs.Log("err", $"[-] {DescribeLoginError(ex)}");
            LoginBtn.IsEnabled = true;
        }
    }

    private async Task PollDeviceLoopAsync(string deviceCode, int expiresIn, int interval, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(expiresIn);
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), ct);
                string? token;
                try
                {
                    token = await GitHubService.PollAccessTokenAsync(deviceCode, ct);
                }
                catch (Exception ex)
                {
                    LogCrash("轮询令牌", ex);
                    UserCodeText.Text = "";
                    OpenVerifyBtn.Visibility = Visibility.Collapsed;
                    LoginText.Text = DescribeLoginError(ex);
                    LoginBtn.IsEnabled = true;
                    Logs.Log("err", $"[-] {DescribeLoginError(ex)}");
                    return;
                }
                if (token is null)
                {
                    LoginText.Text = "等待授权中…（浏览器确认后自动登录）";
                    interval = Math.Min(interval + 5, 30);
                    continue;
                }
                AbkStore.Save(token);
                UserCodeText.Text = "";
                OpenVerifyBtn.Visibility = Visibility.Collapsed;
                Logs.Log("ok", "[+] 设备授权成功，令牌已加密保存");
                await LoginFlowAsync(token);
                return;
            }
            UserCodeText.Text = "";
            OpenVerifyBtn.Visibility = Visibility.Collapsed;
            LoginText.Text = "设备码已过期，请重新点击登录";
            LoginBtn.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
            LoginBtn.IsEnabled = true;
        }
    }

    private void OnOpenVerify(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/login/device") { UseShellExecute = true });
        }
        catch { }
    }

    private async void OnSaveToken(object sender, RoutedEventArgs e)
    {
        try
        {
            var token = TokenBox.Password.Trim();
            if (token.Length < 20)
            {
                LoginText.Text = "令牌太短，请检查是否完整";
                return;
            }
            AbkStore.Save(token);
            LoginText.Text = "验证令牌…";
            Logs.Log("info", "[*] 令牌已加密保存到 %APPDATA%\\RomExtractor\\abk.dat");
            await LoginFlowAsync(token);
        }
        catch { }
    }

    private void OnClearToken(object sender, RoutedEventArgs e)
    {
        _deviceCts?.Cancel();
        GitHubAuth.Logout(); // 删令牌 + 清进程内 token + 广播，标题栏/更新卡片同步刷新
        TokenBox.Password = "";
        _client = null;
        _login = "";
        LoginText.Text = "已退出登录，点击「登录 GitHub」重新登录";
        ForkText.Text = "";
        Logs.Log("info", "[*] 已清除本地令牌");
        UpdateAuthUi();
    }

    private async void OnCheckFork(object sender, RoutedEventArgs e)
    {
        await CheckForkAsync();
    }

    private async Task CheckForkAsync()
    {
        if (_client is null || _login.Length == 0) return;
        try
        {
            ForkText.Text = "检查 fork 中…";
            var exists = await GitHubService.ForkExistsAsync(_client, _login, CancellationToken.None);
            if (exists)
            {
                ForkText.Text = "fork 已就绪（ABK 仓库）";
                ForkBtn.Visibility = Visibility.Collapsed;
                SyncBtn.Visibility = Visibility.Visible;
                Logs.Log("ok", "[+] fork 检查: 已就绪");
            }
            else
            {
                ForkText.Text = "尚未 fork ABK 仓库";
                ForkBtn.Visibility = Visibility.Visible;
                SyncBtn.Visibility = Visibility.Collapsed;
                Logs.Log("warn", "[!] fork 检查: 尚未 fork，点击「创建 Fork」自动完成");
            }
        }
        catch (Exception ex)
        {
            ForkText.Text = "fork 检查失败（见日志）";
            Logs.Log("err", $"[-] 检查 fork 失败: {ex.Message}");
        }
    }

    /// <summary>登录后全自动：检查 fork → 无则创建并等待 → 落后则自动同步上游。</summary>
    private async Task AutoForkAndSyncAsync()
    {
        if (_client is null || _login.Length == 0) return;
        try
        {
            // 1) 检查 fork
            ForkText.Text = "自动检查 fork 中…";
            var exists = await GitHubService.ForkExistsAsync(_client, _login, CancellationToken.None);
            if (!exists)
            {
                // 2) 无 fork → 自动创建
                ForkText.Text = "未 fork，自动创建中…（GitHub 后台约 1-3 分钟）";
                Logs.Log("warn", "[!] 未 fork ABK 仓库，自动创建…");
                try
                {
                    await GitHubService.ForkAsync(_client, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    ForkText.Text = "自动创建 fork 失败（见日志）";
                    Logs.Log("err", $"[-] fork 创建失败: {ex.Message}");
                    ForkBtn.Visibility = Visibility.Visible;
                    return;
                }
                var ready = false;
                for (var i = 0; i < 10; i++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30));
                    try
                    {
                        if (await GitHubService.ForkExistsAsync(_client, _login, CancellationToken.None))
                        {
                            ready = true;
                            break;
                        }
                    }
                    catch { }
                }
                if (!ready)
                {
                    ForkText.Text = "fork 创建中（超时未就绪，可稍后点「检查 Fork」）";
                    Logs.Log("warn", "[!] 等待 fork 就绪超时，稍后可手动检查");
                    CheckForkBtn.Visibility = Visibility.Visible;
                    return;
                }
                Logs.Log("ok", "[+] fork 创建完成");
            }

            // 3) 检查是否落后上游
            ForkText.Text = "检查上游更新…";
            var (ahead, behind) = await GitHubService.CompareUpstreamAsync(_client, _login, CancellationToken.None);
            if (behind > 0)
            {
                ForkText.Text = $"落后上游 {behind} 个提交，自动同步中…";
                Logs.Log("warn", $"[!] fork 落后上游 {behind} 个提交，自动同步…");
                var (status, body) = await GitHubService.SyncUpstreamAsync(_client, _login, CancellationToken.None);
                if (status == 200 || status == 201 || status == 204)
                {
                    ForkText.Text = "已自动同步到上游最新";
                    Logs.Log("ok", "[+] fork 已自动同步到上游最新");
                }
                else if (status == 409)
                {
                    ForkText.Text = "fork 有本地改动，合并冲突需手动处理";
                    Logs.Log("err", "[-] 同步冲突（fork 有本地改动），请到 GitHub 网页处理");
                    SyncBtn.Visibility = Visibility.Visible;
                    return;
                }
                else
                {
                    ForkText.Text = $"自动同步失败（HTTP {status}，见日志）";
                    Logs.Log("err", $"[-] 自动同步失败: {status} {body}");
                    SyncBtn.Visibility = Visibility.Visible;
                    return;
                }
            }
            else
            {
                ForkText.Text = "fork 已就绪，与上游一致";
                Logs.Log("ok", "[+] fork 与上游一致，无需同步");
            }
            ForkBtn.Visibility = Visibility.Collapsed;
            SyncBtn.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            LogCrash("自动 fork/同步", ex);
            ForkText.Text = "自动检查失败（见日志），可手动操作";
            Logs.Log("err", $"[-] 自动 fork/同步流程失败: {ex.Message}");
            CheckForkBtn.Visibility = Visibility.Visible;
            SyncBtn.Visibility = Visibility.Visible;
        }
    }

    private async void OnCreateFork(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        try
        {
            ForkBtn.IsEnabled = false;
            ForkText.Text = "fork 创建中…（GitHub 后台执行，约 1-5 分钟）";
            Logs.Log("info", "[*] 提交 fork 创建请求…");
            try { EncryptedLogger.Log("INFO", "ABK-创建fork", "提交 fork 请求"); } catch { }
            await GitHubService.ForkAsync(_client, CancellationToken.None);
            Logs.Log("ok", "[+] fork 请求已提交");
            try { EncryptedLogger.Log("INFO", "ABK-创建fork结果", "请求已提交"); } catch { }
            // 后台轮询直到 fork 就绪
            _ = WaitForkReadyAsync();
        }
        catch (Exception ex)
        {
            ForkBtn.IsEnabled = true;
            ForkText.Text = $"fork 创建失败: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] fork 创建失败: {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "ABK-创建fork", ex.ToString()); } catch { }
        }
    }

    private async Task WaitForkReadyAsync()
    {
        for (var i = 0; i < 12; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            if (_client is null || _login.Length == 0) return;
            try
            {
                if (await GitHubService.ForkExistsAsync(_client, _login, CancellationToken.None))
                {
                    _queue.TryEnqueue(() =>
                    {
                        ForkText.Text = "fork 已就绪（ABK 仓库）";
                        ForkBtn.Visibility = Visibility.Collapsed;
                        SyncBtn.Visibility = Visibility.Visible;
                        Logs.Log("ok", "[+] fork 创建完成");
                    });
                    return;
                }
            }
            catch { }
        }
        _queue.TryEnqueue(() =>
        {
            ForkBtn.IsEnabled = true;
            ForkText.Text = "fork 状态未知，请稍后点击刷新检查";
            Logs.Log("warn", "[!] fork 轮询超时，请稍后重新登录以检查状态");
        });
    }

    private async void OnSyncUpstream(object sender, RoutedEventArgs e)
    {
        if (_client is null || _login.Length == 0) return;
        try
        {
            SyncBtn.IsEnabled = false;
            Logs.Log("info", "[*] 同步上游 dev 分支…");
            try { EncryptedLogger.Log("INFO", "ABK-同步上游", "开始同步 dev 分支"); } catch { }
            var (status, body) = await GitHubService.SyncUpstreamAsync(_client, _login, CancellationToken.None);
            if (status == 204)
            {
                Logs.Log("ok", "[+] 已是最新，无需同步");
            }
            else if (status == 200 || status == 201)
            {
                Logs.Log("ok", "[+] 上游已合并到 fork 的 dev 分支");
            }
            else if (status == 409)
            {
                Logs.Log("err", "[-] 合并冲突，请到 GitHub 网页手动处理");
            }
            else
            {
                Logs.Log("warn", $"[!] 同步返回 {status}: {body}");
            }
            try { EncryptedLogger.Log(status is 200 or 201 or 204 ? "INFO" : "ERROR", "ABK-同步上游结果", $"status={status}, body={body}"); } catch { }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 同步失败: {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "ABK-同步上游", ex.ToString()); } catch { }
        }
        finally
        {
            SyncBtn.IsEnabled = true;
        }
    }

    // ---------- 设备检测 ----------

    private async void OnDetectDevice(object sender, RoutedEventArgs e)
    {
        try
        {
            DetectBtn.IsEnabled = false;
            DetectText.Text = "检测中…";
            var dict = await AndroidTools.DetectDeviceAbkAsync(m => Logs.Log("info", m));
            if (dict is null)
            {
                DetectText.Text = "未检测到可用设备或内核非 GKI，请手动填写参数";
                return;
            }
            _syncing = true;
            SelectByTag(AndroidBox, dict["android_version"]);
            SelectByTag(KernelBox, dict["kernel_version"]);
            _syncing = false;
            // 真实子版本/补丁不在数据库时补进选项
            RefreshSubLevelOptions();
            if (SubLevelBox.Items.Cast<ComboBoxItem>().All(i => i.Tag as string != dict["sub_level"]))
            {
                SubLevelBox.Items.Insert(0, new ComboBoxItem { Content = dict["sub_level"], Tag = dict["sub_level"] });
            }
            SelectByTag(SubLevelBox, dict["sub_level"]);
            RefreshPatchOptions();
            UpdateRevisionBox();
            // 用 KMI 数据库校正补丁级别：厂商可能在旧 sublevel 上 cherry-pick 新补丁，
            // 但 GKI 工作流只认数据库中该 sublevel 对应的官方补丁级别
            var dbPatches = PatchesForLine(dict["android_version"], dict["kernel_version"], dict["sub_level"]);
            var phonePatch = dict["os_patch_level"];
            if (dbPatches.Count > 0 && !dbPatches.Contains(phonePatch))
            {
                dict["os_patch_level"] = dbPatches.Last(); // 取该 sublevel 最新的官方补丁
                Logs.Log("warn", $"[!] 手机安全补丁 {phonePatch} 与内核 {dict["kernel_version"]}.{dict["sub_level"]} 不匹配，已自动校正为 {dict["os_patch_level"]}");
            }
            SelectByTag(PatchBox, dict["os_patch_level"]);
            if (SelTag(KernelBox) != "5.10" || string.IsNullOrWhiteSpace(RevisionBox.Text))
                RevisionBox.Text = dict["revision"];
            DetectText.Text = $"已推荐: 内核分支 {dict["android_version"]} + 内核 {dict["kernel_version"]}.{dict["sub_level"]}（uname -r 解析，与设备 KMI 一致）";
        }
        catch (Exception ex)
        {
            DetectText.Text = $"检测失败: {ErrorText.Describe(ex)}";
        }
        finally
        {
            DetectBtn.IsEnabled = true;
        }
    }

    private static void SelectByTag(ComboBox box, string tag)
    {
        for (var i = 0; i < box.Items.Count; i++)
        {
            if ((box.Items[i] as ComboBoxItem)?.Tag as string == tag)
            {
                box.SelectedIndex = i;
                return;
            }
        }
    }

    private static readonly Dictionary<string, string> BranchKernelMap = new()
    {
        ["android12"] = "5.10",
        ["android13"] = "5.15",
        ["android14"] = "6.1",
        ["android15"] = "6.6",
        ["android16"] = "6.12",
        ["android17"] = "6.18",
    };

    /// <summary>oneplus-custom.yml 声明的 workflow_dispatch 输入（与上游仓库保持 1:1）。</summary>
    private static readonly HashSet<string> OnePlusInputs = new()
    {
        "cpu", "device_manifest", "android_version", "kernel_version", "ksu_variant", "nyasu_modules",
        "enable_susfs", "use_kpm", "use_lz4kd", "use_bbg", "use_bbr",
        "use_proxy_optimization", "use_unicode_bypass"
    };

    /// <summary>kernel-source.yml 声明的 workflow_dispatch 输入（与上游仓库保持 1:1）。</summary>
    private static readonly HashSet<string> KernelSourceInputs = new()
    {
        "source_repo", "source_ref", "source_private", "defconfigs", "device_label", "version_overrides",
        "kernelsu_variant", "kernelsu_branch", "custom_ref", "version", "build_time",
        "virtualization_support", "use_zram", "use_bbg", "use_ddk", "use_ntsync",
        "use_networking", "use_kpm", "use_rekernel", "cancel_susfs", "zram_full_algo",
        "zram_extra_algos", "kpm_password", "nyasu_modules", "custom_kernel_options"
    };

    /// <summary>仅保留指定 workflow 声明的输入，其余（GKI 基础键）剔除，三者工作流参数 1:1 对齐。</summary>
    private static Dictionary<string, string> FilterInputs(Dictionary<string, string> src, HashSet<string> allowed)
    {
        var ret = new Dictionary<string, string>();
        foreach (var (k, v) in src)
            if (allowed.Contains(k)) ret[k] = v;
        return ret;
    }

    private void OnSourceModeChanged(object sender, SelectionChangedEventArgs e)
    {
        SaveAbkSettings();
        if (SourceModeBox is null || AospParamsPanel is null || LosParamsPanel is null || OnePlusParamsPanel is null) return;
        var idx = SourceModeBox.SelectedIndex;
        AospParamsPanel.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        LosParamsPanel.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
        OnePlusParamsPanel.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (DetectBtn is not null) DetectBtn.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (DetectText is not null) DetectText.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (WorkflowText is null) return;
        _ = RefreshWorkflowStateAsync();
    }

    /// <summary>当前模式对应的 workflow 文件名。</summary>
    private string CurrentWorkflowFile()
        => SourceModeBox?.SelectedIndex switch
        {
            1 => "kernel-source.yml",
            2 => "oneplus-custom.yml",
            _ => GitHubService.WorkflowFile
        };

    private CancellationTokenSource? _wfCts;

    /// <summary>切换构建模式时，向上游确认这个 workflow 到底存不存在，
    /// 把「界面上能选」和「真的能提交」区分开（LOS 模式上游就没这个工作流）。</summary>
    private async Task RefreshWorkflowStateAsync()
    {
        _wfCts?.Cancel();
        _wfCts?.Dispose();
        var cts = new CancellationTokenSource();
        _wfCts = cts;
        var wf = CurrentWorkflowFile();
        if (WorkflowText is null) return;
        if (_client is null || _login.Length == 0)
        {
            WorkflowText.Text = $"工作流 {wf}：登录后校验";
            return;
        }
        WorkflowText.Text = $"工作流 {wf}：校验中…";
        try
        {
            var (_, exists) = await GitHubService.CheckWorkflowAsync(_client, _login, wf, cts.Token);
            if (cts.IsCancellationRequested || WorkflowText is null) return;
            if (exists)
            {
                WorkflowText.Text = $"工作流 {wf}：可用 ✓";
                Logs.Log("info", $"[*] 工作流校验通过: {wf}");
            }
            else
            {
                WorkflowText.Text = $"工作流 {wf}：上游不存在 ✗，此模式无法提交，请切换到其它构建模式";
                Logs.Log("warn", $"[!] 上游仓库没有 {wf}，该构建模式不可用");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (WorkflowText is not null && !cts.IsCancellationRequested)
                WorkflowText.Text = $"工作流 {wf}：校验失败（{ErrorText.Describe(ex)}），提交时会再次确认";
        }
    }

    private void OnFieldChanged(object sender, TextChangedEventArgs e)
    {
        SaveAbkSettings();
    }

    private void OnNyaSuModulesChanged(object sender, TextChangedEventArgs e)
    {
        SaveAbkSettings();
        UpdateModulesPreview();
    }

    private void OnToggled(object sender, RoutedEventArgs e)
    {
        SaveAbkSettings();
    }

    private void OnComboChanged(object sender, SelectionChangedEventArgs e)
    {
        SaveAbkSettings();
    }

    private void OnOpToggleChanged(object sender, RoutedEventArgs e)
    {
        SaveAbkSettings();
    }

    private void OnZramFullAlgoToggled(object sender, RoutedEventArgs e)
    {
        if (ZramExtraAlgosBox is not null)
            ZramExtraAlgosBox.IsEnabled = !ZramFullAlgoSw.IsOn;
    }

    private void OnKpmPwdToggled(object sender, RoutedEventArgs e)
    {
        if (KpmPasswordBox is not null)
            KpmPasswordBox.IsEnabled = !KpmPwdSw.IsOn;
    }

    /// <summary>页签切换：提交栏只在「构建配置」出现；切到「构建运行」时若还没拉过就顺手拉一次。</summary>
    private void OnAbkPivotChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AbkPivot is null || BuildBar is null) return;
        var idx = AbkPivot.SelectedIndex;
        BuildBar.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        // 切到「构建运行」：空列表必刷；有数据则 15 秒节流刷（新构建/构建完成切回来就能看到）
        if (idx == 1 && RunsList is not null && _login.Length > 0 && !_refreshing && !_building
            && (RunsList.Items.Count == 0 || DateTimeOffset.UtcNow - _lastRunsRefresh > TimeSpan.FromSeconds(15)))
        {
            _ = RefreshRunsAsync();
        }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        // 只在还没有选中项时补默认值：本页 NavigationCacheMode=Required，每次重导航无条件赋 0 会把用户保存的模式重置掉
        if (SourceModeBox.SelectedIndex == -1) SourceModeBox.SelectedIndex = 0;
        OnZramFullAlgoToggled(ZramFullAlgoSw, new RoutedEventArgs());
        OnKpmPwdToggled(KpmPwdSw, new RoutedEventArgs());
        // 恢复上次的网络配置并把真实状态显示出来（避免界面摆着两个不生效的控件）
        ProxyBox.Text = GitHubService.ConfiguredProxy;
        if (IgnoreCertSw.IsOn != GitHubService.IgnoreCert) IgnoreCertSw.IsOn = GitHubService.IgnoreCert;
        ApplyNetworkSettings(quiet: true);
        LoadAbkSettings();
        LoadModulesCache();
        UpdateModulesPreview();
        PreloadCheckedModuleSets();
    }

    // ---------- 设置持久化 ----------

    private void SaveAbkSettings()
    {
        // 加载完成前禁写，防默认值覆盖用户设置（构造函数/Loaded 里的默认赋值都会触发本方法）
        if (!_settingsLoaded) return;
        if (_loadingSettings) return;
        try
        {
            var dir = Path.GetDirectoryName(AbkSettingsPath)!;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            var obj = new Dictionary<string, string>
            {
                ["android"] = SelTag(AndroidBox),
                ["kernel"] = SelTag(KernelBox),
                ["sub"] = SelTag(SubLevelBox),
                ["ksu_variant"] = SelTag(KsuBox),
                ["ksu_branch"] = SelTag(BranchBox),
                ["vm"] = SelTag(VmBox),
                ["patch"] = SelTag(PatchBox),
                ["revision"] = RevisionBox.Text,
                ["zram"] = ZramSw.IsOn ? "1" : "0",
                ["bbg"] = BbgSw.IsOn ? "1" : "0",
                ["ddk"] = DdkSw.IsOn ? "1" : "0",
                ["ntsync"] = NtsyncSw.IsOn ? "1" : "0",
                ["net"] = NetSw.IsOn ? "1" : "0",
                ["kpm"] = KpmSw.IsOn ? "1" : "0",
                ["rekernel"] = RekernelSw.IsOn ? "1" : "0",
                ["cancel_susfs"] = CancelSusfsSw.IsOn ? "1" : "0",
                ["supp_op"] = SuppOpSw.IsOn ? "1" : "0",
                ["zram_full_algo"] = ZramFullAlgoSw.IsOn ? "1" : "0",
                ["zram_extra_algos"] = ZramExtraAlgosBox.Text,
                ["kpm_pwd"] = KpmPwdSw.IsOn ? "1" : "0",
                ["kpm_password"] = KpmPasswordBox.Text,
                ["version"] = VersionBox.Text,
                ["build_time"] = BuildTimeBox.Text,
                ["custom_ref"] = CustomRefBox.Text,
                ["custom_kernel_options"] = CustomKernelOptionsBox.Text,
                ["nyasu_modules"] = NyaSuModulesBox.Text,
                ["source_mode"] = SourceModeBox.SelectedIndex.ToString(),
                ["module_catalog"] = ModuleCatalogUrl.Text,
                // LOS
                ["los_source_repo"] = SourceRepoBox.Text,
                ["los_source_ref"] = SourceRefBox.Text,
                ["los_source_access"] = SelTag(SourceAccessBox),
                ["los_source_commit"] = SourceCommitBox.Text,
                ["los_kernel_version_override"] = SourceKernelVersionOverrideBox.Text,
                ["los_source_device"] = SourceDeviceLabelBox.Text,
                ["los_defconfigs"] = SourceDefconfigsBox.Text,
                // OnePlus
                ["op_cpu"] = SelTag(OpCpuBox),
                ["op_device"] = SelTag(OpDeviceBox),
                ["op_ksu_variant"] = SelTag(OpKsuBox),
                ["op_susfs"] = OpSusfsToggle.IsOn ? "1" : "0",
                ["op_kpm"] = OpKpmToggle.IsOn ? "1" : "0",
                ["op_lz4kd"] = OpLz4kdToggle.IsOn ? "1" : "0",
                ["op_bbg"] = OpBbgToggle.IsOn ? "1" : "0",
                ["op_bbr"] = OpBbrToggle.IsOn ? "1" : "0",
                ["op_proxy"] = OpProxyToggle.IsOn ? "1" : "0",
                ["op_unicode"] = OpUnicodeToggle.IsOn ? "1" : "0",
            };
            File.WriteAllText(AbkSettingsPath, System.Text.Json.JsonSerializer.Serialize(obj));
        }
        catch { }
    }

    private void LoadAbkSettings()
    {
        try
        {
            if (!File.Exists(AbkSettingsPath)) return;
            var json = File.ReadAllText(AbkSettingsPath);
            var obj = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (obj is null) return;
            _loadingSettings = true;
            if (obj.TryGetValue("android", out var v) && v.Length > 0) SelectByTag(AndroidBox, v);
            if (obj.TryGetValue("kernel", out v) && v.Length > 0) SelectByTag(KernelBox, v);
            RefreshSubLevelOptions();
            if (obj.TryGetValue("sub", out v) && v.Length > 0)
            {
                if (SubLevelBox.Items.Cast<ComboBoxItem>().All(i => i.Tag as string != v))
                    SubLevelBox.Items.Insert(0, new ComboBoxItem { Content = v, Tag = v });
                SelectByTag(SubLevelBox, v);
            }
            RefreshPatchOptions();
            if (obj.TryGetValue("patch", out v) && v.Length > 0) SelectByTag(PatchBox, v);
            if (obj.TryGetValue("ksu_variant", out v) && v.Length > 0) SelectByTag(KsuBox, v);
            if (obj.TryGetValue("ksu_branch", out v) && v.Length > 0) SelectByTag(BranchBox, v);
            if (obj.TryGetValue("vm", out v) && v.Length > 0) SelectByTag(VmBox, v);
            if (obj.TryGetValue("revision", out v)) RevisionBox.Text = v;
            if (obj.TryGetValue("zram", out v)) ZramSw.IsOn = v == "1";
            if (obj.TryGetValue("bbg", out v)) BbgSw.IsOn = v == "1";
            if (obj.TryGetValue("ddk", out v)) DdkSw.IsOn = v == "1";
            if (obj.TryGetValue("ntsync", out v)) NtsyncSw.IsOn = v == "1";
            if (obj.TryGetValue("net", out v)) NetSw.IsOn = v == "1";
            if (obj.TryGetValue("kpm", out v)) KpmSw.IsOn = v == "1";
            if (obj.TryGetValue("rekernel", out v)) RekernelSw.IsOn = v == "1";
            if (obj.TryGetValue("cancel_susfs", out v)) CancelSusfsSw.IsOn = v == "1";
            if (obj.TryGetValue("supp_op", out v)) SuppOpSw.IsOn = v == "1";
            if (obj.TryGetValue("zram_full_algo", out v)) ZramFullAlgoSw.IsOn = v == "1";
            if (obj.TryGetValue("zram_extra_algos", out v)) ZramExtraAlgosBox.Text = v;
            if (obj.TryGetValue("kpm_pwd", out v)) KpmPwdSw.IsOn = v == "1";
            if (obj.TryGetValue("kpm_password", out v)) KpmPasswordBox.Text = v;
            if (obj.TryGetValue("version", out v)) VersionBox.Text = v;
            if (obj.TryGetValue("build_time", out v)) BuildTimeBox.Text = v;
            if (obj.TryGetValue("custom_ref", out v)) CustomRefBox.Text = v;
            if (obj.TryGetValue("custom_kernel_options", out v)) CustomKernelOptionsBox.Text = v;
            if (obj.TryGetValue("nyasu_modules", out v)) NyaSuModulesBox.Text = v;
            if (obj.TryGetValue("source_mode", out v) && int.TryParse(v, out var sm)) SourceModeBox.SelectedIndex = sm;
            if (obj.TryGetValue("module_catalog", out v) && v.Length > 0) ModuleCatalogUrl.Text = v;
            // LOS
            if (obj.TryGetValue("los_source_repo", out v)) SourceRepoBox.Text = v;
            if (obj.TryGetValue("los_source_ref", out v)) SourceRefBox.Text = v;
            if (obj.TryGetValue("los_source_access", out v) && v.Length > 0)
            {
                if (v == "ssh")
                {
                    // kernel-source.yml 当前只接受 HTTPS。迁移旧 SSH 设置到 GitHub HTTPS；
                    // 私有仓库凭据由 fork Secret 提供，不再把无法使用的 SSH 选项留在界面。
                    SelectByTag(SourceAccessBox, "private_https");
                    SourceRepoBox.Text = ConvertLegacyGithubSshUrl(SourceRepoBox.Text) ?? SourceRepoBox.Text;
                }
                else
                {
                    SelectByTag(SourceAccessBox, v);
                }
            }
            if (obj.TryGetValue("los_source_commit", out v)) SourceCommitBox.Text = v;
            if (obj.TryGetValue("los_kernel_version_override", out v)) SourceKernelVersionOverrideBox.Text = v;
            if (obj.TryGetValue("los_source_device", out v)) SourceDeviceLabelBox.Text = v;
            if (obj.TryGetValue("los_defconfigs", out v) && v.Length > 0) SourceDefconfigsBox.Text = v;
            // OnePlus
            if (obj.TryGetValue("op_cpu", out v) && v.Length > 0) SelectByTag(OpCpuBox, v);
            if (obj.TryGetValue("op_device", out v) && v.Length > 0) SelectByTag(OpDeviceBox, v);
            if (obj.TryGetValue("op_ksu_variant", out v) && v.Length > 0) SelectByTag(OpKsuBox, v);
            if (obj.TryGetValue("op_susfs", out v)) OpSusfsToggle.IsOn = v == "1";
            if (obj.TryGetValue("op_kpm", out v)) OpKpmToggle.IsOn = v == "1";
            if (obj.TryGetValue("op_lz4kd", out v)) OpLz4kdToggle.IsOn = v == "1";
            if (obj.TryGetValue("op_bbg", out v)) OpBbgToggle.IsOn = v == "1";
            if (obj.TryGetValue("op_bbr", out v)) OpBbrToggle.IsOn = v == "1";
            if (obj.TryGetValue("op_proxy", out v)) OpProxyToggle.IsOn = v == "1";
            if (obj.TryGetValue("op_unicode", out v)) OpUnicodeToggle.IsOn = v == "1";
        }
        catch { }
        finally
        {
            _loadingSettings = false;
            // 无论是否读到配置文件都算「加载完成」：首启无文件时也必须放行保存，否则设置永远写不进去
            _settingsLoaded = true;
        }
    }

    private static string? ConvertLegacyGithubSshUrl(string value)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            value.Trim(),
            @"^(?:git@github\.com:|ssh://git@github\.com/)(?<path>[^?#\s]+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        var path = match.Groups["path"].Value.TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            path = path[..^4];
        var segments = path.Split('/');
        if (segments.Length != 2 || segments.Any(s => s.Length == 0 || s is "." or ".."))
            return null;
        return $"https://github.com/{segments[0]}/{segments[1]}";
    }

    // ---------- 模块目录缓存 ----------

    private void SaveModulesCache()
    {
        // 恢复勾选的半途 _modules 还不完整，此时的保存会把缓存截断成部分模块
        // （用户勾选排在前部时每次重启都被截断，表现为「重新打开就是初始状态/只剩前几个」）—— 恢复完再统一保存
        if (_restoringModules) return;
        try
        {
            var dir = Path.GetDirectoryName(AbkModulesCachePath)!;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            var list = new List<Dictionary<string, object>>();
            foreach (var m in _modules)
            {
                var d = new Dictionary<string, object>
                {
                    ["name"] = m.Name,
                    ["version"] = m.Version,
                    ["description"] = m.Description,
                    ["repo_url"] = m.RepoUrl,
                    ["is_module_set"] = m.IsModuleSet,
                    ["checked"] = m.Checked,
                    ["abk_targets"] = m.AbkTargets,
                    ["abk_kernels"] = m.AbkKernels,
                    ["abk_roots"] = m.AbkRoots,
                };
                // 模块集的子模块勾选状态（repo_url 必须写 —— Load 侧用它恢复子模块）
                if (m.IsModuleSet && m.Children.Count > 0)
                {
                    var children = new List<Dictionary<string, object>>();
                    foreach (var c in m.Children)
                    {
                        children.Add(new Dictionary<string, object>
                        {
                            ["name"] = c.Name,
                            ["repo_url"] = c.RepoUrl,
                            ["checked"] = c.Checked,
                        });
                    }
                    d["children"] = children;
                }
                // 普通模块的阶段勾选
                else if (!m.IsModuleSet)
                {
                    var stages = new Dictionary<string, bool>();
                    foreach (var s in m.StageOptions)
                        stages[s.Hint] = s.Checked;
                    d["stages"] = stages;
                }
                list.Add(d);
            }
            var obj = new Dictionary<string, object>
            {
                ["catalog_url"] = ModuleCatalogUrl.Text,
                ["modules"] = list,
            };
            File.WriteAllText(AbkModulesCachePath, System.Text.Json.JsonSerializer.Serialize(obj));
        }
        catch (Exception ex)
        {
            // 缓存写失败不能静默 —— 用户勾选会莫名丢失，必须留痕
            try { EncryptedLogger.Log("WARN", "ABK-Cache", $"保存模块缓存失败: {ex.Message}"); } catch { }
        }
    }

    private void LoadModulesCache()
    {
        try
        {
            if (!File.Exists(AbkModulesCachePath)) return;
            var json = File.ReadAllText(AbkModulesCachePath);
            var obj = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(json);
            if (obj is null) return;
            _restoringModules = true; // 恢复期间拦住 SaveModulesCache：半途写入 = 缓存截断
            if (obj.TryGetValue("catalog_url", out var urlObj) && urlObj is System.Text.Json.JsonElement urlEl && urlEl.GetString() is { Length: > 0 } url)
                ModuleCatalogUrl.Text = url;
            if (obj.TryGetValue("modules", out var modObj) && modObj is System.Text.Json.JsonElement modEl && modEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                _modules.Clear();
                var stageLookup = new Dictionary<(string moduleName, string stageName), bool>();
                var childLookup = new Dictionary<string, List<Dictionary<string, object>>>();
                var skipped = 0;
                foreach (var el in modEl.EnumerateArray())
                {
                    try
                    {
                        // 全字段容错读取：缓存里任何一条残缺都只跳过该条，不能中断整批恢复
                        string GetS(string k) => el.TryGetProperty(k, out var x) && x.ValueKind == System.Text.Json.JsonValueKind.String ? x.GetString() ?? "" : "";
                        List<string> GetList(string k) => el.TryGetProperty(k, out var x)
                            && x.ValueKind == System.Text.Json.JsonValueKind.Array
                                ? x.EnumerateArray()
                                    .Where(value => value.ValueKind == System.Text.Json.JsonValueKind.String)
                                    .Select(value => value.GetString() ?? "")
                                    .Where(value => value.Length > 0)
                                    .ToList()
                                : new List<string>();
                        var name = GetS("name");
                        var repo = GetS("repo_url");
                        if (name.Length == 0 || repo.Length == 0) { skipped++; continue; }
                        var version = GetS("version");
                        var desc = GetS("description");
                        var isSet = el.TryGetProperty("is_module_set", out var sEl) && sEl.ValueKind == System.Text.Json.JsonValueKind.True;
                        var checked_ = el.TryGetProperty("checked", out var cEl) && cEl.GetBoolean();
                        // 解析阶段
                        var stages = new Dictionary<string, bool>();
                        if (el.TryGetProperty("stages", out var stEl) && stEl.ValueKind == System.Text.Json.JsonValueKind.Object)
                            foreach (var p in stEl.EnumerateObject())
                                stages[p.Name] = p.Value.GetBoolean();
                        // 解析子模块
                        var childrenData = new List<Dictionary<string, object>>();
                        if (el.TryGetProperty("children", out var chEl) && chEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                            foreach (var ch in chEl.EnumerateArray())
                            {
                                var chName = ch.TryGetProperty("name", out var cn) && cn.ValueKind == System.Text.Json.JsonValueKind.String ? cn.GetString() ?? "" : "";
                                if (chName.Length == 0) continue;
                                var chRepo = ch.TryGetProperty("repo_url", out var cr) && cr.ValueKind == System.Text.Json.JsonValueKind.String ? cr.GetString() ?? "" : "";
                                var chStages = new Dictionary<string, bool>();
                                if (ch.TryGetProperty("stages", out var chStEl) && chStEl.ValueKind == System.Text.Json.JsonValueKind.Object)
                                    foreach (var p in chStEl.EnumerateObject())
                                        chStages[p.Name] = p.Value.GetBoolean();
                                var chChecked = ch.TryGetProperty("checked", out var chCheckedEl)
                                    ? chCheckedEl.ValueKind == System.Text.Json.JsonValueKind.True
                                    : chStages.Values.Any(value => value);
                                childrenData.Add(new Dictionary<string, object>
                                {
                                    ["name"] = chName,
                                    ["repo_url"] = chRepo,
                                    ["stages"] = chStages,
                                    ["checked"] = chChecked,
                                });
                            }
                        // 构造 ModuleVm
                        var item = new GhModuleItem
                        {
                            Name = name,
                            Version = version,
                            Description = desc,
                            RepoUrl = repo,
                            Kind = isSet ? "module_set" : "module",
                            AbkTargets = GetList("abk_targets"),
                            AbkKernels = GetList("abk_kernels"),
                            AbkRoots = GetList("abk_roots"),
                        };
                        var vm = new ModuleVm(item, UpdateModulesPreview, message => Logs.Log("warn", message));
                        // 恢复普通模块阶段
                        if (!isSet)
                        {
                            foreach (var s in vm.StageOptions)
                                if (stages.TryGetValue(s.Hint, out var on)) s.Checked = on;
                        }
                        _modules.Add(vm);
                        vm.RestoreCheckedSilently(checked_); // 静默恢复，模块集不走 setter（会覆盖子模块阶段细调）
                        // 子模块稍后恢复
                        if (isSet && childrenData.Count > 0)
                            childLookup[name] = childrenData;
                    }
                    catch { skipped++; } // 单条残缺跳过，继续恢复其余模块
                }
                ModulesHost.ItemsSource = null;
                ModulesHost.ItemsSource = _modules;
                ModulesHint.Text = skipped > 0
                    ? $"已从缓存加载 {_modules.Count} 个模块（{skipped} 条残缺记录已跳过）。"
                    : $"已从缓存加载 {_modules.Count} 个模块。";
                // 恢复子模块
                foreach (var m in _modules)
                {
                    if (!m.IsModuleSet || !childLookup.TryGetValue(m.Name, out var chList)) continue;
                    foreach (var ch in chList)
                    {
                        var chName = ch["name"].ToString()!;
                        var chRepo = ch.TryGetValue("repo_url", out var cr) ? cr?.ToString() ?? "" : "";
                        var chStages = (Dictionary<string, bool>)ch["stages"];
                        var chChecked = ch.TryGetValue("checked", out var checkedValue) && checkedValue is bool selected && selected;
                        var childItem = new GhModuleSetChild
                        {
                            Name = chName,
                            RepoUrl = chRepo,
                            SupportedStages = new List<string>(chStages.Keys),
                        };
                        var childVm = new ModuleSetChildVm(childItem, UpdateModulesPreview, chChecked);
                        foreach (var s in childVm.StageOptions)
                            if (chStages.TryGetValue(s.Hint, out var on)) s.Checked = on;
                        m.Children.Add(childVm);
                    }
                    m.SetChildrenExpanded(true);
                }
                _restoringModules = false; // 恢复完成，_modules 已是全量，此处允许保存（顺带把旧格式升级为新格式）
                UpdateModulesPreview();
            }
        }
        catch (Exception ex)
        {
            // 缓存损坏不能静默 —— 用户勾选丢失却查不到原因
            try { EncryptedLogger.Log("WARN", "ABK-Cache", $"加载模块缓存失败: {ex.Message}"); } catch { }
            try { Logs.Log("warn", "[!] 模块缓存加载失败（已忽略，可点「刷新模块」重新拉取）"); } catch { }
        }
        finally { _restoringModules = false; }
    }

    private void OnAndroidBoxChanged(object sender, SelectionChangedEventArgs e)
    {
        SaveAbkSettings();
        UpdateVirtualizationOptions();
        if (_syncing)
        {
            RefreshSubLevelOptions();
            RefreshPatchOptions();
            UpdateRevisionBox();
            return;
        }
        // 选分支时自动跳该分支的标准内核；若用户已手改过内核则不覆盖（尊重非标组合）
        if (!_kernelTouched && BranchKernelMap.TryGetValue(SelTag(AndroidBox), out var k))
        {
            _syncing = true;
            SelectByTag(KernelBox, k);
            _syncing = false;
        }
        RefreshSubLevelOptions();
        RefreshPatchOptions();
        UpdateRevisionBox();
    }

    private void OnKernelBoxChanged(object sender, SelectionChangedEventArgs e)
    {
        SaveAbkSettings();
        UpdateVirtualizationOptions();
        UpdateRevisionBox();
        RefreshSubLevelOptions();
        RefreshPatchOptions();
        if (_syncing) return;
        // 反向联动：手选内核版本时，自动切到该内核对应的标准分支
        _kernelTouched = true;
        var branch = BranchKernelMap.FirstOrDefault(p => p.Value == SelTag(KernelBox)).Key;
        if (branch is not null && SelTag(AndroidBox) != branch)
        {
            _syncing = true;
            SelectByTag(AndroidBox, branch);
            _syncing = false;
            RefreshSubLevelOptions();
            RefreshPatchOptions();
        }
    }

    private void OnSubLevelChanged(object sender, SelectionChangedEventArgs e)
    {
        SaveAbkSettings();
        RefreshPatchOptions();
        UpdateRevisionBox();
    }

    private void UpdateRevisionBox()
    {
        var is510 = SelTag(KernelBox) == "5.10";
        RevisionBox.IsEnabled = is510;
        if (!is510) return;
        var branch = SelTag(AndroidBox);
        var sub = SelTag(SubLevelBox);
        var supportedRevision = _kmiDb.FirstOrDefault(e =>
            e.Android == branch && e.Kernel == "5.10" && e.Sub == sub)?.Revision;
        if (!string.IsNullOrWhiteSpace(supportedRevision))
            RevisionBox.Text = supportedRevision;
        else if (string.IsNullOrWhiteSpace(RevisionBox.Text))
            RevisionBox.Text = "r11";
    }

    private void UpdateVirtualizationOptions()
    {
        if (VmBox is null) return;
        var current = SelTag(VmBox);
        var options = SelTag(KernelBox) is "6.12" or "6.18"
            ? new List<string> { "off", "on" }
            : new List<string> { "off", "678", "123", "345" };
        FillCombo(VmBox, options, current, "off");
    }

    private string? CurrentModuleKernelLine()
    {
        if (SourceModeBox.SelectedIndex == 0) return SelTag(KernelBox);
        if (SourceModeBox.SelectedIndex == 2) return SelTag(OpKernelBox);

        // kernel-source.yml discovers the source version remotely. Only validate its
        // module kernel constraint locally when the user supplied an explicit override.
        var match = System.Text.RegularExpressions.Regex.Match(
            SourceKernelVersionOverrideBox.Text.Trim(),
            @"^(\d+)\.(\d+)(?:\.\d+)?$");
        if (!match.Success) return null;
        var major = int.Parse(match.Groups[1].Value);
        var minor = int.Parse(match.Groups[2].Value);
        var profiles = new (int Major, int Minor, string Tag)[]
        {
            (5, 10, "5.10"), (5, 15, "5.15"), (6, 1, "6.1"),
            (6, 6, "6.6"), (6, 12, "6.12"), (6, 18, "6.18")
        };
        var selected = profiles[0];
        foreach (var profile in profiles)
        {
            if (profile.Major < major || (profile.Major == major && profile.Minor <= minor))
                selected = profile;
            else
                break;
        }
        return selected.Tag;
    }

    private static string SelTag(ComboBox box) =>
        (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    // ---------- 构建 ----------

    private async void OnBuild(object sender, RoutedEventArgs e)
    {
        if (_client is null || _login.Length == 0)
        {
            BuildStatus.Text = "请先登录 GitHub";
            var dlg = new ContentDialog
            {
                Title = "还没有登录 GitHub",
                Content = "ABK 内核编译依赖 GitHub Actions 云端构建。\n\n请先到「构建配置」页完成 GitHub 授权（设备码登录即可），再回来触发构建。",
                PrimaryButtonText = "知道了",
                XamlRoot = XamlRoot
            };
            try { await dlg.ShowAsync(); } catch { }
            return;
        }
        try
        {
            _building = true;
            BuildBtn.IsEnabled = false;
            BuildStatus.Text = "提交中…";
            // 先确认上游真有这个工作流，否则 GitHub 只会回一句 404，用户看不出是模式选错了
            var wfFile = SourceModeBox.SelectedIndex switch
            {
                1 => "kernel-source.yml",
                2 => "oneplus-custom.yml",
                _ => GitHubService.WorkflowFile
            };
            BuildStatus.Text = $"校验工作流 {wfFile}…";
            var (_, wfExists) = await GitHubService.CheckWorkflowAsync(_client, _login, wfFile, CancellationToken.None);
            if (!wfExists)
            {
                BuildStatus.Text = $"无法提交：上游仓库没有 {wfFile}";
                Logs.Log("err", $"[-] 上游没有工作流 {wfFile}，当前构建模式不可用，请切换构建模式");
                try { EncryptedLogger.Log("ERROR", "ABK-触发构建", $"workflow missing: {wfFile}"); } catch { }
                if (WorkflowText is not null)
                    WorkflowText.Text = $"工作流 {wfFile}：上游不存在 ✗，此模式无法提交";
                return;
            }
            // 模块集的选择需要先解析 module.conf。若在子模块列表加载完成前直接提交，
            // 上游会把未筛选的仓库视为整组模块，导致用户勾选的范围被扩大。
            foreach (var moduleSet in _modules.Where(m => m.IsModuleSet
                         && (m.Checked || m.Children.Any(child => child.Checked))))
            {
                BuildStatus.Text = $"正在解析模块集：{moduleSet.Name}…";
                try
                {
                    await moduleSet.EnsureChildrenLoadedAsync();
                }
                catch (Exception ex)
                {
                    BuildStatus.Text = $"模块集「{moduleSet.Name}」加载失败，未提交构建";
                    Logs.Log("err", $"[-] 模块集「{moduleSet.Name}」加载失败，已取消提交: {ex.Message}");
                    return;
                }
            }
            var target = SourceModeBox.SelectedIndex == 2 ? "oneplus" : "gki";
            var rootVariant = SourceModeBox.SelectedIndex == 2 ? SelTag(OpKsuBox) : SelTag(KsuBox);
            var kernelLine = CurrentModuleKernelLine();
            foreach (var module in _modules.Where(IsModuleSelected))
            {
                string? incompatibility = null;
                if (module.AbkTargets.Count > 0
                    && !module.AbkTargets.Contains(target, StringComparer.OrdinalIgnoreCase))
                    incompatibility = $"目标 {target}（模块支持：{string.Join("、", module.AbkTargets)}）";
                else if (module.AbkRoots.Count > 0
                         && !module.AbkRoots.Contains(rootVariant, StringComparer.OrdinalIgnoreCase))
                    incompatibility = $"Root 方案 {rootVariant}（模块支持：{string.Join("、", module.AbkRoots)}）";
                else if (kernelLine is not null && module.AbkKernels.Count > 0
                         && !module.AbkKernels.Contains(kernelLine, StringComparer.OrdinalIgnoreCase))
                    incompatibility = $"内核线 {kernelLine}（模块支持：{string.Join("、", module.AbkKernels)}）";

                if (incompatibility is null) continue;
                BuildStatus.Text = $"模块「{module.Name}」不支持当前{incompatibility}，已取消提交";
                Logs.Log("err", $"[-] 模块「{module.Name}」不支持当前{incompatibility}；请调整构建配置或取消该模块");
                return;
            }
            var inputs = new Dictionary<string, string>
            {
                ["android_version"] = SelTag(AndroidBox),
                ["kernel_version"] = SelTag(KernelBox),
                ["sub_level"] = SelTag(SubLevelBox),
                ["os_patch_level"] = SelTag(PatchBox),
                ["revision"] = RevisionBox.Text.Trim(),
                ["kernelsu_variant"] = SelTag(KsuBox),
                ["kernelsu_branch"] = SelTag(BranchBox),
                ["virtualization_support"] = SelTag(VmBox),
                ["use_zram"] = ZramSw.IsOn ? "true" : "false",
                ["use_bbg"] = BbgSw.IsOn ? "true" : "false",
                ["use_ddk"] = DdkSw.IsOn ? "true" : "false",
                ["use_ntsync"] = NtsyncSw.IsOn ? "true" : "false",
                ["use_networking"] = NetSw.IsOn ? "true" : "false",
                ["use_kpm"] = "false",
                ["use_rekernel"] = RekernelSw.IsOn ? "true" : "false",
                ["cancel_susfs"] = "true",
                ["supp_op"] = SuppOpSw.IsOn ? "true" : "false",
                ["zram_full_algo"] = ZramFullAlgoSw.IsOn ? "true" : "false",
                ["zram_extra_algos"] = ZramExtraAlgosBox.Text.Trim(),
                ["kpm_password"] = "",
                ["custom_ref"] = CustomRefBox.Text.Trim(),
                ["version"] = VersionBox.Text.Trim(),
                ["build_time"] = BuildTimeBox.Text.Trim(),
                ["custom_kernel_options"] = CustomKernelOptionsBox.Text.Trim(),
                ["nyasu_modules"] = BuildModulesInput()
            };
            // LOS 自定义源码构建参数
            var isCustomSource = SourceModeBox.SelectedIndex == 1;
            if (isCustomSource)
            {
                inputs["source_repo"] = SourceRepoBox.Text.Trim();
                inputs["source_ref"] = SourceRefBox.Text.Trim();
                inputs["defconfigs"] = SourceDefconfigsBox.Text.Trim();
                inputs["device_label"] = SourceDeviceLabelBox.Text.Trim();
                inputs["source_private"] = SourceAccessBox.SelectedIndex == 1 ? "true" : "false";
                // 上游 kernel-source.yml 将补丁月份与版本覆盖打包成 JSON 输入。
                inputs["version_overrides"] = System.Text.Json.JsonSerializer.Serialize(
                    new Dictionary<string, string>
                    {
                        ["os_patch_level"] = SourceCommitBox.Text.Trim(),
                        ["kernel_version_override"] = SourceKernelVersionOverrideBox.Text.Trim()
                    });
                // 只保留 kernel-source.yml 声明的输入，剔除 GKI 基础键（GitHub 忽略未声明输入，保持 1:1 干净）
                inputs = FilterInputs(inputs, KernelSourceInputs);
                Logs.Log("info", $"[*] LOS 模式: {inputs["source_repo"]} @ {inputs["source_ref"]}");
            }
            // OnePlus 一加设备构建参数
            var isOnePlus = SourceModeBox.SelectedIndex == 2;
            if (isOnePlus)
            {
                inputs["device_manifest"] = SelTag(OpDeviceBox);
                inputs["cpu"] = SelTag(OpCpuBox);
                inputs["android_version"] = SelTag(OpAndroidBox);
                inputs["kernel_version"] = SelTag(OpKernelBox);
                inputs["ksu_variant"] = SelTag(OpKsuBox);
                inputs["enable_susfs"] = "false";
                inputs["use_kpm"] = "false";
                inputs["use_lz4kd"] = OpLz4kdToggle.IsOn ? "true" : "false";
                inputs["use_bbg"] = OpBbgToggle.IsOn ? "true" : "false";
                inputs["use_bbr"] = OpBbrToggle.IsOn ? "true" : "false";
                inputs["use_proxy_optimization"] = OpProxyToggle.IsOn ? "true" : "false";
                inputs["use_unicode_bypass"] = OpUnicodeToggle.IsOn ? "true" : "false";
                // 只保留 oneplus-custom.yml 声明的输入
                inputs = FilterInputs(inputs, OnePlusInputs);
                Logs.Log("info", $"[*] OnePlus 模式: {inputs["device_manifest"]} / {inputs["cpu"]} / {inputs["kernel_version"]}");
            }
            if (isCustomSource)
                Logs.Log("info", $"[*] LOS 构建: {inputs["source_repo"]} @ {inputs["source_ref"]}");
            else if (isOnePlus)
                Logs.Log("info", $"[*] OnePlus 构建: {inputs["device_manifest"]} / {inputs["cpu"]} / {inputs["kernel_version"]}");
            else
                Logs.Log("info", $"[*] 触发构建: {inputs["kernel_version"]}.{inputs["sub_level"]} / {inputs["android_version"]} / {inputs["kernelsu_variant"]} {inputs["kernelsu_branch"]}");
            try { EncryptedLogger.Log("INFO", "ABK-触发构建", $"mode={(isCustomSource ? "LOS" : isOnePlus ? "OnePlus" : "标准")}, kernel={inputs.GetValueOrDefault("kernel_version", "")}.{inputs.GetValueOrDefault("sub_level", "")}, android={inputs.GetValueOrDefault("android_version", "")}, ksu={inputs.GetValueOrDefault("kernelsu_variant", "")}"); } catch { }
            await GitHubService.DispatchBuildAsync(_client, _login, inputs, CancellationToken.None,
                isOnePlus ? "oneplus-custom.yml" : isCustomSource ? "kernel-source.yml" : null);
            BuildStatus.Text = "已提交！正在刷新运行列表…";
            Logs.Log("ok", "[+] 工作流已触发，等待 GitHub 创建运行…");
            try { EncryptedLogger.Log("INFO", "ABK-触发构建结果", "已提交，等待创建 run"); } catch { }
            // 提交后立刻切到「构建运行」：提交结果要在看得见的地方反馈
            if (AbkPivot is not null) AbkPivot.SelectedIndex = 1;
            if (PollText is not null) PollText.Text = "已提交新构建，等待 GitHub 创建运行…";
            // GitHub 创建 run 需要时间，多次重试确保拿到最新列表
            var gotNewRun = false;
            for (int i = 0; i < 5; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(3));
                await RefreshRunsAsync();
                if (RunsList.Items.Count > 0 && _runs.Any(r => r.CreatedAt > DateTime.UtcNow.AddMinutes(-2)))
                {
                    gotNewRun = true;
                    break;
                }
                Logs.Log("info", $"[*] 第 {i + 1} 次刷新，等待新 run 出现…");
                if (PollText is not null)
                    PollText.Text = $"已提交，等待新运行出现…（第 {i + 1} 次刷新）";
            }
            // 选中最新 run 并启动轮询
            if (gotNewRun)
            {
                RunsList.SelectedIndex = 0;
                if (PollText is not null)
                    PollText.Text = $"已跟踪运行 #{_currentRun?.Id ?? 0}，每 30 秒自动刷新";
                if (!_timer.IsRunning) _timer.Start();
            }
            else if (RunsList.Items.Count > 0)
            {
                RunsList.SelectedIndex = 0;
                if (PollText is not null)
                    PollText.Text = "提交成功，但暂时没刷到新运行（GitHub 创建 run 有延迟），稍后点「刷新运行」确认";
            }
            else
            {
                if (PollText is not null)
                    PollText.Text = "提交成功，但没有拉到任何运行，请点「刷新运行」重试（网络或权限问题）";
            }
        }
        catch (Exception ex)
        {
            BuildStatus.Text = $"触发失败: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 触发构建失败: {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "ABK-触发构建", ex.ToString()); } catch { }
        }
        finally
        {
            _building = false;
            BuildBtn.IsEnabled = true;
        }
    }

    // ---------- 外部模块（ABK 仓库 abk-modules.json） ----------

    private async void OnRefreshModules(object sender, RoutedEventArgs e)
    {
        try
        {
            RefreshModulesBtn.IsEnabled = false;
            ModulesHint.Text = "正在加载模块目录…";
            var url = string.IsNullOrWhiteSpace(ModuleCatalogUrl.Text)
                ? OfficialModuleCatalogUrl
                : ModuleCatalogUrl.Text.Trim();
            var catalog = await GitHubService.FetchModuleCatalogAsync(url, CancellationToken.None);

            // 快照当前勾选状态（含模块集子模块），刷新后按 名称+仓库 匹配恢复，不再清零
            var prev = _modules.ToDictionary(
                m => m.Name + "\n" + m.RepoUrl,
                m => m,
                StringComparer.Ordinal);

            _restoringModules = true; // 重建期间不写缓存（_modules 不完整）
            _modules.Clear();
            foreach (var item in catalog.Modules)
            {
                if (string.IsNullOrWhiteSpace(item.RepoUrl)) continue;
                var vm = new ModuleVm(item, UpdateModulesPreview, message => Logs.Log("warn", message));
                if (prev.TryGetValue(vm.Name + "\n" + vm.RepoUrl, out var old))
                {
                    if (!vm.IsModuleSet)
                    {
                        foreach (var s in vm.StageOptions)
                            foreach (var os in old.StageOptions)
                                if (os.Hint == s.Hint) s.Checked = os.Checked;
                    }
                    else
                    {
                        // 刷新目录时保留已加载的子模块选择。
                        foreach (var c in old.Children) vm.Children.Add(c);
                        if (vm.Children.Count > 0) vm.SetChildrenExpanded(true);
                    }
                    vm.RestoreCheckedSilently(old.Checked);
                }
                _modules.Add(vm);
            }
            _restoringModules = false;
            ModulesHost.ItemsSource = null;
            ModulesHost.ItemsSource = _modules;
            ModulesHint.Text = $"目录「{catalog.Name}」共 {_modules.Count} 个模块。选中项会按上游 nyasu_modules 规则提交为逐行仓库 URL；模块集支持 #children=id1,id2 子项筛选。";
            UpdateModulesPreview();
            SaveModulesCache();
            PreloadCheckedModuleSets();
        }
        catch (Exception ex)
        {
            ModulesHint.Text = $"加载失败: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 模块目录加载失败: {ex.Message}");
        }
        finally
        {
            RefreshModulesBtn.IsEnabled = true;
        }
    }

    private string BuildModulesInput()
    {
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRepository(string repository)
        {
            var value = repository.Trim();
            if (value.Length > 0 && seen.Add(value)) parts.Add(value);
        }

        foreach (var m in _modules)
        {
            if (!m.IsModuleSet)
            {
                if (m.Checked) AddRepository(m.RepoUrl);
            }
            else
            {
                if (m.Children.Count == 0)
                {
                    // 尚未解析 module.conf 时不能把模块集根仓库当成“全选”提交。
                    if (m.ChildrenLoaded && m.Checked) AddRepository(m.RepoUrl);
                    continue;
                }

                var selectedChildren = m.Children.Where(child => child.Checked)
                    .Select(child => child.Id).Where(id => id.Length > 0).ToList();
                if (selectedChildren.Count == m.Children.Count && selectedChildren.Count > 0)
                    AddRepository(m.RepoUrl);
                else if (selectedChildren.Count > 0)
                    AddRepository($"{m.RepoUrl}#children={string.Join(",", selectedChildren)}");
            }
        }

        foreach (var line in (NyaSuModulesBox.Text ?? "").Replace("\r", "").Split('\n'))
        {
            var value = line.Trim();
            if (value.Length == 0 || value.StartsWith("#", StringComparison.Ordinal)) continue;
            AddRepository(value);
        }

        return string.Join(Environment.NewLine, parts);
    }

    private static bool IsModuleSelected(ModuleVm module)
    {
        if (!module.IsModuleSet) return module.Checked;
        if (module.ChildrenLoaded && module.Children.Count > 0)
            return module.Children.Any(child => child.Checked);
        return module.Checked;
    }

    private void PreloadCheckedModuleSets()
    {
        foreach (var moduleSet in _modules.Where(m => m.IsModuleSet && m.Checked && !m.ChildrenLoaded))
            _ = PreloadModuleSetAsync(moduleSet);
    }

    private async Task PreloadModuleSetAsync(ModuleVm moduleSet)
    {
        try
        {
            await moduleSet.EnsureChildrenLoadedAsync();
            UpdateModulesPreview();
            SaveModulesCache();
        }
        catch (Exception ex)
        {
            Logs.Log("warn", $"[!] 已选模块集「{moduleSet.Name}」加载失败，可展开后重试: {ex.Message}");
        }
    }

    private async void OnLoadModuleSetChildren(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not ModuleVm vm) return;
        if (vm.ChildrenLoaded || vm.Children.Count > 0)
        {
            vm.SetChildrenExpanded(!(vm.ChildrenVisibility == Visibility.Visible));
            btn.Content = vm.ChildrenVisibility == Visibility.Visible ? "收起子模块" : "展开子模块";
            return;
        }
        btn.IsEnabled = false;
        btn.Content = "加载中…";
        try
        {
            await vm.EnsureChildrenLoadedAsync();
            vm.SetChildrenExpanded(true);
            btn.Content = "收起子模块";
            UpdateModulesPreview();
            Logs.Log("info", $"[*] 模块集「{vm.Name}」子模块已加载（{vm.Children.Count} 个）");
        }
        catch (Exception ex)
        {
            btn.Content = "展开子模块";
            Logs.Log("err", $"[-] 模块集「{vm.Name}」子模块加载失败: {ex.Message}");
            ModulesHint.Text = $"模块集「{vm.Name}」加载失败: {ErrorText.Describe(ex)}";
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private void UpdateModulesPreview()
    {
        ModulesPreview.Text = BuildModulesInput();
        SaveModulesCache();
    }

    // ---------- 运行跟踪 ----------

    private bool _refreshing;
    /// <summary>提交构建进行中：此时不要让页签切换再触发一次运行列表刷新（OnBuild 自己会刷）。</summary>
    private bool _building;

    private async void OnRefreshRuns(object sender, RoutedEventArgs e)
    {
        try
        {
            RefreshBtn.IsEnabled = false;
            RefreshBtn.Content = "刷新中…";
            await RefreshRunsAsync();
        }
        catch { }
        finally
        {
            RefreshBtn.IsEnabled = true;
            RefreshBtn.Content = "刷新";
        }
    }

    private async Task RefreshRunsAsync()
    {
        if (_client is null || _login.Length == 0)
        {
            Logs.Log("warn", "[!] 请先登录 GitHub");
            return;
        }
        if (_refreshing) return;
        _refreshing = true;
        RefreshBtn.IsEnabled = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var runs = await GitHubService.ListRunsAsync(_client, _login, ct: cts.Token);
            _runs.Clear();
            _runs.AddRange(runs);
            _lastRunsRefresh = DateTimeOffset.UtcNow;
            // 分类：运行页只放进行中的（queued/in_progress/waiting），已完成的去「构建产物」页
            var active = runs.Where(r => r.Status != "completed").ToList();
            var done = runs.Where(r => r.Status == "completed").ToList();
            RunsList.ItemsSource = null;
            RunsList.ItemsSource = active;
            ArtifactRunsList.ItemsSource = null;
            ArtifactRunsList.ItemsSource = done;
            if (RunsEmptyText is not null)
                RunsEmptyText.Visibility = active.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (ArtRunsEmptyText is not null)
                ArtRunsEmptyText.Visibility = done.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Logs.Log("info", $"[*] 共 {runs.Count} 个构建运行：进行中 {active.Count} · 已完成 {done.Count}（含 OnePlus）");
            try { EncryptedLogger.Log("INFO", "ABK-刷新运行", $"共 {runs.Count}：进行中 {active.Count} · 已完成 {done.Count}"); } catch { }
            if (active.Count > 0) RunsList.SelectedIndex = 0;
            else RunsList.SelectedItem = null;
        }
        catch (OperationCanceledException)
        {
            Logs.Log("err", "[-] 刷新运行超时（网络不通？请检查代理/网络后重试）");
            try { EncryptedLogger.Log("ERROR", "ABK-刷新运行", "超时（网络不通或代理问题）"); } catch { }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 刷新运行失败: {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "ABK-刷新运行", ex.ToString()); } catch { }
        }
        finally
        {
            _refreshing = false;
            RefreshBtn.IsEnabled = true;
        }
    }

    private void OnRunSelected(object sender, SelectionChangedEventArgs e)
    {
        Trace($"OnRunSelected 进入 ({(RunsList.SelectedItem as GhRun)?.Id})");
        try
        {
            CancelPoll();
            CancelDetail();
            _timer.Stop();
            _runSeq++;
            Trace($"OnRunSelected 已停轮询 (seq={_runSeq})");
            _currentRun = RunsList.SelectedItem as GhRun;
            _artifactRun = null; // 运行页选中 = 跟踪上下文，清掉产物页旧选中
            if (_currentRun is null) { Trace("OnRunSelected 无选中退出"); BuildProgressGrid.Visibility = Visibility.Collapsed; return; }
            // ★ PollText.Text 是纯 TextBlock，所有历史版本修改它都没问题
            PollText.Text = $"运行 #{_currentRun.Id} · {_currentRun.Status} · {_currentRun.Conclusion ?? ""}";
            BuildProgressGrid.Visibility = Visibility.Collapsed;
            if (_currentRun.Status is "queued" or "in_progress" or "waiting")
            {
                _timer.Start();
            }
            Trace("OnRunSelected 完成");
        }
        catch (Exception ex)
        {
            LogCrash("OnRunSelected", ex);
        }
    }

    /// <summary>产物页选中已完成构建：只设产物上下文，不打断运行页的跟踪轮询。</summary>
    private void OnArtifactRunSelected(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            _artifactRun = ArtifactRunsList.SelectedItem as GhRun;
            if (_artifactRun is not null)
                Trace($"OnArtifactRunSelected ({_artifactRun.Id})");
        }
        catch (Exception ex)
        {
            LogCrash("OnArtifactRunSelected", ex);
        }
    }

    private async void OnLoadRunDetail(object sender, RoutedEventArgs e)
    {
        if (_currentRun is null) { Logs.Log("warn", "[!] 请先选中一个运行"); return; }
        try
        {
            LoadDetailBtn.IsEnabled = false;
            LoadDetailBtn.Content = "加载中…";
            // 详情加载绑定独立 CTS：切换运行/卸载时被取消，避免旧请求
            // 在 UI 线程继续把大文本塞进 StepsText，触发布局引擎 COMException
            _detailCts?.Cancel();
            _detailCts = new CancellationTokenSource();
            var ct = _detailCts.Token;
            if (_currentRun.Status == "completed")
            {
                await LoadArtifactsAsync(ct);
            }
            await LoadStepsAsync(ct);
        }
        catch { }
        finally
        {
            LoadDetailBtn.IsEnabled = true;
            LoadDetailBtn.Content = "加载详情";
        }
    }

    private async Task LoadStepsAsync(CancellationToken ct = default)
    {
        if (_client is null || _currentRun is null) return;
        var seq = _runSeq;
        try
        {
            await Task.Yield();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            var jobs = await GitHubService.GetRunJobsAsync(_client, _login, _currentRun.Id, cts.Token);
            GhJob? liveJob = null;
            int totalStepsAll = 0, doneStepsAll = 0;
            foreach (var j in jobs)
            {
                totalStepsAll += j.Steps.Count;
                doneStepsAll += j.Steps.Count(s => s.Status == "completed");
                if (liveJob is null && j.Status == "in_progress") liveJob = j;
            }
            if (_runSeq == seq)
            {
                var pct = totalStepsAll > 0 ? (int)(doneStepsAll * 100L / totalStepsAll) : 0;
                BuildProgress.Value = pct;
                BuildProgressText.Text = $"{pct}%";
                BuildProgressLabel.Text = $"步骤 {doneStepsAll}/{totalStepsAll}";
                BuildProgressGrid.Visibility = Visibility.Visible;
            }
            _liveJobUrl = liveJob?.HtmlUrl ?? "";
            string liveLog = "";
            if (liveJob is not null)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    liveLog = await GitHubService.GetJobLogAsync(_client, _login, liveJob.Id, maxLines: 200, ct: cts.Token);
                }
                catch (Exception ex)
                {
                    liveLog = $"日志获取失败: {ex.Message}";
                }
            }
            ct.ThrowIfCancellationRequested();
            try
            {
                var logDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "RomExtractor", "logs");
                Directory.CreateDirectory(logDir);
                var fullText = string.Join("\n", jobs.Select(j =>
                    $"[{j.Name} · {j.Status}] {string.Join(", ", j.Steps.Select(s => $"{s.Name}={s.Status}"))}"))
                    + (liveLog.Length > 0 ? "\n\n" + liveLog : "");
                File.WriteAllText(Path.Combine(logDir, $"run_{_currentRun.Id}.log"), fullText, Encoding.UTF8);
            }
            catch { }
            if (_runSeq != seq || ct.IsCancellationRequested) return;
            BuildStepsUI(jobs, liveJob, liveLog);
            Trace($"LoadStepsAsync 已刷新步骤 UI (seq={seq})");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logs.Log("warn", $"[!] 加载步骤失败: {ex.Message}");
        }
    }

    private static string StepIcon(string status) => status switch
    {
        "completed" => "\u2713",
        "in_progress" => "\u25CF",
        "queued" or "waiting" or "pending" => "\u25CB",
        _ => "\u25CB"
    };

    private static SolidColorBrush StepColor(string status, string? conclusion) => status switch
    {
        "completed" => conclusion == "success"
            ? new SolidColorBrush(Microsoft.UI.Colors.ForestGreen)
            : conclusion == "failure"
                ? new SolidColorBrush(Microsoft.UI.Colors.OrangeRed)
                : new SolidColorBrush(Microsoft.UI.Colors.Gray),
        "in_progress" => new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue),
        _ => new SolidColorBrush(Microsoft.UI.Colors.Gray)
    };

    private void BuildStepsUI(List<GhJob> jobs, GhJob? liveJob, string liveLog)
    {
        StepsPanel.Children.Clear();
        foreach (var j in jobs)
        {
            // Job 标题栏
            var jobDone = j.Steps.Count(s => s.Status == "completed");
            var jobHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 6, 0, 4) };
            jobHeader.Children.Add(new TextBlock
            {
                Text = StepIcon(j.Status),
                Foreground = StepColor(j.Status, j.Conclusion),
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            jobHeader.Children.Add(new TextBlock
            {
                Text = j.Name,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });
            jobHeader.Children.Add(new TextBlock
            {
                Text = $"{jobDone}/{j.Steps.Count}",
                FontSize = 11,
                Foreground = (SolidColorBrush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            });
            StepsPanel.Children.Add(jobHeader);
            // 每个 Step 用 Expander 折叠
            foreach (var s in j.Steps)
            {
                var expander = new Expander
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(16, 1, 0, 1),
                    IsExpanded = s.Status == "in_progress"
                };
                // Expander Header
                var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Padding = new Thickness(0, 4, 0, 4) };
                header.Children.Add(new TextBlock
                {
                    Text = StepIcon(s.Status),
                    Foreground = StepColor(s.Status, s.Conclusion),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                });
                header.Children.Add(new TextBlock
                {
                    Text = s.Name,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                });
                if (s.Status == "in_progress")
                {
                    header.Children.Add(new ProgressRing { Width = 12, Height = 12, IsActive = true, Margin = new Thickness(4, 0, 0, 0) });
                }
                if (s.StartedAt is not null)
                {
                    var elapsed = s.CompletedAt is not null
                        ? (s.CompletedAt.Value - s.StartedAt.Value)
                        : (DateTime.UtcNow - s.StartedAt.Value);
                    var timeText = elapsed.TotalMinutes >= 1
                        ? $"{(int)elapsed.TotalMinutes}m{elapsed.Seconds}s"
                        : $"{(int)elapsed.TotalSeconds}s";
                    header.Children.Add(new TextBlock
                    {
                        Text = timeText,
                        FontSize = 11,
                        Foreground = (SolidColorBrush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(4, 0, 0, 0)
                    });
                }
                if (s.Conclusion is not null && s.Status == "completed")
                {
                    header.Children.Add(new TextBlock
                    {
                        Text = s.Conclusion,
                        FontSize = 11,
                        Foreground = StepColor(s.Status, s.Conclusion),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                expander.Header = header;
                // Expander Content: 日志
                if (s.Status == "in_progress" && liveJob?.Id == j.Id && liveLog.Length > 0)
                {
                    var sanitized = GitHubService.SanitizeLog(liveLog);
                    var lines = sanitized.Split('\n');
                    var start = Math.Max(0, lines.Length - 80);
                    var sb = new StringBuilder();
                    for (var i = start; i < lines.Length; i++)
                    {
                        var ln = lines[i];
                        if (ln.Length > 300) ln = ln.Substring(0, 300) + "...";
                        sb.AppendLine(ln);
                    }
                    expander.Content = new ScrollViewer
                    {
                        MaxHeight = 200,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Content = new TextBlock
                        {
                            Text = sb.ToString().TrimEnd(),
                            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono,Consolas"),
                            FontSize = 11,
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = (SolidColorBrush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                            Margin = new Thickness(16, 4, 0, 4)
                        }
                    };
                }
                else if (s.Status == "completed")
                {
                    expander.Content = new TextBlock
                    {
                        Text = $"完成于 {s.CompletedAt:yyyy-MM-dd HH:mm:ss}",
                        FontSize = 11,
                        Foreground = (SolidColorBrush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                        Margin = new Thickness(16, 4, 0, 4)
                    };
                }
                StepsPanel.Children.Add(expander);
            }
        }
        StepsScroll.Visibility = StepsPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task PollRunAsync(CancellationToken token = default)
    {
        if (_client is null || _currentRun is null) return;
        try
        {
            var run = await GitHubService.GetRunAsync(_client, _login, _currentRun.Id, token);
            if (run is null) return;
            _currentRun = run;
            PollText.Text = $"运行 #{run.Id} · {run.Status} · {DateTime.Now:HH:mm:ss} 轮询";
            await LoadStepsAsync(token);
            if (run.Status is "queued" or "in_progress" or "waiting")
            {
                return;
            }
            _timer.Stop();
            if (run.Conclusion == "success")
            {
                BuildProgress.Value = 100;
                BuildProgressText.Text = "✓";
                BuildProgressLabel.Text = $"步骤 全部完成";
                PollText.Text = $"运行 #{run.Id} 构建成功，已加载产物列表";
                Logs.Log("ok", $"[+] 构建成功: {run.DisplayTitle}");
                _artifactRun = run; // 刚完成的构建就是产物上下文
                await LoadArtifactsAsync(token);
            }
            else
            {
                BuildProgressGrid.Visibility = Visibility.Collapsed;
                PollText.Text = $"运行 #{run.Id} 结束: {run.Conclusion ?? run.Status}";
                Logs.Log("warn", $"[!] 构建结束: {run.Conclusion ?? run.Status}（详情见网页 {run.HtmlUrl}）");
            }
        }
        catch (OperationCanceledException)
        {
            // 切换运行/页面卸载导致的取消，静默忽略
        }
        catch (Exception ex)
        {
            Logs.Log("warn", $"[!] 轮询失败: {ex.Message}");
        }
    }

    private void OnOpenWebLog(object sender, RoutedEventArgs e)
    {
        var url = _liveJobUrl.Length > 0 ? _liveJobUrl
            : _currentRun?.HtmlUrl ?? "";
        if (url.Length == 0)
        {
            Logs.Log("warn", "[!] 暂无运行可查看日志");
            return;
        }
        OpenUrl(url);
    }

    /// <summary>产物页：打开选中构建的 GitHub 网页日志（失败排错入口）。</summary>
    private void OnOpenArtifactWebLog(object sender, RoutedEventArgs e)
    {
        var run = ArtifactRun;
        if (run is null)
        {
            Logs.Log("warn", "[!] 请先选中一个已完成的构建");
            return;
        }
        OpenUrl(run.HtmlUrl);
    }

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 打开网页失败: {ex.Message}");
        }
    }

    private void OnOpenLocalLog(object sender, RoutedEventArgs e)
    {
        if (_currentRun is null)
        {
            Logs.Log("warn", "[!] 请先选中一个运行");
            return;
        }
        var logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RomExtractor", "logs", $"run_{_currentRun.Id}.log");
        if (!File.Exists(logPath))
        {
            Logs.Log("warn", "[!] 本地日志不存在，请先「加载详情」或等待轮询生成");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(logPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 打开本地日志失败: {ex.Message}");
        }
    }

    // ---------- 产物缓存 ----------

    private static string ArtifactCachePath(long runId)
    {
        Directory.CreateDirectory(AbkArtifactsCacheDir);
        return Path.Combine(AbkArtifactsCacheDir, $"run_{runId}.json");
    }

    private static void SaveArtifactCache(long runId, List<GhArtifact> artifacts)
    {
        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(artifacts);
            File.WriteAllText(ArtifactCachePath(runId), json, Encoding.UTF8);
        }
        catch { }
    }

    private static List<GhArtifact>? LoadArtifactCache(long runId)
    {
        try
        {
            var path = ArtifactCachePath(runId);
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path, Encoding.UTF8);
            return System.Text.Json.JsonSerializer.Deserialize<List<GhArtifact>>(json);
        }
        catch { return null; }
    }

    // ---------- 产物 ----------

    private async void OnLoadArtifacts(object sender, RoutedEventArgs e)
    {
        // 手动点击「加载产物」：不绑定轮询 token，但绑定详情 CTS 以便切换/卸载时中止
        var ct = _detailCts?.Token ?? CancellationToken.None;
        await LoadArtifactsAsync(ct);
    }

    private async Task LoadArtifactsAsync(CancellationToken ct = default)
    {
        if (_loadingArtifacts)
        {
            Logs.Log("warn", "[!] 产物加载/下载进行中，请稍候再试");
            return;
        }
        _loadingArtifacts = true;
        try
        {
            if (_client is null)
            {
                Logs.Log("err", "[-] 未登录 GitHub，请先登录");
                return;
            }
            // 没有产物上下文 → 自动选最近成功的，找不到再提示
            if (ArtifactRun is null || !_runs.Contains(ArtifactRun))
            {
                var best = _runs.FirstOrDefault(r => r.Status == "completed" && r.Conclusion == "success")
                    ?? _runs.FirstOrDefault(r => r.Status == "completed");
                if (best is null)
                {
                    Logs.Log("warn", "[!] 请先在「④ 构建产物」里选择一个已完成的构建");
                    return;
                }
                _artifactRun = best;
                if (ArtifactRunsList is not null) ArtifactRunsList.SelectedItem = best;
            }
            var runId = (ArtifactRun ?? _currentRun!)!.Id;

            // 1. 先加载本地缓存，立即显示
            var cached = LoadArtifactCache(runId);
            if (cached is { Count: > 0 })
            {
                Logs.Log("info", $"[*] 从缓存加载 {cached.Count} 个产物…");
                _artifacts.Clear();
                var cachedDisplay = new List<string>(cached.Count);
                foreach (var a in cached)
                {
                    _artifacts.Add(a);
                    cachedDisplay.Add($"{a.Name}  ({a.SizeInBytes / 1e6:0.0} MB)  [{GitHubService.ArtifactTypeLabel(a.Name)}]{(a.Expired ? "  [已过期]" : "")}");
                }
                ArtifactsList.ItemsSource = cachedDisplay;
            }

            // 2. 后台刷新
            LoadArtBtn.IsEnabled = false;
            LoadArtBtn.Content = "刷新中…";
            Logs.Log("info", $"[*] 正在刷新运行 #{runId} 的产物…");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            var arts = new List<GhArtifact>();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                arts = await GitHubService.ListArtifactsAsync(_client, _login, runId, cts.Token);
                if (arts.Count > 0) break;
                if (attempt < 2)
                {
                    Logs.Log("info", $"[*] 产物尚未上架，5 秒后重试（{attempt + 1}/2）…");
                    await Task.Delay(5000, cts.Token);
                }
            }
            if (ct.IsCancellationRequested) return;
            var display = new List<string>(arts.Count);
            _artifacts.Clear();
            foreach (var a in arts)
            {
                _artifacts.Add(a);
                display.Add($"{a.Name}  ({a.SizeInBytes / 1e6:0.0} MB)  [{GitHubService.ArtifactTypeLabel(a.Name)}]{(a.Expired ? "  [已过期]" : "")}");
            }
            ArtifactsList.ItemsSource = display;
            // 保存到缓存
            if (arts.Count > 0) SaveArtifactCache(runId, arts);
            if (arts.Count == 0 && cached is { Count: > 0 })
            {
                Logs.Log("info", $"[*] 刷新完成，仍为 {cached.Count} 个产物（来自缓存）");
            }
            else if (arts.Count == 0)
            {
                Logs.Log("warn", "[!] 该运行暂无产物（构建未完成或产物已过期）；运行成功后才有产物可下载");
            }
            else
            {
                Logs.Log("info", $"[*] 共 {arts.Count} 个产物，选中后点「下载选中产物」");
            }
        }
        catch (OperationCanceledException)
        {
            Logs.Log("err", "[-] 加载产物超时（网络不通？）");
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 加载产物失败: {ex.Message}");
        }
        finally
        {
            LoadArtBtn.IsEnabled = true;
            LoadArtBtn.Content = "加载产物";
            _loadingArtifacts = false;
        }
    }

    private void OnArtifactSelected(object sender, SelectionChangedEventArgs e)
    {
        var art = SelectedArtifact();
        DownloadArtBtn.IsEnabled = art is not null && !art.Expired;
    }

    private bool _loadingArtifacts;
    private GhArtifact? SelectedArtifact()
    {
        var i = ArtifactsList.SelectedIndex;
        return i >= 0 && i < _artifacts.Count ? _artifacts[i] : null;
    }

    private string ArtifactDir()
    {
        var dir = TaoCatPaths.AbkDir(ArtifactRun?.Id ?? _currentRun?.Id ?? 0);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private async void OnDownloadArtifact(object sender, RoutedEventArgs e)
    {
        var art = SelectedArtifact();
        if (art is not null)
        {
            await DownloadArtifactAsync(art);
        }
    }

    private async Task<bool> DownloadArtifactAsync(GhArtifact art)
    {
        if (_client is null || art.Expired)
        {
            if (art.Expired) Logs.Log("err", "[-] 该产物已过期（GitHub 产物默认保留 90 天），无法下载");
            return false;
        }
        try
        {
            DownloadArtBtn.IsEnabled = false;
            var dir = ArtifactDir();
            _artifactsDir = dir;
            var zipName = art.Name + ".zip";
            var zip = Path.Combine(dir, zipName);

            Logs.Log("info", $"[*] 解析产物 {art.Name} 下载地址…");
            try { EncryptedLogger.Log("INFO", "ABK-产物下载", $"artifact={art.Name}, expired={art.Expired}"); } catch { }
            var resolvedUrl = await GitHubService.ResolveArtifactRedirectUrlAsync(_client, art.ArchiveDownloadUrl, CancellationToken.None);
            Logs.Log("info", $"[*] 加入 ABDownload 队列 → {zip}");

            var task = DownloadManager.Add(resolvedUrl, _queue, workers: 8, outDir: dir, fileName: zipName);
            if (task is null)
            {
                Logs.Log("warn", "[!] 该产物已在下载队列中");
                try { EncryptedLogger.Log("WARN", "ABK-产物下载", "已在下载队列中"); } catch { }
                DownloadArtBtn.IsEnabled = true;
                return false;
            }

            Logs.Log("ok", $"[+] 已加入下载队列，可在「下载管理」页查看进度");
            Logs.Log("info", $"[*] 下载完成后自动解压到 {dir}");
            try { EncryptedLogger.Log("INFO", "ABK-产物下载结果", $"queued=true, dest={zip}"); } catch { }

            // 后台监听下载完成，自动解压
            _ = WatchAndExtractAsync(task, art, dir, zip);
            return true;
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 产物下载失败: {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "ABK-产物下载", ex.ToString()); } catch { }
        }
        finally
        {
            DownloadArtBtn.IsEnabled = true;
        }
        return false;
    }

    private async Task WatchAndExtractAsync(DownloadTask task, GhArtifact art, string dir, string zip)
    {
        // 等待下载完成（最多等 2 小时）
        var sw = Stopwatch.StartNew();
        while (task.State != TaskState.Finished && task.State != TaskState.Failed
               && sw.Elapsed < TimeSpan.FromHours(2))
        {
            await Task.Delay(1000);
        }
        if (task.State == TaskState.Failed)
        {
            Logs.Log("err", $"[-] 产物 {art.Name} 下载失败");
            try { EncryptedLogger.Log("ERROR", "ABK-产物解压", $"下载失败 artifact={art.Name}"); } catch { }
            return;
        }
        if (task.State != TaskState.Finished)
        {
            Logs.Log("warn", $"[!] 产物 {art.Name} 下载超时");
            try { EncryptedLogger.Log("WARN", "ABK-产物解压", $"下载超时 artifact={art.Name}"); } catch { }
            return;
        }

        Logs.Log("ok", $"[+] 下载完成，解压中…");
        try
        {
            string? signingKey = null;
            var ghClient = _client;
            if (ghClient is null)
                Logs.Log("warn", "[!] GitHub 客户端已失效（可能已退出登录），无法验证 bundle 签名");
            else
                try { signingKey = await GitHubService.GetForkSigningPublicKeyAsync(ghClient, _login, CancellationToken.None); } catch { }
            if (signingKey is null)
                Logs.Log("warn", "[!] 未获取到 fork 签名公钥；bundle 将被拒绝解包");

            var extractDir = Path.Combine(dir, art.Name);
            var extracted = await Task.Run(() =>
            {
                if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
                Directory.CreateDirectory(extractDir);
                ZipFile.ExtractToDirectory(zip, extractDir);
                var allBundlesVerified = UnpackBundles(extractDir, signingKey);
                var files = Directory.GetFiles(extractDir, "*", SearchOption.AllDirectories)
                    .Where(f => !IsBundleMetadata(Path.GetFileName(f)))
                    .Select(f => (Rel: Path.GetRelativePath(extractDir, f), Size: new FileInfo(f).Length))
                    .OrderBy(x => x.Size)
                    .ToList();
                return (AllBundlesVerified: allBundlesVerified, Files: files);
            });
            RefreshFilesList(extractDir, extracted.Files);
            OpenDirBtn.IsEnabled = true;
            Logs.Log("ok", $"[+] 解压完成，共 {extracted.Files.Count} 个文件");
            try { EncryptedLogger.Log("INFO", "ABK-产物解压结果", $"ok={extracted.AllBundlesVerified}, files={extracted.Files.Count}, dir={extractDir}"); } catch { }
            if (!extracted.AllBundlesVerified)
            {
                Logs.Log("err", "[!] 存在未通过签名验证的 bundle；未解出其中的镜像，已跳过自动修补");
                return;
            }
            await OfferPatchAsync(extractDir, extracted.Files);
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 解压失败: {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "ABK-产物解压", ex.ToString()); } catch { }
        }
    }

    /// <summary>ABK 产物解包：bundle.zip 必须先通过签名验证（SHA256withRSA，对齐 ABK App），
    /// 再把真实 payload（boot.img / AK3 zip）平铺出来，校验 SHA256。
    /// 任一 bundle 无法验证时返回 false，且不会放行其 payload 或自动修补。</summary>
    private bool UnpackBundles(string extractDir, string? signingKey)
    {
        var bundles = Directory.GetFiles(extractDir, "*.bundle.zip", SearchOption.AllDirectories);
        if (bundles.Length == 0)
        {
            Logs.Log("info", "[*] 未发现 .bundle.zip（旧版产物或普通文件），按原样列出");
            return true;
        }
        var allVerified = true;
        foreach (var b in bundles)
        {
            var bundleName = Path.GetFileNameWithoutExtension(b);
            var bundleDir = Path.Combine(extractDir, bundleName);
            var bundleVerified = false;
            if (string.IsNullOrEmpty(signingKey))
            {
                Logs.Log("err", $"[!] {Path.GetFileName(b)} 缺少签名公钥，拒绝解包");
                allVerified = false;
                continue;
            }

            var (sigOk, sigMsg) = GitHubService.VerifyBundleSignature(b, signingKey);
            Logs.Log(sigOk ? "ok" : "err",
                sigOk
                    ? $"[+] {Path.GetFileName(b)} 签名验证通过（SHA256withRSA）"
                    : $"[!] {Path.GetFileName(b)} 签名验证失败：{sigMsg}");
            if (!sigOk)
            {
                allVerified = false;
                continue;
            }

            try
            {
                if (Directory.Exists(bundleDir)) Directory.Delete(bundleDir, true);
                Directory.CreateDirectory(bundleDir);
                ZipFile.ExtractToDirectory(b, bundleDir);
                var manifest = ParseBundleManifest(bundleDir);
                if (manifest is null ||
                    string.IsNullOrWhiteSpace(manifest.PayloadName) ||
                    string.IsNullOrWhiteSpace(manifest.PayloadSha256))
                {
                    Logs.Log("err", $"[!] {Path.GetFileName(b)} 清单缺失或不完整，拒绝使用");
                    allVerified = false;
                    continue;
                }

                var payloadName = Path.GetFileName(manifest.PayloadName);
                var payload = Directory.GetFiles(bundleDir, "*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), payloadName, StringComparison.OrdinalIgnoreCase));
                if (payload is null)
                {
                    Logs.Log("err", $"[!] {Path.GetFileName(b)} 缺少清单指定的载荷 {payloadName}，拒绝使用");
                    allVerified = false;
                    continue;
                }
                if (!VerifySha256(payload, manifest.PayloadSha256))
                {
                    Logs.Log("err", $"[!] {payloadName} SHA256 与已签名清单不一致，拒绝使用（{bundleName}）");
                    allVerified = false;
                    continue;
                }

                var dest = Path.Combine(extractDir, payloadName);
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(payload, dest);
                bundleVerified = true;
                Logs.Log("ok", $"[+] {payloadName} 已解出，SHA256 校验通过（{bundleName}）");
            }
            catch (Exception ex)
            {
                allVerified = false;
                bundleVerified = false;
                Logs.Log("warn", $"[!] Bundle 解包失败 {bundleName}: {ex.Message}");
            }
            finally
            {
                if (!bundleVerified && Directory.Exists(bundleDir))
                    try { Directory.Delete(bundleDir, true); } catch { }
            }
            // 无论验证结果如何都移除 bundle，避免失败载荷被用户从目录中误拿去修补。
            try { File.Delete(b); } catch (Exception ex) { Logs.Log("warn", $"[!] 临时 bundle 删除失败: {Path.GetFileName(b)} ({ex.Message})"); }
        }
        return allVerified;
    }

    private static GhBundleManifest? ParseBundleManifest(string bundleDir)
    {
        try
        {
            var path = Path.Combine(bundleDir, "ABK_BUNDLE_MANIFEST.json");
            return File.Exists(path)
                ? System.Text.Json.JsonSerializer.Deserialize<GhBundleManifest>(File.ReadAllText(path))
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool VerifySha256(string file, string expected)
    {
        try
        {
            using var fs = File.OpenRead(file);
            var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
            return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void RefreshFilesList(string dir, List<(string Rel, long Size)> files)
    {
        Trace($"RefreshFilesList 开始, 文件 {files.Count}");
        // 产物解包后文件可能成千上万，逐个 Add 会在 UI 线程实例化模板导致卡死。
        // 用 ItemsSource 批量赋值（ListView 虚拟化）＋ 限制显示数量双保险。
        const int MaxShown = 600;
        var shown = files.Count > MaxShown ? files.Take(MaxShown).ToList() : files;
        var items = new List<string>(shown.Count);
        foreach (var (rel, size) in shown)
        {
            items.Add($"{rel}  ({size / 1e6:0.0} MB)  [{GitHubService.ArtifactTypeLabel(Path.GetFileName(rel))}]");
        }
        FilesList.ItemsSource = items;
        FilesList.Tag = dir;
        Trace($"RefreshFilesList 完成, 显示 {shown.Count}");
        if (files.Count > shown.Count)
        {
            Logs.Log("warn", $"[!] 文件较多（共 {files.Count} 个），仅显示前 {MaxShown} 个；其余请在产物目录中查看");
        }
    }

    private static bool IsBundleMetadata(string name) =>
        name == "LICENSE" ||
        name == "THIRD_PARTY_NOTICES.md" ||
        name.StartsWith("ABK_BUNDLE_MANIFEST", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".sig", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".bundle.zip", StringComparison.OrdinalIgnoreCase);

    private static bool _patchOfferShown;

    /// <summary>产物下载拆包后：自动选中候选并询问是否立即去修补（不用用户自己翻文件）。
    /// 优先级：AK3 zip（AnyKernel3 替换包）＞ boot 镜像；目标 boot 镜像由用户在修补页自行选择。
    /// 每会话只询问一次。</summary>
    private async Task OfferPatchAsync(string dir, List<(string Rel, long Size)> files)
    {
        if (_patchOfferShown || files.Count == 0) return;
        var boot = files
            .Select(f => f.Rel)
            .FirstOrDefault(f =>
                f.EndsWith(".img", StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(f).Contains("boot", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(f).Contains("vendor_boot", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(f).Contains("vendor_kernel_boot", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(f).Contains("vbmeta", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(f).Contains("recovery", StringComparison.OrdinalIgnoreCase));
        var ak3 = files
            .Select(f => f.Rel)
            .FirstOrDefault(f =>
                f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                (Path.GetFileName(f).Contains("anykernel", StringComparison.OrdinalIgnoreCase) ||
                 Path.GetFileName(f).Contains("ak3", StringComparison.OrdinalIgnoreCase)));
        if (ak3 is null && boot is null) return;
        _patchOfferShown = true;

        var (target, title, message) = ak3 is not null
            ? (ak3, "AK3 内核包已就绪",
               $"已自动选中 AK3 包「{Path.GetFileName(ak3)}」。\n\n确认后前往「Root 专区」页（AK3 模式），目标 boot 镜像由你在修补页自行选择后即可替换。")
            : (boot!, "内核产物已就绪",
               $"已自动选中「{Path.GetFileName(boot)}」。\n\n是否立即前往「Root 专区」页？\n在修补页选择方案（Magisk / KernelSU / SukiSU / APatch）即可一键修补。");

        var display = $"{target}  ({new FileInfo(Path.Combine(dir, target)).Length / 1e6:0.0} MB)  [{GitHubService.ArtifactTypeLabel(Path.GetFileName(target))}]";
        FilesList.SelectedItem = display;
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = "立即修补",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        App.PendingPatchFile = Path.Combine(dir, target);
        (App.MainWindowInstance as MainWindow)?.GoToPatch();
    }

    private void OnOpenDir(object sender, RoutedEventArgs e)
    {
        var dir = FilesList.Tag as string ?? _artifactsDir;
        if (dir is null || !Directory.Exists(dir)) return;
        try
        {
            Process.Start("explorer.exe", dir);
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 打开目录失败: {ex.Message}");
        }
    }

    private void OnFilesSelected(object sender, SelectionChangedEventArgs e)
    {
        FlashBootBtn.IsEnabled = false;
        SendPatchBtn.IsEnabled = false;
        if (FilesList.SelectedItem is string s)
        {
            var file = s.Split("  (")[0].Trim();
            var isImg = file.EndsWith(".img", StringComparison.OrdinalIgnoreCase);
            var isZip = file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            FlashBootBtn.IsEnabled = isImg && file.Contains("boot", StringComparison.OrdinalIgnoreCase);
            SendPatchBtn.IsEnabled = isImg || isZip;
        }
    }

    private void OnSendToPatch(object sender, RoutedEventArgs e)
    {
        if (FilesList.SelectedItem is not string s) return;
        var dir = FilesList.Tag as string;
        if (dir is null) return;
        var file = Path.Combine(dir, s.Split("  (")[0].Trim());
        if (!File.Exists(file)) return;
        App.PendingPatchFile = file;
        (App.MainWindowInstance as MainWindow)?.GoToPatch();
    }

    private async void OnFlashBoot(object sender, RoutedEventArgs e)
    {
        try
        {
            if (FilesList.SelectedItem is not string s) return;
            var dir = FilesList.Tag as string;
            if (dir is null) return;
            var file = Path.Combine(dir, s.Split("  (")[0].Trim());
            var fb = AndroidTools.ToolPath("fastboot.exe");
            if (fb is null)
            {
                Logs.Log("err", "[-] 未找到内置 fastboot.exe");
                return;
            }
            var detect = AndroidTools.DetectPartition(file);
            var hint = detect is null
                ? "未能自动识别分区类型，请按设备情况选择"
                : $"自动识别: {detect.Value.Reason}";
            var dlg = new ContentDialog
            {
                Title = "确认刷入内核",
                Content = $"将执行: fastboot flash <分区>\n{file}\n\n{hint}\n\n• boot —— 含内核的 boot 镜像\n• init_boot —— 无内核、仅含通用 ramdisk 的 init_boot 镜像\n\n请按原始镜像所属分区选择，不能仅凭 Android 版本判断。请确认手机处于 fastboot 模式，且该镜像与设备匹配。",
                PrimaryButtonText = "刷入 boot",
                SecondaryButtonText = "刷入 init_boot",
                CloseButtonText = "取消",
                DefaultButton = detect switch
                {
                    ("init_boot", _) => ContentDialogButton.Secondary,
                    ("boot", _) => ContentDialogButton.Primary,
                    _ => ContentDialogButton.Close
                },
                XamlRoot = XamlRoot
            };
            var result = await dlg.ShowAsync();
            var partition = result switch
            {
                ContentDialogResult.Primary => "boot",
                ContentDialogResult.Secondary => "init_boot",
                _ => null
            };
            if (partition is null) return;
            Logs.Log("warn", $"[!] 执行: fastboot flash {partition} \"{file}\"");
            try { EncryptedLogger.Log("WARN", "ABK-刷入内核", $"partition={partition}, file={file}"); } catch { }
            var lines = await AndroidTools.RunToolLines(fb, $"flash {partition} \"{file}\"", timeout: TimeSpan.FromMinutes(5));
            foreach (var l in lines) Logs.Log("info", l);
            var flashOk = lines.Any(l => l.Contains("OKAY", StringComparison.OrdinalIgnoreCase));
            Logs.Log(flashOk ? "ok" : "err", flashOk
                ? $"[+] fastboot flash {partition} 执行完成"
                : $"[-] fastboot flash {partition} 执行失败");
            try { EncryptedLogger.Log(flashOk ? "INFO" : "ERROR", "ABK-刷入内核结果", $"partition={partition}, ok={flashOk}"); } catch { }
        }
        catch (Exception ex)
        {
            try { EncryptedLogger.Log("ERROR", "ABK-刷入内核", ex.ToString()); } catch { }
        }
    }
}

/// <summary>ABK 模块目录列表项；模块和模块集选择最终转换为上游 nyasu_modules 仓库列表。</summary>
public sealed class ModuleVm : System.ComponentModel.INotifyPropertyChanged
{
    private readonly Action _onChanged;
    private readonly Action<string>? _log;
    private readonly bool _isModuleSet;
    private bool _checked;
    private bool _childrenExpanded;
    private bool _childrenLoaded;
    private Task? _childrenLoadTask;

    public string Name { get; }
    public string Version { get; }
    public string Description { get; }
    public string RepoUrl { get; }
    public bool IsModuleSet => _isModuleSet;
    public string KindTag => _isModuleSet ? "[模块集]" : "";
    public List<string> AbkTargets { get; }
    public List<string> AbkKernels { get; }
    public List<string> AbkRoots { get; }
    public System.Collections.ObjectModel.ObservableCollection<ModuleStageVm> StageOptions { get; } = new();
    public System.Collections.ObjectModel.ObservableCollection<ModuleSetChildVm> Children { get; } = new();
    public bool ChildrenLoaded => _childrenLoaded;

    public Visibility ModuleCheckVisibility => Visibility.Visible;
    public Visibility StagePanelVisibility => Visibility.Collapsed;
    public Visibility SetButtonVisibility => _isModuleSet ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ChildrenVisibility => _isModuleSet && _childrenExpanded ? Visibility.Visible : Visibility.Collapsed;

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            Raise(nameof(Checked));
            // 模块集勾选时，自动展开并全选子模块
            if (_isModuleSet && value && Children.Count == 0)
            {
                _ = LoadChildrenAndSelectAllAsync();
            }
            else if (_isModuleSet)
            {
                // 勾选/取消模块集时同步子模块选择。
                foreach (var child in Children) child.Checked = value;
            }
            _onChanged();
        }
    }

    /// <summary>从缓存/刷新恢复勾选状态：直接落字段，不走 setter，避免覆盖已恢复的子模块选择。</summary>
    public void RestoreCheckedSilently(bool value)
    {
        if (_checked == value) return;
        _checked = value;
        Raise(nameof(Checked));
        _onChanged();
    }

    private async Task LoadChildrenAndSelectAllAsync()
    {
        try
        {
            await EnsureChildrenLoadedAsync();
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[!] 模块集「{Name}」子模块加载失败，可展开后重试: {ex.Message}");
        }
    }

    public async Task EnsureChildrenLoadedAsync()
    {
        if (!_isModuleSet || _childrenLoaded) return;
        // 子模块可能来自本地缓存或目录刷新时迁移的旧 ViewModel。
        if (Children.Count > 0)
        {
            _childrenLoaded = true;
            Raise(nameof(ChildrenLoaded));
            return;
        }

        if (_childrenLoadTask is null)
            _childrenLoadTask = LoadChildrenCoreAsync();

        var task = _childrenLoadTask;
        try
        {
            await task;
        }
        catch
        {
            if (ReferenceEquals(_childrenLoadTask, task))
                _childrenLoadTask = null;
            throw;
        }
    }

    private async Task LoadChildrenCoreAsync()
    {
        var conf = await GitHubService.FetchModuleConfAsync(RepoUrl, System.Threading.CancellationToken.None);
        foreach (var child in conf.Children)
            Children.Add(new ModuleSetChildVm(child, _onChanged, _checked));
        _childrenLoaded = true;
        Raise(nameof(ChildrenLoaded));
        if (_checked) SetChildrenExpanded(true);
        _onChanged();
    }

    public ModuleVm(GhModuleItem item, Action onChanged, Action<string>? log = null)
    {
        _onChanged = onChanged;
        _log = log;
        _isModuleSet = item.Kind == "module_set";
        Name = item.Name;
        Version = item.Version;
        Description = item.Description;
        RepoUrl = item.RepoUrl;
        AbkTargets = item.AbkTargets?.ToList() ?? new List<string>();
        AbkKernels = item.AbkKernels?.ToList() ?? new List<string>();
        AbkRoots = item.AbkRoots?.ToList() ?? new List<string>();
        if (_isModuleSet) return;
        var supported = item.SupportedStages.Count > 0
            ? item.SupportedStages.Select(s => s.Trim().ToLowerInvariant()).Where(s => s.Length > 0).Distinct().ToList()
            : new List<string> { "after_patch", "before_build" };
        if (supported.Count == 0) supported.Add("after_patch");
        var recommended = item.RecommendedStages
            .Select(s => s.Trim().ToLowerInvariant())
            .Where(supported.Contains).Distinct().ToList();
        if (recommended.Count == 0)
        {
            var def = item.DefaultStage.Trim().ToLowerInvariant();
            recommended = supported.Contains(def) ? new List<string> { def } : new List<string> { supported[0] };
        }
        foreach (var stage in supported)
        {
            StageOptions.Add(new ModuleStageVm(stage, recommended.Contains(stage), onChanged));
        }
    }

    public void SetChildrenExpanded(bool expanded)
    {
        _childrenExpanded = expanded;
        Raise(nameof(ChildrenVisibility));
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name)
    {
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
    }
}

/// <summary>模块集子模块（module.conf 的 ABK_MODULE_SET_ITEMS），部分选择通过仓库 URL 的 #children 选择器提交。</summary>
public sealed class ModuleSetChildVm
{
    private readonly Action _onChanged;
    private bool _checked;

    public string Id { get; }
    public string Name { get; }
    public string RepoUrl { get; }
    public string Description { get; }
    public System.Collections.ObjectModel.ObservableCollection<ModuleStageVm> StageOptions { get; } = new();

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Checked)));
            _onChanged();
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public ModuleSetChildVm(GhModuleSetChild child, Action onChanged, bool isChecked = false)
    {
        _onChanged = onChanged;
        Id = child.Id;
        Name = child.Name;
        RepoUrl = child.RepoUrl;
        Description = child.Description;
        _checked = isChecked;
        var supported = child.SupportedStages.Count > 0
            ? new List<string>(child.SupportedStages)
            : new List<string> { "after_patch" };
        if (supported.Count == 0) supported.Add("after_patch");
        var recommended = child.RecommendedStages.Where(supported.Contains).Distinct().ToList();
        if (recommended.Count == 0)
        {
            recommended = new List<string>
            {
                supported.Contains(child.DefaultStage) ? child.DefaultStage : supported[0]
            };
        }
        foreach (var stage in supported)
        {
            StageOptions.Add(new ModuleStageVm(stage, recommended.Contains(stage), onChanged));
        }
    }
}

/// <summary>单个构建阶段选项（after_patch / before_build），复选框绑定。与 ABK App 的 stage 多选一致。</summary>
public sealed class ModuleStageVm : System.ComponentModel.INotifyPropertyChanged
{
    private readonly Action _onChanged;

    public string Hint { get; }

    private bool _checked;

    public ModuleStageVm(string hint, bool recommended, Action onChanged)
    {
        Hint = hint;
        _checked = recommended;
        _onChanged = onChanged;
    }

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Checked)));
            _onChanged();
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}
