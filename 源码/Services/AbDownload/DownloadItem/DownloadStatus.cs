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
