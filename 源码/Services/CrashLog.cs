namespace RomExtractor.Services;

/// <summary>崩溃/卡死日志落盘到可写目录（%APPDATA%\RomExtractor\crash.log）。
/// 安装到 Program Files 时系统目录不可写，务必用可写路径。</summary>
public static class CrashLog
{
    public static string Path2()
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "RomExtractor");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "crash.log");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "RomExtractor_crash.log");
        }
    }

    public static void Write(string tag, string message)
    {
        try
        {
            File.AppendAllText(
                Path2(),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{tag}] {message}\n");
        }
        catch { }
    }

    public static void WriteException(string tag, Exception ex)
    {
        Write(tag, ex.ToString());
    }
}
