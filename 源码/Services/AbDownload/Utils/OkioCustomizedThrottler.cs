// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using System.Diagnostics;

namespace RomExtractor.AbDownload.Utils;

/// <summary>
/// 令牌桶限速器（忠实移植自原版 utils/speedlimiter/OkioCustomizedThrottler.kt）。
/// 时间基准用真纳秒（Stopwatch ticks 按 Frequency 换算，对齐 System.nanoTime()）。
/// </summary>
public sealed class OkioCustomizedThrottler
{
    private readonly object _lock = new();
    private long _bytesPerSecond;
    private long _allocatedUntil = NowNanos();
    private long _waitByteCount = 8 * 1024;   // 8 KiB
    private long _maxByteCount = 256 * 1024;  // 256 KiB

    private static long NowNanos() =>
        Stopwatch.GetTimestamp() * 1_000_000_000L / Stopwatch.Frequency;

    /// <summary>设置速率（0 = 不限速）。changeImmediately 会重置 allocatedUntil 使新速率立即生效。</summary>
    public void BytesPerSecond(long bytesPerSecond, long? waitByteCount = null,
        long? maxByteCount = null, bool changeImmediately = true)
    {
        lock (_lock)
        {
            if (bytesPerSecond < 0) throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
            if (changeImmediately) _allocatedUntil = NowNanos();
            _bytesPerSecond = bytesPerSecond;
            if (waitByteCount is { } w) _waitByteCount = w;
            if (maxByteCount is { } m) _maxByteCount = m;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>登记 byteCount 字节；超速时阻塞等待。</summary>
    public void Throttle(long byteCount)
    {
        if (byteCount <= 0) return;
        if (_bytesPerSecond == 0) return; // 不限速

        lock (_lock)
        {
            var remaining = byteCount;
            while (remaining > 0)
            {
                var now = NowNanos();
                var result = ByteCountOrWaitNanos(now, remaining);
                if (result >= 0)
                {
                    remaining -= result;
                    continue;
                }
                var waitMs = (int)Math.Min((-result) / 1_000_000L, 2000);
                if (waitMs > 0) Monitor.Wait(_lock, waitMs);
            }
        }
    }

    private long ByteCountOrWaitNanos(long now, long byteCount)
    {
        if (_bytesPerSecond == 0) return byteCount;

        var idleInNanos = Math.Max(_allocatedUntil - now, 0L);
        var immediateBytes = _maxByteCount - (idleInNanos * _bytesPerSecond / 1_000_000_000L);

        if (immediateBytes >= byteCount)
        {
            _allocatedUntil = now + idleInNanos + byteCount * 1_000_000_000L / _bytesPerSecond;
            return byteCount;
        }

        if (immediateBytes >= _waitByteCount)
        {
            _allocatedUntil = now + _maxByteCount * 1_000_000_000L / _bytesPerSecond;
            return immediateBytes;
        }

        var minByteCount = Math.Min(_waitByteCount, byteCount);
        var minWaitNanos = idleInNanos + (minByteCount - _maxByteCount) * 1_000_000_000L / _bytesPerSecond;

        if (minWaitNanos == 0L)
        {
            _allocatedUntil = now + _maxByteCount * 1_000_000_000L / _bytesPerSecond;
            return minByteCount;
        }

        return -minWaitNanos;
    }
}
