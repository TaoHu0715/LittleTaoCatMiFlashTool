// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using RomExtractor.AbDownload.Utils;

namespace RomExtractor.AbDownload.DownloadItem;

/// <summary>
/// 下载任务运行时状态（忠实移植自原版 downloaditem/DownloadJobStatus.kt）。
/// </summary>
public abstract class DownloadJobStatus
{
    public int Order { get; }
    protected DownloadStatus DownloadStatusValue { get; }

    protected DownloadJobStatus(int order, DownloadStatus status)
    {
        Order = order;
        DownloadStatusValue = status;
    }

    public DownloadStatus AsDownloadStatus() => DownloadStatusValue;

    public interface IActive { }
    public interface ICanBeResumed { }

    public sealed class Downloading : DownloadJobStatus, IActive
    {
        public Downloading() : base(0, DownloadStatus.Downloading) { }
    }

    public sealed class Retrying : DownloadJobStatus, IActive
    {
        public long TimeUntilRetry { get; }
        public Retrying(long timeUntilRetry) : base(0, DownloadStatus.Paused) { TimeUntilRetry = timeUntilRetry; }
    }

    public sealed class Resuming : DownloadJobStatus, IActive
    {
        public Resuming() : base(0, DownloadStatus.Downloading) { }
    }

    public sealed class PreparingFile : DownloadJobStatus, IActive
    {
        public int? Percent { get; }
        public PreparingFile(int? percent) : base(1, DownloadStatus.Downloading) { Percent = percent; }
    }

    public sealed class Canceled : DownloadJobStatus, ICanBeResumed
    {
        public Exception Error { get; }
        public Canceled(Exception e)
            : base(2, ExceptionUtils.IsNormalCancellation(e) ? DownloadStatus.Paused : DownloadStatus.Error)
        {
            Error = e;
        }
    }

    public sealed class Idle : DownloadJobStatus, ICanBeResumed
    {
        public Idle() : base(2, DownloadStatus.Added) { }
    }

    public sealed class Finished : DownloadJobStatus
    {
        public Finished() : base(3, DownloadStatus.Completed) { }
    }
}
