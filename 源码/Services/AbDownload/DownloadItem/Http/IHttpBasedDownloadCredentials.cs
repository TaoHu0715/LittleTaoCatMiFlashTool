// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.DownloadItem.Http;

/// <summary>基于 HTTP 的凭证（忠实移植自原版 IHttpBasedDownloadCredentials.kt）。</summary>
public interface IHttpBasedDownloadCredentials : IDownloadCredentials
{
    IReadOnlyDictionary<string, string>? Headers { get; }
    string? Username { get; }
    string? Password { get; }
    string? UserAgent { get; }
}

/// <summary>HTTP 下载凭证（对齐原版 IHttpDownloadCredentials）。</summary>
public interface IHttpDownloadCredentials : IHttpBasedDownloadCredentials { }
