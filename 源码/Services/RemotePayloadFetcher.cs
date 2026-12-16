using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace RomExtractor.Services;

/// <summary>
/// 链接提取的「免整包下载」入口：远端 zip 里只读 payload 清单来列分区；
/// 提取时只把所选分区的数据区间落到本地稀疏 payload.bin，再交给 payload-dumper-go。
/// 任何一环不成立都返回 null，调用方回退成原来的整包下载。
/// </summary>
public static class RemotePayloadFetcher
{
    /// <summary>线刷包（tgz/gz）里没有 payload.bin，不必尝试。</summary>
    public static bool CanTryFastPath(string url)
    {
        var path = url.Split('?')[0].Split('#')[0].ToLowerInvariant();
        return !path.EndsWith(".tgz") && !path.EndsWith(".tar.gz") && !path.EndsWith(".gz");
    }

    internal sealed record Opened(IRandomAccessSource Source, PayloadIndex Index);

    /// <returns>Opened 非 null 时可继续；null 时看 DefinitiveNoPayload 判断是否值得回退整包。</returns>
    internal static async Task<(Opened? Opened, bool DefinitiveNoPayload)> OpenAsync(
        string url, Action<string> log, CancellationToken ct)
    {
        var raw = await HttpRangeSource.OpenAsync(url, log, ct);
        if (raw is null) return (null, false);
        try
        {
            var (entry, isZip) = await RemoteZip.FindPayloadExAsync(raw, log, ct);
            if (entry is null)
            {
                // 确认是 zip 但里面没有 payload.bin：整包下载后同样解不出 payload，属确定性失败。
                // 其余情况（非 zip、Range 不支持、payload 压缩存储）下载整包还有救，不置位。
                raw.Dispose();
                return (null, isZip);
            }
            if (entry.Entry.Method != 0)
            {
                log($"[!] zip 内 payload.bin 是压缩存储（method={entry.Entry.Method}），回退整包下载");
                raw.Dispose();
                return (null, false);
            }

            // payload 在 zip 里不从 0 开始：后续全部按 payload 内部偏移处理
            var payload = new WindowSource(raw, entry.DataOffset, entry.Entry.UncompressedSize, ownsInner: true);
            var index = await PayloadFormat.ReadIndexAsync(payload, log, ct);
            if (index is null) { payload.Dispose(); return (null, false); }
            return (new Opened(payload, index), false);
        }
        catch
        {
            raw.Dispose();
            throw;
        }
    }

    /// <summary>只读远端清单列分区（不下载整包）；不支持或失败返回 null。</summary>
    public static async Task<List<FirmwareExtractor.PartInfo>?> TryListAsync(string url, Action<string> log, CancellationToken ct)
        => (await TryListExAsync(url, log, ct)).Parts;

    /// <summary>同 <see cref="TryListAsync"/>，另返回 <c>DefinitiveNoPayload</c>：
    /// true 表示已确认该包不含 payload.bin（是 zip 但没有），下载整包也无济于事。</summary>
    public static async Task<(List<FirmwareExtractor.PartInfo>? Parts, bool DefinitiveNoPayload)> TryListExAsync(
        string url, Action<string> log, CancellationToken ct)
    {
        if (!CanTryFastPath(url)) return (null, false);
        var (opened, definitive) = await OpenAsync(url, log, ct);
        if (opened is null) return (null, definitive);
        using var src = opened.Source;
        var parts = opened.Index.Partitions
            .Select(p => new FirmwareExtractor.PartInfo(p.Name, PayloadFormat.FormatSize(p.Size)))
            .ToList();
        return (parts.Count > 0 ? parts : null, false);
    }

    /// <summary>
    /// 镜像测速排序：并发探测各镜像，读「文件深处」一段估算真实吞吐，快的排前面。
    /// 实测很关键的两点：1) 小米各镜像差别巨大（bigota/hugeota 有的直接 403）；
    /// 2) 只读文件头会误判 —— 头部在 CDN 缓存里很快（bigota 964KB/s），
    ///    payload 深处才是真实速度（bigota 27KB/s、cdnorg 103KB/s、阿里 OSS 491KB/s）。
    /// 失败/太慢的排后面，不丢弃，留作兜底。
    /// </summary>
    public static async Task<List<string>> RankMirrorsAsync(
        IReadOnlyList<string> mirrors, Action<string> log, CancellationToken ct, string? preferredHost = null)
    {
        if (mirrors.Count <= 1) return mirrors.ToList();

        var results = await Task.WhenAll(mirrors.Select(Probe));
        var ordered = results
            .OrderBy(r => IsPreferredHost(r.Url) ? 0 : 1)
            .ThenByDescending(r => r.Kbps)
            .ToList();
        log("[*] 镜像探测（深处 256KB 实测）：" + string.Join("  ", ordered
            .Select(r => $"{(IsPreferredHost(r.Url) ? "首选 " : "")}{(r.Kbps <= 0 ? $"{HostOf(r.Url)}=不可用" : $"{HostOf(r.Url)}={r.Kbps:0}KB/s")}")));
        return ordered.Select(r => r.Url).ToList();

        bool IsPreferredHost(string url)
        {
            if (string.IsNullOrWhiteSpace(preferredHost) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return false;
            return string.Equals(uri.Host, preferredHost, StringComparison.OrdinalIgnoreCase);
        }

        async Task<(string Url, double Kbps)> Probe(string url)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));   // 8 秒还读不完 256KB（<32KB/s）就当不可用
            try
            {
                using var src = await HttpRangeSource.OpenAsync(url, _ => { }, cts.Token);
                if (src is null) return (url, 0);

                const int take = 256 * 1024;
                var offset = src.Length > take * 4 ? src.Length * 3 / 4 : 0;   // 取 3/4 处，代表真实取数位置
                var sw = Stopwatch.StartNew();
                var data = await src.ReadAsync(offset, (int)Math.Min(take, src.Length - offset), cts.Token);
                var secs = sw.Elapsed.TotalSeconds;
                return (url, secs <= 0 ? 0 : data.Length / 1024.0 / secs);
            }
            catch
            {
                if (ct.IsCancellationRequested) throw;   // 用户取消要往上抛
                return (url, 0);
            }
        }
    }

    private static string HostOf(string url)
    {
        try { return new Uri(url).Host; } catch { return url; }
    }

    /// <summary>确保本地稀疏 payload.bin 含所选分区的数据，返回其路径；失败返回 null。</summary>
    public static async Task<string?> TryMaterializeAsync(string url, string cacheDir, IReadOnlyList<string> selected,
        Action<string> log, Action<int>? progress, CancellationToken ct)
    {
        if (!CanTryFastPath(url)) return null;
        var (opened, _) = await OpenAsync(url, log, ct);
        if (opened is null) return null;
        using var src = opened.Source;

        return await TryMaterializeAsync(opened.Source, opened.Index, url, cacheDir, selected, log, progress, ct);
    }

    /// <summary>使用已打开并缓存的远端 payload，避免重新建立 Range 连接和重复读取清单。</summary>
    public static async Task<string?> TryMaterializeAsync(IRandomAccessSource source, PayloadIndex index,
        string sourceUrl, string cacheDir, IReadOnlyList<string> selected,
        Action<string> log, Action<int>? progress, CancellationToken ct)
    {
        var url = sourceUrl;

        var dir = Path.Combine(cacheDir, "remote_" + ShortHash(url));
        Directory.CreateDirectory(dir);
        var payloadPath = Path.Combine(dir, "payload.bin");
        var rangesPath = payloadPath + ".ranges.json";
        try { File.WriteAllText(Path.Combine(dir, "source.txt"), url); } catch { }

        var ok = await SparsePayloadWriter.EnsureAsync(source, index, selected, payloadPath, rangesPath, log, progress, ct);
        return ok ? payloadPath : null;
    }

    private static string ShortHash(string s)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(s));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }
}
