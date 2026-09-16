namespace RomExtractor.AbDownload.Connection;

/// <summary>一次下载连接（忠实移植自原版 connection/Connection.kt）。</summary>
public sealed class Connection<TResponseInfo> : IDisposable where TResponseInfo : IResponseInfo
{
    public Stream Source { get; }
    public long ContentLength { get; }
    public TResponseInfo ResponseInfo { get; }

    public Connection(Stream source, long contentLength, TResponseInfo responseInfo)
    {
        Source = source;
        ContentLength = contentLength;
        ResponseInfo = responseInfo;
    }

    public void Dispose() => Source.Dispose();
}
