// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.Part;

/// <summary>
/// 分段下载状态（忠实移植自原版 part/PartDownloadStatus.kt）。
/// </summary>
public abstract class PartDownloadStatus
{
    public interface IActive { }
    public interface IInactive { }

    public sealed class Idle : PartDownloadStatus, IInactive
    {
        public override string ToString() => "IDLE";
    }

    public sealed class Canceled : PartDownloadStatus, IInactive
    {
        public Exception Error { get; }
        public Canceled(Exception e) => Error = e;

        public bool IsNormalCancellation() =>
            Utils.ExceptionUtils.IsNormalCancellation(Error);

        public override string ToString() => "Canceled";
    }

    public sealed class Completed : PartDownloadStatus, IInactive
    {
        public override string ToString() => "Completed";
    }

    public sealed class Connecting : PartDownloadStatus, IActive
    {
        public override string ToString() => "Connecting";
    }

    public sealed class ReceivingData : PartDownloadStatus, IActive
    {
        public override string ToString() => "ReceivingData";
    }
}
