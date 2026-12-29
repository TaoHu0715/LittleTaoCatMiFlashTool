namespace RomExtractor.Services;

/// <summary>解压炸弹保护：目录预检和流式写出共用同一组上限。</summary>
internal static class ArchiveExtractionLimits
{
    // ROM 包通常远低于这个比例；保留足够余量给高度可压缩的脚本/稀疏数据。
    public const double MaxExpansionRatio = 200.0;
    // 很小的压缩包允许最多膨胀到 1 GiB，避免把正常的小文本包误判成炸弹。
    public const long MinimumExpandedBytes = 1L * 1024 * 1024 * 1024;
    // 防止“压缩包很大所以按比例放大”绕过保护。
    public const long AbsoluteExpandedBytes = 4L * 1024 * 1024 * 1024 * 1024;

    public static long GetMaximumExpandedBytes(long compressedBytes)
    {
        if (compressedBytes <= 0) return MinimumExpandedBytes;
        var byRatio = compressedBytes > (long)(AbsoluteExpandedBytes / MaxExpansionRatio)
            ? AbsoluteExpandedBytes
            : (long)Math.Ceiling(compressedBytes * MaxExpansionRatio);
        return Math.Min(AbsoluteExpandedBytes, Math.Max(MinimumExpandedBytes, byRatio));
    }

    public static void CheckDeclaredTotal(long compressedBytes, long expandedBytes)
    {
        if (expandedBytes < 0 || expandedBytes > AbsoluteExpandedBytes)
            throw new InvalidDataException($"压缩包声明的解压大小超过安全上限（{Format(AbsoluteExpandedBytes)}）。");
        var limit = GetMaximumExpandedBytes(compressedBytes);
        if (expandedBytes > limit)
        {
            var ratio = compressedBytes > 0 ? expandedBytes / (double)compressedBytes : double.PositiveInfinity;
            throw new InvalidDataException(
                $"压缩包解压比例异常（约 {ratio:0.##}:1），预计输出 {Format(expandedBytes)}，超过限制 {Format(limit)}。" );
        }
    }

    public static void CheckWritten(long compressedBytes, long expandedBytes)
    {
        var limit = GetMaximumExpandedBytes(compressedBytes);
        if (expandedBytes > limit || expandedBytes > AbsoluteExpandedBytes)
            throw new InvalidDataException(
                $"解压输出超过安全限制（已写出 {Format(expandedBytes)}，限制 {Format(limit)}），已停止解压。" );
    }

    private static string Format(long bytes) => bytes >= 1L << 30
        ? $"{bytes / (double)(1L << 30):0.##} GiB"
        : $"{bytes / (double)(1L << 20):0.##} MiB";
}
