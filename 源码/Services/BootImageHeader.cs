using System.Buffers.Binary;

namespace RomExtractor.Services;

/// <summary>按 Android 镜像头及实际内容长度识别分区，不使用文件名推断。</summary>
internal static class BootImageHeader
{
    internal sealed record Info(string Kind, uint HeaderVersion, uint OsVersion, long KernelSize, long RamdiskSize);

    public static Info? Probe(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var header = new byte[(int)Math.Min(stream.Length, 2128)];
            stream.ReadExactly(header);
            var data = header.AsSpan();
            if (data.Length < 8) return null;
            if (data[..8].SequenceEqual("VNDRBOOT"u8))
                return ReadVendor(data, (ulong)stream.Length);
            if (!data[..8].SequenceEqual("ANDROID!"u8) || data.Length < 44) return null;

            var version = U32(data, 40);
            return version switch
            {
                <= 2 => ReadLegacy(data, (ulong)stream.Length, version),
                3 or 4 => ReadModern(data, (ulong)stream.Length, version),
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    private static Info? ReadLegacy(ReadOnlySpan<byte> data, ulong length, uint version)
    {
        var headerSize = version switch { 0 => 1632, 1 => 1648, _ => 1660 };
        if (data.Length < headerSize) return null;
        var pageSize = U32(data, 36);
        if (!ValidPageSize(pageSize) || pageSize < headerSize) return null;
        if (version > 0 && U32(data, 1644) != headerSize) return null;

        var kernel = U32(data, 8);
        var ramdisk = U32(data, 16);
        if (kernel == 0) return null;
        ulong cursor = pageSize;
        if (!Section(ref cursor, kernel, pageSize, length)
            || !Section(ref cursor, ramdisk, pageSize, length)
            || !Section(ref cursor, U32(data, 24), pageSize, length)) return null;

        if (version > 0)
        {
            var recoveryDtbo = U32(data, 1632);
            if (recoveryDtbo != 0 && BinaryPrimitives.ReadUInt64LittleEndian(data[1636..]) != cursor)
                return null;
            if (!Section(ref cursor, recoveryDtbo, pageSize, length)) return null;
        }
        if (version == 2 && !Section(ref cursor, U32(data, 1648), pageSize, length)) return null;
        return new Info("boot", version, U32(data, 44), kernel, ramdisk);
    }

    private static Info? ReadModern(ReadOnlySpan<byte> data, ulong length, uint version)
    {
        var headerSize = version == 3 ? 1580 : 1584;
        if (data.Length < headerSize || U32(data, 20) != headerSize) return null;
        var kernel = U32(data, 8);
        var ramdisk = U32(data, 12);
        // init_boot uses v4 and contains the generic ramdisk, without a kernel.
        if (kernel == 0 && (version != 4 || ramdisk == 0)) return null;
        ulong cursor = 4096;
        if (!Section(ref cursor, kernel, 4096, length)
            || !Section(ref cursor, ramdisk, 4096, length)
            || (version == 4 && !Section(ref cursor, U32(data, 1580), 4096, length))) return null;
        return new Info(kernel == 0 ? "init_boot" : "boot", version, U32(data, 16), kernel, ramdisk);
    }

    private static Info? ReadVendor(ReadOnlySpan<byte> data, ulong length)
    {
        if (data.Length < 12) return null;
        var version = U32(data, 8);
        var headerSize = version switch { 3 => 2112, 4 => 2128, _ => 0 };
        if (headerSize == 0 || data.Length < headerSize || U32(data, 2096) != headerSize) return null;
        var pageSize = U32(data, 12);
        if (!ValidPageSize(pageSize)) return null;
        var ramdisk = U32(data, 24);
        ulong cursor = Align((ulong)headerSize, pageSize);
        if (cursor > length || !Section(ref cursor, ramdisk, pageSize, length)
            || !Section(ref cursor, U32(data, 2100), pageSize, length)) return null;
        if (version == 4)
        {
            var tableSize = U32(data, 2112);
            var entryCount = U32(data, 2116);
            var entrySize = U32(data, 2120);
            if ((entryCount != 0 && entrySize < 108) || (ulong)entryCount * entrySize != tableSize
                || !Section(ref cursor, tableSize, pageSize, length)
                || !Section(ref cursor, U32(data, 2124), pageSize, length)) return null;
        }
        return new Info("vendor_boot", version, 0, 0, ramdisk);
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private static bool ValidPageSize(uint size) =>
        size >= 512 && size <= 1024 * 1024 && (size & (size - 1)) == 0;

    private static ulong Align(ulong size, uint pageSize) =>
        (size + pageSize - 1) / pageSize * pageSize;

    private static bool Section(ref ulong cursor, uint size, uint pageSize, ulong length)
    {
        if (size == 0) return true;
        if (cursor > length || size > length - cursor) return false;
        cursor += Align(size, pageSize);
        return true;
    }
}
