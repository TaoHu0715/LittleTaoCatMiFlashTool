using System.Diagnostics;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>
/// 解析 xiaomirom 下载页里的镜像直链，并下载 ROM 包。不依赖 romx。
/// 镜像直链藏在 onclick="window.open('<url>', ...)" 中。
/// 系统代理不可用时自动回退直连。
/// </summary>
public static class RomUrlTools
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";

    public static bool IsDirectFile(string url) =>
        Regex.IsMatch(url, @"\.(zip|tgz|tar\.gz|bin|img)(\?|#|$)", RegexOptions.IgnoreCase);

    private static HttpClient MakeClient(bool useProxy, TimeSpan? timeout = null)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            UseProxy = useProxy
        };
        var http = new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(40) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        http.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");
        return http;
    }

    /// <summary>给定下载页 URL（或直链），返回镜像直链列表。
    /// <paramref name="wantRecovery"/> 为 true 时只保留卡刷包（.zip），
    /// 为 false 时只保留线刷包（.tgz / .tar.gz），null 则不过滤。</summary>
    public static async Task<List<string>> ResolveMirrorsAsync(
        string url, Action<string> log, CancellationToken ct, bool? wantRecovery = null)
    {
        if (IsDirectFile(url)) return new List<string> { url };

        log("[*] 解析 ROM 页面镜像直链…");
        var html = await HttpGetStringAsync(url, ct);
        if (html is null) { log("[-] 页面获取失败（可能被 Cloudflare/限流拦截）"); return new List<string>(); }

        var all = new List<string>();
        foreach (Match m in Regex.Matches(html, @"window\.open\(\s*'(https?://[^']+)'"))
            all.Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(html, @"window\.open\(\s*""(https?://[^""]+)"""))
            all.Add(m.Groups[1].Value);

        var distinct = all.Distinct().ToList();
        var files = distinct.Where(IsDirectFile).ToList();
        if (wantRecovery is bool rec)
        {
            files = files.Where(f => IsRecoveryPackage(f) == rec).ToList();
        }
        var result = files.Count > 0 ? files : (wantRecovery is null ? distinct : files);
        log($"[+] 解析到 {result.Count} 个{(wantRecovery is bool r2 ? (r2 ? "卡刷" : "线刷") : "")}镜像直链");
        return result;
    }

    /// <summary>卡刷包（.zip，ota_full）为 true；线刷包（.tgz，images）为 false。</summary>
    private static bool IsRecoveryPackage(string url)
    {
        var path = url;
        var q = path.IndexOfAny(new[] { '?', '#' });
        if (q >= 0) path = path[..q];
        return path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>下载到 destFile，输出 [prog]/[spd] 进度行。代理不可用自动回退直连。</summary>
    public static async Task<bool> DownloadAsync(string url, string destFile, Action<string> log, CancellationToken ct)
    {
        try
        {
            return await DownloadOnceAsync(url, destFile, log, useProxy: true, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException)
        {
            log("[!] 代理不可用，改用直连重试…");
            try { return await DownloadOnceAsync(url, destFile, log, useProxy: false, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log($"[-] 下载失败: {ex.Message}"); return false; }
        }
        catch (Exception ex)
        {
            log($"[-] 下载失败: {ex.Message}");
            return false;
        }
    }

    private static async Task<bool> DownloadOnceAsync(string url, string destFile, Action<string> log, bool useProxy, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(destFile);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var http = MakeClient(useProxy, Timeout.InfiniteTimeSpan);
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? -1;
        log($"[*] 下载中: {url}（{(total > 0 ? (total / 1024.0 / 1024.0).ToString("0.0") + " MB" : "大小未知")}）");

        using var src = await resp.Content.ReadAsStreamAsync(ct);
        using var dst = File.Create(destFile);
        var buf = new byte[1 << 20];
        long read = 0;
        var sw = Stopwatch.StartNew();
        long lastMs = 0;
        int n;
        while ((n = await src.ReadAsync(buf, ct)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            read += n;
            if (total > 0) log($"[prog]{(int)(read * 100 / total)}");
            if (sw.ElapsedMilliseconds - lastMs >= 800)
            {
                lastMs = sw.ElapsedMilliseconds;
                var mbps = read / 1024.0 / 1024.0 / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                log($"[spd]{mbps:0.0}");
            }
        }
        log("[+] 下载完成");
        return true;
    }

    private static async Task<string?> HttpGetStringAsync(string url, CancellationToken ct)
    {
        try
        {
            using var http = MakeClient(useProxy: true);
            using var resp = await http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException)
        {
            try
            {
                using var http = MakeClient(useProxy: false);
                using var resp = await http.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) return null;
                return await resp.Content.ReadAsStringAsync(ct);
            }
            catch { return null; }
        }
        catch { return null; }
    }
}
