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
            catch { /* 忽略单个 XML 解析失败 */ }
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


}
