// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.DownloadItem.Http;

/// <summary>
/// HTTP 下载凭证（忠实移植自原版 downloaditem/http/HttpDownloadCredentials.kt）。
/// </summary>
public sealed class HttpDownloadCredentials : IHttpDownloadCredentials
{
    public string Link { get; set; }
    public string? DownloadPage { get; set; }
    public IReadOnlyDictionary<string, string>? Headers { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? UserAgent { get; set; }

    public HttpDownloadCredentials(
        string link,
        IReadOnlyDictionary<string, string>? headers = null,
        string? username = null,
        string? password = null,
        string? downloadPage = null,
        string? userAgent = null)
    {
        Link = link;
        Headers = headers;
        Username = username;
        Password = password;
        DownloadPage = downloadPage;
        UserAgent = userAgent;
    }

    public void ValidateCredentials() => Validate(this);

    public HttpDownloadCredentials From(IHttpDownloadCredentials credentials) => new(
        credentials.Link, credentials.Headers, credentials.Username,
        credentials.Password, credentials.DownloadPage, credentials.UserAgent);

    public static HttpDownloadCredentials Empty() => new("");

    /// <summary>校验 URL 合法（对齐原版 HttpUrlUtils.isValidUrl）。</summary>
    public static void Validate(IHttpDownloadCredentials credentials)
    {
        if (!IsValidUrl(credentials.Link))
            throw new ArgumentException("url is not valid");
    }

    public static bool IsValidUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}
