// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.DownloadItem;

/// <summary>下载状态（忠实移植自原版 downloaditem/DownloadStatus.kt）。</summary>
public enum DownloadStatus
{
    Error,
    Added,
    Paused,
    Downloading,
    Completed,
}
