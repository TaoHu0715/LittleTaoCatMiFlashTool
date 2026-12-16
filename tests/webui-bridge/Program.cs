using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using RomExtractor.Services;

if (args.FirstOrDefault() == "--child")
{
    if (args[1] == "wait") { await Task.Delay(30000); return 0; }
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
var root = new DirectoryInfo(AppContext.BaseDirectory);
while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "源码"))) root = root.Parent;
var node = ProcessRunner.CreateStartInfo("node", [Path.Combine(root!.FullName, "tests", "webui-bridge", "shim.test.cjs")]);
using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
    Check(await ProcessRunner.RunAsync(node, Console.WriteLine, Console.Error.WriteLine, timeout.Token) == 0, "Production JavaScript shim executes the native SDK contract.");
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
