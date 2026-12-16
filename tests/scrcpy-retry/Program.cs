using RomExtractor.Services;

var checks = 0;
void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
    checks++;
}

Check(!ScrcpyRetryPolicy.ShouldRetry(1, false, false, "ERROR: unknown option --new-display"),
    "Unsupported options must not loop through reconnect attempts.");
Check(!ScrcpyRetryPolicy.ShouldRetry(1, false, false, "ERROR: New display is not supported before Android 14"),
    "Unsupported virtual displays must not loop through reconnect attempts.");
Check(!ScrcpyRetryPolicy.ShouldRetry(1, false, false, "ERROR: Could not start app: com.example.app"),
    "App launch errors must not loop through reconnect attempts.");
foreach (var tail in new[]
{
    "Server connection failed", "Device disconnected", "error: device offline",
    "Connection reset", "Broken pipe", "Unknown device message type", "Controller error"
})
{
    Check(ScrcpyRetryPolicy.ShouldRetry(1, false, false, tail),
        "Transient connection errors should still reconnect: " + tail);
    Check(!ScrcpyRetryPolicy.ShouldRetry(1, true, false, tail),
        "User cancellation must prevent reconnects: " + tail);
}
Check(ScrcpyRetryPolicy.ShouldRetry(-1, false, true, ""),
    "A confirmed window creation timeout should still reconnect.");
Check(!ScrcpyRetryPolicy.ShouldRetry(-1, true, true, ""),
    "User cancellation must prevent reconnect after a window timeout.");
Check(!ScrcpyRetryPolicy.ShouldRetry(0, false, true, "Device disconnected"),
    "A normal exit must not reconnect.");
Check(!ScrcpyRetryPolicy.ShouldRetry(1, false, false, ""),
    "An unexplained startup failure is not a confirmed window timeout.");
Console.WriteLine($"PASS {checks} scrcpy retry checks. Offline only; no processes or devices were started.");
