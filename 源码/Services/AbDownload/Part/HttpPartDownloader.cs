// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using RomExtractor.AbDownload.Connection;
using RomExtractor.AbDownload.Destination;
using RomExtractor.AbDownload.DownloadItem.Http;
using RomExtractor.AbDownload.Exceptions;
using RomExtractor.AbDownload.Utils;

namespace RomExtractor.AbDownload.Part;

/// <summary>
/// HTTP 分段下载器（忠实移植自原版 part/HttpPartDownloader.kt）。
/// </summary>
public sealed class HttpPartDownloader : PartDownloader<RangedPart>
{
    private readonly IHttpDownloadCredentials _credentials;
    private readonly Func<HttpDownloaderClient> _clientProvider;
    private readonly IReadOnlyList<SpeedLimiter> _speedLimiters;
    private readonly bool _strictMode;
    private readonly PartSplitSupport _partSplitSupport;

    public HttpPartDownloader(
        IHttpDownloadCredentials credentials,
        Func<DestWriter> getDestWriter,
        RangedPart part,
        Func<HttpDownloaderClient> clientProvider,
        IReadOnlyList<SpeedLimiter> speedLimiters,
        bool strictMode,
        object partSplitLock)
        : base(part, getDestWriter)
    {
        _credentials = credentials;
        _clientProvider = clientProvider;
        _speedLimiters = speedLimiters;
        _strictMode = strictMode;
        _partSplitSupport = new PartSplitSupport(part, partSplitLock);
    }

    public override long HowMuchCanRead(long maxAllowed) =>
        _partSplitSupport.HowMuchCanRead(maxAllowed, tryToExtendSafeZone: true);

    public bool CanBeSplit() => _partSplitSupport.CanSplit();

    public RangedPart? SplitPart() => _partSplitSupport.SplitPart();

    protected override async Task<bool> DownloadOnceAsync(CancellationToken ct)
    {
        // 备份当前段（拆分时 To 会变），用于校验响应
        var partCopy = Part.Clone();

        Part.SetStatus(new PartDownloadStatus.Connecting());
        // 每次重连都现取 client：代理设置变更后重连自动走新客户端，不会抱死旧实例
        using var conn = await _clientProvider().ConnectAsync(_credentials, partCopy.Current, partCopy.To, ct)
            .ConfigureAwait(false);

        var contentLength = conn.ContentLength < 0 ? (long?)null : conn.ContentLength;
        if (contentLength != partCopy.RemainingLength)
        {
            var throwException = true;
            if (_strictMode)
            {
                var cr = conn.ResponseInfo.ContentRange;
                // 若响应起点与请求起点一致，允许继续（服务器可能返回更长的段）
                if (cr?.RangeStart == partCopy.Current) throwException = false;
            }
            var ex = new ServerPartIsNotTheSameAsWeExpectException(
                partCopy.Current, partCopy.To, partCopy.RemainingLength, contentLength);
            if (throwException) throw ex;
        }

        var writer = GetDestWriter();
        writer.Prepare();
        MarkProgress(); // 连接建立也算流动：从这里开始计「无数据」时长
        try
        {
            var buffer = new byte[81920];
            var stream = conn.Source;
            var firstLoop = true;

            while (true)
            {
                if (ct.IsCancellationRequested || StopRequested)
                    throw new OperationCanceledException();

                var allowed = HowMuchCanRead(buffer.Length);
                if (allowed <= 0)
                    return Part.IsCompleted; // 被拆分且本段已完成

                var toRead = (int)Math.Min(buffer.Length, allowed);
                var n = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);

                if (n <= 0)
                {
                    // EOF：盲段标记完成；有界段由基类补正 current
                    if (Part.IsBlind) Part.SetBlindAsCompleted();
                    return true;
                }

                foreach (var limiter in _speedLimiters) limiter.Throttle(n);

                writer.Write(buffer.AsSpan(0, n));
                Part.Current += n;
                MarkProgress();

                if (firstLoop)
                {
                    Tries = 0;
                    Part.SetStatus(new PartDownloadStatus.ReceivingData());
                    firstLoop = false;
                }
            }
        }
        finally
        {
            try { writer.Release(); } catch { }
            writer.Dispose();
        }
    }
}
