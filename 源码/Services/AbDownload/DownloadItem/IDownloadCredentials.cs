// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.DownloadItem;

/// <summary>下载凭证（忠实移植自原版 downloaditem/IDownloadCredentials.kt）。</summary>
public interface IDownloadCredentials
{
    string Link { get; set; }
    string? DownloadPage { get; set; }
    void ValidateCredentials();
}
