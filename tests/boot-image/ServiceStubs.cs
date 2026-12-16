namespace RomExtractor.Services
{
    public static class AppSettings
    {
        public static string? GetString(string key) => null;
    }

    public static class ToolsUpdateService
    {
        public static string OverrideRoot => Path.Combine(AppContext.BaseDirectory, "unused-overrides");
        public static string ResolveFile(string path) => path;
    }

    public static class EncryptedLogger
    {
        public static void Log(string level, string category, string message) { }
        public static void LogCommand(string command, string output, int code, TimeSpan elapsed) { }
    }
}

namespace RomExtractor
{
    public static class MainWindow
    {
        public static LogStub? GlobalLogs => null;
    }

    public sealed class LogStub
    {
        public void Log(string level, string message) { }
    }
}
