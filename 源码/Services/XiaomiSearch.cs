using System.Text;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>版本类型。</summary>
public enum VersionType
{
    /// <summary>稳定版</summary>
    Stable,
    /// <summary>开发版/周更</summary>
    Dev,
    /// <summary>未知</summary>
    Unknown
}

/// <summary>单个可下载版本。</summary>
public sealed class RomVersion
{
    public string Version { get; set; }
    public string DlUrl { get; set; }
    public bool IsRecovery { get; set; }
    public VersionType Type { get; set; }

    /// <summary>供 UI 显示：recovery=卡刷 / fastboot=线刷。</summary>
    public string Kind => IsRecovery ? "recovery" : "fastboot";

    public RomVersion(string version, string dlUrl, bool isRecovery, VersionType type)
    {
        Version = version;
        DlUrl = dlUrl;
        IsRecovery = isRecovery;
        Type = type;
    }
}

/// <summary>
/// 原生复刻 romx links 的固件搜索，不依赖 romx.exe。
/// 数据源：xiaomirom
///   1) cn/sitemap.xml → 全部 /rom/&lt;型号&gt;-&lt;代号&gt;-&lt;地区&gt;-fastboot-recovery-rom/ 索引（缓存 24h）
///   2) ROM 页 → 版本 + /download/&lt;设备&gt;-&lt;渠道&gt;-&lt;版本&gt;/#&lt;地区&gt;-&lt;类型&gt; 链接
///   3) /download/ 页 → window.open 的 bigota/cdnorg/hugeota/aliyun 镜像（由 RomUrlTools 解析）
/// </summary>
public static class XiaomiSearch
{
    private const string SitemapUrl = "https://xiaomirom.com/cn/sitemap.xml";
    private const string BaseUrl = "https://xiaomirom.com";

    private static readonly string CacheDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RomExtractor", "rom_search");
    private static readonly string CacheFile = Path.Combine(CacheDir, "sitemap_slugs.txt");

    /// <summary>机型索引缓存是否存在（false = 下一次搜索要先抓整个 sitemap 建索引，明显更慢）。</summary>
    public static bool HasIndexCache => File.Exists(CacheFile);

    private static readonly SemaphoreSlim Gate = new(1, 1);

    // 地区 token（出现在 URL 与下载锚点中）
    public static readonly HashSet<string> Regions = new(StringComparer.OrdinalIgnoreCase)
    {
        "china", "global", "europe", "india", "indonesia", "russia", "taiwan", "turkey", "japan", "korea"
    };

    // 共享客户端：搜索页一次会话要抓几十个页面，每请求 new HttpClient 会造成 socket/TIME_WAIT 堆积。
    // 直连/代理各留一条长驻实例（handler 的 UseProxy 不同没法合并）。
    private static readonly HttpClient SysProxyClient = MakeClient(useProxy: true);
    private static readonly HttpClient DirectClient = MakeClient(useProxy: false);

    private static HttpClient MakeClient(bool useProxy)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            UseProxy = useProxy
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
        c.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");
        return c;
    }

    private static async Task<string> FetchAsync(string url, bool useProxy, CancellationToken ct)
    {
        var http = useProxy ? SysProxyClient : DirectClient;
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>取字符串。系统代理不可用（如代理客户端未开）时自动回退直连。</summary>
    private static async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        try
        {
            return await FetchAsync(url, useProxy: true, ct);
        }
        catch (HttpRequestException)
        {
            return await FetchAsync(url, useProxy: false, ct);
        }
    }

    // ---------- 索引 ----------

    /// <summary>获取 sitemap 索引（形如 "xiaomi-15-dada-china" 的 slug，去重）。validHours 内用缓存。</summary>
    public static async Task<List<string>> GetIndexAsync(int validHours, Action<string>? log, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(CacheDir);
            if (File.Exists(CacheFile))
            {
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(CacheFile);
                if (age < TimeSpan.FromHours(validHours))
                {
                    var cached = (await File.ReadAllLinesAsync(CacheFile, ct))
                        .Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                    if (cached.Count > 0)
                    {
                        log?.Invoke($"[*] 使用机型索引缓存（{cached.Count} 项，{age.TotalHours:0.0}h 前）");
                        return cached;
                    }
                }
            }

            log?.Invoke("[*] 正在抓取 xiaomirom sitemap 索引…");
            var xml = await GetStringAsync(SitemapUrl, ct);
            var slugs = Regex.Matches(xml, @"https://xiaomirom\.com/rom/[^<""'\s]+")
                .Select(m => ToSlug(m.Value))
                .Where(s => s is not null)
                .Select(s => s!)
                .Distinct()
                .ToList();
            log?.Invoke($"[+] 索引 {slugs.Count} 个机型");

            if (slugs.Count > 0)
                await File.WriteAllLinesAsync(CacheFile, slugs, ct);
            return slugs;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[-] 索引获取失败: {ex.Message}");
            if (File.Exists(CacheFile))
            {
                log?.Invoke("[!] 使用旧缓存兜底");
                return (await File.ReadAllLinesAsync(CacheFile, ct)).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            }
            return new List<string>();
        }
        finally { Gate.Release(); }
    }

    /// <summary>把 /rom/&lt;mid&gt;-fastboot-recovery-rom/ 转成 slug "&lt;型号&gt;-&lt;代号&gt;-&lt;地区&gt;"。</summary>
    private static string? ToSlug(string url)
    {
        var m = Regex.Match(url, @"/rom/(.+?)/?(?:$|[""'\s])");
        if (!m.Success) return null;
        var mid = m.Groups[1].Value.TrimEnd('/');
        const string tail = "-fastboot-recovery-rom";
        if (!mid.EndsWith(tail, StringComparison.OrdinalIgnoreCase)) return null;
        mid = mid[..^tail.Length];
        var parts = mid.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return null;
        var region = parts[^1];
        if (!Regions.Contains(region)) return null;
        return mid; // models-codename-region
    }

    /// <summary>从 slug 拆出 (型号+代号, 地区)。</summary>
    public static (string model, string region)? Split(string slug)
    {
        var parts = slug.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return null;
        var region = parts[^1];
        if (!Regions.Contains(region)) return null;
        return (string.Join('-', parts[..^1]), region);
    }

    // ---------- 机型匹配 ----------

    /// <summary>归一化查询串：小写、中文品牌替换、去除所有非字母数字。</summary>
    private static string Normalize(string s)
    {
        var lower = (s ?? "").ToLowerInvariant()
            .Replace("红米", "redmi").Replace("小米", "xiaomi").Replace("米", "xiaomi");
        return Regex.Replace(lower, @"[^a-z0-9]", "");
    }

    /// <summary>
    /// 判断型号段是否匹配关键词。把查询与型号都去掉分隔符后做子串匹配，
    /// 天然支持中文连写（"小米15" / "红米k60"）与常见写法。
    /// </summary>
    public static bool ModelMatches(string model, string query)
    {
        var q = Normalize(query);
        if (q.Length == 0) return true;

        // 归一化型号：只把「独立 token」mi 视作 xiaomi（老机型 slug：mi-8-dipper ≡ xiaomi-8），
        // 避免 redmi8 里的子串 "mi8" 被误当成小米（否则搜「小米8」会混入红米8）。
        var parts = model.ToLowerInvariant().Split('-', StringSplitOptions.RemoveEmptyEntries);
        var m = string.Concat(parts.Select(p => p == "mi" ? "xiaomi" : p));
        return m.Contains(q, StringComparison.Ordinal);
    }

    /// <summary>
    /// 搜索相似机型。返回候选 slug（形如 "xiaomi-15-dada"，可喂给 FormatModelName 显示）。
    /// 优先精确匹配地区；不足则跨地区补充。
    /// </summary>
    public static async Task<(List<string> candidates, string selected)> QuickSearchAsync(
        string query, string region, string type, Action<string> log, CancellationToken ct)
    {
        var slugs = await GetIndexAsync(24, log, ct);
        if (slugs.Count == 0) return (new List<string>(), string.Empty);

        var inRegion = new List<string>();
        var otherRegion = new List<string>();
        foreach (var slug in slugs)
        {
            var sp = Split(slug);
            if (sp is null) continue;
            if (!ModelMatches(sp.Value.model, query)) continue;
            if (string.Equals(sp.Value.region, region, StringComparison.OrdinalIgnoreCase))
                inRegion.Add(sp.Value.model);
            else
                otherRegion.Add(sp.Value.model);
        }

        var result = inRegion.Distinct().ToList();
        foreach (var m in otherRegion.Distinct())
            if (!result.Contains(m)) result.Add(m);

        // 短名优先（更可能是用户想要的精确型号）
        result.Sort((a, b) =>
        {
            var c = a.Length.CompareTo(b.Length);
            return c != 0 ? c : string.CompareOrdinal(a, b);
        });

        return (result, result.FirstOrDefault() ?? string.Empty);
    }

    // ---------- ROM 页解析 ----------

    private static readonly Regex DownloadLinkRe =
        new(@"href=[""']?/download/([^""'\s>]+)[""']?", RegexOptions.IgnoreCase);

    /// <summary>
    /// 抓取指定机型+地区的 ROM 页，解析出该地区、该类型（recovery/fastboot）的版本列表。
    /// </summary>
    public static async Task<List<RomVersion>> GetVersionsAsync(
        string model, string region, string type, Action<string> log, CancellationToken ct)
    {
        var wantRecovery = !string.Equals(type, "fastboot", StringComparison.OrdinalIgnoreCase);
        var url = $"{BaseUrl}/rom/{model}-{region}-fastboot-recovery-rom/";
        log($"[*] 抓取 ROM 页: {url}");

        string html;
        try { html = await GetStringAsync(url, ct); }
        catch (Exception ex)
        {
            log($"[-] ROM 页获取失败: {ex.Message}");
            return new List<RomVersion>();
        }

        var list = new List<RomVersion>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in DownloadLinkRe.Matches(html))
        {
            var path = m.Groups[1].Value;                 // 设备-渠道-版本/#地区-类型
            var hashIdx = path.IndexOf('#');
            var anchor = hashIdx >= 0 ? path[(hashIdx + 1)..] : "";
            var cleanPath = hashIdx >= 0 ? path[..hashIdx] : path;
            cleanPath = cleanPath.TrimEnd('/');

            // 锚点 <地区>-<类型>
            var isRecovery = anchor.EndsWith("recovery", StringComparison.OrdinalIgnoreCase);
            var anchorRegion = anchor.Contains('-') ? anchor[..anchor.LastIndexOf('-')] : anchor;
            if (anchorRegion.Length > 0 &&
                !string.Equals(anchorRegion, region, StringComparison.OrdinalIgnoreCase)) continue;
            if (isRecovery != wantRecovery) continue;

            // 版本 = 路径最后一个 '-' 段（版本串不含 '-'）
            var segs = cleanPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var last = segs.Length > 0 ? segs[^1] : cleanPath;
            var dashIdx = last.LastIndexOf('-');
            var version = dashIdx >= 0 ? last[(dashIdx + 1)..] : last;
            if (version.Length == 0) continue;

            // 版本类型：从渠道推断（-stable- 稳定，-weekly-/-dev-/-beta- 开发版）
            var verType = VersionType.Stable;
            if (cleanPath.Contains("-weekly-", StringComparison.OrdinalIgnoreCase) ||
                cleanPath.Contains("-dev-", StringComparison.OrdinalIgnoreCase) ||
                cleanPath.Contains("-beta-", StringComparison.OrdinalIgnoreCase))
            {
                verType = VersionType.Dev;
            }

            var key = version + (isRecovery ? "|r" : "|f");
            if (!seen.Add(key)) continue;

            var dlUrl = $"{BaseUrl}/download/{cleanPath}/";
            list.Add(new RomVersion(version, dlUrl, isRecovery, verType));
        }

        // 最新在前：HyperOS(OS 开头) 整体排在 MIUI(V 开头) 之前，各系列内按版本号降序
        // 优先：稳定版 > 开发版/周更
        list.Sort((a, b) =>
        {
            // 优先按类型：稳定版 > 开发版
            if (a.Type != b.Type)
            {
                return a.Type == VersionType.Stable ? -1 : 1;
            }
            return CompareVersions(a.Version, b.Version);
        });

        log($"[+] 解析到 {list.Count} 个{(wantRecovery ? "卡刷" : "线刷")}版本");
        return list;
    }

    private static readonly Regex DigitsRe = new(@"\d+");

    /// <summary>
    /// 版本家族排序权重（大者在前）：
    /// HyperOS 稳定 4 &gt; HyperOS 开发 3 &gt; MIUI 稳定 2 &gt; MIUI 开发 1 &gt; MIUI 周更(日期号) 0。
    /// </summary>
    private static int VersionFamily(string v)
    {
        var isDev = v.Contains(".DEV", StringComparison.OrdinalIgnoreCase);
        if (v.StartsWith("OS", StringComparison.OrdinalIgnoreCase)) return isDev ? 3 : 4;
        if (v.StartsWith("V", StringComparison.OrdinalIgnoreCase)) return isDev ? 1 : 2;
        return 0;
    }

    /// <summary>按「家族优先 + 数字段降序」比较版本号（负数 = a 更新，排前面）。</summary>
    public static int CompareVersions(string a, string b)
    {
        var fa = VersionFamily(a);
        var fb = VersionFamily(b);
        if (fa != fb) return fb.CompareTo(fa); // OS 系列在前

        var na = DigitsRe.Matches(a).Select(m => long.TryParse(m.Value, out var v) ? v : 0).ToList();
        var nb = DigitsRe.Matches(b).Select(m => long.TryParse(m.Value, out var v) ? v : 0).ToList();
        var n = Math.Max(na.Count, nb.Count);
        for (var i = 0; i < n; i++)
        {
            var x = i < na.Count ? na[i] : 0;
            var y = i < nb.Count ? nb[i] : 0;
            if (x != y) return y.CompareTo(x); // 数字大者在前
        }
        return string.CompareOrdinal(b, a);
    }
}
