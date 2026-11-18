using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace RomExtractor.Services;

/// <summary>目标区间（字节）。</summary>
public sealed record PayloadExtent(long Offset, long Length);

/// <summary>payload 里的一条安装操作（只保留免下载提取需要的字段）。</summary>
public sealed record PayloadOp(int Type, long DataOffset, long DataLength, IReadOnlyList<PayloadExtent> DstExtents);

/// <summary>payload 里的一个分区。</summary>
public sealed record PayloadPartition(string Name, long Size, IReadOnlyList<PayloadOp> Ops);

/// <summary>payload.bin 的索引：头部（清单区）长度 + 分区/操作表。</summary>
public sealed class PayloadIndex
{
    /// <summary>清单区（文件头 + manifest + 元数据签名）字节数，稀疏文件必须补全这一段。</summary>
    public long HeaderLength { get; init; }
    public IReadOnlyList<PayloadPartition> Partitions { get; init; } = Array.Empty<PayloadPartition>();
}

/// <summary>
/// 直接解析 payload.bin：CrAU 头 → brotli manifest → protobuf。
/// 这样列分区只要读清单区（几百 KB～几 MB），不必下载整包。
/// </summary>
public static class PayloadFormat
{
    public const long BlockSize = 4096;
    private const int MaxManifestSize = 128 * 1024 * 1024;

    public static async Task<PayloadIndex?> ReadIndexAsync(IRandomAccessSource src, Action<string> log, CancellationToken ct)
    {
        if (src.Length < 24) { log("[-] payload 过小"); return null; }

        var head = await src.ReadAsync(0, 24, ct);
        if (Encoding.ASCII.GetString(head, 0, 4) != "CrAU")
        {
            log("[-] 不是 payload.bin（缺少 CrAU 魔数）");
            return null;
        }
        // payload 头的 version / manifest_size / metadata_signature_size 都是大端（网络序）
        var version = BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(4));
        if (version != 2)
        {
            log($"[-] 不支持的 payload 版本 {version}（只支持 v2）");
            return null;
        }
        var manifestSize = BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(12));
        var metadataSigSize = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(20));
        if (manifestSize == 0 || manifestSize > MaxManifestSize)
        {
            log($"[-] manifest 尺寸异常（{manifestSize} 字节）");
            return null;
        }

        var manifestRaw = await src.ReadAsync(24, (int)manifestSize, ct);
        var headerLength = 24L + (long)manifestSize + metadataSigSize;

        // 实测：随包的 payload-dumper-go 只吃明文 manifest，所以明文优先；解不开再试 brotli
        var index = TryBuildIndex(manifestRaw, headerLength, src.Length, log);
        if (index is null)
        {
            var inflated = TryBrotli(manifestRaw);
            if (inflated is not null) index = TryBuildIndex(inflated, headerLength, src.Length, log);
        }
        if (index is null)
        {
            log("[-] manifest 解析失败（明文 / brotli 都没成功）");
            return null;
        }

        log($"[+] payload 清单解析完成：{index.Partitions.Count} 个分区，数据区起点 {FormatSize(headerLength)}");
        return index;
    }

    private static PayloadIndex? TryBuildIndex(byte[] manifest, long headerLength, long payloadLength, Action<string> log)
    {
        // data_offset 是「相对数据区起点」的偏移（update_engine / payload_dumper / payload-dumper-go 一致），
        // 个别包可能给绝对值，所以两种基准都试一遍。
        foreach (var baseOffset in new[] { headerLength, 0L })
        {
            List<PayloadPartition> partitions;
            try
            {
                partitions = ParseManifest(manifest, baseOffset);
            }
            catch
            {
                continue;
            }
            if (partitions.Count == 0) continue;
            if (!Validate(partitions, headerLength, payloadLength)) continue;
            log(baseOffset == headerLength
                ? "[*] 数据偏移按「相对数据区起点」解释"
                : "[*] 数据偏移按「文件绝对偏移」解释");
            return new PayloadIndex { HeaderLength = headerLength, Partitions = partitions };
        }
        return null;
    }

    private static bool Validate(List<PayloadPartition> partitions, long headerLength, long payloadLength)
    {
        foreach (var p in partitions)
        {
            foreach (var op in p.Ops)
            {
                if (op.DataLength <= 0) continue;
                if (op.DataOffset < headerLength || op.DataOffset + op.DataLength > payloadLength)
                    return false;
            }
        }
        return true;
    }

    /// <summary>manifest 解压输出上限：恶意 manifest（128MB 压缩）可能膨胀到数 GB，无上限会直接 OOM。</summary>
    private const long MaxInflatedManifestSize = 512L * 1024 * 1024;

    private static byte[]? TryBrotli(byte[] data)
    {
        try
        {
            using var input = new MemoryStream(data);
            using var brotli = new BrotliStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            // 限量拷贝：超过上限立即中止（返回 null = 解析失败），不做无限解压
            var buf = new byte[1 << 16];
            long total = 0;
            int n;
            while ((n = brotli.Read(buf, 0, buf.Length)) > 0)
            {
                total += n;
                if (total > MaxInflatedManifestSize) return null;
                output.Write(buf, 0, n);
            }
            return output.Length > 0 ? output.ToArray() : null;
        }
        catch { return null; }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:0.##} {units[i]}";
    }

    // ---------- 极简 protobuf ----------

    private static List<PayloadPartition> ParseManifest(byte[] b, long dataStart)
    {
        var list = new List<PayloadPartition>();
        var r = new ProtoReader(b);
        while (!r.Eof)
        {
            var (field, wire) = r.ReadTag();
            if (field == 13 && wire == 2) list.Add(ParsePartition(r.ReadBytes(), dataStart));
            else r.Skip(wire);
        }
        return list;
    }

    private static PayloadPartition ParsePartition(byte[] b, long dataStart)
    {
        var name = "";
        long size = -1;
        var ops = new List<PayloadOp>();
        var r = new ProtoReader(b);
        while (!r.Eof)
        {
            var (field, wire) = r.ReadTag();
            switch (field)
            {
                case 1 when wire == 2: name = Encoding.UTF8.GetString(r.ReadBytes()); break;
                case 8 when wire == 2: ops.Add(ParseOp(r.ReadBytes(), dataStart)); break;   // operations
                case 7 when wire == 2: size = ParsePartitionInfoSize(r.ReadBytes()); break; // new_partition_info
                default: r.Skip(wire); break;
            }
        }
        if (name.Length == 0) name = "(未命名)";
        if (size < 0) size = ops.Sum(o => o.DstExtents.Sum(e => e.Length));
        return new PayloadPartition(name, size, ops);
    }

    private static long ParsePartitionInfoSize(byte[] b)
    {
        var r = new ProtoReader(b);
        while (!r.Eof)
        {
            var (field, wire) = r.ReadTag();
            if (field == 1 && wire == 0) return (long)r.ReadVarint();
            r.Skip(wire);
        }
        return -1;
    }

    private static PayloadOp ParseOp(byte[] b, long dataStart)
    {
        var type = 0;
        long dataOffset = 0, dataLength = 0;
        var extents = new List<PayloadExtent>();
        var r = new ProtoReader(b);
        while (!r.Eof)
        {
            var (field, wire) = r.ReadTag();
            switch (field)
            {
                case 1 when wire == 0: type = (int)r.ReadVarint(); break;
                // data_offset 相对数据区起点，换算成 payload 文件内的绝对偏移
                case 2 when wire == 0: dataOffset = dataStart + (long)r.ReadVarint(); break;
                case 3 when wire == 0: dataLength = (long)r.ReadVarint(); break;
                case 6 when wire == 2: extents.Add(ParseExtent(r.ReadBytes())); break; // dst_extents
                default: r.Skip(wire); break;
            }
        }
        return new PayloadOp(type, dataOffset, dataLength, extents);
    }

    private static PayloadExtent ParseExtent(byte[] b)
    {
        long start = 0, num = 0;
        var r = new ProtoReader(b);
        while (!r.Eof)
        {
            var (field, wire) = r.ReadTag();
            if (field == 1 && wire == 0) start = (long)r.ReadVarint();
            else if (field == 2 && wire == 0) num = (long)r.ReadVarint();
            else r.Skip(wire);
        }
        return new PayloadExtent(start * BlockSize, num * BlockSize);
    }

    private sealed class ProtoReader
    {
        private readonly byte[] _b;
        private int _i;

        public ProtoReader(byte[] b) { _b = b; }

        public bool Eof => _i >= _b.Length;

        public (int field, int wire) ReadTag()
        {
            var key = ReadVarint();
            return ((int)(key >> 3), (int)(key & 7));
        }

        public ulong ReadVarint()
        {
            ulong result = 0;
            var shift = 0;
            while (true)
            {
                if (_i >= _b.Length) throw new IOException("protobuf varint 越界");
                var b = _b[_i++];
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
                if (shift > 63) throw new IOException("protobuf varint 过长");
            }
        }

        public byte[] ReadBytes()
        {
            var len = (int)ReadVarint();
            if (len < 0 || _i + len > _b.Length) throw new IOException("protobuf 长度越界");
            var buf = new byte[len];
            Array.Copy(_b, _i, buf, 0, len);
            _i += len;
            return buf;
        }

        public void Skip(int wire)
        {
            switch (wire)
            {
                case 0: ReadVarint(); break;
                case 1: _i += 8; break;
                case 2:
                    // 注意：必须先读长度再推进，否则 _i += ReadVarint() 会用推进前的旧值相加
                    var len = (int)ReadVarint();
                    _i += len;
                    break;
                case 5: _i += 4; break;
                default: throw new IOException($"不支持的 protobuf wire type {wire}");
            }
            if (_i > _b.Length) throw new IOException("protobuf 越界");
        }
    }
}
