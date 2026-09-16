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
