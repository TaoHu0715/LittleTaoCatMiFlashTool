// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.Utils;

/// <summary>
/// 下载限速器（忠实移植自原版 utils/speedlimiter/SpeedLimiter.kt）。
/// 包装 OkioCustomizedThrottler；C# 里用 Throttle(bytes) 代替 Okio source 包装。
/// </summary>
public sealed class SpeedLimiter
{
    private readonly OkioCustomizedThrottler _throttler = new();

    public void BytesPerSecond(long bytesPerSecond) =>
        _throttler.BytesPerSecond(bytesPerSecond, changeImmediately: true);

    public void Throttle(long bytes) => _throttler.Throttle(bytes);
}
