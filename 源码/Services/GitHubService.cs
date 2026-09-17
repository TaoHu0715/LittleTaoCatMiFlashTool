using System.IO.Compression;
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
    // 直连 GitHub（禁用系统代理）：实测系统代理 127.0.0.1:10808 的 SSL 隧道已坏，
    // 而 UseProxy=false 直连 github.com 正常（404/200）。交给系统默认代理会连不上。
    private static readonly HttpClient _http = CreateDirectHttpClient();
    private static readonly HttpClient _httpDeviceFlow = CreateDirectHttpClient();
    private static readonly HttpClient _httpWithProxy = CreateProxyHttpClient();

    private static HttpClient CreateDirectHttpClient()
    {
        var handler = new HttpClientHandler { UseProxy = false };
        var c = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com"), Timeout = TimeSpan.FromSeconds(45) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("RomExtractor-ABK");
        return c;
    }

    private static HttpClient CreateProxyHttpClient()
    {
        var handler = new HttpClientHandler { UseProxy = true };
        var c = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com"), Timeout = TimeSpan.FromSeconds(45) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("RomExtractor-ABK");
        return c;
    }

    /// <summary>先试系统代理、失败回退直连。</summary>
    private static async Task<HttpResponseMessage> SendWithProxyFallbackAsync(HttpRequestMessage req, CancellationToken ct)
    {
        try
        {
            using var proxyReq = CloneRequest(req);
            var resp = await _httpWithProxy.SendAsync(proxyReq, ct);
            if (resp.IsSuccessStatusCode) return resp;
            resp.Dispose();
        }
        catch { }
        using var directReq = CloneRequest(req);
        return await _http.SendAsync(directReq, ct);
    }

    /// <summary>带 ResponseHeadersRead 的代理回退（用于流式读取日志）。</summary>
    private static async Task<HttpResponseMessage> SendWithProxyFallbackAsync(HttpRequestMessage req, HttpCompletionOption option, CancellationToken ct)
    {
        try
        {
            using var proxyReq = CloneRequest(req);
            var resp = await _httpWithProxy.SendAsync(proxyReq, option, ct);
            if (resp.IsSuccessStatusCode) return resp;
            resp.Dispose();
        }
        catch { }
        using var directReq = CloneRequest(req);
        return await _http.SendAsync(directReq, option, ct);
    }

    private static HttpRequestMessage CloneRequest(HttpRequestMessage req)
    {
        // 确保 URI 是绝对的（_httpWithProxy 有 BaseAddress，相对 URI 也行，
        // 但 Clone 出来的 req 可能已经解析过，稳妥起见统一处理）
        var uri = req.RequestUri!.IsAbsoluteUri
            ? req.RequestUri
            : new Uri(new Uri("https://api.github.com"), req.RequestUri);
        var clone = new HttpRequestMessage(req.Method, uri);
        foreach (var h in req.Headers)
            clone.Headers.TryAddWithoutValidation(h.Key, h.Value);
        if (req.Content is not null)
        {
            var body = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            clone.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        }
        return clone;
    }

    public const string UpstreamOwner = "xingguangcuican6666";
    public const string UpstreamRepo = "ABK";
    public const string WorkflowFile = "kernel-custom.yml";
    public const string DefaultBranch = "dev";

    /// <summary>运行列表覆盖的自定义内核构建 workflow（kernel-custom + OnePlus custom）。</summary>
    public static readonly string[] CustomWorkflowFiles = { "kernel-custom.yml", "oneplus-custom.yml" };

    /// <summary>ABK 官方 OAuth App client_id（Device Flow 公开参数，同 ABK App）。</summary>
    public const string ClientId = "Ov23li8skGo6AFPBeSTh";

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = null };

    private static bool _deviceFlowHeadersInitialized = false;

    private static void EnsureDeviceFlowHeaders()
    {
        if (!_deviceFlowHeadersInitialized)
        {
            _httpDeviceFlow.Timeout = TimeSpan.FromMinutes(1);
            _httpDeviceFlow.DefaultRequestHeaders.UserAgent.ParseAdd("RomExtractor-ABK");
            _httpDeviceFlow.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            _deviceFlowHeadersInitialized = true;
        }
    }

    // ---------- Device Flow ----------

    public sealed record DeviceFlowCode(string DeviceCode, string UserCode, string VerifyUri, int ExpiresIn, int Interval);

    public static async Task<DeviceFlowCode> RequestDeviceCodeAsync(CancellationToken ct)
    {
        EnsureDeviceFlowHeaders();
        using var resp = await _httpDeviceFlow.PostAsync("https://github.com/login/device/code",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["scope"] = "repo workflow write:packages"
            }), ct);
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
        EnsureDeviceFlowHeaders();
        using var resp = await _httpDeviceFlow.PostAsync("https://github.com/login/oauth/access_token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["device_code"] = deviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
            }), ct);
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
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _currentToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd("RomExtractor-ABK");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        return request;
    }

    private static async Task<T?> GetJson<T>(HttpClient c, string url, CancellationToken ct)
    {
        using var request = CreateApiRequest(url);
        using var resp = await c.SendAsync(request, ct);
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<T>(text, JsonOpts);
    }

    public static Task<GhUser?> GetUserAsync(HttpClient c, CancellationToken ct)
        => GetJson<GhUser>(c, "/user", ct);

    /// <summary>检查自己的 fork 是否存在。true=存在，false=未 fork。</summary>
    public static async Task<bool> ForkExistsAsync(HttpClient c, string login, CancellationToken ct)
    {
        using var request = CreateApiRequest($"/repos/{login}/{UpstreamRepo}");
        using var resp = await c.SendAsync(request, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
        resp.EnsureSuccessStatusCode();
        return true;
    }

    /// <summary>创建 fork（GitHub 异步执行，可能需要几分钟）。</summary>
    public static async Task ForkAsync(HttpClient c, CancellationToken ct)
    {
        using var req = CreateApiRequest($"/repos/{UpstreamOwner}/{UpstreamRepo}/forks", HttpMethod.Post);
        using var resp = await c.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>把上游 dev 分支合并进自己的 fork。</summary>
    public static async Task<(int status, string body)> SyncUpstreamAsync(HttpClient c, string login, CancellationToken ct)
    {
        using var req = CreateApiRequest($"/repos/{login}/{UpstreamRepo}/merge-upstream", HttpMethod.Post);
        req.Content = new StringContent("{\"branch\":\"" + DefaultBranch + "\"}", Encoding.UTF8, "application/json");
        using var resp = await c.SendAsync(req, ct);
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
            using var resp = await c.SendAsync(request, ct);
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

    /// <summary>触发 kernel-custom 工作流。inputs 值全部转字符串（GitHub 要求）。</summary>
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
        using var resp = await c.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
    }

    private static readonly Dictionary<string, long> _workflowIds = new();

    /// <summary>解析指定 workflow 文件的工作流 ID（改名/改路径也稳定），失败返回 0（退回按文件名过滤）。</summary>
    public static async Task<long> ResolveWorkflowIdAsync(HttpClient c, string login, string workflowFile, CancellationToken ct)
    {
        if (_workflowIds.TryGetValue(workflowFile, out var cached) && cached > 0) return cached;
        try
        {
            using var request = CreateApiRequest($"/repos/{login}/{UpstreamRepo}/actions/workflows/{workflowFile}");
            using var resp = await SendWithProxyFallbackAsync(request, ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("id", out var id))
            {
                var wfId = id.GetInt64();
                _workflowIds[workflowFile] = wfId;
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
            page++;
        }
        return runs;
    }

    /// <summary>列出全部自定义内核构建 workflow（kernel-custom、oneplus-custom 等）的运行，合并去重，
    /// 按创建时间倒序。用 workflow_id 过滤（稳定）；拿不到 ID 时退回 workflow 文件名过滤。
    /// 并行拉取两个 workflow，使用代理回退避免国内直连 GitHub 失败。</summary>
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
            using var resp = await c.SendAsync(request, ct);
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
            using (var resp = await c.SendAsync(request, ct))
            {
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                releaseId = doc.RootElement.TryGetProperty("id", out var id) ? id.GetInt64() : 0;
            }
            if (releaseId <= 0) return null;

            string assetUrl = "";
            using (var request = CreateApiRequest($"/repos/{login}/{UpstreamRepo}/releases/{releaseId}/assets?per_page=100"))
            using (var resp = await c.SendAsync(request, ct))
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
            using var resp2 = await c.SendAsync(req, ct);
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
                using var resp = await _http.SendAsync(request, ct);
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
                using var resp = await _http.SendAsync(request, ct);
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
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var ghClient = new HttpClient(handler);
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
        // === 第一步：带 auth + 禁用重定向，拿到 GitHub 的 Location URL ===
        string? redirectUrl = null;
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var ghClient = new HttpClient(handler);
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
                await using var fs = File.Create(dest);
                await using var ns = await ghResp.Content.ReadAsStreamAsync(ct);
                var buf2 = new byte[1 << 20];
                long got2 = 0;
                int n2;
                while ((n2 = await ns.ReadAsync(buf2, ct)) > 0)
                {
                    await fs.WriteAsync(buf2.AsMemory(0, n2), ct);
                    got2 += n2;
                    progress?.Report((got2, total));
                }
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
        using var dlClient = new HttpClient(new HttpClientHandler { UseProxy = false });
        dlClient.DefaultRequestHeaders.UserAgent.ParseAdd("RomExtractor/1.0");
        using var dlResp = await dlClient.GetAsync(redirectUrl, HttpCompletionOption.ResponseHeadersRead, ct);

        if (!dlResp.IsSuccessStatusCode)
        {
            var errBody = await dlResp.Content.ReadAsStringAsync(ct);
            throw new Exception($"下载失败 HTTP {(int)dlResp.StatusCode}: {errBody}");
        }

        var dlTotal = dlResp.Content.Headers.ContentLength ?? 0L;
        await using var dlFs = File.Create(dest);
        await using var dlStream = await dlResp.Content.ReadAsStreamAsync(ct);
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
}
