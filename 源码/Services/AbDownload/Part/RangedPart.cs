namespace RomExtractor.AbDownload.Part;

/// <summary>
/// 字节区间分段（忠实移植自原版 part/RangedPart.kt）。
/// </summary>
public sealed class RangedPart : IDownloadPart
{
    public long From { get; set; }

    /// <summary>结束位置（含），null = 盲段（未知总长）。</summary>
    public long? To { get; set; }

    private long _current;
    public long Current { get => _current; set => _current = value; }

    public RangedPart(long from, long? to, long? current = null)
    {
        From = from;
        To = to;
        _current = current ?? from;
    }

    public long HowMuchProceed() => _current - From;
    public void ResetCurrent() => _current = From;

    private PartDownloadStatus _status = new PartDownloadStatus.Idle();
    public PartDownloadStatus Status => _status;
    public event Action<PartDownloadStatus>? StatusChanged;

    public void SetStatus(PartDownloadStatus status)
    {
        _status = status;
        StatusChanged?.Invoke(status);
    }

    /// <summary>剩余字节数（含两端）。</summary>
    public long? RemainingLength => To.HasValue ? (To.Value - _current) + 1 : null;

    /// <summary>分段总长度（含两端）。</summary>
    public long? PartLength => To.HasValue ? (To.Value - From) + 1 : null;

    public int? Percent
    {
        get
        {
            var len = PartLength;
            if (len is null || len.Value == 0) return null;
            return (int)(HowMuchProceed() * 100.0 / len.Value);
        }
    }

    /// <summary>因两端含，完成位置是 to + 1。</summary>
    public bool IsCompleted => To.HasValue && _current == To.Value + 1;

    public bool IsBlind => To is null;

    /// <summary>盲段到达 EOF 时标记完成：to = current - 1。</summary>
    public void SetBlindAsCompleted() => To = _current - 1;

    public long GetID() => From;

    public RangedPart Clone() => new(From, To, _current);

    public override string ToString() => $"RangedPart({From}-{To} cur={_current})";
}
