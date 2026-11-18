using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace RomExtractor.Services;

/// <summary>
/// 可随机读取的数据源：HTTP Range（远端 zip）或本地文件（自测/复用）。
/// 「链接提取」免整包下载就是靠它只读需要的字节区间。
/// </summary>
public interface IRandomAccessSource : IDisposable
{
    long Length { get; }
    Task<byte[]> ReadAsync(long offset, int length, CancellationToken ct);

    /// <summary>
    /// 把源数据 [offset, offset+length) 直接落盘到 dest 的 destOffset 处。
    /// onBytes 回调本次已写入字节数（进度/断点记录用）。
    /// 源偏移与目标偏移分开，是因为窗口源（payload 在 zip 里）两者不同。
    /// </summary>
    Task ReadToFileAsync(long offset, long length, FileStream dest, long destOffset, Action<long> onBytes, CancellationToken ct);
}

/// <summary>本地文件数据源（自测、以及以后可能的本地直用）。</summary>
public sealed class LocalFileSource : IRandomAccessSource
{
    private readonly FileStream _fs;

    public LocalFileSource(string path)
    {
        _fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Length = _fs.Length;
    }

    public long Length { get; }

    public Task<byte[]> ReadAsync(long offset, int length, CancellationToken ct)
    {
        if (length <= 0) return Task.FromResult(Array.Empty<byte>());
        if (offset < 0 || offset + length > Length)
            throw new IOException($"本地读取越界 {offset}+{length}/{Length}");
        var buf = new byte[length];
        return Task.FromResult(RandomAccess.Read(_fs.SafeFileHandle, buf, offset) == length
            ? buf
            : throw new IOException($"本地读取不完整 @ {offset}"));
    }

    public async Task ReadToFileAsync(long offset, long length, FileStream dest, long destOffset, Action<long> onBytes, CancellationToken ct)
    {
        if (length <= 0) return;
        if (offset < 0 || offset + length > Length)
            throw new IOException($"本地读取越界 {offset}+{length}/{Length}");
        var buf = new byte[1 << 20];
        long done = 0;
        while (done < length)
        {
            ct.ThrowIfCancellationRequested();
            var want = (int)Math.Min(buf.Length, length - done);
            // 用按偏移读写（不碰 FileStream.Position），这样多个区间可以并发
            var n = await RandomAccess.ReadAsync(_fs.SafeFileHandle, buf.AsMemory(0, want), offset + done, ct);
            if (n <= 0) throw new IOException($"本地读取不完整 ({done}/{length} @ {offset})");
            await RandomAccess.WriteAsync(dest.SafeFileHandle, buf.AsMemory(0, n), destOffset + done, ct);
            done += n;
            onBytes(done);
        }
    }

    public void Dispose() => _fs.Dispose();
}

/// <summary>HTTP Range 数据源：探测服务器是否支持 206 分段，再按需取区间。</summary>
public sealed class HttpRangeSource : IRandomAccessSource
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";

    private readonly HttpClient _http;
    private readonly string _url;
    private readonly Action<string> _log;

    private HttpRangeSource(HttpClient http, string url, long length, Action<string> log)
    {
        _http = http;
        _url = url;
        Length = length;
        _log = log;
    }

    public long Length { get; }

    /// <summary>探测 Range 支持；不支持时返回 null（调用方回退整包下载）。</summary>
    public static async Task<HttpRangeSource?> OpenAsync(string url, Action<string> log, CancellationToken ct)
    {
        var http = NewClient();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, 0);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode != HttpStatusCode.PartialContent)
            {
                log($"[!] 服务器不支持 Range（HTTP {(int)resp.StatusCode}），回退整包下载");
                http.Dispose();
                return null;
            }
            var len = resp.Content.Headers.ContentRange?.Length;
            if (len is null or <= 0)
            {
                log("[!] 服务器未返回总长度（Content-Range），回退整包下载");
                http.Dispose();
                return null;
            }
            return new HttpRangeSource(http, url, len.Value, log);
        }
        catch (OperationCanceledException) { http.Dispose(); throw; }
        catch (Exception ex)
        {
            log($"[!] 探测 Range 失败: {ex.Message}");
            http.Dispose();
            return null;
        }
    }

    private static HttpClient NewClient()
    {
        // 镜像 CDN（bigota/aliyun 等）直连最优；不走系统代理，避免代理客户端未开导致失败
        // 整体超时保持无限（大文件 Range 读取中途掐断没法续），但连接建立必须有上限：
        // 否则既不吐数据也不断开的挂起连接会让重试逻辑永远等不到异常
        var sockets = new System.Net.Http.SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(30),
            UseProxy = false,
            AutomaticDecompression = System.Net.DecompressionMethods.All
        };
        var http = new HttpClient(sockets) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return http;
    }

    public async Task<byte[]> ReadAsync(long offset, int length, CancellationToken ct)
    {
        if (length <= 0) return Array.Empty<byte>();
        if (offset < 0 || offset + length > Length)
            throw new IOException($"范围读取越界 {offset}+{length}/{Length}");

        var delayMs = 500;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, _url);
                req.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.StatusCode != HttpStatusCode.PartialContent)
                    throw new IOException($"服务器拒绝范围请求 (HTTP {(int)resp.StatusCode})");

                var buf = new byte[length];
                await using var s = await resp.Content.ReadAsStreamAsync(ct);
                var read = 0;
                while (read < length)
                {
                    var n = await s.ReadAsync(buf.AsMemory(read, length - read), ct);
                    if (n <= 0) break;
                    read += n;
                }
                if (read != length) throw new IOException($"范围读取不完整 ({read}/{length} @ {offset})");
                return buf;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (attempt >= 3) throw;
                _log($"[!] 读取 {offset}~{offset + length} 失败（第 {attempt} 次）: {ex.Message}，重试…");
                await Task.Delay(delayMs, ct);
                delayMs *= 2;
            }
        }
    }

    /// <summary>流式取区间直接落盘；中途失败按已写入字节续取（最多 3 次）。</summary>
    public async Task ReadToFileAsync(long offset, long length, FileStream dest, long destOffset, Action<long> onBytes, CancellationToken ct)
    {
        if (length <= 0) return;
        if (offset < 0 || offset + length > Length)
            throw new IOException($"范围读取越界 {offset}+{length}/{Length}");

        var buf = new byte[1 << 20];
        long done = 0;
        var delayMs = 500;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, _url);
                req.Headers.Range = new RangeHeaderValue(offset + done, offset + length - 1);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.StatusCode != HttpStatusCode.PartialContent)
                    throw new IOException($"服务器拒绝范围请求 (HTTP {(int)resp.StatusCode})");

                await using var s = await resp.Content.ReadAsStreamAsync(ct);
                while (done < length)
                {
                    var want = (int)Math.Min(buf.Length, length - done);
                    var n = await s.ReadAsync(buf.AsMemory(0, want), ct);
                    if (n <= 0) break;
                    // 按偏移写，多个区间可以并发而不会互相踩 FileStream.Position
                    await RandomAccess.WriteAsync(dest.SafeFileHandle, buf.AsMemory(0, n), destOffset + done, ct);
                    done += n;
                    onBytes(done);
                }
                if (done != length) throw new IOException($"范围读取不完整 ({done}/{length} @ {offset})");
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (attempt >= 3 || done >= length) throw;
                _log($"[!] 续取 {offset} 失败（第 {attempt} 次，已收 {PayloadFormat.FormatSize(done)}）: {ex.Message}，重试…");
                await Task.Delay(delayMs, ct);
                delayMs *= 2;
            }
        }
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// 把底层数据源的 [baseOffset, baseOffset+length) 当成一个独立数据源。
/// payload.bin 在 zip 里并不从 0 开始，靠它把偏移换算成 payload 内部偏移。
/// </summary>
public sealed class WindowSource : IRandomAccessSource
{
    private readonly IRandomAccessSource _inner;
    private readonly long _base;
    private readonly bool _ownsInner;

    public WindowSource(IRandomAccessSource inner, long baseOffset, long length, bool ownsInner = false)
    {
        _inner = inner;
        _base = baseOffset;
        _ownsInner = ownsInner;
        Length = length;
    }

    public long Length { get; }

    public Task<byte[]> ReadAsync(long offset, int length, CancellationToken ct)
        => _inner.ReadAsync(_base + offset, length, ct);

    public Task ReadToFileAsync(long offset, long length, FileStream dest, long destOffset, Action<long> onBytes, CancellationToken ct)
        => _inner.ReadToFileAsync(_base + offset, length, dest, destOffset, onBytes, ct);

    public void Dispose()
    {
        if (_ownsInner) _inner.Dispose();
    }
}

/// <summary>zip 中央目录里的一条记录。</summary>
public sealed record ZipEntryInfo(string Name, ushort Method, long CompressedSize, long UncompressedSize, long LocalHeaderOffset);

/// <summary>把 IRandomAccessSource 的一段区间当作只读流（给 DeflateStream / BrotliStream 用）。</summary>
public sealed class EntryStream : Stream
{
    /// <summary>读前缓冲：Brotli/Deflate 会按几 KB 的小块反复索要数据，
    /// 每次都直接发 Range 请求会退化成海量小请求，所以按块预取。</summary>
    private const int ReadAhead = 1 << 20;

    private readonly IRandomAccessSource _src;
    private readonly long _start;
    private readonly long _length;
    private readonly byte[] _buf = new byte[ReadAhead];
    private int _bufPos;
    private int _bufLen;
    private long _pos;

    public EntryStream(IRandomAccessSource src, long start, long length)
    {
        _src = src;
        _start = start;
        _length = length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _pos; set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_bufPos >= _bufLen) await FillAsync(ct).ConfigureAwait(false);
        var n = Math.Min(buffer.Length, _bufLen - _bufPos);
        if (n <= 0) return 0;
        _buf.AsMemory(_bufPos, n).CopyTo(buffer);
        _bufPos += n;
        _pos += n;
        return n;
    }

    private async Task FillAsync(CancellationToken ct)
    {
        var remaining = _length - _pos;
        if (remaining <= 0) { _bufPos = _bufLen = 0; return; }
        var want = (int)Math.Min(_buf.Length, remaining);
        var data = await _src.ReadAsync(_start + _pos, want, ct).ConfigureAwait(false);
        data.CopyTo(_buf, 0);
        _bufPos = 0;
        _bufLen = data.Length;
    }

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>远端 zip 里的 payload.bin：含本地文件头算出的数据起始偏移。</summary>
public sealed record RemotePayloadEntry(ZipEntryInfo Entry, long DataOffset);

/// <summary>
/// 只读远端 zip 的中央目录（含 ZIP64），定位 payload.bin，避免下载整包。
/// </summary>
public static class RemoteZip
{
    private const uint SigLocal = 0x04034b50;
    private const uint SigCentral = 0x02014b50;
    private const uint SigEocd = 0x06054b50;
    private const uint SigZip64Eocd = 0x06064b50;
    private const uint SigZip64Locator = 0x07064b50;

    /// <summary>在远端 zip 里找 payload.bin（取最大的一个）。找不到/异常都返回 null。</summary>
    public static async Task<RemotePayloadEntry?> FindPayloadAsync(IRandomAccessSource src, Action<string> log, CancellationToken ct)
        => (await FindPayloadExAsync(src, log, ct)).Entry;

    /// <summary>与 <see cref="FindPayloadAsync"/> 相同，另外返回 <c>IsZip</c>：
    /// true 表示远端文件确实是 zip（成功找到中央目录）。调用方据此区分
    /// 「不是 zip（可能是 tgz）」与「是 zip 但里面没有 payload.bin」。</summary>
    public static async Task<(RemotePayloadEntry? Entry, bool IsZip)> FindPayloadExAsync(
        IRandomAccessSource src, Action<string> log, CancellationToken ct)
    {
        if (src.Length < 22) { log("[-] 远端文件过小，不像 zip"); return (null, false); }

        var loc = await ReadDirectoryLocationAsync(src, log, ct);
        if (loc is null) { log("[-] 未找到 zip 中央目录（可能是 tgz 或非 zip 包）"); return (null, false); }
        var (cdOffset, cdSize) = loc.Value;

        var entries = await ReadCentralDirectoryAsync(src, cdOffset, cdSize, log, ct);
        if (entries.Count == 0) { log("[-] zip 中央目录为空"); return (null, true); }

        var payload = entries
            .Where(e => e.Name.Replace('\\', '/').EndsWith("payload.bin", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.UncompressedSize)
            .FirstOrDefault();
        if (payload is null)
        {
            log("[-] 远端 zip 内未找到 payload.bin（旧版 MIUI 卡刷包用 system.new.dat.br，或线刷包只有 img）");
            return (null, true);
        }

        // 本地文件头的 name/extra 长度可能与中央目录不同，必须实测数据起点
        var head = await src.ReadAsync(payload.LocalHeaderOffset, 30, ct);
        if (BitConverter.ToUInt32(head, 0) != SigLocal)
        {
            log("[-] payload.bin 本地文件头签名异常");
            return (null, true);
        }
        int nameLen = BitConverter.ToUInt16(head, 26);
        int extraLen = BitConverter.ToUInt16(head, 28);
        var dataOffset = payload.LocalHeaderOffset + 30 + nameLen + extraLen;
        if (dataOffset < 0 || dataOffset + payload.CompressedSize > src.Length)
        {
            log("[-] payload.bin 数据区间越界");
            return (null, true);
        }

        log($"[+] 远端 zip 命中 payload.bin：{PayloadFormat.FormatSize(payload.UncompressedSize)}，" +
            $"存储方式 {(payload.Method == 0 ? "STORE" : $"method={payload.Method}")}，整包 {PayloadFormat.FormatSize(src.Length)}");
        return (new RemotePayloadEntry(payload, dataOffset), true);
    }

    // ---------- 中央目录定位 ----------

    /// <summary>只读远端 zip 的中央目录，返回全部条目（旧版 MIUI 卡刷包用）。</summary>
    public static async Task<List<ZipEntryInfo>> ListEntriesAsync(
        IRandomAccessSource src, Action<string> log, CancellationToken ct)
    {
        if (src.Length < 22) return new();
        var loc = await ReadDirectoryLocationAsync(src, log, ct);
        if (loc is null) return new();
        var (cdOffset, cdSize) = loc.Value;
        return await ReadCentralDirectoryAsync(src, cdOffset, cdSize, log, ct);
    }

    /// <summary>实测某条目的数据起点（本地文件头的 name/extra 可能与中央目录不同）。</summary>
    public static async Task<long> DataOffsetOfAsync(IRandomAccessSource src, ZipEntryInfo e, CancellationToken ct)
    {
        var head = await src.ReadAsync(e.LocalHeaderOffset, 30, ct);
        if (BitConverter.ToUInt32(head, 0) != SigLocal)
            throw new IOException($"条目 {e.Name} 本地文件头签名异常");
        int nameLen = BitConverter.ToUInt16(head, 26);
        int extraLen = BitConverter.ToUInt16(head, 28);
        var off = e.LocalHeaderOffset + 30 + nameLen + extraLen;
        if (off < 0 || off + e.CompressedSize > src.Length)
            throw new IOException($"条目 {e.Name} 数据区间越界");
        return off;
    }

    /// <summary>把条目打开为只读流：STORE 直通，method=8 走 Deflate 解压。</summary>
    public static async Task<Stream> OpenEntryStreamAsync(
        IRandomAccessSource src, ZipEntryInfo e, CancellationToken ct)
    {
        var start = await DataOffsetOfAsync(src, e, ct);
        var raw = new EntryStream(src, start, e.CompressedSize);
        return e.Method switch
        {
            0 => raw,
            8 => new DeflateStream(raw, CompressionMode.Decompress),
            _ => throw new NotSupportedException($"不支持的 zip 压缩方式 method={e.Method}（{e.Name}）")
        };
    }

    private static async Task<(long cdOffset, long cdSize)?> ReadDirectoryLocationAsync(
        IRandomAccessSource src, Action<string> log, CancellationToken ct)
    {
        // EOCD 在文件末尾 22 + 最多 65535 注释字节内
        var tailLen = (int)Math.Min(src.Length, 65557 + 20);
        var tailStart = src.Length - tailLen;
        var tail = await src.ReadAsync(tailStart, tailLen, ct);

        var eocdPos = FindEocd(tail, tailStart, src.Length);
        if (eocdPos < 0) return null;

        long cdSize = BitConverter.ToUInt32(tail, eocdPos + 12);
        long cdOffset = BitConverter.ToUInt32(tail, eocdPos + 16);
        long entries = BitConverter.ToUInt16(tail, eocdPos + 10);

        var needZip64 = cdOffset == 0xFFFFFFFFL || cdSize == 0xFFFFFFFFL || entries == 0xFFFF;
        if (!needZip64) return (cdOffset, cdSize);

        // ZIP64 EOCD locator 紧挨在 EOCD 之前（20 字节）
        var locPos = eocdPos - 20;
        byte[] locBytes;
        if (locPos >= 0) locBytes = tail;
        else
        {
            var abs = tailStart + eocdPos - 20;
            if (abs < 0) return null;
            locBytes = await src.ReadAsync(abs, 20, ct);
            locPos = 0;
        }
        if (BitConverter.ToUInt32(locBytes, locPos) != SigZip64Locator)
        {
            log("[-] ZIP64 定位记录缺失");
            return null;
        }
        var z64Off = BitConverter.ToInt64(locBytes, locPos + 8);
        if (z64Off < 0 || z64Off + 56 > src.Length) { log("[-] ZIP64 EOCD 偏移越界"); return null; }

        var z64 = await src.ReadAsync(z64Off, 56, ct);
        if (BitConverter.ToUInt32(z64, 0) != SigZip64Eocd) { log("[-] ZIP64 EOCD 签名异常"); return null; }
        cdSize = BitConverter.ToInt64(z64, 40);
        cdOffset = BitConverter.ToInt64(z64, 48);
        if (cdOffset < 0 || cdSize <= 0 || cdOffset + cdSize > src.Length)
        {
            log("[-] ZIP64 中央目录区间越界");
            return null;
        }
        return (cdOffset, cdSize);
    }

    /// <summary>从尾部往回找 EOCD，优先接受注释长度自洽的那条。</summary>
    private static int FindEocd(byte[] tail, long tailStart, long fileLength)
    {
        int fallback = -1;
        for (var i = tail.Length - 22; i >= 0; i--)
        {
            if (BitConverter.ToUInt32(tail, i) != SigEocd) continue;
            var commentLen = BitConverter.ToUInt16(tail, i + 20);
            if (tailStart + i + 22 + commentLen == fileLength) return i;
            if (fallback < 0) fallback = i;
        }
        return fallback;
    }

    // ---------- 中央目录解析 ----------

    private static async Task<List<ZipEntryInfo>> ReadCentralDirectoryAsync(
        IRandomAccessSource src, long cdOffset, long cdSize, Action<string> log, CancellationToken ct)
    {
        var list = new List<ZipEntryInfo>();
        if (cdSize <= 0 || cdSize > 64L * 1024 * 1024)
        {
            log($"[-] 中央目录尺寸异常（{cdSize} 字节）");
            return list;
        }

        var cd = await src.ReadAsync(cdOffset, (int)cdSize, ct);
        var p = 0;
        while (p + 46 <= cd.Length)
        {
            if (BitConverter.ToUInt32(cd, p) != SigCentral) break;

            var method = BitConverter.ToUInt16(cd, p + 10);
            long csize = BitConverter.ToUInt32(cd, p + 20);
            long usize = BitConverter.ToUInt32(cd, p + 24);
            int nameLen = BitConverter.ToUInt16(cd, p + 28);
            int extraLen = BitConverter.ToUInt16(cd, p + 30);
            int commentLen = BitConverter.ToUInt16(cd, p + 32);
            long lho = BitConverter.ToUInt32(cd, p + 42);

            if (p + 46 + nameLen > cd.Length) break;
            var name = Encoding.UTF8.GetString(cd, p + 46, nameLen);

            // ZIP64 扩展字段 0x0001：按 usize / csize / lho 的顺序补齐被写成 0xFFFFFFFF 的项
            var ep = p + 46 + nameLen;
            var extraEnd = Math.Min(cd.Length, ep + extraLen);
            while (ep + 4 <= extraEnd)
            {
                var id = BitConverter.ToUInt16(cd, ep);
                var len = BitConverter.ToUInt16(cd, ep + 2);
                var dp = ep + 4;
                if (dp + len > cd.Length) break;
                if (id == 0x0001)
                {
                    var q = dp;
                    if (usize == 0xFFFFFFFFL && q + 8 <= dp + len) { usize = BitConverter.ToInt64(cd, q); q += 8; }
                    if (csize == 0xFFFFFFFFL && q + 8 <= dp + len) { csize = BitConverter.ToInt64(cd, q); q += 8; }
                    if (lho == 0xFFFFFFFFL && q + 8 <= dp + len) { lho = BitConverter.ToInt64(cd, q); q += 8; }
                }
                if (len == 0) break; // 防呆，避免死循环
                ep = dp + len;
            }

            list.Add(new ZipEntryInfo(name, method, csize, usize, lho));
            p += 46 + nameLen + extraLen + commentLen;
        }
        return list;
    }
}
