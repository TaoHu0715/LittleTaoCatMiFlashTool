using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RomExtractor.Services;

public sealed class GhUser
{
    [JsonPropertyName("login")] public string Login { get; set; } = "";
}

public sealed class GhRun
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("conclusion")] public string? Conclusion { get; set; }
    [JsonPropertyName("created_at")] public DateTime CreatedAt { get; set; }
    [JsonPropertyName("html_url")] public string HtmlUrl { get; set; } = "";
    [JsonPropertyName("display_title")] public string DisplayTitle { get; set; } = "";
    [JsonPropertyName("workflow_id")] public long WorkflowId { get; set; }
    [JsonPropertyName("workflow_name")] public string WorkflowName { get; set; } = "";
}

public sealed class GhStep
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("conclusion")] public string? Conclusion { get; set; }
    [JsonPropertyName("number")] public int Number { get; set; }
    [JsonPropertyName("started_at")] public DateTime? StartedAt { get; set; }
    [JsonPropertyName("completed_at")] public DateTime? CompletedAt { get; set; }
}

public sealed class GhJob
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("conclusion")] public string? Conclusion { get; set; }
    [JsonPropertyName("html_url")] public string HtmlUrl { get; set; } = "";
    [JsonPropertyName("steps")] public List<GhStep> Steps { get; set; } = new();
}

public sealed class GhArtifact
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("size_in_bytes")] public long SizeInBytes { get; set; }
    [JsonPropertyName("archive_download_url")] public string ArchiveDownloadUrl { get; set; } = "";
    [JsonPropertyName("expired")] public bool Expired { get; set; }
}

/// <summary>ABK 签名 Bundle 清单（bundle.zip 内 ABK_BUNDLE_MANIFEST.json）。</summary>
public sealed class GhBundleManifest
{
    [JsonPropertyName("schema")] public int Schema { get; set; }
    [JsonPropertyName("bundle_name")] public string BundleName { get; set; } = "";
    [JsonPropertyName("artifact_type")] public string ArtifactType { get; set; } = "";
    [JsonPropertyName("run_id")] public long RunId { get; set; }
    [JsonPropertyName("payload_name")] public string PayloadName { get; set; } = "";
    [JsonPropertyName("payload_sha256")] public string PayloadSha256 { get; set; } = "";
    [JsonPropertyName("payload_size_bytes")] public long PayloadSizeBytes { get; set; }
}

/// <summary>ABK 模块仓库目录项（abk-modules.json 的 modules 数组元素）。</summary>
public sealed class GhModuleItem
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "module";
    [JsonPropertyName("moduleSetId")] public string ModuleSetId { get; set; } = "";
    [JsonPropertyName("repoUrl")] public string RepoUrl { get; set; } = "";
    [JsonPropertyName("defaultStage")] public string DefaultStage { get; set; } = "after_patch";
    [JsonPropertyName("supportedStages")] public List<string> SupportedStages { get; set; } = new();
    [JsonPropertyName("recommendedStages")] public List<string> RecommendedStages { get; set; } = new();
    [JsonPropertyName("author")] public string Author { get; set; } = "";
    [JsonPropertyName("homepage")] public string Homepage { get; set; } = "";
    [JsonPropertyName("abkTargets")] public List<string> AbkTargets { get; set; } = new();
    [JsonPropertyName("abkKernels")] public List<string> AbkKernels { get; set; } = new();
    [JsonPropertyName("abkRoots")] public List<string> AbkRoots { get; set; } = new();
}

/// <summary>ABK 模块仓库目录（abk-modules.json 根对象）。</summary>
public sealed class GhModuleCatalog
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("modules")] public List<GhModuleItem> Modules { get; set; } = new();
}

/// <summary>ABK 模块集子模块（module.conf 的 ABK_MODULE_SET_ITEMS 行，字段 | 分隔）。</summary>
public sealed class GhModuleSetChild
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string RepoUrl { get; set; } = "";
    public List<string> SupportedStages { get; set; } = new();
    public string DefaultStage { get; set; } = "after_patch";
    public List<string> RecommendedStages { get; set; } = new();
    public string GroupRole { get; set; } = "";
}

/// <summary>ABK 外部模块元数据（仓库根 module.conf 解析结果，与 ABK App 的 ExternalModuleMetadata 一致）。</summary>
public sealed class GhModuleConf
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Description { get; set; } = "";
    public string Kind { get; set; } = "module";
    public string ModuleSetId { get; set; } = "";
    public List<string> SupportedStages { get; set; } = new();
    public string DefaultStage { get; set; } = "after_patch";
    public List<string> RecommendedStages { get; set; } = new();
    public List<GhModuleSetChild> Children { get; set; } = new();
}

public static class GitHubService
{
    // ==================== 网络路由 ====================
    // 界面上的「代理 / 忽略证书」必须是真的，所以这里统一三条事实并保证一致：
    //   1. 代理路线 = 自定义代理（用户显式填写）优先，未填则用系统代理
    //   2. 直连路线 = 永不走代理（自定义代理挂了也能自救）
    //   3. 自定义代理 / 忽略证书 对所有 GitHub 请求生效（API、设备码、模块目录、产物下载）
    // 走通的路线会被记住（_preferredRoute），下次先走它，避免每个请求都先撞一次坏代理。
    private static HttpClient _http = null!;          // 直连路线（静态构造函数里创建）
    private static HttpClient _httpWithProxy = null!; // 代理路线
    private static HttpClient _oauth = null!;         // OAuth 令牌交换（强制证书校验，静态构造函数里创建）
    private static HttpClient _artifactProbe = null!; // 产物 302 探测（禁重定向，静态构造函数里创建）
    private static HttpClient _artifactDownload = null!; // 产物下载（允许重定向，静态构造函数里创建）
    private static HttpClient _artifactDownloadAlt = null!; // 产物下载备用线路（主线路挂了再走它）
    private static string _customProxy = "";
    private static Uri? _customProxyUri;
    private static string _customProxyUser = "";
    private static string _customProxyPass = "";
    private static bool _ignoreCert;
    private static int _preferredRoute;       // 0=代理路线 1=直连
    private static readonly List<(HttpClient Client, DateTime RetiredAtUtc)> _retired = new();
    private static readonly object _netLock = new();

    static GitHubService()
    {
        // 类首次被触碰时恢复上次保存的网络配置（早于任何请求）
        try
        {
            _customProxy = AppSettings.GetString("AbkProxy") ?? "";
            _ignoreCert = AppSettings.GetInt("AbkIgnoreCert", 0) == 1;
            _customProxyUri = TryParseProxy(_customProxy, out _customProxyUser, out _customProxyPass);
        }
        catch { }
        lock (_netLock) RebuildClients();
    }

    /// <summary>解析代理地址：支持 host:port / http://host:port / http://user:pass@host:port。
    /// 返回 null = 没填或填错（地址无效时由 ConfigureNetwork 另行报错）。</summary>
    private static Uri? TryParseProxy(string? raw, out string user, out string pass)
    {
        user = "";
        pass = "";
        var s = (raw ?? "").Trim().TrimEnd('/');
        if (s.Length == 0) return null;
        if (!s.Contains("://", StringComparison.Ordinal)) s = "http://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        if (string.IsNullOrEmpty(uri.Host)) return null;
        // Uri 会把「http://这不是地址」也认成合法 URI（Unicode 域名），这里拦掉明显填错的
        if (uri.Host.Any(c => c > 127)) return null;
        if (uri.IdnHost.Contains(' ', StringComparison.Ordinal)) return null;
        if (uri.UserInfo.Length > 0)
        {
            var idx = uri.UserInfo.IndexOf(':');
            if (idx >= 0)
            {
                user = Uri.UnescapeDataString(uri.UserInfo[..idx]);
                pass = Uri.UnescapeDataString(uri.UserInfo[(idx + 1)..]);
            }
            else
            {
                user = Uri.UnescapeDataString(uri.UserInfo);
            }
        }
        var b = new UriBuilder(uri) { UserName = "", Password = "" };
        return b.Uri;
    }

    private static HttpClientHandler NewHandler(bool useProxy)
    {
        var h = new HttpClientHandler { UseProxy = useProxy };
        if (useProxy && _customProxyUri is not null)
            h.Proxy = BuildProxy();
        if (_ignoreCert)
            h.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        return h;
    }

    private static WebProxy BuildProxy()
    {
        var p = new WebProxy(_customProxyUri);
        if (_customProxyUser.Length > 0)
            p.Credentials = new NetworkCredential(_customProxyUser, _customProxyPass);
        return p;
    }

    /// <summary>产物下载/取重定向用的 handler：保持原来的「直连」策略，
    /// 只有用户显式填了自定义代理才走代理（系统代理不参与，避免下载被坏代理拖死）。</summary>
    private static HttpClientHandler NewDownloadHandler(bool allowRedirect)
    {
        var h = new HttpClientHandler
        {
            AllowAutoRedirect = allowRedirect,
            UseProxy = _customProxyUri is not null
        };
        if (_customProxyUri is not null) h.Proxy = BuildProxy();
        if (_ignoreCert)
            h.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        return h;
    }

    /// <summary>下载备用线路：填了自定义代理时备用=直连；没填时备用=系统代理
    /// （系统代理开着就是一条真的退路，没开则与直连等价，无副作用）。</summary>
    private static HttpClientHandler NewAltDownloadHandler(bool allowRedirect)
    {
        var h = new HttpClientHandler
        {
            AllowAutoRedirect = allowRedirect,
            UseProxy = _customProxyUri is null // Proxy 留 null 即用系统默认代理
        };
        if (_ignoreCert)
            h.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        return h;
    }

    /// <summary>按当前配置重建两个路线的客户端（调用方需持有 _netLock）。
    /// 旧客户端按「退休满 60 秒」逐条延迟释放，给在途请求留时间，避免 ObjectDisposedException。</summary>
    private static void RebuildClients()
    {
        var old1 = _http;
        var old2 = _httpWithProxy;
        var oldOauth = _oauth;
        var oldProbe = _artifactProbe;
        var oldDl = _artifactDownload;
        var oldDlAlt = _artifactDownloadAlt;
        _http = Wrap(NewHandler(false));
        _httpWithProxy = Wrap(NewHandler(true));
        _oauth = CreateOAuthClient();
        _artifactProbe = new HttpClient(NewDownloadHandler(allowRedirect: false))
        {
            BaseAddress = new Uri("https://api.github.com"),
            Timeout = TimeSpan.FromSeconds(45)
        };
        _artifactDownload = new HttpClient(NewDownloadHandler(allowRedirect: true))
        {
            // 产物动辄几百 MB，超时会把读到一半的响应流掐断，创建时就设为无限
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        };
        _artifactDownloadAlt = new HttpClient(NewAltDownloadHandler(allowRedirect: true))
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        };
        if (old1 is not null) _retired.Add((old1, DateTime.UtcNow));
        if (old2 is not null) _retired.Add((old2, DateTime.UtcNow));
        if (oldOauth is not null) _retired.Add((oldOauth, DateTime.UtcNow));
        if (oldProbe is not null) _retired.Add((oldProbe, DateTime.UtcNow));
        if (oldDl is not null) _retired.Add((oldDl, DateTime.UtcNow));
        if (oldDlAlt is not null) _retired.Add((oldDlAlt, DateTime.UtcNow));
        _ = DisposeRetiredLaterAsync();
    }

    /// <summary>
    /// OAuth 令牌交换专用客户端。无论「忽略证书」是否开启都强制校验服务器证书：
    /// 忽略证书是给抓包/代理环境用的，而 device flow 换来的 access_token 拥有 repo+workflow
    /// 权限，被中间人截获等于交出整个 GitHub 账号的仓库写权限。代理仍允许（访问 github.com 可能必需）。
    /// </summary>
    private static HttpClient CreateOAuthClient()
    {
        var h = new HttpClientHandler { UseProxy = true };
        if (_customProxyUri is not null) h.Proxy = BuildProxy();
        // 刻意不设置 ServerCertificateCustomValidationCallback —— 证书校验必须开启
        var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("RomExtractor-ABK");
        return c;
    }

    private static HttpClient Wrap(HttpClientHandler handler)
    {
        var c = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.github.com"),
            Timeout = TimeSpan.FromSeconds(45)
        };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("RomExtractor-ABK");
        return c;
    }

    private static async Task DisposeRetiredLaterAsync()
    {
        // 按条计时而不是平铺延时：60 秒内改两次设置时，第一个定时器到点不能把第二批
        // （退休还不满 60 秒、仍在被在途 artifact 下载使用）的 client 一起 dispose 掉——
        // 下载客户端 Timeout=无限，大文件流几分钟，被提前 dispose 就是 ObjectDisposedException
        while (true)
        {
            List<HttpClient> due = new();
            var minRemain = TimeSpan.MaxValue;
            lock (_netLock)
            {
                var now = DateTime.UtcNow;
                for (var i = _retired.Count - 1; i >= 0; i--)
                {
                    var remain = TimeSpan.FromSeconds(60) - (now - _retired[i].RetiredAtUtc);
                    if (remain <= TimeSpan.Zero)
                    {
                        due.Add(_retired[i].Client);
                        _retired.RemoveAt(i);
                    }
                    else if (remain < minRemain) minRemain = remain;
                }
            }
            foreach (var c in due)
            {
                try { c.Dispose(); } catch { }
            }
            if (minRemain == TimeSpan.MaxValue) return; // 没有剩余待退休条目，收工
            await Task.Delay(minRemain); // 还有未满 60 秒的：按最小余量等下一轮
        }
    }

    /// <summary>配置网络。返回空串=成功，否则返回给用户看的错误说明。</summary>
    public static string ConfigureNetwork(string? proxyAddress, bool ignoreCert)
    {
        var raw = (proxyAddress ?? "").Trim();
        string user = "", pass = "";
        Uri? uri = null;
        if (raw.Length > 0)
        {
            uri = TryParseProxy(raw, out user, out pass);
            if (uri is null)
                return $"代理地址无效：{raw}（示例：http://127.0.0.1:7890 或 127.0.0.1:7890）";
        }
        lock (_netLock)
        {
            if (raw == _customProxy && uri == _customProxyUri && ignoreCert == _ignoreCert)
                return ""; // 没变化，不重建客户端
            _customProxy = raw;
            _customProxyUri = uri;
            _customProxyUser = user;
            _customProxyPass = pass;
            _ignoreCert = ignoreCert;
            RebuildClients();
            // 配置变了，之前学到的「最近走通的线路」不再适用，重置为先试代理
            Volatile.Write(ref _preferredRoute, 0);
        }
        try
        {
            AppSettings.Set("AbkProxy", raw);
            AppSettings.Set("AbkIgnoreCert", ignoreCert ? 1 : 0);
        }
        catch { }
        return "";
    }

    public static string ConfiguredProxy => _customProxy;
    public static bool IgnoreCert => _ignoreCert;

    /// <summary>给界面用的一句话网络状态（真实反映当前路由）。</summary>
    public static string NetworkDescription
    {
        get
        {
            var route = _customProxyUri is not null ? $"自定义代理 {_customProxy}"
                : "系统代理优先、失败回退直连";
            var cert = _ignoreCert ? "证书校验已忽略（抓包/代理环境）" : "证书校验正常";
            var last = Volatile.Read(ref _preferredRoute) == 0 ? "代理线路" : "直连线路";
            return $"{route} · {cert} · 最近走通：{last}";
        }
    }

    /// <summary>带线路回退的请求发送：先走记住的线路，失败再走另一条；两条线路全挂时
    /// 隔 1.5 秒再补一发（DNS / 直连抖动通常几秒内会翻回去）。
    /// 明确的业务应答（404/401/422…）不算线路故障，不会白白重发一遍。</summary>
    private static async Task<HttpResponseMessage> SendRoutedAsync(HttpRequestMessage req,
        HttpCompletionOption option, bool allowRetry, CancellationToken ct)
    {
        var pref = Volatile.Read(ref _preferredRoute);
        var attempts = allowRetry ? 2 : 1;
        var delayedRetry = false;
        Exception? lastEx = null;
        HttpResponseMessage? lastNonSuccess = null;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var route = attempt % 2 == 0 ? pref : 1 - pref;
            try
            {
                using var clone = CloneRequest(req);
                var resp = await (route == 0 ? _httpWithProxy : _http).SendAsync(clone, option, ct);
                if (resp.IsSuccessStatusCode)
                {
                    Volatile.Write(ref _preferredRoute, route);
                    lastNonSuccess?.Dispose();
                    return resp;
                }
                var status = (int)resp.StatusCode;
                lastNonSuccess?.Dispose();
                lastNonSuccess = resp;
                if (!allowRetry || !IsRouteFailure(status)) break;
            }
            catch (OperationCanceledException)
            {
                lastNonSuccess?.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                lastEx = ex;
                if (attempt + 1 < attempts) continue;
                if (allowRetry && !delayedRetry)
                {
                    delayedRetry = true;
                    attempts++; // 隔 1.5 秒补一发
                    try { await Task.Delay(1500, ct); }
                    catch (OperationCanceledException)
                    {
                        lastNonSuccess?.Dispose();
                        throw;
                    }
                    continue;
                }
                lastNonSuccess?.Dispose();
                throw;
            }
        }
        if (lastNonSuccess is not null) return lastNonSuccess;
        throw lastEx ?? new Exception("GitHub 请求失败");
    }

    /// <summary>只有这类状态才说明「线路有问题」，值得换条线路再试一次。</summary>
    private static bool IsRouteFailure(int status)
        => status == 407 || status == 408 || status == 429 || status >= 500;

    private static Task<HttpResponseMessage> SendWithProxyFallbackAsync(HttpRequestMessage req, CancellationToken ct)
        => SendRoutedAsync(req, HttpCompletionOption.ResponseContentRead, true, ct);

    private static Task<HttpResponseMessage> SendWithProxyFallbackAsync(HttpRequestMessage req, HttpCompletionOption option, CancellationToken ct)
        => SendRoutedAsync(req, option, true, ct);

    private static HttpRequestMessage CloneRequest(HttpRequestMessage req)
    {
        // 确保 URI 是绝对的；内容按原始头复制（不能写死 application/json，
        // 设备码登录的表单请求是 x-www-form-urlencoded）
        var uri = req.RequestUri!.IsAbsoluteUri
            ? req.RequestUri
            : new Uri(new Uri("https://api.github.com"), req.RequestUri);
        var clone = new HttpRequestMessage(req.Method, uri);
        foreach (var h in req.Headers)
            clone.Headers.TryAddWithoutValidation(h.Key, h.Value);
        if (req.Content is not null)
        {
            var body = req.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            var content = new ByteArrayContent(body);
            foreach (var h in req.Content.Headers)
                content.Headers.TryAddWithoutValidation(h.Key, h.Value);
            clone.Content = content;
        }
        return clone;
    }

    public const string UpstreamOwner = "xingguangcuican6666";
    public const string UpstreamRepo = "ABK";
    public const string WorkflowFile = "kernel-custom.yml";
    public const string DefaultBranch = "dev";

    /// <summary>运行列表覆盖的自定义内核工作流（GKI、类 LineageOS 源码、OnePlus）。</summary>
    public static readonly string[] CustomWorkflowFiles =
        { "kernel-custom.yml", "kernel-source.yml", "oneplus-custom.yml" };

    /// <summary>ABK 官方 OAuth App client_id（Device Flow 公开参数，同 ABK App）。</summary>
    public const string ClientId = "Ov23li8skGo6AFPBeSTh";

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = null };

    // ---------- Device Flow ----------

    public sealed record DeviceFlowCode(string DeviceCode, string UserCode, string VerifyUri, int ExpiresIn, int Interval);

    private static HttpRequestMessage CreateFormRequest(string url, Dictionary<string, string> form)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(form)
        };
        req.Headers.UserAgent.ParseAdd("RomExtractor-ABK");
        req.Headers.Accept.ParseAdd("application/json");
        return req;
    }

    /// <summary>github.com 直连偶尔被重置（「远程主机强迫关闭了一个现有的连接」）：瞬时网络错误
    /// 自动重试 2 次、间隔 1.5 秒；取消不重试。OAuth 专用客户端发送（证书强制校验在客户端上，不变）。</summary>
    private static async Task<HttpResponseMessage> PostFormWithRetryAsync(string url, Dictionary<string, string> form, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var req = CreateFormRequest(url, form);
                return await _oauth.SendAsync(req, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (HttpRequestException) when (attempt < 2)
            {
                try { await Task.Delay(1500, ct); } catch (OperationCanceledException) { throw; }
            }
        }
    }

    public static async Task<DeviceFlowCode> RequestDeviceCodeAsync(CancellationToken ct)
    {
        using var resp = await PostFormWithRetryAsync("https://github.com/login/device/code",
            new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["scope"] = "repo workflow write:packages"
            }, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        return new DeviceFlowCode(
            root.GetProperty("device_code").GetString() ?? "",
            root.GetProperty("user_code").GetString() ?? "",
            root.GetProperty("verification_uri").GetString() ?? "https://github.com/login/device",
            root.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 900,
            root.TryGetProperty("interval", out var i) ? Math.Max(3, i.GetInt32()) : 5);
    }

    /// <summary>轮询 access_token。返回 null=仍在等待授权；抛出异常=过期/拒绝。</summary>
    public static async Task<string?> PollAccessTokenAsync(string deviceCode, CancellationToken ct)
    {
        using var resp = await PostFormWithRetryAsync("https://github.com/login/oauth/access_token",
            new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["device_code"] = deviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
            }, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        if (root.TryGetProperty("access_token", out var tok))
        {
            return tok.GetString();
        }
        var err = root.TryGetProperty("error", out var er) ? er.GetString() : "";
        if (err == "authorization_pending" || err == "slow_down") return null;
        throw new Exception(err == "expired_token" ? "授权码已过期，请重新登录"
            : err == "access_denied" ? "用户拒绝了授权" : $"授权失败: {err}");
    }

    private static string _currentToken = "";

    /// <summary>是否已带登录令牌（供各页面显示登录状态、决定要不要自动加载保存的令牌）。</summary>
    public static bool HasAuthToken => _currentToken.Length > 0;

    /// <summary>
    /// 进程内共享的 HttpClient：BaseAddress / Timeout / UserAgent 都是固定的，鉴权走 _currentToken，
    /// 因此无需每次调用都 new 一个（socket 耗尽 + DNS 反复解析）。调用方不要 Dispose 返回的实例。
    /// </summary>
    private static readonly HttpClient SharedClient = CreateSharedClient();

    private static HttpClient CreateSharedClient()
    {
        var c = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri("https://api.github.com"),
            Timeout = TimeSpan.FromSeconds(45)
        };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("RomExtractor-ABK");
        return c;
    }

    public static HttpClient NewClient(string token)
    {
        _currentToken = token;
        return SharedClient;
    }

    private static HttpRequestMessage CreateApiRequest(string url, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, url);
        // 没有令牌时不要发空 Bearer（GitHub 会直接 401，公开仓库也跟着遭殃）
        if (_currentToken.Length > 0)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _currentToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd("RomExtractor-ABK");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        return request;
    }

    private static async Task<T?> GetJson<T>(HttpClient c, string url, CancellationToken ct)
    {
        using var request = CreateApiRequest(url);
        using var resp = await SendRoutedAsync(request, HttpCompletionOption.ResponseContentRead, true, ct);
        if (!resp.IsSuccessStatusCode)
        {
            if (IsRateLimited(resp))
                throw new HttpRequestException(RateLimitMessage(resp), null, resp.StatusCode);
            resp.EnsureSuccessStatusCode();
        }
        var text = await resp.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<T>(text, JsonOpts);
    }

    /// <summary>403/429 且 X-RateLimit-Remaining=0 才是配额用尽（普通 403 是权限问题）。</summary>
    private static bool IsRateLimited(HttpResponseMessage resp)
    {
        var code = (int)resp.StatusCode;
        if (code != 403 && code != 429) return false;
        return resp.Headers.TryGetValues("X-RateLimit-Remaining", out var v) && v.Any(x => x == "0");
    }

    private static string RateLimitMessage(HttpResponseMessage resp)
    {
        var resetAt = "";
        if (resp.Headers.TryGetValues("X-RateLimit-Reset", out var v)
            && long.TryParse(v.FirstOrDefault(), out var ts))
            resetAt = $"，{DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime():HH:mm} 恢复";
        return $"GitHub API 配额已用完{resetAt}（未登录 60 次/小时，登录 GitHub 账号后 5000 次/小时）";
    }

    public static Task<GhUser?> GetUserAsync(HttpClient c, CancellationToken ct)
        => GetJson<GhUser>(c, "/user", ct);

    // ---------- GitHub Release（root 组件在线更新用） ----------

    public sealed class GhRelease
    {
        [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
        [JsonPropertyName("draft")] public bool Draft { get; set; }
        [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
        [JsonPropertyName("html_url")] public string HtmlUrl { get; set; } = "";
        [JsonPropertyName("assets")] public List<GhReleaseAsset> Assets { get; set; } = new();
    }

    public sealed class GhReleaseAsset
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("browser_download_url")] public string BrowserDownloadUrl { get; set; } = "";
        [JsonPropertyName("size")] public long Size { get; set; }
        /// <summary>"sha256:…"（GitHub 2025 起提供；旧响应无此字段则为 null）。</summary>
        [JsonPropertyName("digest")] public string? Digest { get; set; }
    }

    /// <summary>最新正式 Release；404（全预发布 / 没 release）返回 null。</summary>
    public static async Task<GhRelease?> GetLatestReleaseAsync(string repo, CancellationToken ct)
    {
        try { return await GetJson<GhRelease>(SharedClient, $"/repos/{repo}/releases/latest", ct); }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }
    }

    /// <summary>最新 Release：优先 latest；404 时回退发布列表取首个非草稿（兼容只发预发布的仓库）。</summary>
    public static async Task<GhRelease?> GetNewestReleaseAsync(string repo, CancellationToken ct)
    {
        var latest = await GetLatestReleaseAsync(repo, ct);
        if (latest is not null) return latest;
        var list = await GetJson<List<GhRelease>>(SharedClient, $"/repos/{repo}/releases?per_page=5", ct);
        return list is null ? null : list.FirstOrDefault(r => !r.Draft);
    }

    /// <summary>线路级失败：值得换一条线路/稍后重试。业务性失败（404 等）不走这条路。</summary>
    private sealed class RouteFailureException : Exception
    {
        public RouteFailureException(string message) : base(message) { }
    }

    /// <summary>GitHub 直连失效时的第三方前缀镜像（把完整原始 URL 拼在前缀后即得代理地址）。
    /// 公共镜像可用性随时变化，只作直连失败后的兜底；完整性靠 API digest 校验兜住。</summary>
    private static readonly string[] AssetMirrorPrefixes =
    {
        "https://ghfast.top/",
        "https://gh-proxy.com/",
    };

    /// <summary>下载公开 Release 资产：不带令牌（无效 Bearer 会 401），.part 落盘后原子改名。
    /// 线路依次：主直连 → 备用（系统代理）→ 公共镜像 ghfast.top → gh-proxy.com → 隔 1.5 秒回主直连。
    /// sha256 非空时（来自 Release API 的 digest 字段）每条线路下载完都校验，不匹配按线路失败换下一条——
    /// 公共镜像属于第三方转发，校验是唯一能兜住完整性的手段。log 非空时输出线路选择过程。</summary>
    public static async Task DownloadReleaseAssetAsync(string url, string dest,
        IProgress<(long Got, long Total)>? progress, CancellationToken ct,
        string? sha256 = null, Action<string>? log = null, long expectedSize = 0, bool validateApk = false)
    {
        var tmp = dest + "." + Guid.NewGuid().ToString("N") + ".part";
        Exception? last = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (validateApk && attempt is (2 or 3) && string.IsNullOrWhiteSpace(sha256)) continue;
            if (attempt == 4)
            {
                try { await Task.Delay(1500, ct); } catch (OperationCanceledException) { throw; }
            }
            // 每次尝试现取 client：代理重配会重建并延迟释放旧 client，
            // 重试若用缓存的旧引用会拿到已 dispose 的死引用
            var client = attempt == 1 ? _artifactDownloadAlt : _artifactDownload;
            var routeUrl = attempt is 2 or 3 ? AssetMirrorPrefixes[attempt - 2] + url : url;
            var routeName = attempt switch
            {
                0 => "直连",
                1 => "代理",
                2 => "镜像 ghfast.top",
                3 => "镜像 gh-proxy.com",
                _ => "直连重试",
            };
            try
            {
                // 每条线路 180 秒硬上限：流式下载的 ReadAsync 没有读超时，慢速滴漏/挂死
                // 的连接（镜像限速、TCP 半开）会永远等下去（实证：02:50 挂死 10+ 分钟零进展）
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(TimeSpan.FromSeconds(180));
                await DownloadAssetOnceAsync(client, routeUrl, tmp, progress, attemptCts.Token);
                if (expectedSize > 0 && new FileInfo(tmp).Length != expectedSize)
                    throw new RouteFailureException("下载大小与 Release 不符");
                if (sha256 is not null && !await VerifySha256Async(tmp, sha256, ct))
                {
                    throw new RouteFailureException("下载内容与官方 digest 不符（疑似镜像篡改或传输损坏）");
                }
                if (validateApk)
                {
                    try
                    {
                        using var zip = ZipFile.OpenRead(tmp);
                        if (zip.GetEntry("AndroidManifest.xml") is not { Length: > 0 })
                            throw new InvalidDataException("缺少 AndroidManifest.xml");
                    }
                    catch (InvalidDataException ex) { throw new RouteFailureException($"下载内容不是完整 APK：{ex.Message}"); }
                }
                ct.ThrowIfCancellationRequested();
                IncompleteFileMove(tmp, dest);
                log?.Invoke($"[+] 资产下载完成（{routeName}）{(sha256 is not null ? "，SHA256 校验通过" : "")}");
                return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 本线路 180 秒超时（外层令牌未取消）：按线路失败换下一条
                last = new RouteFailureException("线路超时（180 秒）");
                log?.Invoke($"[!] 线路 {routeName} 失败：超时");
            }
            catch (OperationCanceledException) { throw; }
            catch (RouteFailureException ex) { last = ex; log?.Invoke($"[!] 线路 {routeName} 失败：{ex.Message}"); }
            catch (HttpRequestException ex) { last = ex; log?.Invoke($"[!] 线路 {routeName} 失败：{ex.Message}"); }
            catch (IOException ex) { last = ex; log?.Invoke($"[!] 线路 {routeName} 失败：{ex.Message}"); }
            catch (ObjectDisposedException ex) { last = ex; } // 重配恰好 dispose 了在用 client：换重建后的新 client 重试
            finally { try { File.Delete(tmp); } catch { } }
        }
        throw last ?? new Exception("资产下载失败");
    }

    /// <summary>校验文件 SHA256 与期望一致。期望值形如 "sha256:HEX" 或裸 HEX。</summary>
    private static async Task<bool> VerifySha256Async(string file, string expected, CancellationToken ct)
    {
        var hex = expected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? expected[7..] : expected;
        await using var fs = File.OpenRead(file);
        var actual = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(fs, ct));
        return string.Equals(actual, hex, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task DownloadAssetOnceAsync(HttpClient client, string url,
        string tmp, IProgress<(long Got, long Total)>? progress, CancellationToken ct)
    {
        try
        {
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var code = (int)resp.StatusCode;
                var body = await resp.Content.ReadAsStringAsync(ct);
                var msg = $"资产下载失败 HTTP {code}{(body.Length <= 200 ? ": " + body : "")}";
                if (IsRouteFailure(code)) throw new RouteFailureException(msg);
                throw new Exception(msg); // 业务性失败（404 等）：换线路也没用，直接冒泡
            }
            var total = resp.Content.Headers.ContentLength ?? 0L;
            await using (var fs = File.Create(tmp))
            await using (var ns = await resp.Content.ReadAsStreamAsync(ct))
            {
                var buf = new byte[1 << 20];
                long got = 0;
                int n;
                while ((n = await ns.ReadAsync(buf, ct)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, n), ct);
                    got += n;
                    progress?.Report((got, total));
                }
            }
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>检查自己的 fork 是否存在。true=存在，false=未 fork。</summary>
    public static async Task<bool> ForkExistsAsync(HttpClient c, string login, CancellationToken ct)
    {
        using var request = CreateApiRequest($"/repos/{login}/{UpstreamRepo}");
        using var resp = await SendRoutedAsync(request, HttpCompletionOption.ResponseContentRead, true, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
        resp.EnsureSuccessStatusCode();
        return true;
    }

    /// <summary>创建 fork（GitHub 异步执行，可能需要几分钟）。
    /// allowRetry=false：fork 是写操作，线路抖动自动重发可能创建出两个 fork。</summary>
    public static async Task ForkAsync(HttpClient c, CancellationToken ct)
    {
        using var req = CreateApiRequest($"/repos/{UpstreamOwner}/{UpstreamRepo}/forks", HttpMethod.Post);
        using var resp = await SendRoutedAsync(req, HttpCompletionOption.ResponseContentRead, false, ct);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>把上游 dev 分支合并进自己的 fork。
    /// allowRetry=false：merge-upstream 是写操作，重发可能触发两次合并。</summary>
    public static async Task<(int status, string body)> SyncUpstreamAsync(HttpClient c, string login, CancellationToken ct)
    {
        using var req = CreateApiRequest($"/repos/{login}/{UpstreamRepo}/merge-upstream", HttpMethod.Post);
        req.Content = new StringContent("{\"branch\":\"" + DefaultBranch + "\"}", Encoding.UTF8, "application/json");
        using var resp = await SendRoutedAsync(req, HttpCompletionOption.ResponseContentRead, false, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return ((int)resp.StatusCode, body);
    }

    /// <summary>对比 fork 与上游 dev 分支，返回 (ahead, behind)。异常时视为无需同步。</summary>
    public static async Task<(int ahead, int behind)> CompareUpstreamAsync(HttpClient c, string login, CancellationToken ct)
    {
        try
        {
            var url = $"/repos/{login}/{UpstreamRepo}/compare/{UpstreamOwner}:{DefaultBranch}...{DefaultBranch}";
            using var request = CreateApiRequest(url);
            using var resp = await SendRoutedAsync(request, HttpCompletionOption.ResponseContentRead, true, ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var ahead = root.TryGetProperty("ahead_by", out var a) ? a.GetInt32() : 0;
            var behind = root.TryGetProperty("behind_by", out var b) ? b.GetInt32() : 0;
            return (ahead, behind);
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>触发 kernel-custom 工作流。inputs 值全部转字符串（GitHub 要求）。
    /// allowRetry=false：触发类请求即使线路抖动也不自动重发，避免重复排队构建。</summary>
    public static async Task DispatchBuildAsync(HttpClient c, string login,
        Dictionary<string, string> inputs, CancellationToken ct, string? workflowFile = null)
    {
        var wf = workflowFile ?? WorkflowFile;
        var payload = new Dictionary<string, object>
        {
            ["ref"] = DefaultBranch,
            ["inputs"] = inputs
        };
        using var req = CreateApiRequest($"/repos/{login}/{UpstreamRepo}/actions/workflows/{wf}/dispatches", HttpMethod.Post);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await SendRoutedAsync(req, HttpCompletionOption.ResponseContentRead, false, ct);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>查询 workflow 文件是否真实存在，用于「提交前先确认上游有没有这个工作流」。
    /// exists=false 只在 GitHub 明确返回 404 时成立；网络失败一律当作存在，不误导用户。</summary>
    public static async Task<(long Id, bool Exists)> CheckWorkflowAsync(HttpClient c, string login, string workflowFile, CancellationToken ct)
    {
        try
        {
            using var request = CreateApiRequest($"/repos/{login}/{UpstreamRepo}/actions/workflows/{workflowFile}");
            using var resp = await SendRoutedAsync(request, HttpCompletionOption.ResponseContentRead, true, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return (0, false);
            if (!resp.IsSuccessStatusCode) return (0, true);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("id", out var id))
            {
                var wfId = id.GetInt64();
                lock (_workflowIds) _workflowIds[workflowFile] = wfId;
                return (wfId, true);
            }
            return (0, true);
        }
        catch
        {
            return (0, true);
        }
    }

    private static readonly Dictionary<string, long> _workflowIds = new();

    /// <summary>解析指定 workflow 文件的工作流 ID（改名/改路径也稳定），失败返回 0（退回按文件名过滤）。</summary>
    public static async Task<long> ResolveWorkflowIdAsync(HttpClient c, string login, string workflowFile, CancellationToken ct)
    {
        lock (_workflowIds)
        {
            if (_workflowIds.TryGetValue(workflowFile, out var cached) && cached > 0) return cached;
        }
        try
        {
            using var request = CreateApiRequest($"/repos/{login}/{UpstreamRepo}/actions/workflows/{workflowFile}");
            using var resp = await SendWithProxyFallbackAsync(request, ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("id", out var id))
            {
                var wfId = id.GetInt64();
                lock (_workflowIds) _workflowIds[workflowFile] = wfId;
                return wfId;
            }
        }
        catch
        {
            // 网络失败时退回文件名过滤
        }
        return 0;
    }

    /// <summary>拉取单个 workflow 的全部运行（分页），使用代理回退。</summary>
    private static async Task<List<GhRun>> ListRunsOfAsync(HttpClient c, string login, string workflowFile, int perPage, CancellationToken ct)
    {
        var wfId = await ResolveWorkflowIdAsync(c, login, workflowFile, ct);
        var wfParam = wfId > 0 ? $"workflow_id={wfId}" : $"workflow={Uri.EscapeDataString(workflowFile)}";
        var runs = new List<GhRun>();
        var page = 1;
        while (page <= 4)
        {
            using var request = CreateApiRequest(
                $"/repos/{login}/{UpstreamRepo}/actions/runs?{wfParam}&per_page={perPage}&page={page}");
            using var resp = await SendWithProxyFallbackAsync(request, ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var count = 0;
            if (doc.RootElement.TryGetProperty("workflow_runs", out var arr))
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var r = JsonSerializer.Deserialize<GhRun>(el.GetRawText(), JsonOpts);
                    if (r is not null && (wfId <= 0 || r.WorkflowId == wfId))
                    {
                        runs.Add(r);
                        count++;
                    }
                }
            }
            if (count < perPage) break;
            if (page == 4)
            {
                // 达到分页上限且最后一页仍满：更早的运行被静默截断，至少留痕可查
                try { EncryptedLogger.Log("WARN", "GitHub", $"runs 分页达上限（4×{perPage}），更早的构建记录未列出"); } catch { }
            }
            page++;
        }
        return runs;
    }

    /// <summary>列出全部自定义内核构建 workflow（GKI、类 LineageOS 源码、OnePlus）的运行，合并去重，
    /// 按创建时间倒序。用 workflow_id 过滤（稳定）；拿不到 ID 时退回 workflow 文件名过滤。
    /// 并行拉取全部自定义构建 workflow，使用代理回退避免国内直连 GitHub 失败。</summary>
    public static async Task<List<GhRun>> ListRunsAsync(HttpClient c, string login, int perPage = 100, CancellationToken ct = default)
    {
        var seen = new HashSet<long>();
        var runs = new List<GhRun>();
        var tasks = CustomWorkflowFiles.Select(wf => ListRunsOfAsync(c, login, wf, perPage, ct)).ToArray();
        var results = await Task.WhenAll(tasks);
        foreach (var list in results)
            foreach (var r in list)
                if (seen.Add(r.Id)) runs.Add(r);
        runs.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
        return runs;
    }

    public static async Task<GhRun?> GetRunAsync(HttpClient c, string login, long runId, CancellationToken ct)
        => await GetJson<GhRun>(c, $"/repos/{login}/{UpstreamRepo}/actions/runs/{runId}", ct);

    public static async Task<List<GhJob>> GetRunJobsAsync(HttpClient c, string login, long runId, CancellationToken ct)
    {
        using var request = CreateApiRequest($"/repos/{login}/{UpstreamRepo}/actions/runs/{runId}/jobs?per_page=50");
        using var resp = await SendWithProxyFallbackAsync(request, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var jobs = new List<GhJob>();
        if (doc.RootElement.TryGetProperty("jobs", out var arr))
        {
            foreach (var el in arr.EnumerateArray())
            {
                var j = JsonSerializer.Deserialize<GhJob>(el.GetRawText(), JsonOpts);
                if (j is not null) jobs.Add(j);
            }
        }
        return jobs;
    }

    /// <summary>清洗单行日志：去 ANSI 转义（CSI/OSC 变体）与全部控制字符（保留 \t）。
    /// RichEdit/DirectWrite 遇到控制字符/异常序列会抛 0x8007007A 布局异常并拖死 UI 线程。</summary>
    private static string SanitizeLogLine(string line)
    {
        if (line.IndexOf('\u001b') >= 0)
        {
            line = System.Text.RegularExpressions.Regex.Replace(line, "\u001b\\[[0-9;?]*[a-zA-Z]", "");
            line = System.Text.RegularExpressions.Regex.Replace(line, "\u001b\\][^\\x07\\x1b]*\\x07", "");
        }
        var sb = new System.Text.StringBuilder(line.Length);
        foreach (var ch in line)
        {
            sb.Append(ch < 0x20 && ch != '\t' && ch != '\r' && ch != '\n' ? ' ' : ch);
        }
        return sb.ToString();
    }

    /// <summary>清洗整段日志：逐行调用 <see cref="SanitizeLogLine"/>，保留换行/制表符。</summary>
    public static string SanitizeLog(string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = SanitizeLogLine(lines[i]);
        }
        return string.Join('\n', lines);
    }

    /// <summary>拉取指定 job 的实时日志文本，清洗 ANSI 色码与 ##[ 命令标记后返回尾部若干行。</summary>
    public static async Task<string> GetJobLogAsync(HttpClient c, string login, long jobId, int maxLines = 150, CancellationToken ct = default)
    {
        using var request = CreateApiRequest($"/repos/{login}/{UpstreamRepo}/actions/jobs/{jobId}/logs");
        using var resp = await SendWithProxyFallbackAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new System.IO.StreamReader(stream);
        var lines = new List<string>();
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            line = SanitizeLogLine(line);
            if (line.StartsWith("##[", StringComparison.Ordinal)) continue;
            lines.Add(line);
            if (lines.Count > maxLines * 2) lines.RemoveRange(0, lines.Count - maxLines);
        }
        var kept = lines.Count > maxLines ? lines.Skip(lines.Count - maxLines).ToList() : lines;
        while (kept.Count > 0 && string.IsNullOrWhiteSpace(kept[^1])) kept.RemoveAt(kept.Count - 1);
        return string.Join("\n", kept);
    }

    /// <summary>清洗 Actions 日志：去 ANSI 转义色码、跳 ##[ 命令标记行、去尾部空行、截尾 N 行。</summary>
    public static string CleanJobLog(string text, int maxLines = 150)
    {
        var lines = text.Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (var raw in lines)
        {
            var line = SanitizeLogLine(raw.TrimEnd('\r'));
            if (line.StartsWith("##[", StringComparison.Ordinal)) continue;
            kept.Add(line);
        }
        while (kept.Count > 0 && string.IsNullOrWhiteSpace(kept[^1])) kept.RemoveAt(kept.Count - 1);
        var take = kept.Count > maxLines ? kept.GetRange(kept.Count - maxLines, maxLines) : kept;
        return string.Join("\n", take);
    }

    /// <summary>分页拉取该运行的全部产物（per_page=100，最多 3 页）。</summary>
    public static async Task<List<GhArtifact>> ListArtifactsAsync(HttpClient c, string login, long runId, CancellationToken ct)
    {
        var arts = new List<GhArtifact>();
        var page = 1;
        while (page <= 3)
        {
            using var request = CreateApiRequest(
                $"/repos/{login}/{UpstreamRepo}/actions/runs/{runId}/artifacts?per_page=100&page={page}");
            using var resp = await SendRoutedAsync(request, HttpCompletionOption.ResponseContentRead, true, ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var count = 0;
            if (doc.RootElement.TryGetProperty("artifacts", out var arr))
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var a = JsonSerializer.Deserialize<GhArtifact>(el.GetRawText(), JsonOpts);
                    if (a is not null)
                    {
                        arts.Add(a);
                        count++;
                    }
                }
            }
            if (count < 100) break;
            if (page == 3)
            {
                try { EncryptedLogger.Log("WARN", "GitHub", $"artifacts 分页达上限（3×100），更多产物未列出: run {runId}"); } catch { }
            }
            page++;
        }
        return arts;
    }

    /// <summary>fork 产物签名发布信息（与 ABK App 一致：固定 tag 的 Release 内放公钥 asset）。</summary>
    public const string ForkSigningReleaseTag = "abk-artifact-key";
    public const string ForkSigningAssetName = "abk-artifact-signing-public.pem";

    /// <summary>从自己 fork 的 Release（tag=abk-artifact-key）下载产物签名公钥（RSA PUBLIC KEY PEM）。
    /// 任意环节失败返回 null（未配置签名/网络问题）。</summary>
    public static async Task<string?> GetForkSigningPublicKeyAsync(HttpClient c, string login, CancellationToken ct)
    {
        try
        {
            long releaseId = 0;
            using (var request = CreateApiRequest($"/repos/{login}/{UpstreamRepo}/releases/tags/{ForkSigningReleaseTag}"))
            using (var resp = await SendRoutedAsync(request, HttpCompletionOption.ResponseContentRead, true, ct))
            {
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                releaseId = doc.RootElement.TryGetProperty("id", out var id) ? id.GetInt64() : 0;
            }
            if (releaseId <= 0) return null;

            string assetUrl = "";
            using (var request = CreateApiRequest($"/repos/{login}/{UpstreamRepo}/releases/{releaseId}/assets?per_page=100"))
            using (var resp = await SendRoutedAsync(request, HttpCompletionOption.ResponseContentRead, true, ct))
            {
                resp.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("assets", out var arr))
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (el.TryGetProperty("name", out var n) && n.GetString() == ForkSigningAssetName)
                        {
                            assetUrl = el.TryGetProperty("browser_download_url", out var u)
                                ? u.GetString() ?? ""
                                : "";
                            break;
                        }
                    }
                }
            }
            if (assetUrl.Length == 0) return null;

            using var req = new HttpRequestMessage(HttpMethod.Get, assetUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _currentToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
            using var resp2 = await SendRoutedAsync(req, HttpCompletionOption.ResponseContentRead, true, ct);
            resp2.EnsureSuccessStatusCode();
            var text = await resp2.Content.ReadAsStringAsync(ct);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>验证 ABK bundle 签名（SHA256withRSA，与 ABK App ArtifactVerification 一致）：
    /// 清单原始字节由 .sig 签名；再核对 bundle 文件名、payload 大小与 SHA256。
    /// publicKeyPem 为空时返回缺公钥失败。</summary>
    public static (bool Ok, string Message) VerifyBundleSignature(string bundleZipPath, string publicKeyPem)
    {
        if (!File.Exists(bundleZipPath) ||
            !bundleZipPath.EndsWith(".bundle.zip", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "受信产物必须是 .bundle.zip");
        }
        using var rsa = ParsePublicKeyPem(publicKeyPem);
        if (rsa is null) return (false, "缺少 fork 签名公钥");
        try
        {
            using var zip = ZipFile.OpenRead(bundleZipPath);
            var manifestEntry = zip.GetEntry("ABK_BUNDLE_MANIFEST.json");
            var sigEntry = zip.GetEntry("ABK_BUNDLE_MANIFEST.sig");
            if (manifestEntry is null || sigEntry is null)
            {
                return (false, "bundle 内缺少 ABK_BUNDLE_MANIFEST.json / .sig");
            }
            byte[] manifestBytes;
            byte[] sigBytes;
            using (var ms = new MemoryStream())
            {
                using var s1 = manifestEntry.Open();
                s1.CopyTo(ms);
                manifestBytes = ms.ToArray();
            }
            using (var ms = new MemoryStream())
            {
                using var s2 = sigEntry.Open();
                s2.CopyTo(ms);
                sigBytes = ms.ToArray();
            }
            if (!rsa.VerifyData(manifestBytes, sigBytes,
                    System.Security.Cryptography.HashAlgorithmName.SHA256,
                    System.Security.Cryptography.RSASignaturePadding.Pkcs1))
            {
                return (false, "签名验证失败（manifest 与 .sig 不匹配）");
            }
            var manifest = JsonSerializer.Deserialize<GhBundleManifest>(manifestBytes, JsonOpts);
            if (manifest is null) return (false, "清单解析失败");
            if (!string.Equals(manifest.BundleName, Path.GetFileName(bundleZipPath), StringComparison.OrdinalIgnoreCase))
            {
                return (false, "bundle 文件名与清单不符");
            }
            var payloadEntry = zip.GetEntry(manifest.PayloadName);
            if (payloadEntry is null) return (false, $"bundle 内缺少 payload: {manifest.PayloadName}");
            if (payloadEntry.Length != manifest.PayloadSizeBytes) return (false, "payload 大小不符");
            using var payloadStream = payloadEntry.Open();
            using var sha = System.Security.Cryptography.SHA256.Create();
            var actual = Convert.ToHexString(sha.ComputeHash(payloadStream));
            if (!string.Equals(actual, manifest.PayloadSha256, StringComparison.OrdinalIgnoreCase))
            {
                return (false, "payload SHA256 不符");
            }
            return (true, $"签名验证通过（{Path.GetFileName(bundleZipPath)}）");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static System.Security.Cryptography.RSA? ParsePublicKeyPem(string pem)
    {
        try
        {
            var b64 = string.Concat(pem.Split('\n', '\r')
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith("-----", StringComparison.Ordinal)));
            var der = Convert.FromBase64String(b64);
            var rsa = System.Security.Cryptography.RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(der, out _);
            return rsa;
        }
        catch
        {
            return null;
        }
    }

    public static string ArtifactTypeLabel(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower.Contains("_kernel-android") || lower.Contains("kernel-android")) return "内核包";
        if (lower.Contains("boot-img") || lower.Contains("boot_img") || lower.Contains("raw-image")) return "boot 镜像";
        if (lower.EndsWith(".img") && (lower.Contains("boot") || lower.Contains("kernel") || lower.Contains("gki"))) return "boot 镜像";
        if (lower.Contains("anykernel") || lower.Contains("ak3")) return "AK3 包";
        if (lower.Contains("susfs") || lower.Contains("module") || lower.Contains("magisk") || lower.Contains("zygisk")) return "Root 模块";
        if (lower.Contains("abk-apks") || (lower.Contains("abk") && lower.EndsWith(".apk"))) return "管理器";
        return "其他";
    }

    /// <summary>拉取 ABK 模块仓库目录（仓库根目录 abk-modules.json，与 ABK App 一致的格式）。
    /// 仓库 URL 为 https://github.com/{owner}/{repo}，尝试 main/master 分支。</summary>
    public static async Task<GhModuleCatalog> FetchModuleCatalogAsync(string repoUrl, CancellationToken ct)
    {
        const string indexFile = "abk-modules.json";
        var clean = repoUrl.Trim().TrimEnd('/');
        var candidates = new List<string>();
        if (clean.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(clean);
        }
        else
        {
            var m = System.Text.RegularExpressions.Regex.Match(clean,
                @"github\.com/([^/]+)/([^/]+)/?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success)
            {
                throw new Exception("模块目录 URL 需为 GitHub 仓库地址（https://github.com/{owner}/{repo}）或直链 .json");
            }
            var owner = m.Groups[1].Value;
            var repo = m.Groups[2].Value.TrimEnd('.');
            foreach (var branch in new[] { "main", "master" })
            {
                candidates.Add($"https://raw.githubusercontent.com/{owner}/{repo}/{branch}/{indexFile}");
            }
        }
        Exception? last = null;
        foreach (var url in candidates)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("RomExtractor-ABK");
                using var resp = await SendRoutedAsync(request, HttpCompletionOption.ResponseContentRead, true, ct);
                if (!resp.IsSuccessStatusCode) continue;
                var json = await resp.Content.ReadAsStringAsync(ct);
                var catalog = JsonSerializer.Deserialize<GhModuleCatalog>(json, JsonOpts);
                if (catalog is not null && catalog.Modules.Count > 0)
                {
                    return catalog;
                }
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }
        throw last ?? new Exception("未找到 abk-modules.json（仓库不存在或格式不正确）");
    }

    /// <summary>拉取 ABK 模块仓库的 module.conf（仓库根，main/master 分支或直链），解析为模块元数据。
    /// 与 ABK App 的 fetchExternalModuleMetadata + parseExternalModuleConf 行为一致。</summary>
    public static async Task<GhModuleConf> FetchModuleConfAsync(string repoUrl, CancellationToken ct)
    {
        const string confFile = "module.conf";
        var clean = repoUrl.Trim().TrimEnd('/');
        var candidates = new List<string>();
        if (clean.EndsWith(confFile, StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(clean);
        }
        else
        {
            var m = System.Text.RegularExpressions.Regex.Match(clean,
                @"github\.com/([^/]+)/([^/]+)/?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success)
            {
                throw new Exception("模块仓库 URL 需为 GitHub 仓库地址（https://github.com/{owner}/{repo}）或 module.conf 直链");
            }
            var owner = m.Groups[1].Value;
            var repo = m.Groups[2].Value.TrimEnd('.');
            foreach (var branch in new[] { "main", "master" })
            {
                candidates.Add($"https://raw.githubusercontent.com/{owner}/{repo}/{branch}/{confFile}");
            }
        }
        Exception? last = null;
        foreach (var url in candidates)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("RomExtractor-ABK");
                using var resp = await SendRoutedAsync(request, HttpCompletionOption.ResponseContentRead, true, ct);
                if (!resp.IsSuccessStatusCode) continue;
                var body = await resp.Content.ReadAsStringAsync(ct);
                try
                {
                    return ParseModuleConf(body);
                }
                catch (Exception ex)
                {
                    last = ex;
                    continue;
                }
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }
        throw last ?? new Exception("未找到 module.conf（仓库不存在或格式不正确）");
    }

    /// <summary>解析 module.conf（对齐 App parseExternalModuleConf / parseModuleSetChildren）。</summary>
    public static GhModuleConf ParseModuleConf(string body)
    {
        var v = ParseShellConf(body);
        string Get(string key) => v.TryGetValue(key, out var val) ? val : "";
        var kind = NormalizeModuleKind(Get("ABK_MODULE_KIND"));
        var isSet = kind == "module_set";
        var name = (isSet ? Get("ABK_MODULE_SET_NAME") : Get("ABK_MODULE_NAME")).Trim();
        if (name.Length == 0)
        {
            throw new Exception("module.conf 缺少名称（ABK_MODULE_SET_NAME / ABK_MODULE_NAME）");
        }
        var supported = SplitStages(Get("ABK_MODULE_SUPPORTED_STAGES"), new[] { "after_patch", "before_build" });
        var defaultStage = NormalizeModuleStage(Get("ABK_MODULE_DEFAULT_STAGE"));
        if (!supported.Contains(defaultStage)) defaultStage = supported[0];
        var recommendedRaw = new[] {
            "ABK_MODULE_RECOMMENDED_STAGES", "ABK_MODULE_RECOMMEND_STAGES",
            "ABK_MODULE_RECOMMENDED_STAGE", "ABK_MODULE_RECOMMEND_STAGE", "ABK_MODULE_RECOMMEND",
            "ABK_MODULE_DEFAULT_STAGE", "ABK_MODULE_STAGE"
        }.Select(Get).FirstOrDefault(s => s.Length > 0) ?? "";
        var recommended = SplitStages(recommendedRaw, new[] { defaultStage })
            .Where(supported.Contains).Distinct().ToList();
        if (recommended.Count == 0) recommended.Add(defaultStage);
        var children = isSet ? ParseSetChildren(Get("ABK_MODULE_SET_ITEMS")) : new List<GhModuleSetChild>();
        if (isSet && children.Count == 0)
        {
            throw new Exception("module.conf 为模块集但 ABK_MODULE_SET_ITEMS 为空");
        }
        return new GhModuleConf
        {
            Name = name,
            Version = (isSet ? Get("ABK_MODULE_SET_VERSION") : Get("ABK_MODULE_VERSION")).Trim(),
            Description = (isSet ? Get("ABK_MODULE_SET_DESCRIPTION") : Get("ABK_MODULE_DESCRIPTION")).Trim(),
            Kind = kind,
            ModuleSetId = Get("ABK_MODULE_SET_ID").Trim(),
            SupportedStages = supported,
            DefaultStage = defaultStage,
            RecommendedStages = recommended,
            Children = children
        };
    }

    private static string NormalizeModuleStage(string stage)
    {
        var s = stage.Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        return s is "before_build" or "befor_build" ? "before_build" : "after_patch";
    }

    private static string NormalizeModuleKind(string kind)
    {
        var k = kind.Trim().ToLowerInvariant();
        return k is "module_set" or "set" or "module-set" or "moduleset" ? "module_set" : "module";
    }

    private static List<string> SplitStages(string? raw, string[] fallback)
    {
        if (raw is null) return fallback.ToList();
        var list = raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeModuleStage).Distinct().ToList();
        return list.Count > 0 ? list : fallback.ToList();
    }

    private static List<GhModuleSetChild> ParseSetChildren(string raw)
    {
        var result = new List<GhModuleSetChild>();
        foreach (var line in raw.Split('\n'))
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith("#")) continue;
            var parts = t.Split('|');
            if (parts.Length < 6) continue;
            var id = parts[0].Trim();
            var name = parts[1].Trim();
            var description = parts[2].Trim();
            var repoUrl = parts[3].Trim();
            if (id.Length == 0 || name.Length == 0 || repoUrl.Length == 0) continue;
            var supported = parts[4].Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => NormalizeModuleStage(p.Trim()))
                .Where(s => s is "after_patch" or "before_build")
                .Distinct().ToList();
            if (supported.Count == 0) supported.Add("after_patch");
            var defaultStage = parts.Length > 5 ? NormalizeModuleStage(parts[5]) : "after_patch";
            if (!supported.Contains(defaultStage)) defaultStage = supported[0];
            var recommended = parts.Length > 6
                ? parts[6].Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => NormalizeModuleStage(p.Trim()))
                    .Where(supported.Contains).Distinct().ToList()
                : new List<string>();
            if (recommended.Count == 0) recommended.Add(defaultStage);
            if (result.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))) continue;
            result.Add(new GhModuleSetChild
            {
                Id = id,
                Name = name,
                Description = description,
                RepoUrl = repoUrl,
                SupportedStages = supported,
                DefaultStage = defaultStage,
                RecommendedStages = recommended,
                GroupRole = parts.Length > 7 ? parts[7].Trim() : ""
            });
        }
        return result;
    }

    private static Dictionary<string, string> ParseShellConf(string body)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = body.Split('\n');
        var i = 0;
        while (i < lines.Length)
        {
            var clean = BeforeChar(lines[i], '#').Trim();
            if (clean.Length == 0 || !clean.Contains('='))
            {
                i++;
                continue;
            }
            var key = BeforeChar(clean, '=').Trim();
            var value = AfterChar(clean, '=').Trim();
            if (key.Length == 0)
            {
                i++;
                continue;
            }
            if ((value == "'" || value == "\"") && i + 1 < lines.Length)
            {
                var quote = value;
                var collected = new List<string>();
                i++;
                while (i < lines.Length)
                {
                    var rawLine = lines[i];
                    if (rawLine.Trim() == quote) break;
                    collected.Add(rawLine);
                    i++;
                }
                value = string.Join("\n", collected);
            }
            else
            {
                value = TrimShellQuotes(value);
            }
            result[key] = value;
            i++;
        }
        return result;
    }

    private static string TrimShellQuotes(string value)
    {
        var clean = value.Trim();
        if (clean.Length >= 2 &&
            ((clean[0] == '"' && clean[^1] == '"') || (clean[0] == '\'' && clean[^1] == '\'')))
        {
            return clean.Substring(1, clean.Length - 2);
        }
        return clean;
    }

    private static string BeforeChar(string s, char c)
    {
        var idx = s.IndexOf(c);
        return idx < 0 ? s : s.Substring(0, idx);
    }

    private static string AfterChar(string s, char c)
    {
        var idx = s.IndexOf(c);
        return idx < 0 ? "" : s.Substring(idx + 1);
    }

    /// <summary>解析 GitHub 产物 archive_download_url 的 302 重定向，返回实际下载地址（Azure Blob）。</summary>
    public static async Task<string> ResolveArtifactRedirectUrlAsync(HttpClient c, string url, CancellationToken ct)
    {
        var ghClient = _artifactProbe;
        using var ghReq = new HttpRequestMessage(HttpMethod.Get, url);
        ghReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _currentToken);
        ghReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        ghReq.Headers.UserAgent.ParseAdd("RomExtractor-ABK");

        using var ghResp = await ghClient.SendAsync(ghReq, HttpCompletionOption.ResponseHeadersRead, ct);
        if (ghResp.StatusCode == System.Net.HttpStatusCode.OK)
            return url;
        if (ghResp.StatusCode is System.Net.HttpStatusCode.Redirect or System.Net.HttpStatusCode.MovedPermanently
            && ghResp.Headers.Location is { } loc)
            return loc.ToString();
        throw new Exception($"GitHub 返回 {(int)ghResp.StatusCode}，无法解析产物下载地址");
    }

    /// <summary>流式下载（artifacts 等），progress 上报 (已下载, 总大小)。
    /// GitHub 产物 archive_download_url 会 302 重定向到 Azure Blob Storage，
    /// 不能把 Authorization header 带到重定向地址，否则 Azure 返回 403。
    /// 策略：第一次请求用 noRedirect client + auth 拿到 Location，
    /// 第二次请求用干净 client（无 auth，允许重定向）直接下载文件。</summary>
    public static async Task DownloadFileAsync(HttpClient c, string url, string dest,
        IProgress<(long Got, long Total)>? progress, CancellationToken ct)
    {
        // 统一写到 .part 临时文件、完成后原子改名：中断不会留下与完整文件无法区分的残缺包
        var tmp = dest + ".part";
        try
        {
            // === 第一步：带 auth + 禁用重定向，拿到 GitHub 的 Location URL ===
            string? redirectUrl = null;
            {
                var ghClient = _artifactProbe;
                using var ghReq = new HttpRequestMessage(HttpMethod.Get, url);
                ghReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _currentToken);
                ghReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                ghReq.Headers.UserAgent.ParseAdd("RomExtractor-ABK");

                using var ghResp = await ghClient.SendAsync(ghReq, HttpCompletionOption.ResponseHeadersRead, ct);
                var ghStatus = ghResp.StatusCode;
                redirectUrl = ghResp.Headers.Location?.ToString();
                var ghBody = await ghResp.Content.ReadAsStringAsync(ct);

                if (ghStatus == System.Net.HttpStatusCode.OK)
                {
                    // 直接200返回 — 直接读取当前响应流（已带 auth，无需重新请求）
                    var total = ghResp.Content.Headers.ContentLength ?? 0;
                    await using (var fs = File.Create(tmp))
                    await using (var ns = await ghResp.Content.ReadAsStreamAsync(ct))
                    {
                        var buf2 = new byte[1 << 20];
                        long got2 = 0;
                        int n2;
                        while ((n2 = await ns.ReadAsync(buf2, ct)) > 0)
                        {
                            await fs.WriteAsync(buf2.AsMemory(0, n2), ct);
                            got2 += n2;
                            progress?.Report((got2, total));
                        }
                    }
                    IncompleteFileMove(tmp, dest);
                    return;
                }
                if (ghStatus == System.Net.HttpStatusCode.Forbidden)
                {
                    throw new Exception($"GitHub 返回 403: {ghBody}");
                }
                if (ghStatus == System.Net.HttpStatusCode.Unauthorized)
                {
                    throw new Exception($"GitHub 返回 401: {ghBody}");
                }
                if (ghStatus != System.Net.HttpStatusCode.Redirect
                    && ghStatus != System.Net.HttpStatusCode.MovedPermanently)
                {
                    throw new Exception($"GitHub 返回非预期状态码 {(int)ghStatus}: {ghBody}");
                }
            }

            if (string.IsNullOrEmpty(redirectUrl))
            {
                throw new Exception("GitHub 返回重定向但未提供 Location URL");
            }

            // === 第二步：用干净的 client（无 auth，允许自动重定向）下载文件 ===
            // （创建时已设 Timeout=无限，产物动辄几百 MB，超时会把读到一半的响应流掐断）
            var dlClient = _artifactDownload;
            using var dlResp = await dlClient.GetAsync(redirectUrl, HttpCompletionOption.ResponseHeadersRead, ct);

            if (!dlResp.IsSuccessStatusCode)
            {
                var errBody = await dlResp.Content.ReadAsStringAsync(ct);
                throw new Exception($"下载失败 HTTP {(int)dlResp.StatusCode}: {errBody}");
            }

            var dlTotal = dlResp.Content.Headers.ContentLength ?? 0L;
            await using (var dlFs = File.Create(tmp))
            await using (var dlStream = await dlResp.Content.ReadAsStreamAsync(ct))
            {
                var buf = new byte[1 << 20];
                long got = 0;
                int n;
                while ((n = await dlStream.ReadAsync(buf, ct)) > 0)
                {
                    await dlFs.WriteAsync(buf.AsMemory(0, n), ct);
                    got += n;
                    progress?.Report((got, dlTotal));
                }
            }
            IncompleteFileMove(tmp, dest);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>下载产物落盘收尾：.part 临时文件原子改名成最终文件（overwrite 走 MoveFileEx 原子替换）。</summary>
    private static void IncompleteFileMove(string tmp, string dest)
    {
        File.Move(tmp, dest, overwrite: true);
    }
}
