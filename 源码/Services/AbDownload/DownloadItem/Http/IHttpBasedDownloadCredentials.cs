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
