using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static class RootManagerChecks
{
    public static async Task RunAsync(string root)
    {
        var page = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "源码/Pages/PatchPage.Modules.cs")))
            .GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.Text == "PatchPage");
        var names = new[] { "ManagerApkSource", "PrepareManagerApkAsync", "OnGetManagerApk" };
        var methods = page.Members.OfType<MethodDeclarationSyntax>().Where(m => names.Contains(m.Identifier.Text));
        var oneKey = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "源码/Pages/PatchPage.OneKeyRoot.cs"))).GetRoot();
        var finish = oneKey.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.Text == "FinishRootManagerAsync");
        var common = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "源码/Pages/PatchPage.xaml.cs"))).GetRoot();
        var packages = common.DescendantNodes().OfType<FieldDeclarationSyntax>()
            .Single(f => f.Declaration.Variables.Any(v => v.Identifier.Text == "ManagerPackages"));
        var pathMethods = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "源码/Services/TaoCatPaths.cs")))
            .GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.Text is "RootManagerDir" or "DownloadRoot");
        var source = Harness.Replace("/* METHODS */", string.Join(Environment.NewLine, methods.Append(finish)), StringComparison.Ordinal)
            .Replace("/* PATHS */", string.Join(Environment.NewLine, pathMethods), StringComparison.Ordinal)
            .Replace("/* PACKAGES */", packages.ToFullString(), StringComparison.Ordinal);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("RootManagerChecks", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        if (!result.Success) throw new InvalidOperationException(string.Join(Environment.NewLine,
            result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        var assembly = Assembly.Load(image.ToArray());
        try { await (Task)assembly.GetType("ManagerChecks.PatchPage")!.GetMethod("RunAsync")!.Invoke(null, [root])!; }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); }
    }

    private const string Harness = """
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.IO.Compression;
namespace ManagerChecks;
public static class Environment
{
    public enum SpecialFolder { UserProfile }
    public static string Profile = "";
    public static string GetFolderPath(SpecialFolder folder) => Profile;
}
public class FrameworkElement { }
public static class TaoCatPaths
{
    public static string DownloadsRoot() => Path.Combine(Environment.Profile, "redirected");
    /* PATHS */
}
public class RoutedEventArgs : EventArgs { }
public class ComboBoxItem { public object? Tag { get; set; } }
public class ComboBox { public object? SelectedItem { get; set; } }
public class TextBlock { public string Text { get; set; } = ""; }
public class MenuFlyoutItem
{
    public string Text { get; set; } = "";
    public object? Tag { get; set; }
    public event EventHandler<RoutedEventArgs>? Click;
}
public class MenuFlyout
{
    public static MenuFlyout? Last;
    public List<MenuFlyoutItem> Items { get; } = new();
    public void ShowAt(FrameworkElement sender) => Last = this;
}
public class TestLog { public void Log(string level, string text) { } }
public sealed class TestDownloadTask
{
    public string DestPath { get; }
    public long DownloadedBytes => new FileInfo(DestPath).Length;
    public TestDownloadTask(string destPath) => DestPath = destPath;
    public Task<bool> VerifyFileAsync(CancellationToken ct) => Task.FromResult(true);
}
public static class DownloadManager
{
    public static Task<(bool ok, TestDownloadTask? task)> AddAndWatchAsync(
        string url, object queue, string directory, string name, Action<TestDownloadTask> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("AndroidManifest.xml").Open()))
            writer.Write("synthetic manifest");
        var task = new TestDownloadTask(path);
        progress(task);
        return Task.FromResult<(bool ok, TestDownloadTask? task)>((true, task));
    }
    public static void ConfigureManagedTask(TestDownloadTask task, string digest) { }
    public static void Remove(TestDownloadTask task) { try { File.Delete(task.DestPath); } catch { } }
}
public static class AndroidTools
{
    public static readonly List<(string Exe, string Args)> Queries = new();
    public static Task<List<string>> RunToolLines(string exe, string args, CancellationToken ct, TimeSpan? timeout, bool logCmd)
    {
        ct.ThrowIfCancellationRequested();
        Queries.Add((exe, args));
        return Task.FromResult(new List<string> { "1" });
    }
}
public static class ToolsUpdateService
{
    public class MagiskMapping { public string Asset { get; set; } = ""; }
    public class Component
    {
        public string Id { get; set; } = "";
        public string Repo { get; set; } = "";
        public MagiskMapping? MagiskApk { get; set; }
    }
    public class Manifest { public List<Component> Components { get; set; } = new(); }
    public static Manifest Data = new();
    public static List<string> Requests = new();
    public static GitHubService.Release Release = new();
    public static Component? FindComponent(string id) => Data.Components.FirstOrDefault(c => c.Id == id);
    public static Task<GitHubService.Release?> GetReleaseCachedAsync(string repo, CancellationToken ct)
    { Requests.Add(repo); return Task.FromResult<GitHubService.Release?>(Release); }
}
public static class GitHubService
{
    public class Asset
    {
        public string Name { get; set; } = "";
        public string BrowserDownloadUrl { get; set; } = "";
        public string? Digest { get; set; }
        public long Size { get; set; }
    }
    public class Release { public string TagName { get; set; } = "v-test"; public List<Asset> Assets { get; set; } = new(); }
    public static int Downloads;
    public static Task DownloadReleaseAssetAsync(string url, string dest, IProgress<(long Got,long Total)>? progress,
        CancellationToken ct, string? sha256 = null, Action<string>? log = null, long expectedSize = 0, bool validateApk = false)
    { Downloads++; File.WriteAllBytes(dest, new byte[] { 7, 8, 9 }); return Task.CompletedTask; }
}
public class PatchPage
{
    private readonly object _queue = new();
    private TextBlock RootStatusText = new();
    private readonly List<(int Step, string State)> steps = new();
    private readonly List<(string Provider, string Adb, string Serial)> installs = new();
    private void SetRootStep(int step, string state) => steps.Add((step, state));
    private Task<bool> InstallManagerForOneClickAsync(string provider, string adb, string serial, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        installs.Add((provider, adb, serial));
        return Task.FromResult(true);
    }
    private bool _getApkBusy;
    private string? _lastManagerApkPath;
    private string? _detectedManager = "kernelsu";
    private TextBlock ManagerInfoText = new();
    private ComboBox RootProviderBox = new();
    private TestLog Logs = new();
    private void OnGetManagerApkPick(object? sender, RoutedEventArgs e) { }
    /* PACKAGES */
    /* METHODS */
    private static void Check(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    public static async Task RunAsync(string repository)
    {
        var root = Path.Combine(Path.GetTempPath(), "taocat-manager-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Environment.Profile = root;
        ToolsUpdateService.Data = JsonSerializer.Deserialize<ToolsUpdateService.Manifest>(
            File.ReadAllText(Path.Combine(repository, "源码/tools/versions.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        try
        {
            var page = new PatchPage();
            await page.CheckFinishAsync();
            Check(ManagerPackages["sukisu"].Contains("com.sukisu.nova"), "Nova identity remains intact.");
            Check(ManagerPackages["resukisu"].Contains("com.resukisu.resukisu"), "BakaSU retains its published package identity.");
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await Reject<OperationCanceledException>(async () => { await page.PrepareManagerApkAsync("resukisu", null, canceled.Token); });
            Check(ToolsUpdateService.Requests.Count == 0, "Cancellation prevents acquisition.");
            ToolsUpdateService.Release.Assets = new()
            {
                new() { Name = "ReSukiSU_v4.2.0-rc3-x86_64-release.apk" },
                new() { Name = "ReSukiSU_v4.2.0-rc3-arm64-v8a-release.apk" }
            };
            var baka = await page.PrepareManagerApkAsync("resukisu", null, CancellationToken.None);
            Check(ToolsUpdateService.Requests.Last() == "Baka-SU/BakaSU" && baka.Name.Contains("arm64-v8a"),
                "BakaSU uses its current repository and selects ARM64 even when x86 is listed first.");
            var count = GitHubService.Downloads;
            ToolsUpdateService.Release.Assets.RemoveAt(1);
            await Reject<Exception>(async () => { await page.PrepareManagerApkAsync("resukisu", null, CancellationToken.None); });
            Check(GitHubService.Downloads == count, "Wrong-ABI releases are not downloaded.");
            ToolsUpdateService.Release.Assets = new() { new() { Name = "KernelSU_v3.3.1-release.apk" } };
            var generic = await page.PrepareManagerApkAsync("kernelsu", null, CancellationToken.None);
            Check(generic.Name == "KernelSU_v3.3.1-release.apk", "Universal APK names without an ABI suffix remain supported.");
            var providers = new[] { "sukisu", "resukisu", "kernelsu", "magisk", "magisk-alpha", "magisk-delta", "apatch" };
            ToolsUpdateService.Release.Assets = new() { new() { Name = "app-debug.apk" }, new() { Name = "stub-release.apk" } };
            await Reject<InvalidDataException>(() => page.PrepareManagerApkAsync("magisk-delta", null, CancellationToken.None));
            ToolsUpdateService.Release.Assets.Add(new() { Name = "app-release.apk" });
            var alpha = await page.PrepareManagerApkAsync("magisk-alpha", null, CancellationToken.None);
            Check(ToolsUpdateService.Requests.Last() == "vvb2060/Magisk", "Alpha has its own APK source.");
            var delta = await page.PrepareManagerApkAsync("magisk-delta", null, CancellationToken.None);
            var managerDir = Path.Combine(TaoCatPaths.DownloadsRoot(), "TaoCat", "RootManagers");
            Check(ToolsUpdateService.Requests.Last() == "Jordan231111/KitsuneMagisk" && alpha.Path != delta.Path &&
                Path.GetDirectoryName(alpha.Path) == managerDir && Path.GetDirectoryName(delta.Path) == managerDir &&
                Path.GetDirectoryName(generic.Path) == managerDir, "All manager APKs use the dedicated folder in the redirected Downloads location.");
            ToolsUpdateService.Release.TagName = "v-next";
            var next = await page.PrepareManagerApkAsync("magisk-alpha", null, CancellationToken.None);
            var paths = new[] { alpha.Path, delta.Path, next.Path };
            Check(paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() == paths.Length && paths.All(File.Exists),
                "A generic upstream filename cannot overwrite a different fork or an older release of the same fork.");
            Check(page._lastManagerApkPath == next.Path, "The last downloaded file is the successful release.");
            await Reject<InvalidOperationException>(() => page.PrepareManagerApkAsync("unknown", null, CancellationToken.None));
            Check(page._lastManagerApkPath == next.Path, "A failed acquisition does not replace the file to reveal.");
            foreach (var provider in providers)
            {
                page.RootProviderBox.SelectedItem = new ComboBoxItem { Tag = provider };
                page.OnGetManagerApk(new FrameworkElement(), new RoutedEventArgs());
                var menu = MenuFlyout.Last!.Items;
                Check((string)menu[0].Tag! == provider, "Current provider is the default manager choice.");
                Check(menu.Count == providers.Length && menu.Select(i => (string)i.Tag!).ToHashSet().SetEquals(providers),
                    "All manager choices are present once.");
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private async Task CheckFinishAsync()
    {
        const string provider = "magisk", adb = "fake-adb", serial = "TEST-SERIAL";
        var skipped = FinishRootManagerAsync(true, provider, adb, serial, CancellationToken.None);
        Check(skipped.IsCompletedSuccessfully && !await skipped, "Skipping does not wait for a rebooted device.");
        Check(AndroidTools.Queries.Count == 0 && installs.Count == 0, "Skipping does not probe or install.");
        Check(steps.SequenceEqual(new[] { (7, "skip") }) && RootStatusText.Text.Contains("跳过"),
            "The final step directly displays skipped.");
        steps.Clear();
        var ok = await FinishRootManagerAsync(false, provider, adb, serial, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        Check(ok && AndroidTools.Queries.SequenceEqual(new[] { (adb, "-s " + serial + " shell getprop sys.boot_completed") }),
            "The readiness check is an ADB shell command on the selected device.");
        Check(installs.SequenceEqual(new[] { (provider, adb, serial) }) && steps.Last() == (7, "ok"),
            "A ready device receives one manager installation.");
        var queries = AndroidTools.Queries.Count;
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Reject<OperationCanceledException>(() => FinishRootManagerAsync(false, provider, adb, serial, canceled.Token));
        Check(AndroidTools.Queries.Count == queries && installs.Count == 1, "Canceling does not probe or install.");
    }
}
""";
}
