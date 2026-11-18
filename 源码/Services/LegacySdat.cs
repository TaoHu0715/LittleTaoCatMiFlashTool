using System.IO.Compression;
using System.Text;

namespace RomExtractor.Services;

/// <summary>
/// 旧版 MIUI 卡刷包（Android 7~9 时代）分区提取：包内没有 payload.bin，而是
/// <c>&lt;分区&gt;.new.dat.br</c>（brotli 压缩的块数据）+ <c>&lt;分区&gt;.transfer.list</c>（块映射表），
/// 外加 boot.img / firmware-update/*.img 这类本来就是完整镜像的条目。
/// 等价于 sdat2img：transfer.list 里的 new 段按顺序消费 .dat 流，按块号写入镜像偏移。
/// 全部按 HTTP Range 从远端 zip 现取，不必下载整包。
/// </summary>
public static class LegacySdat
{
    public const long BlockSize = 4096;

    /// <summary>一个可提取项：要么是完整镜像，要么是 dat + transfer 对。</summary>
    public sealed record LegacyPart(string Name, string Size, ZipEntryInfo? Image, ZipEntryInfo? Data, ZipEntryInfo? Transfer);

    private sealed record TransferList(List<(long Begin, long End)> NewRanges, long MaxEnd);

    /// <summary>读远端 zip 中央目录，识别旧包结构；不是旧包返回空列表。</summary>
    public static async Task<List<LegacyPart>> ListAsync(
        IRandomAccessSource src, Action<string> log, CancellationToken ct)
    {
        var entries = await RemoteZip.ListEntriesAsync(src, log, ct);
        var parts = new List<LegacyPart>();
        if (entries.Count == 0) return parts;

        var byName = new Dictionary<string, ZipEntryInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries) byName[e.Name] = e;

        var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1) sdat 对：<分区>.transfer.list + <分区>.new.dat(.br)
        foreach (var e in entries)
        {
            if (!e.Name.EndsWith(".transfer.list", StringComparison.OrdinalIgnoreCase)) continue;
            var part = e.Name[..^".transfer.list".Length];   // "system" / "vendor" / "firmware-update/x" 等
            ZipEntryInfo? dat = null;
            foreach (var cand in new[] { part + ".new.dat.br", part + ".new.dat" })
                if (byName.TryGetValue(cand, out var d)) { dat = d; break; }
            if (dat is null) continue;

            var tl = await ReadTransferListAsync(src, e, ct);
            if (tl.NewRanges.Count == 0) continue;
            // 不可信输入：异常块号直接跳过该条目，避免溢出算出负数尺寸
            if (tl.MaxEnd < 0 || tl.MaxEnd > (64L << 30) / BlockSize) continue;
            var size = (tl.MaxEnd + 1) * BlockSize;
            parts.Add(new LegacyPart(part, PayloadFormat.FormatSize(size), null, dat, e));
            consumed.Add(e.Name);
            consumed.Add(dat.Name);
        }

        // 2) 完整镜像：boot.img / firmware-update/*.img
        foreach (var e in entries)
        {
            if (consumed.Contains(e.Name)) continue;
            if (!e.Name.EndsWith(".img", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileNameWithoutExtension(e.Name);
            parts.Add(new LegacyPart(name, PayloadFormat.FormatSize(e.UncompressedSize), e, null, null));
        }

        return parts;
    }

    /// <summary>提取一项到 outDir，返回产物路径；失败返回 null。</summary>
    /// <param name="maxNewBytes">调试/自测用：只重建前 N 字节数据后停止（null = 全量）。</param>
    public static async Task<string?> ExtractAsync(
        IRandomAccessSource src, LegacyPart part, string outDir,
        Action<string> log, Action<int>? progress, CancellationToken ct, long? maxNewBytes = null)
    {
        Directory.CreateDirectory(outDir);
        var outPath = Path.Combine(outDir, part.Name.Replace('/', '_') + ".img");

        if (part.Image is not null)
        {
            log($"[*] 提取 {part.Name}.img（{part.Size}）…");
            await using var s = await RemoteZip.OpenEntryStreamAsync(src, part.Image, ct);
            await using var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await CopyWithProgressAsync(s, fs, part.Image.UncompressedSize, progress, ct);
            log($"[+] 已写出 {outPath}");
            return outPath;
        }

        if (part.Data is null || part.Transfer is null)
        {
            log($"[-] {part.Name} 缺少 dat/transfer 条目");
            return null;
        }

        var tl = await ReadTransferListAsync(src, part.Transfer, ct);
        // transfer.list 是不可信输入：恶意/损坏的 MaxEnd 乘上块大小可能溢出或生成超大文件
        const long MaxImageBytes = 64L << 30; // 单分区上限 64GB（远超任何真实手机分区）
        if (tl.MaxEnd < 0 || tl.MaxEnd > MaxImageBytes / BlockSize)
            throw new IOException($"transfer.list 异常：最大块号 {tl.MaxEnd} 超出合理范围，拒绝重建 {part.Name}.img");
        var imgLen = (tl.MaxEnd + 1) * BlockSize;
        var totalBytes = tl.NewRanges.Sum(r => (r.End - r.Begin + 1) * BlockSize);
        log($"[*] 重建 {part.Name}.img：{PayloadFormat.FormatSize(imgLen)}，{tl.NewRanges.Count} 个数据段，"
            + $"实际写入 {PayloadFormat.FormatSize(totalBytes)}（其余为空洞=0）");

        await using var dat = await RemoteZip.OpenEntryStreamAsync(src, part.Data, ct);
        await using var br = new BrotliStream(dat, CompressionMode.Decompress);
        await using var img = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None);
        img.SetLength(imgLen);   // 稀疏：未写区间读作 0（等价 sdat2img 的 erase/zero）

        long done = 0;
        var lastPct = -1;
        foreach (var (begin, end) in tl.NewRanges)
        {
            ct.ThrowIfCancellationRequested();
            var n = (end - begin + 1) * BlockSize;
            if (maxNewBytes is { } cap)
            {
                var left = cap - done;
                if (left <= 0) break;
                n = Math.Min(n, left);
                if (n <= 0) break;
            }
            await WriteExactlyAtAsync(img, br, begin * BlockSize, n, ct);
            done += n;
            if (progress is not null && totalBytes > 0)
            {
                var pct = (int)Math.Clamp(done * 100 / totalBytes, 0, 100);
                if (pct != lastPct) { lastPct = pct; progress(pct); }
            }
            if (maxNewBytes is { } cap2 && done >= cap2) break;
        }
        log($"[+] 已写出 {outPath}");
        return outPath;
    }

    private static async Task<TransferList> ReadTransferListAsync(
        IRandomAccessSource src, ZipEntryInfo e, CancellationToken ct)
    {
        await using var s = await RemoteZip.OpenEntryStreamAsync(src, e, ct);
        using var sr = new StreamReader(s, Encoding.UTF8);
        var text = await sr.ReadToEndAsync(ct);

        var lines = text.Replace("\r", "").Split('\n');
        var ranges = new List<(long, long)>();
        long maxEnd = -1;

        // 头部行数随版本变化（v1/v2：版本+总块数；v3 加 stash 需要数；v4 再加 stash 上限），
        // 统一跳过开头的纯数字行，第一条带空格的命令行为操作区起点。
        var start = 0;
        while (start < lines.Length && long.TryParse(lines[start].Trim(), out _)) start++;

        for (var i = start; i < lines.Length; i++)
        {
            var ln = lines[i].Trim();
            var sp = ln.IndexOf(' ');
            if (sp < 0) continue;
            var op = ln[..sp];
            var nums = ln[(sp + 1)..].Split(',');
            // 统一格式：nums[0] = 值的个数，其后成对出现 (begin, end)，闭区间，单位=块
            for (var j = 1; j + 1 < nums.Length; j += 2)
            {
                if (!long.TryParse(nums[j], out var b) || !long.TryParse(nums[j + 1], out var en)) continue;
                if (en > maxEnd) maxEnd = en;
                // erase/zero 写零，稀疏空洞天然满足；只有 new 才消费 .dat 流
                if (op == "new") ranges.Add((b, en));
            }
        }
        return new TransferList(ranges, maxEnd);
    }

    private static async Task WriteExactlyAtAsync(
        FileStream fs, Stream src, long offset, long count, CancellationToken ct)
    {
        var buf = new byte[1 << 20];
        long done = 0;
        while (done < count)
        {
            var want = (int)Math.Min(buf.Length, count - done);
            var n = await src.ReadAsync(buf.AsMemory(0, want), ct).ConfigureAwait(false);
            if (n <= 0) throw new IOException($"解压数据不足（已读 {done}/{count} 字节）");
            await RandomAccess.WriteAsync(fs.SafeFileHandle, buf.AsMemory(0, n), offset + done, ct).ConfigureAwait(false);
            done += n;
        }
    }

    private static async Task CopyWithProgressAsync(
        Stream src, Stream dst, long total, Action<int>? progress, CancellationToken ct)
    {
        var buf = new byte[1 << 20];
        long done = 0;
        var lastPct = -1;
        while (true)
        {
            var n = await src.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n <= 0) break;
            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            done += n;
            if (progress is not null && total > 0)
            {
                var pct = (int)Math.Clamp(done * 100 / total, 0, 100);
                if (pct != lastPct) { lastPct = pct; progress(pct); }
            }
        }
    }
}
