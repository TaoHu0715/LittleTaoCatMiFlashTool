using System.Text;

namespace RomExtractor.Services;

/// <summary>
/// 操作日志服务：每步操作记录到日志文件（明文，历史上曾加密，类名沿用旧称）。
/// 日志目录：%APPDATA%\RomExtractor\logs\
/// 文件名：session_YYYYMMDD_HHmmss.log
/// </summary>
public static class EncryptedLogger
{
    private static readonly object _lock = new();
    private static string? _currentFile;
    private static StreamWriter? _writer;

    public static string? CurrentFile => _currentFile;

    public static string LogDir
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "RomExtractor", "logs");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static void StartSession()
    {
        lock (_lock)
        {
            CloseWriter();
            var ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            _currentFile = Path.Combine(LogDir, $"session_{ts}.log");
            try
            {
                // 常开写入句柄：原来每行 Log 都 AppendAllText（开关文件各一次），
                // 刷机时动辄上千次 adb 调用，这个开销很可观。
                // FileShare 放开读写和删除，保证「查看日志」「清空日志」仍然可用。
                var fs = new FileStream(_currentFile, FileMode.Create, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                _writer = new StreamWriter(fs, Encoding.UTF8)
                {
                    AutoFlush = true,   // 崩溃时日志不能丢，代价只是一次 write 系统调用
                    NewLine = "\n",     // 与历史日志格式保持一致（不要 CRLF）
                };
                _writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [INFO] 会话开始 | App v{GetAppVersion()}");
            }
            catch
            {
                _writer = null;
                _currentFile = null;
            }
        }
    }

    public static void Log(string level, string step, string detail = "")
    {
        lock (_lock)
        {
            if (_writer is null) return;
            var ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            var line = $"[{ts}] [{level}] {step}";
            if (!string.IsNullOrEmpty(detail))
                line += $" | {detail}";
            try { _writer.WriteLine(line); } catch { }
        }
    }

    private static void CloseWriter()
    {
        try { _writer?.Dispose(); } catch { }
        _writer = null;
    }

    public static void LogCommand(string command, string? output, int exitCode, TimeSpan elapsed)
    {
        var status = exitCode == 0 ? "OK" : $"FAIL(code={exitCode})";
        var detail = $"cmd={command} | exit={status} | {elapsed.TotalMilliseconds:F0}ms";
        if (!string.IsNullOrEmpty(output))
        {
            // 命令输出完整落日志，不做任何截断：getvar all 的分区表、刷写明细都是排查的生命线，
            // 2000/20000 字符的上限都会把大分区表砍成半截——日志就该是完整的。
            detail += $" | out={output}";
        }
        Log("CMD", "adb/fastboot", detail);
    }

    public static void LogError(string step, Exception ex)
    {
        Log("ERROR", step, $"{ex.GetType().Name}: {ex.Message}");
    }

    public static void Close()
    {
        lock (_lock)
        {
            if (_writer is null) return;
            Log("INFO", "会话结束");
            CloseWriter();
        }
    }

    public static string[] GetRecentLogs(int count = 10)
    {
        return Directory.GetFiles(LogDir, "session_*.log")
            .OrderByDescending(f => f)
            .Take(count)
            .ToArray();
    }

    private static string GetAppVersion()
    {
        try
        {
            var ver = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileVersionInfo;
            return ver?.FileVersion ?? "unknown";
        }
        catch { return "unknown"; }
    }
}
