namespace RomExtractor.Services.Edl;

/// <summary>9008 当前分区进度的无设备计算：只使用工具报告的百分比，不把本地文件大小冒充设备已写字节。</summary>
public static class EdlProgressMath
{
    public static long BytesAtPercent(double percent, long totalBytes)
    {
        if (percent < 0 || totalBytes <= 0) return -1;
        var bounded = Math.Clamp(percent, 0, 99.9);
        return (long)(totalBytes * bounded / 100.0);
    }

    /// <summary>Percent derived from fully acknowledged transfer chunks only; no unconfirmed in-flight bytes are counted.</summary>
    public static double PercentAtBytes(long confirmedBytes, long totalBytes, bool finished = false)
    {
        if (totalBytes <= 0 || confirmedBytes < 0) return -1;
        if (finished && confirmedBytes >= totalBytes) return 100;
        return Math.Clamp(confirmedBytes * 100.0 / totalBytes, 0, 99.9);
    }

    public static double BytesPerSecond(long previousBytes, long currentBytes, double elapsedSeconds)
    {
        if (previousBytes < 0 || currentBytes <= previousBytes || elapsedSeconds < 0.25) return -1;
        return (currentBytes - previousBytes) / elapsedSeconds;
    }

    /// <summary>Explicitly estimated progress when fh_loader exposes no byte counter.</summary>
    public static long EstimatedBytesAtElapsed(double elapsedSeconds, double bytesPerSecond, long totalBytes)
    {
        if (elapsedSeconds < 0 || bytesPerSecond <= 0 || totalBytes <= 0) return 0;
        var estimated = elapsedSeconds * bytesPerSecond;
        return estimated >= totalBytes ? totalBytes : Math.Max(0, (long)estimated);
    }

    public static double OverallPercent(int completed, int total, double currentPercent)
    {
        if (total <= 0) return 0;
        if (currentPercent < 0) return Math.Clamp(completed * 100.0 / total, 0, 99.9);
        return Math.Clamp((completed + Math.Clamp(currentPercent, 0, 99.9) / 100.0) * 100.0 / total, 0, 99.9);
    }
}
