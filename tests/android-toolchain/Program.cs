using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RomExtractor.Services;

[assembly: InternalsVisibleTo("AndroidToolchainUpdates")]

if (args.SequenceEqual(new[] { "--offline-scrcpy-child" }) &&
    Environment.GetEnvironmentVariable("TAOCAT_TOOLCHAIN_OFFLINE_CHILD") == "1")
{
    Console.WriteLine(JsonSerializer.Serialize(new {
        Adb = Environment.GetEnvironmentVariable("ADB"), Server = Environment.GetEnvironmentVariable("SCRCPY_SERVER_PATH"),
        Lang = Environment.GetEnvironmentVariable("LANG"), NoColor = Environment.GetEnvironmentVariable("NO_COLOR"),
        Directory = Environment.CurrentDirectory
    }));
    return;
}

var checks = 0;
void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException("FAIL: " + message);
    checks++; Console.WriteLine("PASS: " + message);
}
var root = new DirectoryInfo(AppContext.BaseDirectory);
while (root is not null && !File.Exists(Path.Combine(root.FullName, "源码", "tools", "versions.json"))) root = root.Parent;
if (root is null) throw new DirectoryNotFoundException("Repository root was not found.");
var scratch = Path.Combine(Path.GetTempPath(), "taocat-toolchain-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(scratch);
try
{
    UpdateTestPaths.BuiltinRoot = Path.Combine(scratch, "builtin");
    UpdateTestPaths.OverrideRoot = Path.Combine(scratch, "overrides");
    var builtin = Path.Combine(UpdateTestPaths.BuiltinRoot, "platform-tools");
    var updated = Path.Combine(UpdateTestPaths.OverrideRoot, "platform-tools");
    Fixtures.Bundle(builtin, "SDL2.dll", 1); Fixtures.Bundle(updated, "SDL3.dll", 2);
    foreach (var name in Fixtures.SharedNames)
    {
        Fixtures.File(builtin, name, 11); Fixtures.File(updated, name, 99);
        Check(AndroidToolchain.Resolve(name, UpdateTestPaths.BuiltinRoot, UpdateTestPaths.OverrideRoot) == Path.Combine(builtin, name),
            "legacy scrcpy override cannot replace the imported connection file: " + name);
    }
    Check(AndroidToolchain.Resolve("scrcpy.exe", UpdateTestPaths.BuiltinRoot, UpdateTestPaths.OverrideRoot) == Path.Combine(updated, "scrcpy.exe") &&
        AndroidToolchain.Resolve("scrcpy-server", UpdateTestPaths.BuiltinRoot, UpdateTestPaths.OverrideRoot) == Path.Combine(updated, "scrcpy-server"),
        "a complete SDL3 update supplies both client and server from the same directory");
    foreach (var missing in new[] { "scrcpy.exe", "scrcpy-server", "SDL3.dll", "libusb-1.0.dll", "avcodec-99.dll", "avformat-99.dll", "avutil-99.dll", "swresample-99.dll" })
    {
        var path = Path.Combine(updated, missing); var bytes = File.ReadAllBytes(path); File.Delete(path);
        Check(AndroidToolchain.Resolve("scrcpy.exe", UpdateTestPaths.BuiltinRoot, UpdateTestPaths.OverrideRoot) == Path.Combine(builtin, "scrcpy.exe") &&
            AndroidToolchain.Resolve("scrcpy-server", UpdateTestPaths.BuiltinRoot, UpdateTestPaths.OverrideRoot) == Path.Combine(builtin, "scrcpy-server"),
            "a missing runtime file falls back as a whole, without repairing from another version: " + missing);
        Check(!File.Exists(path), "resolution does not copy or modify component files");
        File.WriteAllBytes(path, bytes);
    }
    File.WriteAllText(Path.Combine(updated, "avcodec-99.dll"), new string('x', 512));
    Check(!AndroidToolchain.IsCompleteScrcpyBundle(updated), "a corrupt native DLL is rejected before launch");
    Fixtures.File(updated, "avcodec-99.dll", 2);
    var sharedAdb = Path.Combine(builtin, "adb.exe");
    File.Delete(sharedAdb);
    Check(AndroidToolchain.Resolve("adb.exe", UpdateTestPaths.BuiltinRoot, UpdateTestPaths.OverrideRoot) is null,
        "missing shared ADB never falls back to a legacy copy or system PATH");
    Fixtures.File(builtin, "adb.exe", 11);
    try
    {
        AndroidToolchain.CreateScrcpyStartInfo(Path.Combine(updated, "scrcpy.exe"), "-s OFFLINE", null);
        throw new InvalidOperationException("Missing shared ADB was accepted.");
    }
    catch (FileNotFoundException) { Check(true, "missing shared ADB produces a useful startup error"); }

    // The executable below is a child copy of this test app. Fake ADB and synthetic DLLs
    // are never executed; this checks the actual launch environment and quoting in isolation.
    var childDir = Path.Combine(scratch, "投屏 child with spaces");
    Fixtures.Bundle(childDir, "SDL2.dll", 3);
    foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory))
        File.Copy(path, Path.Combine(childDir, Path.GetFileName(path)), true);
    var childExe = Path.Combine(childDir, Path.GetFileName(Environment.ProcessPath!));
    var oldAdb = Environment.GetEnvironmentVariable("ADB");
    var oldServer = Environment.GetEnvironmentVariable("SCRCPY_SERVER_PATH");
    System.Diagnostics.ProcessStartInfo start;
    try
    {
        Environment.SetEnvironmentVariable("ADB", "must-not-use-system-adb.exe");
        Environment.SetEnvironmentVariable("SCRCPY_SERVER_PATH", "must-not-use-system-server");
        start = AndroidToolchain.CreateScrcpyStartInfo(childExe, "--offline-scrcpy-child", sharedAdb);
    }
    finally
    {
        Environment.SetEnvironmentVariable("ADB", oldAdb); Environment.SetEnvironmentVariable("SCRCPY_SERVER_PATH", oldServer);
    }
    Check(!start.UseShellExecute && start.CreateNoWindow && start.RedirectStandardError && start.RedirectStandardOutput,
        "both casting entry points use a hidden launch with captured output");
    start.Environment["TAOCAT_TOOLCHAIN_OFFLINE_CHILD"] = "1";
    var output = new List<string>();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    Check(await ProcessRunner.RunAsync(start, output.Add, output.Add, deadline.Token) == 0, "test-only casting child launches successfully");
    using (var json = JsonDocument.Parse(output.Single()))
    {
        Check(json.RootElement.GetProperty("Adb").GetString() == sharedAdb, "casting child receives the same imported ADB, overriding ambient ADB");
        Check(json.RootElement.GetProperty("Server").GetString() == Path.Combine(childDir, "scrcpy-server"),
            "casting child receives its own paired server, overriding ambient SCRCPY_SERVER_PATH");
        Check(json.RootElement.GetProperty("Directory").GetString() == childDir && json.RootElement.GetProperty("Lang").GetString() == "C" &&
            json.RootElement.GetProperty("NoColor").GetString() == "1", "casting inherits the shared stable locale and the correct runtime directory");
    }

    // Compile the actual updater unchanged except for its two filesystem roots. Its GitHub
    // dependency copies local ZIP fixtures; no network, shell, or real tool can be reached.
    var updater = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "源码", "Services", "ToolsUpdateService.cs"))).GetRoot();
    var properties = updater.DescendantNodes().OfType<PropertyDeclarationSyntax>()
        .Where(p => p.Identifier.Text is "BuiltinRoot" or "OverrideRoot").ToArray();
    updater = updater.ReplaceNodes(properties, (old, _) => old.WithExpressionBody(SyntaxFactory.ArrowExpressionClause(
        SyntaxFactory.ParseExpression("global::UpdateTestPaths." + old.Identifier.Text))));
    using var harnessStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("UpdaterHarness.cs.txt") ??
        throw new InvalidOperationException("Updater test harness resource was not embedded.");
    var harness = await new StreamReader(harnessStream).ReadToEndAsync();
    var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Append(Assembly.GetExecutingAssembly().Location).Distinct().Select(p => MetadataReference.CreateFromFile(p));
    var compilation = CSharpCompilation.Create("AndroidToolchainUpdates", new[] { CSharpSyntaxTree.Create((CSharpSyntaxNode)updater),
        CSharpSyntaxTree.ParseText(harness) }, refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    using var image = new MemoryStream(); var emitted = compilation.Emit(image);
    Check(emitted.Success, "actual updater compiles with isolated filesystem and local download stubs: " +
        string.Join(Environment.NewLine, emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
    var assembly = Assembly.Load(image.ToArray());
    var run = assembly.GetType("RomExtractor.Services.UpdaterChecks")!.GetMethod("RunAsync")!;
    checks += await (Task<int>)run.Invoke(null, new object[] { Path.Combine(root.FullName, "源码", "tools", "versions.json"), scratch })!;
    var source = File.ReadAllText(Path.Combine(root.FullName, "源码", "Pages", "ScrcpyPage.xaml.cs"));
    Check(source.Contains("BuildCommand(serial)") && source.Contains("targetSerial ?? GetSelectedSerial()"),
        "reconnection builds its command using the captured casting device rather than the changed selector");
    foreach (var path in new[] { "Pages/ScrcpyPage.xaml.cs", "Services/CastSessionManager.cs" })
        Check(File.ReadAllText(Path.Combine(root.FullName, "源码", path)).Contains("AndroidToolchain.CreateScrcpyStartInfo"),
            "main and multi-app casting share the same checked launch factory: " + path);
    AndroidToolchain.ValidateScrcpyBundle(Path.Combine(root.FullName, "源码", "tools", "platform-tools"));
    Check(true, "the bundled scrcpy runtime passes the same completeness checks as updates");
    using (var provenance = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "源码", "tools", "platform-tools", "meowarch-build.json"))))
        foreach (var file in provenance.RootElement.GetProperty("files").EnumerateArray())
        {
            var name = file.GetProperty("name").GetString()!;
            using var stream = System.IO.File.OpenRead(Path.Combine(root.FullName, "源码", "tools", "platform-tools", name));
            Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)) == file.GetProperty("sha256").GetString(),
                "the imported MeowArch binary remains unchanged: " + name);
        }
    Console.WriteLine($"ALL {checks} ANDROID TOOLCHAIN CHECKS PASSED. Only local ZIP fixtures and a child copy of this test app; no ADB, fastboot, scrcpy or device processes.");
}
finally { Directory.Delete(scratch, true); }

public static class UpdateTestPaths
{
    public static string BuiltinRoot = "", OverrideRoot = "";
}
public static class Fixtures
{
    public static readonly string[] SharedNames = { "adb.exe", "fastboot.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll", "meowarch-build.json" };
    public static void File(string dir, string name, byte marker)
    {
        Directory.CreateDirectory(dir);
        var bytes = Enumerable.Repeat(marker, 512).ToArray();
        bytes[0] = name == "scrcpy-server" ? (byte)'P' : (byte)'M'; bytes[1] = name == "scrcpy-server" ? (byte)'K' : (byte)'Z';
        System.IO.File.WriteAllBytes(Path.Combine(dir, name), bytes);
    }
    public static void Bundle(string dir, string sdl, byte marker)
    {
        foreach (var name in new[] { "scrcpy.exe", "scrcpy-server", sdl, "libusb-1.0.dll", "avcodec-99.dll", "avformat-99.dll", "avutil-99.dll", "swresample-99.dll" })
            File(dir, name, marker);
    }
}
