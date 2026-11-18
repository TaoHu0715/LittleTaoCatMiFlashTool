using System.Text;
using System.Xml.Linq;

namespace RomExtractor.Services.Edl;

/// <summary>rawprogram*.xml 里的一个分区条目。</summary>
public sealed class RawProgramEntry
{
    public string FileName { get; init; } = "";
    public string Label { get; init; } = "";
    public int PhysicalPartition { get; init; }
    public long StartSector { get; init; }
    public long NumSectors { get; init; }
    public int SectorSize { get; init; } = 4096;
    public bool Sparse { get; init; }
    public long SizeKB { get; init; }
}

/// <summary>patch*.xml 里的一条修补指令（刷完分区表后修正 GPT 备份表偏移等）。</summary>
public sealed class PatchEntry
{
    public long ByteOffset { get; init; }
    public int PhysicalPartition { get; init; }
    public long StartSector { get; init; }
    public long NumSectors { get; init; }
    public string Value { get; init; } = "";
    public string What { get; init; } = "";
    public int SectorSize { get; init; } = 4096;
}

/// <summary>contents.xml 描述的固件包结构。</summary>
public sealed class ContentsInfo
{
    public string? ProgrammerPath { get; set; }
    public List<string> RawProgramPaths { get; } = new();
    public List<string> PatchPaths { get; } = new();
    public string? StorageConfigPath { get; set; }
    public string FirmwareDir { get; init; } = "";
}

/// <summary>EDL 刷机编排：Sahara 下发 loader → Firehose configure → 按 rawprogram 刷分区。</summary>
public sealed class EdlFlasher
{
    /// <summary>在固件目录里找 programmer（prog_firehose*.elf / *.mbn）。</summary>
    public static string? FindProgrammer(string firmwareDir)
    {
        if (!Directory.Exists(firmwareDir)) return null;
        var patterns = new[] { "prog_firehose*.elf", "prog_firehose*.mbn", "prog_firehose*.melf",
                               "*firehose*.elf", "*firehose*.mbn", "*firehose*.melf", "*.melf" };
        foreach (var p in patterns)
        {
            var f = Directory.GetFiles(firmwareDir, p, SearchOption.AllDirectories)
                .OrderByDescending(x => new FileInfo(x).Length).FirstOrDefault();
            if (f is not null) return f;
        }
        return null;
    }

    /// <summary>找 rawprogram*.xml（优先 rawprogram0.xml）。</summary>
    public static string? FindRawProgram(string firmwareDir)
    {
        var all = FindRawPrograms(firmwareDir);
        return all.Count > 0 ? all[0] : null;
    }

    /// <summary>找目录下所有 rawprogram*.xml（多 LUN 固件每个 LUN 一个），按编号排序。</summary>
    public static List<string> FindRawPrograms(string firmwareDir)
    {
        if (!Directory.Exists(firmwareDir)) return new List<string>();
        return Directory.GetFiles(firmwareDir, "rawprogram*.xml", SearchOption.AllDirectories)
            .OrderBy(RawProgramNumber)
            .ThenBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int RawProgramNumber(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var digits = new string(stem.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, out var v) ? v : 999;
    }

    /// <summary>解析 rawprogram XML 的分区条目。</summary>
    public static List<RawProgramEntry> ParseRawProgram(string rawProgramPath)
    {
        var list = new List<RawProgramEntry>();
        var doc = XDocument.Load(rawProgramPath);

        static long L(XElement e, string name, long def = 0)
        {
            var v = e.Attribute(name)?.Value;
            if (string.IsNullOrWhiteSpace(v)) return def;
            v = v.Trim();
            if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return Convert.ToInt64(v, 16);
            return long.TryParse(v, out var r) ? r : def;
        }

        foreach (var e in doc.Descendants())
        {
            if (!e.Name.LocalName.Equals("program", StringComparison.OrdinalIgnoreCase)) continue;
            var fname = e.Attribute("filename")?.Value?.Trim() ?? "";
            var label = e.Attribute("label")?.Value?.Trim() ?? "";
            // 空文件名的分区也保留（XML 里读到的“其他分区”，即使不刷入也展示）
            if (string.IsNullOrWhiteSpace(fname) && string.IsNullOrWhiteSpace(label)) continue;
            list.Add(new RawProgramEntry
            {
                FileName = fname,
                Label = label,
                PhysicalPartition = (int)L(e, "physical_partition_number"),
                StartSector = L(e, "start_sector"),
                NumSectors = L(e, "num_partition_sectors"),
                SectorSize = (int)L(e, "SECTOR_SIZE_IN_BYTES", 4096),
                Sparse = string.Equals(e.Attribute("sparse")?.Value, "true", StringComparison.OrdinalIgnoreCase),
                SizeKB = L(e, "size_in_KB"),
            });
        }
        return list;
    }

    /// <summary>从 rawprogram XML 直接构建分区列表（厂商精确的扇区/文件，最安全）。</summary>
    public static List<EdlPartitionItem> LoadFromRawProgram(string rawProgramPath)
    {
        var entries = ParseRawProgram(rawProgramPath);
        var dir = Path.GetDirectoryName(rawProgramPath) ?? "";
        var list = new List<EdlPartitionItem>();
        foreach (var e in entries)
        {
            var file = ResolveImage(dir, e.FileName);
            var name = !string.IsNullOrWhiteSpace(e.Label)
                ? e.Label
                : Path.GetFileNameWithoutExtension(e.FileName);
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add(new EdlPartitionItem
            {
                Name = name,
                PhysicalPartition = e.PhysicalPartition,
                StartSector = e.StartSector,
                NumSectors = e.NumSectors,
                FlashSectorSize = e.SectorSize,
                SizeBytes = e.NumSectors * e.SectorSize,
                FilePath = file,
                IsSelected = file is not null,
                Source = "xml",
            });
        }
        return list;
    }

    /// <summary>从多个 rawprogram XML（多 LUN，每个 LUN 一个）合并构建分区列表，按 LUN + 起始扇区排序。</summary>
    public static List<EdlPartitionItem> LoadFromRawPrograms(IEnumerable<string> paths)
    {
        var all = new List<EdlPartitionItem>();
        foreach (var p in paths)
        {
            try { all.AddRange(LoadFromRawProgram(p)); }
            // 单个 LUN 的 XML 解析失败被静默跳过 = 整个 LUN 少刷而无提示，必须留痕
            catch (Exception ex) { try { EncryptedLogger.Log("ERROR", "EdlFlasher", $"rawprogram 解析失败（该 LUN 将缺失）: {p}\n{ex.Message}"); } catch { } }
        }
        return all.OrderBy(x => x.PhysicalPartition).ThenBy(x => x.StartSector).ToList();
    }

    private static string? ResolveImage(string dir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || !Directory.Exists(dir)) return null;
        var direct = Path.Combine(dir, fileName);
        if (File.Exists(direct)) return direct;
        return Directory.GetFiles(dir, fileName, SearchOption.AllDirectories).FirstOrDefault();
    }

    // ========== patch*.xml 支持 ==========

    /// <summary>找目录下所有 patch*.xml（按编号排序）。</summary>
    public static List<string> FindPatches(string firmwareDir)
    {
        if (!Directory.Exists(firmwareDir)) return new List<string>();
        return Directory.GetFiles(firmwareDir, "patch*.xml", SearchOption.AllDirectories)
            .OrderBy(p => PatchNumber(p))
            .ThenBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int PatchNumber(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var digits = new string(stem.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, out var v) ? v : 999;
    }

    /// <summary>解析 patch XML 的修补条目。</summary>
    public static List<PatchEntry> ParsePatch(string patchPath)
    {
        var list = new List<PatchEntry>();
        var doc = XDocument.Load(patchPath);

        static long L(XElement e, string name, long def = 0)
        {
            var v = e.Attribute(name)?.Value;
            if (string.IsNullOrWhiteSpace(v)) return def;
            v = v.Trim();
            if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return Convert.ToInt64(v, 16);
            return long.TryParse(v, out var r) ? r : def;
        }

        foreach (var e in doc.Descendants())
        {
            if (!e.Name.LocalName.Equals("patch", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new PatchEntry
            {
                ByteOffset = L(e, "byte_offset"),
                PhysicalPartition = (int)L(e, "physical_partition_number"),
                StartSector = L(e, "start_sector"),
                NumSectors = L(e, "num_partition_sectors"),
                Value = e.Attribute("value")?.Value?.Trim() ?? "",
                What = e.Attribute("what")?.Value?.Trim() ?? "",
                SectorSize = (int)L(e, "SECTOR_SIZE_IN_BYTES", 4096),
            });
        }
        return list;
    }

    /// <summary>从多个 patch XML 合并修补条目。</summary>
    public static List<PatchEntry> LoadPatches(IEnumerable<string> paths)
    {
        var all = new List<PatchEntry>();
        foreach (var p in paths)
        {
            try { all.AddRange(ParsePatch(p)); }
            catch (Exception ex) { try { EncryptedLogger.Log("ERROR", "EdlFlasher", $"patch 解析失败: {p}\n{ex.Message}"); } catch { } }
        }
        return all;
    }

    // ========== contents.xml 支持 ==========

    /// <summary>找目录下的 contents.xml。</summary>
    public static string? FindContents(string firmwareDir)
    {
        if (!Directory.Exists(firmwareDir)) return null;
        return Directory.GetFiles(firmwareDir, "contents.xml", SearchOption.AllDirectories).FirstOrDefault();
    }

    /// <summary>解析 contents.xml，提取 programmer / rawprogram / patch / storageconfig 路径。</summary>
    public static ContentsInfo? ParseContents(string contentsPath)
    {
        var dir = Path.GetDirectoryName(contentsPath) ?? "";
        var info = new ContentsInfo { FirmwareDir = dir };
        try
        {
            var doc = XDocument.Load(contentsPath);
            foreach (var e in doc.Descendants())
            {
                var name = e.Name.LocalName.ToLowerInvariant();
                var val = e.Value?.Trim() ?? e.Attribute("value")?.Value?.Trim() ?? "";
                if (val.Length == 0) continue;

                if (name.Contains("programmer") || name.Contains("firehose"))
                    info.ProgrammerPath = ResolveImage(dir, val);
                else if (name.Contains("rawprogram"))
                    { var r = ResolveImage(dir, val); if (r is not null) info.RawProgramPaths.Add(r); }
                else if (name.Contains("patch"))
                    { var p = ResolveImage(dir, val); if (p is not null) info.PatchPaths.Add(p); }
                else if (name.Contains("storage") && name.Contains("config"))
                    info.StorageConfigPath = ResolveImage(dir, val);
            }
            // contents.xml 里没写 rawprogram/patch 就在同目录找
            if (info.RawProgramPaths.Count == 0) info.RawProgramPaths.AddRange(FindRawPrograms(dir));
            if (info.PatchPaths.Count == 0) info.PatchPaths.AddRange(FindPatches(dir));
            return info;
        }
        catch { return null; }
    }

    // ========== sparse 镜像展开 ==========

    /// <summary>检测文件是否为 Android sparse 镜像（magic 0x3AFF26ED）。</summary>
    public static bool IsSparseImage(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var buf = new byte[4];
            if (fs.Read(buf, 0, 4) < 4) return false;
            // sparse magic: 0x3AFF26ED (little-endian: ED 26 FF 3A)
            return buf[0] == 0xED && buf[1] == 0x26 && buf[2] == 0xFF && buf[3] == 0x3A;
        }
        catch { return false; }
    }

    /// <summary>
    /// 展开 Android sparse 镜像为 raw 镜像。
    /// sparse 格式：头 28 字节（magic/major/minor/file_hdr_sz/chksum/blk_sz/total_blks/total_chunks），
    /// 后跟 chunk（header 12 字节：type/reserved/chunk_sz + data）。
    /// type=0xCAC1 RAW（原样拷贝）、0xCAC2 FILL（fill 填充）、0xCAC3 DONT_CARE（跳过/空洞）、0xCAC4 CRC32。
    /// 返回展开后的文件路径；失败返回 null。
    /// </summary>
    public static string? ExpandSparse(string sparsePath, Action<string>? log = null)
    {
        // 展开产物写进登记的临时目录（操作收尾 CleanupWorkDirs 自动删除）。
        // 之前写在源文件旁边（.raw.img），单分区 4GB 的 sparse 会留一份双倍体积文件且无人清理。
        string outPath;
        try { outPath = Path.Combine(EdlComTools.NewWorkDir(), Path.GetFileNameWithoutExtension(sparsePath) + ".raw.img"); }
        catch { outPath = Path.ChangeExtension(sparsePath, ".raw.img"); }
        try
        {
            // 删除残骸必须等输出流释放：内联 File.Delete 在 using 持锁期间必失败（Windows 文件独占），
            // 异常被吞、损坏半成品一直留着 —— 核心逻辑只返回成败，清理统一放在这里做
            if (!TryExpandTo(sparsePath, outPath, log))
            {
                try { File.Delete(outPath); } catch { }
                return null;
            }
            return outPath;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[!] sparse 展开失败: {ex.Message}");
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
            return null;
        }
    }

    /// <summary>展开核心：成功返回 true。失败原因经 log 上报，残骸由调用方删除（此处不碰文件）。</summary>
    private static bool TryExpandTo(string sparsePath, string outPath, Action<string>? log)
    {
        using var fs = File.OpenRead(sparsePath);
        using var bw = new BinaryReader(fs);
        // sparse header（28 字节）：magic/major/minor/file_hdr_sz/chunk_hdr_sz/blk_sz/total_blks/total_chunks/checksum
        var magic = bw.ReadUInt32();
        if (magic != 0x3AFF26ED) { log?.Invoke("[!] 非 sparse 镜像"); return false; }
        bw.ReadUInt16(); // major
        bw.ReadUInt16(); // minor
        var fileHdrSz = bw.ReadUInt16();
        var chunkHdrSz = bw.ReadUInt16();
        var blkSz = bw.ReadUInt32(); // ← 必须在这里收下：旧实现读了没用，后面错把 chunk 类型当 blk_sz，展开产物全是坏的
        var totalBlks = bw.ReadUInt32();
        var totalChunks = bw.ReadUInt32();
        bw.ReadUInt32(); // checksum
        if (blkSz == 0 || totalBlks == 0 || chunkHdrSz < 12)
        { log?.Invoke("[!] sparse 头异常（blk_sz/total_blks/chunk_hdr_sz 非法）"); return false; }

        // 跳过 file header 剩余字节
        if (fileHdrSz > 28) fs.Seek(fileHdrSz - 28, SeekOrigin.Current);

        using var os = File.Create(outPath);
        // 先按声明大小建文件，DONT_CARE 段用 Seek 跳过 → 输出里的空洞落为稀疏零区
        os.SetLength(checked((long)totalBlks * blkSz));
        long writePos = 0;
        for (var i = 0u; i < totalChunks; i++)
        {
            if (fs.Position + 12 > fs.Length)
            { log?.Invoke($"[!] sparse 在第 {i} 个 chunk 处截断，展开失败"); return false; }
            var chunkType = bw.ReadUInt16();
            bw.ReadUInt16(); // reserved
            var chunkSz = bw.ReadUInt32(); // in blocks
            // 第 4 字段是 total_sz = chunk 头 + 数据的总字节数（AOSP libsparse 规范），
            // 不是纯数据长度 —— 早期实现当纯长度用，真实镜像每个 RAW chunk 多读 12 字节全线错位
            var chunkTotalSz = bw.ReadUInt32();
            if (chunkTotalSz < chunkHdrSz)
            { log?.Invoke($"[!] sparse 第 {i} 个 chunk total_sz({chunkTotalSz}) < 头长({chunkHdrSz})，展开失败"); return false; }
            var chunkDataSz = chunkTotalSz - chunkHdrSz;

            switch (chunkType)
            {
                case 0xCAC1: // RAW：数据长度必须严格等于 chunk_sz×blk_sz，否则流已错位，继续展开必是坏镜像
                    if (chunkDataSz != (long)chunkSz * blkSz)
                    { log?.Invoke($"[!] sparse RAW chunk 数据长度({chunkDataSz}) ≠ 块数×块大小({(long)chunkSz * blkSz})，展开失败"); return false; }
                    var remaining = chunkDataSz;
                    var buf = new byte[1 << 20];
                    while (remaining > 0)
                    {
                        var want = (int)Math.Min(buf.Length, remaining);
                        var n = fs.Read(buf, 0, want);
                        if (n <= 0)
                        { log?.Invoke("[!] sparse RAW chunk 数据不足（文件截断），展开失败"); return false; }
                        os.Write(buf, 0, n);
                        remaining -= (uint)n;
                    }
                    writePos += (long)chunkSz * blkSz;
                    break;
                case 0xCAC2: // FILL：数据恒 4 字节填充值
                    if (chunkDataSz != 4)
                    { log?.Invoke($"[!] sparse FILL chunk 数据长度({chunkDataSz}) ≠ 4，展开失败"); return false; }
                    var fillVal = bw.ReadUInt32();
                    var fillBuf = BitConverter.GetBytes(fillVal);
                    var fillBytes = (long)chunkSz * blkSz;
                    for (long b = 0; b < fillBytes; b += fillBuf.Length)
                        os.Write(fillBuf, 0, (int)Math.Min(fillBuf.Length, fillBytes - b));
                    writePos += fillBytes;
                    break;
                case 0xCAC3: // DONT_CARE：输出流位置也必须跳过去 —— 旧实现不 seek，后续数据全部前移、镜像损坏
                    os.Seek((long)chunkSz * blkSz, SeekOrigin.Current);
                    writePos += (long)chunkSz * blkSz;
                    break;
                case 0xCAC4: // CRC32：数据恒 4 字节，跳过（不校验，部分工具会填垃圾值）
                    if (chunkDataSz != 4)
                    { log?.Invoke($"[!] sparse CRC32 chunk 数据长度({chunkDataSz}) ≠ 4，展开失败"); return false; }
                    fs.Seek(chunkDataSz, SeekOrigin.Current);
                    break;
                default:
                    log?.Invoke($"[!] 未知 sparse chunk 类型: 0x{chunkType:X4}");
                    return false;
            }
        }
        if (writePos != (long)totalBlks * blkSz)
        { log?.Invoke($"[!] sparse 展开长度不符（头声明 {totalBlks} 块，实际 {writePos / blkSz} 块），文件已丢弃"); return false; }
        log?.Invoke($"[+] sparse 已展开: {Path.GetFileName(outPath)} ({writePos / (double)(1L << 20):0.#} MB)");
        return true;
    }
}
