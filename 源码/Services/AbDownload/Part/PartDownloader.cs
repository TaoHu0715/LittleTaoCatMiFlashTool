// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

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
        CancellationToken ct;
        lock (this)
        {
            if (_active) return;
            StopRequested = false;
            _active = true;
            _lastProgressTicks = Environment.TickCount64;
            // CTS 创建放进锁内：否则 Stop() 可能恰在赋值前后取消到旧/空实例
            _cts = new CancellationTokenSource();
            ct = _cts.Token;
        }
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

    // ==================== 僵尸连接检测 ====================
    // HttpClient.Timeout 只覆盖到响应头（ResponseHeadersRead），正文 ReadAsync 没有任何超时：
    // TCP 静默断开（NAT 过期/CDN 掐线不发 RST）会让本段永久悬挂 —— 段不完成、槽位被占死，
    // 其余已下完的线程全部闲置。看门狗按「多少毫秒没有任何字节流动」判定僵尸并踢掉重连。

    private long _lastProgressTicks = Environment.TickCount64;

    /// <summary>记录一次数据流动（每收到一批字节调用）。</summary>
    public void MarkProgress() => Interlocked.Exchange(ref _lastProgressTicks, Environment.TickCount64);

    /// <summary>仍在运行但已超过 stallMs 毫秒没有任何数据流动 → 僵尸连接。</summary>
    public bool Stalled(int stallMs) =>
        _active && Environment.TickCount64 - Interlocked.Read(ref _lastProgressTicks) > stallMs;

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
                catch (OperationCanceledException) when (ct.IsCancellationRequested || StopRequested)
                {
                    // 用户取消/暂停：正常退出
                    OnCanceled(new OperationCanceledException());
                    break;
                }
                catch (OperationCanceledException oce) when (!ct.IsCancellationRequested && !StopRequested)
                {
                    // HttpClient.Timeout 到点抛 TaskCanceledException：这不是用户取消，
                    // 按网络错误计入重试。此前被当取消静默吞掉后会无限重连且永不报错。
                    Tries++;
                    OnCanceled(new IOException("下载连接超时（HttpClient Timeout），自动重试", oce));
                    if (HaveTooManyErrors())
                    {
                        ICantRetryAnymore(new PartTooManyErrorException(Part,
                            _lastException ?? new Exception("download connection timeout")));
                        break;
                    }
                    continue;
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
