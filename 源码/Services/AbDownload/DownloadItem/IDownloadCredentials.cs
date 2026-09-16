namespace RomExtractor.AbDownload.DownloadItem;

/// <summary>下载凭证（忠实移植自原版 downloaditem/IDownloadCredentials.kt）。</summary>
public interface IDownloadCredentials
{
    string Link { get; set; }
    string? DownloadPage { get; set; }
    void ValidateCredentials();
}
