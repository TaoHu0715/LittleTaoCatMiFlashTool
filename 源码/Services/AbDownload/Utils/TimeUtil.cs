using System.Globalization;

namespace RomExtractor.AbDownload.Utils;

/// <summary>
/// 时间工具（忠实移植自原版 utils/TimeUtils.kt）。
/// </summary>
public static class TimeUtil
{
    /// <summary>把 HTTP Last-Modified 头解析为 Unix 毫秒时间戳（对齐原版 Date.time）。</summary>
    public static long ConvertLastModifiedHeaderToTimestamp(string lastModified)
    {
        // 原版格式："EEE, dd MMM yyyy HH:mm:ss z"
        var formats = new[]
        {
            "ddd, dd MMM yyyy HH:mm:ss 'GMT'",
            "ddd, dd MMM yyyy HH:mm:ss zzz",
            "ddd, dd MMM yyyy HH:mm:ss z",
        };
        if (DateTimeOffset.TryParseExact(lastModified, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
        {
            return dto.ToUnixTimeMilliseconds();
        }
        if (DateTimeOffset.TryParse(lastModified, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto2))
        {
            return dto2.ToUnixTimeMilliseconds();
        }
        throw new ArgumentException($"Invalid Last-Modified header: {lastModified}");
    }
}
