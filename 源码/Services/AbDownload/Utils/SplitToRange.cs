// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.Utils;

/// <summary>
/// 分段计算（忠实移植自原版 utils/SplitToRange.kt）。
/// 将文件按 minPartSize/maxPartCount 规则均分为若干 [from, to] 闭区间。
/// </summary>
public static class SplitToRange
{
    /// <summary>
    /// 把 <paramref name="size"/> 字节均分，每段至少 <paramref name="minPartSize"/>，
    /// 最多 <paramref name="maxPartCount"/> 段，返回闭区间列表（含两端）。
    /// </summary>
    public static List<(long From, long To)> Split(long size, long minPartSize, long maxPartCount)
    {
        if (size < 1) throw new ArgumentOutOfRangeException(nameof(size), $"size must be >= 1 passed: {size}");
        if (minPartSize < 1) throw new ArgumentOutOfRangeException(nameof(minPartSize), $"minPartSize must be >= 1 passed: {minPartSize}");
        if (maxPartCount < 1) throw new ArgumentOutOfRangeException(nameof(maxPartCount), $"maxPartCount must be >= 1 passed: {maxPartCount}");

        // 向下取整：段数 = size/minPartSize 才能保证每段 >= minPartSize。
        // 早先用向上取整（ceil），size 略超 minPartSize 倍数时会切出半个小段
        //（如 131073 字节 + 128KB 最小段 → 2×64KB，违反 MinPartSize 设置）
        var minParts = Math.Max(1, size / minPartSize);
        var actualPartCount = Math.Min(maxPartCount, minParts);
        var idealPartSize = size / actualPartCount;
        var ranges = new List<(long From, long To)>((int)actualPartCount);
        long start = 0, end = 0;
        for (long i = 1; i <= actualPartCount; i++)
        {
            end = start + idealPartSize - 1;
            if (i <= size % actualPartCount) end++;
            ranges.Add((start, end));
            start = end + 1;
        }
        return ranges;
    }
}
