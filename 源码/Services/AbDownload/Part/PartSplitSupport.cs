// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.Part;

/// <summary>
/// 动态分段拆分逻辑（忠实移植自原版 part/PartSplitSupport.kt）。
/// SafeZone（安全区）机制：每段维护安全读取边界，仅安全区外的剩余数据可被拆给其他 worker。
/// </summary>
public sealed class PartSplitSupport
{
    public RangedPart Part { get; }
    private readonly object _partEndLock;

    /// <summary>安全区上界。</summary>
    public long SafeZone { get; set; }

    /// <summary>安全区扩展步长（读缓冲前瞻，128KB）：≥80KB 读块即可周转；
    /// 若沿用 1MB，小段（&lt;1MB+缓冲）第一次扩展就被安全区吞到 To，永远拆不出去。</summary>
    public const long SAFE_ZONE_SIZE = 128 * 1024;

    /// <summary>可拆分的最小外侧余量（64KB）：更小的余量拆出来的新段也能并行，
    /// 慢源尾段才能持续被空闲线程分走；段数由 4×线程数上限兜底。</summary>
    public const long MIN_SPLIT_DELTA = 64 * 1024;

    public PartSplitSupport(RangedPart part, object? partEndLock = null)
    {
        Part = part;
        _partEndLock = partEndLock ?? new object();
        SafeZone = part.Current - 1;
    }

    /// <summary>安全区内剩余可读字节数。</summary>
    public long RemainingSafe() => Math.Max(0, SafeZone + 1 - Part.Current);

    /// <summary>返回本次可读字节数；需要时尝试扩展安全区（对齐原版 howMuchCanRead）。</summary>
    public long HowMuchCanRead(long? expandToBufferSize = null, bool? tryToExtendSafeZone = null)
    {
        var tryExtend = tryToExtendSafeZone ?? (expandToBufferSize is not null);
        var defaultRemaining = RemainingSafe();
        if (tryExtend)
        {
            if (expandToBufferSize is not null)
            {
                if (defaultRemaining < expandToBufferSize)
                {
                    if (ExtendSafeZone()) return RemainingSafe();
                }
            }
            else if (defaultRemaining == 0L)
            {
                if (ExtendSafeZone()) return RemainingSafe();
            }
        }
        return defaultRemaining;
    }

    /// <summary>把安全区向后推进 min(remaining, SAFE_ZONE_SIZE)。</summary>
    public bool ExtendSafeZone()
    {
        lock (_partEndLock)
        {
            var remaining = Part.RemainingLength ?? long.MaxValue;
            if (remaining == 0L) return false;

            var oldSafeZone = SafeZone;
            var newSafeZone = Math.Min(oldSafeZone + Math.Min(remaining, SAFE_ZONE_SIZE),
                                       Part.To ?? long.MaxValue);
            if (oldSafeZone == newSafeZone) return false;
            SafeZone = newSafeZone;
            return true;
        }
    }

    /// <summary>拆分当前段：安全区外数据对半分，后半段返回给新 worker（对齐原版 splitPart）。</summary>
    public RangedPart? SplitPart()
    {
        lock (_partEndLock)
        {
            if (!CanSplit()) return null;

            var delta = Part.To!.Value - SafeZone;
            var safeZoneToEnd = SafeZone + (delta / 2) + (delta % 2);
            if (safeZoneToEnd + 1 > Part.To!.Value) return null;

            var newPart = new RangedPart(safeZoneToEnd + 1, Part.To!.Value);
            Part.To = safeZoneToEnd;
            return newPart;
        }
    }

    /// <summary>仅当安全区外剩余 >= MIN_SPLIT_DELTA 时才值得拆（防止拆出比初始段还小的碎段）。</summary>
    public bool CanSplit()
    {
        if (Part.To is null) return false;
        var delta = Part.To!.Value - SafeZone;
        return delta >= MIN_SPLIT_DELTA;
    }

    public override string ToString() =>
        $"PartSplitSupport(part={Part}, safeZone={SafeZone}, remainingSafe={RemainingSafe()})";
}
