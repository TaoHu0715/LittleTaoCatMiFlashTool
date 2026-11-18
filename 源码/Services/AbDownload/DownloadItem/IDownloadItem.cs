// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.DownloadItem;

/// <summary>
/// 下载条目（忠实移植自原版 downloaditem/IDownloadItem.kt）。
/// </summary>
public interface IDownloadItem : Http.IHttpDownloadCredentials
{
    const long LengthUnknown = -1L;

    long Id { get; set; }
    string Folder { get; set; }
    string Name { get; set; }
    new string Link { get; set; }
    long ContentLength { get; set; }
    new string? DownloadPage { get; set; }
    long DateAdded { get; set; }
    long? StartTime { get; set; }
    long? CompleteTime { get; set; }
    DownloadStatus Status { get; set; }
    int? PreferredConnectionCount { get; set; }
    long SpeedLimit { get; set; }
    string? FileChecksum { get; set; }

    void ValidateItem();
    IDownloadItem WithCredentials(IDownloadCredentials credentials);
}
