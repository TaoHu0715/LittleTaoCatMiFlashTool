namespace RomExtractor.Services.Edl;

public static class EdlImageGeometry
{
    private const uint SparseMagic = 0xED26FF3A;
    private const int SparseHeaderMinimum = 28;

    public static long GetSparseExpandedBytes(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != SparseMagic) throw new InvalidDataException("不是 Android sparse 镜像");
        var major = reader.ReadUInt16();
        reader.ReadUInt16();
        var fileHeaderSize = reader.ReadUInt16();
        var chunkHeaderSize = reader.ReadUInt16();
        var blockSize = reader.ReadUInt32();
        var totalBlocks = reader.ReadUInt32();
        var totalChunks = reader.ReadUInt32();
        reader.ReadUInt32();
        if (major != 1 || fileHeaderSize < SparseHeaderMinimum || chunkHeaderSize < 12 ||
            blockSize == 0 || totalBlocks == 0 || totalChunks == 0)
            throw new InvalidDataException("Android sparse 头部无效");
        return checked((long)blockSize * totalBlocks);
    }

    public static long ResolveDynamicSectors(bool sparse, long fileBytes, int sectorSize, string? sparsePath = null)
    {
        if (sectorSize <= 0 || fileBytes < 0) throw new ArgumentOutOfRangeException(nameof(sectorSize));
        var logicalBytes = sparse
            ? GetSparseExpandedBytes(sparsePath ?? throw new ArgumentNullException(nameof(sparsePath)))
            : fileBytes;
        return checked((logicalBytes + sectorSize - 1) / sectorSize);
    }
}
