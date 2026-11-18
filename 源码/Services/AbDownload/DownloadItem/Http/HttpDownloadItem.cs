// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.DownloadItem.Http;

/// <summary>
/// HTTP 下载条目（忠实移植自原版 downloaditem/http/HttpDownloadItem.kt）。
/// </summary>
public sealed class HttpDownloadItem : IDownloadItem
{
    public string Link { get; set; }
    public IReadOnlyDictionary<string, string>? Headers { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? DownloadPage { get; set; }
    public string? UserAgent { get; set; }

    /// <summary>服务端 ETag。</summary>
    public string? ServerETag { get; set; }

    public long Id { get; set; }
    public string Folder { get; set; }
    public string Name { get; set; }
    public long ContentLength { get; set; } = IDownloadItem.LengthUnknown;
    public long DateAdded { get; set; }
    public long? StartTime { get; set; }
    public long? CompleteTime { get; set; }
    public DownloadStatus Status { get; set; } = DownloadStatus.Added;
    public int? PreferredConnectionCount { get; set; }
    public long SpeedLimit { get; set; } = 0; // 0 = 不限速
    public string? FileChecksum { get; set; }

    public HttpDownloadItem(string link, long id, string folder, string name)
    {
        Link = link;
        Id = id;
        Folder = folder;
        Name = name;
    }

    public void ValidateCredentials() => HttpDownloadCredentials.Validate(this);
    public void ValidateItem() => ValidateCredentials();

    public IDownloadItem WithCredentials(IDownloadCredentials credentials)
    {
        if (credentials is IHttpDownloadCredentials hc)
        {
            Link = hc.Link;
            Headers = hc.Headers;
            Username = hc.Username;
            Password = hc.Password;
            DownloadPage = hc.DownloadPage;
            UserAgent = hc.UserAgent;
        }
        return this;
    }

    /// <summary>深拷贝。</summary>
    public HttpDownloadItem Clone() => new(Link, Id, Folder, Name)
    {
        Headers = Headers,
        Username = Username,
        Password = Password,
        DownloadPage = DownloadPage,
        UserAgent = UserAgent,
        ServerETag = ServerETag,
        ContentLength = ContentLength,
        DateAdded = DateAdded,
        StartTime = StartTime,
        CompleteTime = CompleteTime,
        Status = Status,
        PreferredConnectionCount = PreferredConnectionCount,
        SpeedLimit = SpeedLimit,
        FileChecksum = FileChecksum,
    };

    /// <summary>从其它条目覆盖所有字段（对齐原版 applyFrom）。</summary>
    public void ApplyFrom(HttpDownloadItem other)
    {
        Link = other.Link;
        Headers = other.Headers;
        Username = other.Username;
        Password = other.Password;
        DownloadPage = other.DownloadPage;
        UserAgent = other.UserAgent;

        Id = other.Id;
        Folder = other.Folder;
        Name = other.Name;

        ContentLength = other.ContentLength;
        ServerETag = other.ServerETag;

        DateAdded = other.DateAdded;
        StartTime = other.StartTime;
        CompleteTime = other.CompleteTime;
        Status = other.Status;
        PreferredConnectionCount = other.PreferredConnectionCount;
        SpeedLimit = other.SpeedLimit;
        FileChecksum = other.FileChecksum;
    }

    /// <summary>用凭证创建条目（对齐原版 createWithCredentials）。</summary>
    public static HttpDownloadItem CreateWithCredentials(
        HttpDownloadCredentials credentials, long id, string folder, string name,
        long contentLength = IDownloadItem.LengthUnknown, string? serverETag = null,
        long dateAdded = 0, long? startTime = null, long? completeTime = null,
        DownloadStatus status = DownloadStatus.Added, int? preferredConnectionCount = null,
        long speedLimit = 0, string? fileChecksum = null)
    {
        return new HttpDownloadItem(credentials.Link, id, folder, name)
        {
            Headers = credentials.Headers,
            Username = credentials.Username,
            Password = credentials.Password,
            DownloadPage = credentials.DownloadPage,
            UserAgent = credentials.UserAgent,
            ContentLength = contentLength,
            ServerETag = serverETag,
            DateAdded = dateAdded,
            StartTime = startTime,
            CompleteTime = completeTime,
            Status = status,
            PreferredConnectionCount = preferredConnectionCount,
            SpeedLimit = speedLimit,
            FileChecksum = fileChecksum,
        };
    }
}
