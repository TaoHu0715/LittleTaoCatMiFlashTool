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

    /// <summary>安全区扩展步长（1MB）。</summary>
    public const long SAFE_ZONE_SIZE = 128 * 8192;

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

    /// <summary>仅当安全区外剩余 >= SAFE_ZONE_SIZE 时才值得拆。</summary>
    public bool CanSplit()
    {
        if (Part.To is null) return false;
        var delta = Part.To!.Value - SafeZone;
        return delta >= SAFE_ZONE_SIZE;
    }

    public override string ToString() =>
        $"PartSplitSupport(part={Part}, safeZone={SafeZone}, remainingSafe={RemainingSafe()})";
}
