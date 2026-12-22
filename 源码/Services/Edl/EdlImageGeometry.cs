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

    /// <summary>
    /// A GPT row's sector count is partition capacity, but Firehose program XML must describe
    /// the sectors occupied by this image. The caller reports capacity overruns but may allow them.
    /// </summary>
    public static long ResolveProgramSectors(long imageBytes, int sectorSize)
    {
        var imageSectors = ResolveDynamicSectors(false, imageBytes, sectorSize);
        if (imageSectors <= 0)
            throw new InvalidDataException("镜像为空，拒绝生成 Firehose 写入范围。");
        return imageSectors;
    }

    public static long ResolveTransferChunkSectors(int maxChunkBytes, int sectorSize)
    {
        if (maxChunkBytes <= 0 || sectorSize <= 0) throw new ArgumentOutOfRangeException(nameof(maxChunkBytes));
        var sectors = maxChunkBytes / sectorSize;
        if (sectors <= 0) throw new InvalidDataException("Firehose chunk 上限小于一个逻辑扇区。");
        return sectors;
    }

    public static long TransferChunkCount(long totalSectors, long chunkSectors)
    {
        if (totalSectors < 0 || chunkSectors <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSectors));
        return totalSectors == 0 ? 0 : checked((totalSectors + chunkSectors - 1) / chunkSectors);
    }
}
