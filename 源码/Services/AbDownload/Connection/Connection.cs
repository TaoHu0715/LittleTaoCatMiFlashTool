// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.Connection;

/// <summary>一次下载连接（忠实移植自原版 connection/Connection.kt）。</summary>
public sealed class Connection<TResponseInfo> : IDisposable where TResponseInfo : IResponseInfo
{
    public Stream Source { get; }
    public long ContentLength { get; }
    public TResponseInfo ResponseInfo { get; }

    /// <summary>随连接一并释放的附属资源（如 HttpResponseMessage——只 Dispose 流会让响应对象靠 GC 兜底）。</summary>
    private readonly IDisposable?[] _extras;

    public Connection(Stream source, long contentLength, TResponseInfo responseInfo, params IDisposable?[] extras)
    {
        Source = source;
        ContentLength = contentLength;
        ResponseInfo = responseInfo;
        _extras = extras;
    }

    public void Dispose()
    {
        Source.Dispose();
        foreach (var e in _extras)
        {
            try { e?.Dispose(); } catch { }
        }
    }
}
