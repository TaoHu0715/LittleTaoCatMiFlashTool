// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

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
    /// <summary>已下载到的位置（含）。下载线程写、UI/进度线程读，用 Interlocked 保证
    /// 原子性与可见性（32 位下普通 long 读写有撕裂风险）。</summary>
    public long Current
    {
        get => Interlocked.Read(ref _current);
        set => Interlocked.Exchange(ref _current, value);
    }

    public RangedPart(long from, long? to, long? current = null)
    {
        From = from;
        To = to;
        _current = current ?? from;
    }

    public long HowMuchProceed() => Current - From;
    public void ResetCurrent() => Interlocked.Exchange(ref _current, From);

    private PartDownloadStatus _status = new PartDownloadStatus.Idle();
    public PartDownloadStatus Status => _status;
    public event Action<PartDownloadStatus>? StatusChanged;

    public void SetStatus(PartDownloadStatus status)
    {
        _status = status;
        StatusChanged?.Invoke(status);
    }

    /// <summary>剩余字节数（含两端）。</summary>
    public long? RemainingLength => To.HasValue ? (To.Value - Current) + 1 : null;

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
    public bool IsCompleted => To.HasValue && Current == To.Value + 1;

    public bool IsBlind => To is null;

    /// <summary>盲段到达 EOF 时标记完成：to = current - 1。</summary>
    public void SetBlindAsCompleted() => To = Current - 1;

    public long GetID() => From;

    public RangedPart Clone() => new(From, To, Current);

    public override string ToString() => $"RangedPart({From}-{To} cur={Current})";
}
