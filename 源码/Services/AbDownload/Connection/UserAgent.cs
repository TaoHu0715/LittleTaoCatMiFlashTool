namespace RomExtractor.AbDownload.Connection;

/// <summary>默认 User-Agent（对齐原版 connection/UserAgent.kt）。</summary>
public static class UserAgent
{
    public static string Default { get; set; } =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36";

    public static string GetDefault() => Default;
}
