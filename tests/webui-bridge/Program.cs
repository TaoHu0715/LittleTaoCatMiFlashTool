using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using RomExtractor.Services;

if (args.FirstOrDefault() == "--child")
{
    if (args[1] == "wait") { await Task.Delay(30000); return 0; }
    if (args[1] == "stream")
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.Write("fir");
        Console.Out.Flush();
        Console.Error.Write("warning\n");
        Console.Error.Flush();
        await Task.Delay(80);
        Console.Write("st\nsec");
        Console.Out.Flush();
        await Task.Delay(80);
        Console.Write("ond\n");
        Console.Out.Flush();
        return 0;
    }
    Console.OutputEncoding = Encoding.UTF8;
    Console.Write("[templates.real]\nmodel=\"手机上的模板\"\n");
    Console.Error.Write("root diagnostic");
    return args[1] == "fail" ? 7 : 0;
}

var checks = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    checks++;
}
using var options = JsonDocument.Parse("""{"cwd":"/data/adb/modules/device_faker/my dir","env":{"TEST":"a'b $HOME"}}""");
var command = WebUiBridge.BuildCommand("cat config.toml", options.RootElement, "/data/adb/modules/device_faker");
Check(command.Contains("export MODDIR='/data/adb/modules/device_faker'"), "Module directory environment is preserved.");
Check(command.Contains("cd '/data/adb/modules/device_faker/my dir' || exit $?"), "Native exec cwd is applied in the root shell.");
Check(command.Contains("export TEST='a'\\''b $HOME'"), "Environment values are literal shell arguments.");
using var argv = JsonDocument.Parse("""["a b","x'y","$(id)",""]""");
Check(WebUiBridge.BuildSpawnCommand("/data/a b/tool", argv.RootElement) == "'/data/a b/tool' 'a b' 'x'\\''y' '$(id)' ''",
    "Spawn executable and all arguments retain literal values.");
using var emptyArgv = JsonDocument.Parse("[]");
Check(WebUiBridge.BuildSpawnCommand("sh /data/adb/modules/micharge_ko/mcb.sh mode status", emptyArgv.RootElement)
      == "sh /data/adb/modules/micharge_ko/mcb.sh mode status",
    "Native spawn with an empty argv preserves the complete shell command.");
foreach (var invalid in new[] { """{"env":{"BAD;name":"x"}}""", "[]", """{"cwd":5}""" })
{
    using var json = JsonDocument.Parse(invalid);
    try { WebUiBridge.BuildCommand("id", json.RootElement); throw new Exception("Invalid options accepted."); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { checks++; }
}
var cache = (ConcurrentDictionary<string, string>)typeof(AndroidTools).GetField("_suStyles", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
cache["PHONE_A|su"] = "0";
cache["PHONE_B|su"] = "c";
foreach (var serial in new[] {"PHONE_A", "PHONE_B"})
foreach (var mode in new[] {"ok", "fail", "wait"})
{
    ProcessStartInfo? requested = null;
    ProcessStartInfo Prepare(ProcessStartInfo start)
    {
        requested = start;
        var executable = Environment.ProcessPath!;
        var arguments = new List<string>();
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            arguments.Add(Assembly.GetExecutingAssembly().Location);
        arguments.AddRange(["--child", mode]);
        return ProcessRunner.CreateStartInfo(executable, arguments, encoding: Encoding.UTF8);
    }
    using var timeout = new CancellationTokenSource(mode == "wait" ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(5));
    var result = await WebUiBridge.ExecRootAsync("never-start-real-adb.exe", serial, "cat config.toml",
        moduleDirectory: "/data/adb/modules/device_faker", cancellationToken: timeout.Token, prepare: Prepare);
    Check(requested!.ArgumentList.Take(4).SequenceEqual(new[] {"-s", serial, "shell", "-T"}), "All bridge commands pin the requested device and non-PTY shell.");
    Check(requested.ArgumentList[4].Contains("cd '\\''/data/adb/modules/device_faker'\\'' || exit $?"), "Root wrapper contains the actual module working directory.");
    if (mode == "wait") Check(result.errno == -1 && result.stderr.Contains("取消"), "Window cancellation ends a pending bridge command.");
    else
    {
        Check(result.errno == (mode == "fail" ? 7 : 0), "Native bridge preserves the device command exit status.");
        Check(result.stdout.Contains("手机上的模板") && result.stderr == "root diagnostic", "Config text and stderr remain separate and retain Unicode.");
    }
}
{
    ProcessStartInfo Prepare(ProcessStartInfo start)
    {
        var executable = Environment.ProcessPath!;
        var arguments = new List<string>();
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            arguments.Add(Assembly.GetExecutingAssembly().Location);
        arguments.AddRange(["--child", "stream"]);
        return ProcessRunner.CreateStartInfo(executable, arguments, encoding: Encoding.UTF8);
    }
    var stdout = new List<string>();
    var stderr = new List<string>();
    cache["STREAM_FAKE|su"] = "0";
    var result = await WebUiBridge.ExecRootStreamingAsync("never-start-real-adb.exe", "STREAM_FAKE",
        "logcat -d", moduleDirectory: "/data/adb/modules/device_faker",
        stdoutChunk: chunk => stdout.Add(chunk), stderrChunk: chunk => stderr.Add(chunk),
        cancellationToken: CancellationToken.None, prepare: Prepare);
    Check(result.errno == 0 && result.stdout == "first\nsecond\n" &&
          stdout.SequenceEqual(["first", "second"]),
        "Root spawn forwards complete lines across arbitrary process-read boundaries and retains exact stdout.");
    Check(result.stderr == "warning\n" && stderr.SequenceEqual(["warning"]),
        "Root spawn independently forwards complete stderr lines.");
}
var root = new DirectoryInfo(AppContext.BaseDirectory);
while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "源码"))) root = root.Parent;
var node = ProcessRunner.CreateStartInfo("node", [Path.Combine(root!.FullName, "tests", "webui-bridge", "shim.test.cjs")]);
using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
    Check(await ProcessRunner.RunAsync(node, Console.WriteLine, Console.Error.WriteLine, timeout.Token) == 0, "Production JavaScript shim executes the native SDK contract.");
{
    ProcessStartInfo Prepare(ProcessStartInfo start)
    {
        var executable = Environment.ProcessPath!;
        var arguments = new List<string>();
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            arguments.Add(Assembly.GetExecutingAssembly().Location);
        arguments.AddRange(["--child", "ok"]);
        return ProcessRunner.CreateStartInfo(executable, arguments, encoding: Encoding.UTF8);
    }
    cache["SYNC_FAKE|su"] = "0";
    var result = WebUiBridge.ExecRootSync("never-start-real-adb.exe", "SYNC_FAKE", "id -u",
        moduleDirectory: "/data/adb/modules/device_faker", prepare: Prepare);
    Check(result.errno == 0 && result.stdout.Contains("手机上的模板"),
        "The synchronous compatibility path completes root-shell work without UI-context deadlock.");
}
{
    static string FakeDevice(string command)
    {
        if (command.Contains("cat '/data/adb/modules/device_faker/module.prop'"))
            return "id=device_faker\nname=设备伪装\nversion=v1.2\nversionCode=12\nauthor=Tester\n__TC_FLAG_webroot/index.html=1\n__TC_FLAG_action.sh=1\n";
        if (command.Contains("pm list packages -3"))
            return "package:com.example.app\npackage:com.example.app\n";
        if (command.Contains("dumpsys package 'com.example.app'"))
            return "Package [com.example.app] (abc):\n  versionCode=42 minSdk=23 targetSdk=35\n  versionName=1.2.3\n  userId=10123\n  flags=[ HAS_CODE ]\n";
        if (command.StartsWith("find ", StringComparison.Ordinal) && command.Contains(" -mindepth 1 "))
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(
                "/data/adb/modules/device_faker/module.prop\0/data/adb/modules/device_faker/service.sh\0"));
        if (command.Contains("tail -c +"))
            return "YWJj";
        if (command.Contains("stat -c %s"))
            return "3";
        if (command.StartsWith("if test ", StringComparison.Ordinal))
            return "1";
        if (command.Contains("printf '%s' \"$result\""))
            return "0";
        if (command.Contains("pm list packages"))
            return "package:com.android.settings\n";
        return "";
    }

    var constructor = typeof(WebUiSyncBridge).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
        binder: null,
        types: [typeof(string), typeof(string), typeof(string), typeof(Func<string, string>)],
        modifiers: null)!;
    using var bridge = (WebUiSyncBridge)constructor.Invoke([
        "unused-adb.exe", "FAKE_PHONE", "/data/adb/modules/device_faker", (Func<string, string>)FakeDevice
    ]);
    using var moduleInfo = JsonDocument.Parse(bridge.ModuleInfoSync());
    Check(moduleInfo.RootElement.GetProperty("name").GetString() == "设备伪装" &&
          moduleInfo.RootElement.GetProperty("moduleDir").GetString() == "/data/adb/modules/device_faker" &&
          moduleInfo.RootElement.GetProperty("versionCode").GetInt64() == 12 &&
          moduleInfo.RootElement.GetProperty("hasWebUi").GetBoolean() &&
          moduleInfo.RootElement.GetProperty("hasAction").GetBoolean(),
        "The native moduleInfo API returns the selected module's module.prop metadata.");
    using var packages = JsonDocument.Parse(bridge.ListPackagesSync("user"));
    Check(packages.RootElement.GetArrayLength() == 1 &&
          packages.RootElement[0].GetString() == "com.example.app",
        "The native package API returns sorted, de-duplicated package-name JSON.");
    using var packageInfo = JsonDocument.Parse(bridge.GetPackagesInfoSync("""["com.example.app"]"""));
    Check(packageInfo.RootElement[0].GetProperty("versionName").GetString() == "1.2.3" &&
          packageInfo.RootElement[0].GetProperty("uid").GetInt32() == 10123,
        "The native package-info API returns parsed package metadata.");
    Check(JsonDocument.Parse(bridge.IoSync("exists", "module.prop", "[]")).RootElement.GetBoolean(),
        "The root file facade resolves module-relative paths.");
    using var listing = JsonDocument.Parse(bridge.IoSync("list", ".", "[]"));
    Check(listing.RootElement.GetArrayLength() == 2 &&
          listing.RootElement[0].GetString() == "module.prop",
        "The root file facade returns a JSON filename array.");
    using var inputIdJson = JsonDocument.Parse(bridge.IoSync("inputOpen", "service.sh", "[]"));
    var inputId = inputIdJson.RootElement.GetString()!;
    using var inputChunk = JsonDocument.Parse(bridge.IoSync("inputRead", inputId, "[8192]"));
    Check(inputChunk.RootElement.GetString() == "YWJj" &&
          JsonDocument.Parse(bridge.IoSync("inputClose", inputId, "[]")).RootElement.GetBoolean(),
        "The root file facade reads and closes a streamed file handle.");
    using var outputIdJson = JsonDocument.Parse(bridge.IoSync("outputOpen", "generated.bin", "[false]"));
    var outputId = outputIdJson.RootElement.GetString()!;
    Check(JsonDocument.Parse(bridge.IoSync("outputWrite", outputId, """["YWJj"]""")).RootElement.GetBoolean() &&
          JsonDocument.Parse(bridge.IoSync("outputClose", outputId, "[]")).RootElement.GetBoolean(),
        "The root file facade writes and closes an output stream.");
    using var randomIdJson = JsonDocument.Parse(bridge.IoSync("randomOpen", "random.bin", """["rw"]"""));
    var randomId = randomIdJson.RootElement.GetString()!;
    Check(JsonDocument.Parse(bridge.IoSync("randomSeek", randomId, "[2]")).RootElement.GetBoolean() &&
          JsonDocument.Parse(bridge.IoSync("randomPointer", randomId, "[]")).RootElement.GetInt64() == 2 &&
          JsonDocument.Parse(bridge.IoSync("randomClose", randomId, "[]")).RootElement.GetBoolean(),
        "The root file facade exposes random-access offsets and closes the file.");
    var downloadUrl = bridge.StartChunkedDownload("bridge-test.txt", "text/plain");
    var downloadId = new Uri(downloadUrl).AbsolutePath.Trim('/').Split('/')[0];
    var tempPath = "";
    Check(bridge.WriteDownloadChunk(downloadId, Convert.ToBase64String(Encoding.UTF8.GetBytes("download test"))) &&
          bridge.CompleteChunkedDownload(downloadId) &&
          bridge.TryGetDownloadForUrl(downloadUrl, out var mappedId, out tempPath, out var mappedName) &&
          mappedId == downloadId && mappedName == "bridge-test.txt" &&
          File.ReadAllText(tempPath) == "download test",
        "The native WebUI download API stores chunked downloads and maps its internal URL.");
    bridge.FinishChunkedDownload(downloadId, keepCompletedFile: false);
    Check(!File.Exists(tempPath), "Completed WebUI download staging files are removed after transfer.");
}
if (OperatingSystem.IsWindows())
{
    cache["SYNTHETIC_ONLY|su"] = "0";
    await using var server = new MockAdbShellServer(Encoding.UTF8.GetBytes("[templates.real]\nmodel=\"手机上的模板\"\n"), "diagnostic");
    var adb = Path.Combine(root.FullName, "源码", "tools", "platform-tools", "adb.exe");
    ProcessStartInfo Isolate(ProcessStartInfo start)
    {
        var args = start.ArgumentList.ToArray(); start.ArgumentList.Clear();
        foreach (var item in new[] {"-H", "127.0.0.1", "-P", server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}.Concat(args))
            start.ArgumentList.Add(item);
        return start;
    }
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    var result = await WebUiBridge.ExecRootAsync(adb, "SYNTHETIC_ONLY", "cat config.toml", moduleDirectory: "/data/adb/modules/device_faker",
        cancellationToken: timeout.Token, prepare: Isolate);
    Check(result.errno == 0, "The real MeowArch client reports successful config reads as exit 0 in a GUI/closed-stdin context.");
    Check(result.stdout.Contains("手机上的模板") && result.stderr == "diagnostic", "The real MeowArch path returns actual config and diagnostics on separate channels.");
    Check(server.Requests.Any(request => request.StartsWith("shell,v2,", StringComparison.Ordinal) && request.Contains("cat config.toml")),
        "The root configuration read reaches only the mock shell-v2 server.");
}
Console.WriteLine($"PASS: {checks} WebUI bridge backend checks; fake children and an isolated ADB server. No phones or GUI accessed.");
return 0;

namespace RomExtractor.Services
{
    public static class AppSettings { public static string? GetString(string key) => null; }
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
    public static class MainWindow { public static LogStub? GlobalLogs => null; }
    public class LogStub { public void Log(string level, string message) { } }
}
