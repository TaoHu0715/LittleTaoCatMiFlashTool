using System.Collections.Concurrent;
using System.Reflection;
using RomExtractor.Services;

var checks = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception("FAIL: " + label);
    Console.WriteLine("PASS: " + label);
    checks++;
}

var changed = 0;
AndroidTools.SuPathChanged += () => changed++;
AppSettings.Values["SuPath"] = "/default/su";
Check(AndroidTools.SuBin("-s A ") == "/default/su", "saved default");
AndroidTools.SetTemporarySuPath("A", "/temporary/su");
Check(AndroidTools.SuBin("-s A ") == "/temporary/su", "temporary overrides default");
Check(AndroidTools.SuBin("-s B ") == "/default/su", "another device stays on default");
Check(AndroidTools.SuBin() == "/default/su", "implicit device never inherits override");
AndroidTools.SetTemporarySuPath("B", "/other/su");
Check(AndroidTools.SuBin("-s A ") == "/temporary/su" && AndroidTools.SuBin("-s B ") == "/other/su", "two devices isolated");
AndroidTools.SetTemporarySuPath("A", null);
Check(AndroidTools.GetTemporarySuPath("A") is null && AndroidTools.SuBin("-s A ") == "/default/su", "clear restores default");
Check(AppSettings.Values["SuPath"] == "/default/su", "global saved value unchanged");
AppSettings.Values.Remove("SuPath");
Check(AndroidTools.SuBin("-s A ") == "su", "empty default falls back to PATH");
foreach (var path in new[] { "/data/adb/ksu/bin/su", "/data/local/tmp/my su", "" })
    Check(AndroidTools.TryValidateSuPath(path, out _), "accept safe path: " + path);
foreach (var path in new[] { "su -c", "relative/su", "/data/su;id", "/data/$(id)/su", "/data/su\nid", "/data/su && id" })
    Check(!AndroidTools.TryValidateSuPath(path, out _), "reject unsafe path: " + path.Replace("\n", "\\n"));
AndroidTools.SetTemporarySuPath("A", "/data/local/tmp/my su");
var cmd = AndroidTools.SuCommand("-s A ", "id", style: "0");
Check(cmd.Contains("'/data/local/tmp/my su' 0 sh -c"), "space in path quoted as single shell token");
Check(changed > 0, "path change event emitted");

var cache = (ConcurrentDictionary<string, string>)typeof(AndroidTools)
    .GetField("_suStyles", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
cache.Clear();
cache["A|/old/su"] = "0";
cache["A|/new/su"] = "c";
cache["B|/other/su"] = "0";
AndroidTools.ResetSuStyle("-s A ");
Check(!cache.Keys.Any(k => k.StartsWith("A|")) && cache.ContainsKey("B|/other/su"), "targeted cache invalidation preserves other device");
AndroidTools.ResetSuStyle();
Check(cache.IsEmpty, "full cache reset");

var capacityProbe = "blockdev --getsize64 /dev/block/by-name/boot 2>/dev/null || blockdev --getsize64 /dev/block/mapper/boot";
var probeDevice = "-s \"A\" ";
foreach (var temporaryPath in new string?[] { null, "/data/local/tmp/su" })
{
    foreach (var style in new[] { "0", "c" })
    {
        AndroidTools.SetTemporarySuPath("A", temporaryPath);
        var binary = temporaryPath ?? "su";
        cache["A|" + binary] = style;
        var prefix = await AndroidTools.DetectSuPrefix("adb-must-not-start.exe", probeDevice);
        var expectedPrefix = (temporaryPath is null ? "su" : "'" + temporaryPath + "'")
            + (style == "0" ? " 0 " : " -c ");
        var label = binary + " / " + style;
        Check(prefix == expectedPrefix, "capacity probe gets complete cached su prefix: " + label);
        var probe = AndroidTools.Sh(probeDevice, prefix, capacityProbe);
        var expectedShell = expectedPrefix.TrimEnd() + (style == "0" ? " sh -c 'export PATH=" : " 'export PATH=");
        Check(probe.StartsWith(probeDevice + "shell \"", StringComparison.Ordinal), "capacity probe targets explicit device: " + label);
        Check(probe.Contains(expectedShell, StringComparison.Ordinal), "capacity probe uses executable and correct su wrapper: " + label);
        Check(probe.Contains("; " + capacityProbe + "'", StringComparison.Ordinal), "capacity probe preserves by-name and mapper queries: " + label);
    }
}
var invalidVerification = await AndroidTools.VerifyTemporarySuAsync("adb.exe", "A", "/data/su;id");
Check(!invalidVerification.Ok && invalidVerification.Detail.Contains("不能包含"), "unsafe temporary path is rejected before adb runs");
Console.WriteLine($"ALL {checks} CHECKS PASSED. No adb calls or settings file writes.");

namespace RomExtractor.Services
{
    public static class AppSettings
    {
        public static Dictionary<string, string> Values { get; } = new();
        public static string? GetString(string key) => Values.GetValueOrDefault(key);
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
    public class LogStub
    {
        public void Log(string level, string message) { }
    }
}
