namespace RomExtractor.Services;

internal static class ScrcpyRetryPolicy
{
    internal static bool IsTransientExit(string tail) =>
        tail.Contains("Server connection failed") ||
        tail.Contains("Device disconnected") ||
        tail.Contains("error: device") ||
        tail.Contains("Connection reset") ||
        tail.Contains("Broken pipe") ||
        tail.Contains("Unknown device message type") ||
        tail.Contains("Controller error");

    internal static bool ShouldRetry(int exitCode, bool cancelled, bool windowTimedOut, string tail) =>
        exitCode != 0 && !cancelled && (windowTimedOut || IsTransientExit(tail));
}
