using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace RomExtractor.Services.Edl;

public sealed record RawProgramEntry(string FileName, string Label, int PhysicalPartition,
    long StartSector, string? StartSectorExpression, long NumSectors, int SectorSize,
    long FileSectorOffset, bool Sparse);

/// <summary>解析厂商给出的扇区地址与文件范围，无需读取设备分区表。</summary>
public static class EdlRawProgramXml
{
    private const string DiskEndPrefix = "NUM_DISK_SECTORS-";

    public static List<RawProgramEntry> Read(string path)
    {
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        var document = XDocument.Load(reader, LoadOptions.SetLineInfo);
        var entries = new List<RawProgramEntry>();

        foreach (var element in document.Descendants().Where(e =>
                     e.Name.LocalName.Equals("program", StringComparison.OrdinalIgnoreCase)))
        {
            string? Value(string name) => element.Attribute(name)?.Value.Trim();
            var file = Value("filename") ?? "";
            var label = Value("label") ?? "";
            if (file.Length == 0 && label.Length == 0) continue;

            InvalidDataException Invalid(string name) =>
                new($"第 {((IXmlLineInfo)element).LineNumber} 行（{(label.Length > 0 ? label : file)}）的 {name} 无效");

            long Number(string name, long? fallback = null)
            {
                var raw = Value(name);
                if (raw is null && fallback.HasValue) return fallback.Value;
                if (raw is not null && TryNumber(raw, out var number)) return number;
                throw Invalid(name);
            }

            var lun = Number("physical_partition_number");
            if (lun > int.MaxValue) throw Invalid("physical_partition_number");
            var sectorSize = Number("SECTOR_SIZE_IN_BYTES");
            if (sectorSize is < 512 or > 65536 || (sectorSize & (sectorSize - 1)) != 0)
                throw Invalid("SECTOR_SIZE_IN_BYTES");

            var start = Value("start_sector");
            var startSector = -1L;
            string? expression = null;
            if (start is not null && TryNumber(start, out var absolute))
                startSector = absolute;
            else if (start is not null && start.StartsWith(DiskEndPrefix, StringComparison.Ordinal) &&
                     long.TryParse(start[DiskEndPrefix.Length..].TrimEndSingleDot(), NumberStyles.None,
                         CultureInfo.InvariantCulture, out var distance) && distance > 0)
                expression = FormattableString.Invariant($"{DiskEndPrefix}{distance}.");
            else
                throw Invalid("start_sector");

            var count = Number("num_partition_sectors", 0);
            var offset = Number("file_sector_offset", 0);
            if (count > long.MaxValue / sectorSize) throw Invalid("num_partition_sectors");
            if (offset > long.MaxValue / sectorSize) throw Invalid("file_sector_offset");
            entries.Add(new RawProgramEntry(file, label, (int)lun, startSector, expression, count,
                (int)sectorSize, offset, string.Equals(Value("sparse"), "true", StringComparison.OrdinalIgnoreCase)));
        }

        if (entries.Count == 0) throw new InvalidDataException("没有可用的 <program> 条目");
        return entries;
    }

    private static bool TryNumber(string value, out long number) =>
        (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out number)
            : long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number)) && number >= 0;

    private static ReadOnlySpan<char> TrimEndSingleDot(this string value) =>
        value.EndsWith('.') ? value.AsSpan(0, value.Length - 1) : value.AsSpan();
}
