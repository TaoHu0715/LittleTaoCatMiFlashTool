using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var root = FindRepositoryRoot();
var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "源码/Pages/AppsPage.xaml.cs")));
var page = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
    .Single(c => c.Identifier.Text == "AppsPage");
var uninstall = page.Members.OfType<MethodDeclarationSyntax>()
    .Single(m => m.Identifier.Text == "UninstallPackageAsync");
var validate = page.Members.OfType<MethodDeclarationSyntax>()
    .Single(m => m.Identifier.Text == "IsValidPackageName");
var source = Harness().Replace("/* VALIDATE */", validate.ToFullString(), StringComparison.Ordinal)
    .Replace("/* UNINSTALL */", uninstall.ToFullString(), StringComparison.Ordinal);
var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
    .Select(path => MetadataReference.CreateFromFile(path));
var compilation = CSharpCompilation.Create("AppsUninstallChecks", [CSharpSyntaxTree.ParseText(source)], references,
    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
using var image = new MemoryStream();
var emit = compilation.Emit(image);
if (!emit.Success)
    throw new InvalidOperationException(string.Join(Environment.NewLine,
        emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
var assembly = Assembly.Load(image.ToArray());
await (Task)assembly.GetType("AppsUninstallChecks.PatchPage")!
    .GetMethod("RunAsync")!.Invoke(null, [root])!;

static string FindRepositoryRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null &&
           !File.Exists(Path.Combine(directory.FullName, "源码", "Pages", "AppsPage.xaml.cs")))
        directory = directory.Parent;
    return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
}

static string Harness() => """
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
namespace AppsUninstallChecks;
public sealed class TextBlock { public string Text { get; set; } = ""; }
public sealed class TestLog
{
    public List<(string Level, string Text)> Entries { get; } = new();
    public void Log(string level, string text) => Entries.Add((level, text));
}
public sealed class AppInfo { public string PackageName { get; set; } = ""; }
public static class ErrorText { public static string Describe(Exception ex) => ex.Message; }
public static class EncryptedLogger
{
    public static void Log(string level, string title, string detail) { }
}
public static class AndroidTools
{
    public static readonly List<string> Calls = new();
    public static readonly Dictionary<string, List<string>> Responses = new();
    public static Task<List<string>> RunToolLines(string exe, string args, CancellationToken ct,
        TimeSpan timeout, bool logCmd = true)
    {
        Calls.Add(args);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Responses.TryGetValue(args, out var lines) ? lines : new List<string>());
    }
}
public sealed class PatchPage
{
    private readonly List<AppInfo> _allApps = new();
    private string _currentPkg = "";
    private readonly TextBlock StatusText = new();
    private readonly TestLog Logs = new();
    public int FilterCalls { get; private set; }
    private void ApplyFilter() => FilterCalls++;
    private Task<List<string>> RunAdb(string args, CancellationToken ct = default, TimeSpan? timeout = null) =>
        AndroidTools.RunToolLines("adb", args, ct, timeout ?? TimeSpan.FromSeconds(10));
    /* VALIDATE */
    /* UNINSTALL */
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private static void Set(string args, params string[] lines) =>
        AndroidTools.Responses[args] = lines.ToList();
    private static PatchPage Setup(string packageName, bool system, bool thirdParty, params string[] remaining)
    {
        AndroidTools.Calls.Clear();
        AndroidTools.Responses.Clear();
        const int userId = 10;
        Set("-s TEST shell am get-current-user", "10");
        Set($"-s TEST shell pm list packages --user {userId} -s {packageName}",
            system ? $"package:{packageName}" : "");
        Set($"-s TEST shell pm list packages --user {userId} -3 {packageName}",
            thirdParty ? $"package:{packageName}" : "");
        Set($"-s TEST shell pm list packages --user {userId} {packageName}", remaining);
        return new PatchPage
        {
            _allApps = { new AppInfo { PackageName = packageName }, new AppInfo { PackageName = "keep.me" } },
            _currentPkg = packageName
        };
    }
    private static string[] CommonQueries(string packageName) =>
    [
        "-s TEST shell am get-current-user",
        $"-s TEST shell pm list packages --user 10 -s {packageName}",
        $"-s TEST shell pm list packages --user 10 -3 {packageName}"
    ];
    public static async Task RunAsync(string repository)
    {
        const string pkg = "com.example.app";
        var normal = Setup(pkg, system: false, thirdParty: true);
        Set($"-s TEST shell pm uninstall {pkg}", "Success");
        Check(await normal.UninstallPackageAsync(pkg, "TEST", keepData: false), "Ordinary app uninstall succeeds.");
        Check(AndroidTools.Calls.SequenceEqual(CommonQueries(pkg).Append($"-s TEST shell pm uninstall {pkg}")
                .Append($"-s TEST shell pm list packages --user 10 {pkg}")),
            "Ordinary apps use the global uninstall command and are checked for current-user absence.");
        Check(normal._allApps.All(app => app.PackageName != pkg) && normal._currentPkg == "" &&
              normal.FilterCalls == 1, "The UI removes an ordinary app only after verification.");

        var system = Setup(pkg, system: true, thirdParty: false);
        Set($"-s TEST shell pm uninstall --user 10 {pkg}", "Success");
        Check(await system.UninstallPackageAsync(pkg, "TEST", keepData: false), "System app uninstall succeeds.");
        Check(AndroidTools.Calls.Contains($"-s TEST shell pm uninstall --user 10 {pkg}") &&
              !AndroidTools.Calls.Any(call => call == $"-s TEST shell pm uninstall {pkg}"),
            "System apps are removed only for the active Android user.");
        Check(system.StatusText.Text.Contains("系统预装文件仍保留", StringComparison.Ordinal),
            "The status explains that a system app's factory image remains.");

        var keepData = Setup(pkg, system: true, thirdParty: false);
        Set($"-s TEST shell pm uninstall -k --user 10 {pkg}", "Success");
        Check(await keepData.UninstallPackageAsync(pkg, "TEST", keepData: true) &&
              AndroidTools.Calls.Contains($"-s TEST shell pm uninstall -k --user 10 {pkg}"),
            "Keep-data system uninstall preserves the correct command options.");

        var unknown = Setup(pkg, system: false, thirdParty: false);
        Check(!await unknown.UninstallPackageAsync(pkg, "TEST", keepData: false) &&
              !AndroidTools.Calls.Any(call => call.Contains("pm uninstall", StringComparison.Ordinal)),
            "Unknown app types fail closed without issuing an uninstall.");

        var stillInstalled = Setup(pkg, system: true, thirdParty: false, $"package:{pkg}");
        Set($"-s TEST shell pm uninstall --user 10 {pkg}", "Success");
        Check(!await stillInstalled.UninstallPackageAsync(pkg, "TEST", keepData: false) &&
              stillInstalled._allApps.Any(app => app.PackageName == pkg) && stillInstalled.FilterCalls == 0,
            "A Success response is not trusted while the package remains installed.");

        var invalid = Setup(pkg, system: false, thirdParty: true);
        Check(!await invalid.UninstallPackageAsync("not a package!", "TEST", keepData: false) &&
              AndroidTools.Calls.Count == 0,
            "Invalid package names are rejected before any ADB command.");

        Console.WriteLine("PASS: ordinary/system uninstall scopes, data retention, verification, and fail-closed behavior.");
    }
}
""";
