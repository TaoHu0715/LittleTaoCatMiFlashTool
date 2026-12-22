using System.Buffers.Binary;
using System.Text;

namespace RomExtractor.Services.Edl;

public sealed record EdlGptPartition(
    string Name, long FirstLba, long LastLba, long NumSectors, long SizeBytes, string TypeGuid);

public sealed record EdlGptLayout(
    int SectorSize, long PrimarySectors, long BackupStartSector, long BackupSectors,
    long BackupLba, IReadOnlyList<EdlGptPartition> Partitions);

/// <summary>Parses a primary GPT dump beginning at disk byte zero without assuming its logical sector size.</summary>
public static class EdlGptGeometry
{
    public static EdlGptLayout? Parse(byte[] data, int suggestedSectorSize = 4096, bool skipInvalidEntries = false)
    {
        ArgumentNullException.ThrowIfNull(data);
        string? failure = null;
        foreach (var size in CandidateSectorSizes(data, suggestedSectorSize))
        {
            try { return ParseAtSectorSize(data, size, skipInvalidEntries); }
            catch (InvalidDataException ex) { failure ??= ex.Message; }
            catch (OverflowException) { failure ??= "GPT 容量或偏移超出可支持范围。"; }
        }
        if (failure is not null) throw new InvalidDataException(failure);
        return null;
    }

    /// <summary>Returns the bytes needed from disk byte zero using a CRC-checked primary header.</summary>
    public static long? GetRequiredPrimaryBytes(byte[] data, int suggestedSectorSize = 4096)
    {
        ArgumentNullException.ThrowIfNull(data);
        string? failure = null;
        foreach (var size in CandidateSectorSizes(data, suggestedSectorSize))
        {
            try
            {
                var header = ParseHeader(data, size);
                return checked(header.EntryOffset + header.EntryBytes);
            }
            catch (InvalidDataException ex) { failure ??= ex.Message; }
            catch (OverflowException) { failure ??= "GPT 容量或偏移超出可支持范围。"; }
        }
        if (failure is not null) throw new InvalidDataException(failure);
        return null;
    }

    /// <summary>Validates a paired backup header and returns its actual array-to-header region, including any gap.</summary>
    public static (long StartSector, long NumSectors) GetBackupRegion(
        byte[] primaryData, byte[] backupHeader, int suggestedSectorSize = 4096)
    {
        ArgumentNullException.ThrowIfNull(primaryData);
        ArgumentNullException.ThrowIfNull(backupHeader);
        try
        {
            var layout = Parse(primaryData, suggestedSectorSize)
                ?? throw Invalid("未找到可验证的主 GPT，无法确认备用分区表范围。");
            var primary = ParseHeader(primaryData, layout.SectorSize);
            if (backupHeader.Length < layout.SectorSize) throw Invalid("备用 GPT 头所在扇区不完整。");
            var backup = backupHeader.AsSpan();
            ValidateHeaderCrc(backup, layout.SectorSize);
            if (U64(backup, 24) != (ulong)primary.BackupLba || U64(backup, 32) != 1)
                throw Invalid("主备 GPT 头位置不匹配。");
            if (new Guid(backup.Slice(56, 16)) != primary.DiskGuid
                || U64(backup, 40) != (ulong)primary.FirstUsable
                || U64(backup, 48) != (ulong)primary.LastUsable
                || U32(backup, 80) != primary.EntryCount
                || U32(backup, 84) != primary.EntrySize
                || U32(backup, 88) != primary.EntryCrc)
                throw Invalid("主备 GPT 磁盘标识、可用范围或分区条目信息不一致。");

            var entryLba = CheckedLba(U64(backup, 72));
            if (entryLba <= primary.LastUsable || entryLba >= primary.BackupLba
                || primary.EntrySectors > primary.BackupLba - entryLba)
                throw Invalid("备用 GPT 条目数组与可用分区或备用头重叠。");
            var sectors = checked(primary.BackupLba - entryLba + 1);
            _ = checked(entryLba * layout.SectorSize);
            _ = checked(sectors * layout.SectorSize);
            return (entryLba, sectors);
        }
        catch (OverflowException)
        {
            throw Invalid("备用 GPT 容量或偏移超出可支持范围。");
        }
    }

    private static IEnumerable<int> CandidateSectorSizes(byte[] data, int suggestedSectorSize)
    {
        foreach (var size in new[] { suggestedSectorSize, 512, 4096 }.Distinct())
            if (size >= 512 && size <= 65536 && (size & (size - 1)) == 0
                && data.Length >= size + 8 && data.AsSpan(size, 8).SequenceEqual("EFI PART"u8))
                yield return size;
    }

    private sealed record HeaderGeometry(
        long BackupLba, long FirstUsable, long LastUsable, Guid DiskGuid, uint EntryCount, uint EntrySize, uint EntryCrc,
        long EntryBytes, long EntryOffset, long PrimarySectors, long BackupStart, long EntrySectors);

    private static HeaderGeometry ParseHeader(byte[] data, int sectorSize)
    {
        if (data.Length < sectorSize + 92) throw Invalid("GPT 头不完整。");
        var header = data.AsSpan(sectorSize);
        ValidateHeaderCrc(header, sectorSize);
        if (U64(header, 24) != 1) throw Invalid("读取到的不是磁盘 LBA1 主 GPT 头。");

        var backupLba = CheckedLba(U64(header, 32));
        _ = checked((backupLba + 1) * sectorSize);
        var firstUsable = CheckedLba(U64(header, 40));
        var lastUsable = CheckedLba(U64(header, 48));
        var entryLba = CheckedLba(U64(header, 72));
        var count = U32(header, 80);
        var entrySize = U32(header, 84);
        if (count == 0 || count > 4096 || entrySize < 128 || entrySize > 4096
            || (entrySize & (entrySize - 1)) != 0 || entryLba < 2)
            throw Invalid("GPT 分区条目数量、大小或起始位置无效。");

        var entryBytes = checked((long)count * entrySize);
        var entrySectors = checked((entryBytes + sectorSize - 1) / sectorSize);
        var primarySectors = checked(entryLba + entrySectors);
        // The primary header does not store the backup array address. This is the
        // conventional contiguous layout; callers must read the backup header for noncontiguous layouts.
        var backupStart = checked(backupLba - entrySectors);
        if (firstUsable < primarySectors || lastUsable < firstUsable
            || backupStart <= lastUsable || backupLba <= backupStart)
            throw Invalid("GPT 可用范围与主备分区表重叠或无效。");

        return new(backupLba, firstUsable, lastUsable, new Guid(header.Slice(56, 16)), count, entrySize, U32(header, 88),
            entryBytes, checked(entryLba * sectorSize), primarySectors, backupStart, entrySectors);
    }

    private static void ValidateHeaderCrc(ReadOnlySpan<byte> header, int sectorSize)
    {
        if (header.Length < 92 || !header[..8].SequenceEqual("EFI PART"u8))
            throw Invalid("GPT 头签名无效或内容不完整。");
        var headerSize = U32(header, 12);
        if (headerSize < 92 || headerSize > sectorSize || headerSize > header.Length)
            throw Invalid("GPT 头长度无效。");
        var headerCopy = header[..(int)headerSize].ToArray();
        var headerCrc = U32(headerCopy, 16);
        headerCopy.AsSpan(16, 4).Clear();
        if (Crc32(headerCopy) != headerCrc) throw Invalid("GPT 头 CRC 校验失败，无法确认分区容量。");
    }

    private static EdlGptLayout ParseAtSectorSize(byte[] data, int sectorSize, bool skipInvalidEntries = false)
    {
        var header = ParseHeader(data, sectorSize);
        var entryOffset = header.EntryOffset;
        var entryBytes = header.EntryBytes;
        if (entryOffset > data.LongLength || entryBytes > data.LongLength - entryOffset)
            throw Invalid($"GPT 分区条目数组不完整，需要 {checked(entryOffset + entryBytes)} 字节。");
        var entries = data.AsSpan(checked((int)entryOffset), checked((int)entryBytes));
        if (Crc32(entries) != header.EntryCrc)
            throw Invalid("GPT 分区条目 CRC 校验失败，无法确认分区容量。");

        var partitions = new List<EdlGptPartition>();
        for (var i = 0; i < header.EntryCount; i++)
        {
            var entry = entries.Slice(checked(i * (int)header.EntrySize), (int)header.EntrySize);
            var type = new Guid(entry[..16]);
            if (type == Guid.Empty) continue;
            var first = CheckedLba(U64(entry, 32));
            var last = CheckedLba(U64(entry, 40));
            if (first < header.FirstUsable || last < first || last > header.LastUsable)
            {
                if (skipInvalidEntries) continue;
                throw Invalid($"GPT 第 {i + 1} 个分区范围无效（first={first}, last={last}, usable={header.FirstUsable}-{header.LastUsable}）。");
            }
            var sectors = checked(last - first + 1);
            var bytes = checked(sectors * sectorSize);
            var name = Encoding.Unicode.GetString(entry.Slice(56, 72)).TrimEnd('\0', ' ');
            partitions.Add(new(name, first, last, sectors, bytes, type.ToString("D").ToUpperInvariant()));
        }
        var sorted = partitions.OrderBy(p => p.FirstLba).ToArray();
        for (var i = 1; i < sorted.Length; i++)
            if (sorted[i].FirstLba <= sorted[i - 1].LastLba)
                throw Invalid("GPT 分区范围重叠，无法确认可安全读写的容量。");
        return new(sectorSize, header.PrimarySectors, header.BackupStart, header.EntrySectors + 1, header.BackupLba, partitions);
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset)
        => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));

    private static ulong U64(ReadOnlySpan<byte> data, int offset)
        => BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));

    private static long CheckedLba(ulong value) => checked((long)value);
    private static InvalidDataException Invalid(string message) => new(message);

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1)));
        }
        return ~crc;
    }
}
