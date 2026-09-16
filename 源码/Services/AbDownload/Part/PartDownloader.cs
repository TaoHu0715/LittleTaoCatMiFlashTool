using RomExtractor.AbDownload.Destination;
using RomExtractor.AbDownload.Exceptions;

namespace RomExtractor.AbDownload.Part;

public static class PartDownloaderConst
{
    public const int PartMaxTries = 10;
    public const long RetryDelay = 1000L;
}

/// <summary>
/// 分段下载器基类（忠实移植自原版 part/PartDownloader.kt）。
/// 负责重试循环、状态流转、并发控制；具体下载由子类 DownloadOnceAsync 实现。
/// </summary>
public abstract class PartDownloader<TPart> where TPart : IDownloadPart
{
    public TPart Part { get; }
    public Func<DestWriter> GetDestWriter { get; }

    private CancellationTokenSource? _cts;
    private volatile bool _active;
    public bool Active => _active;

    protected volatile int Tries;
    private Exception? _lastCriticalException;
    private Exception? _lastException;

    private enum CanRetryResult { Yes, No, NoAndStopDownloadJob }

    /// <summary>重试耗尽时的回调（对齐原版 onTooManyErrors）。</summary>
    public Action<Exception>? OnTooManyErrors;

    protected PartDownloader(TPart part, Func<DestWriter> getDestWriter)
    {
        Part = part;
        GetDestWriter = getDestWriter;
    }

    public abstract long HowMuchCanRead(long maxAllowed);

    public volatile bool StopRequested;

    public void Start()
    {
        lock (this)
        {
            if (_active) return;
            StopRequested = false;
            _active = true;
        }
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => RunLoopAsync(ct));
    }

    public void Stop()
    {
        StopRequested = true;
        try { _cts?.Cancel(); } catch { }
    }

    public async Task JoinAsync()
    {
        while (_active)
        {
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    public bool Injured() => HaveTooManyErrors() || _lastCriticalException is not null;

    private bool HaveTooManyErrors() => Tries >= PartDownloaderConst.PartMaxTries;

    private async Task RunLoopAsync(CancellationToken ct)
    {
        Tries = 0;
        _lastCriticalException = null;
        _lastException = null;
        try
        {
            while (!ct.IsCancellationRequested && !StopRequested)
            {
                if (Tries > 0)
                {
                    try { await Task.Delay((int)PartDownloaderConst.RetryDelay, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }

                if (HaveTooManyErrors())
                {
                    ICantRetryAnymore(new PartTooManyErrorException(Part,
                        _lastException ?? new Exception("unknown error: no last exception recorded")));
                    break;
                }
                if (Part.IsCompleted) break;

                bool completed;
                try
                {
                    completed = await DownloadOnceAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    OnCanceled(new OperationCanceledException());
                    break;
                }
                catch (Exception e)
                {
                    Tries++;
                    OnCanceled(e);
                    switch (CanRetry(e))
                    {
                        case CanRetryResult.Yes:
                            continue;
                        case CanRetryResult.NoAndStopDownloadJob:
                            ICantRetryAnymore(e);
                            break;
                    }
                    break;
                }

                if (completed)
                {
                    if (!Part.IsCompleted && Part is RangedPart rp && rp.To.HasValue)
                        rp.Current = rp.To.Value + 1; // 对齐原版 onFinish 语义
                    OnFinish();
                    break;
                }
                // 段被拆分（allowed <= 0 且未完成）→ 退出，由队列重新领取
                break;
            }
        }
        finally
        {
            _active = false;
            if (!Part.IsCompleted) Part.SetStatus(new PartDownloadStatus.Idle());
        }
    }

    protected abstract Task<bool> DownloadOnceAsync(CancellationToken ct);

    private CanRetryResult CanRetry(Exception e)
    {
        if (Utils.ExceptionUtils.IsNormalCancellation(e)) return CanRetryResult.No;
        if (e is DownloadValidationException ve)
            return ve.IsCritical() ? CanRetryResult.NoAndStopDownloadJob : CanRetryResult.Yes;
        return CanRetryResult.Yes;
    }

    private void ICantRetryAnymore(Exception throwable)
    {
        _lastCriticalException = throwable;
        var cb = OnTooManyErrors;
        if (cb is not null) Task.Run(() => cb(throwable));
    }

    protected void OnCanceled(Exception e)
    {
        _lastException = e;
        Part.SetStatus(new PartDownloadStatus.Canceled(e));
    }

    protected void OnFinish()
    {
        Part.SetStatus(new PartDownloadStatus.Completed());
    }
}
