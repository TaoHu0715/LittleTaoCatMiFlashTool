using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var root = FindRepositoryRoot();
var logView = LoadClass("Controls/LogView.xaml.cs", "LogView");
var logcat = LoadClass("Pages/LogcatPage.xaml.cs", "LogcatPage");
AssertEventWiring(logView);
AssertEventWiring(logcat);

var start = Method(logcat, "OnLogcatStart");
var captureLifetime = start.Body!.Statements.OfType<TryStatementSyntax>().Single();
Check(captureLifetime.Finally is not null, "Capture startup has a finally owner.");
Check(captureLifetime.Block.DescendantNodes().OfType<AwaitExpressionSyntax>()
    .Any(a => a.Expression is InvocationExpressionSyntax call && call.Expression.ToString() == "StartLogcatCaptureAsync"),
    "All startup work is awaited inside the lifetime owner.");
Check(!Method(logcat, "StartLogcatCaptureAsync").DescendantNodes()
    .OfType<AssignmentExpressionSyntax>().Any(a => a.Left.ToString() == "_logcatStarting"),
    "Startup branches do not independently release the reentrancy guard.");

var actualStart = start.WithReturnType(SyntaxFactory.ParseTypeName("Task"))
    .NormalizeWhitespace().ToFullString();
var themeMethods = ExtractMethods(logView, "OnLoaded", "OnUnloaded", "DetachThemeRoot", "OnActualThemeChanged");
var scrollMethods = ExtractMethods(logcat, "OnLoaded", "OnUnloaded", "DetachPreviewScroll");
var source = HarnessText.Source.Replace("/* CAPTURE_START */", actualStart, StringComparison.Ordinal)
    .Replace("/* THEME_METHODS */", themeMethods, StringComparison.Ordinal)
    .Replace("/* SCROLL_METHODS */", scrollMethods, StringComparison.Ordinal);
var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
    .Select(p => MetadataReference.CreateFromFile(p));
var compilation = CSharpCompilation.Create("UiLifecycleChecks",
    [CSharpSyntaxTree.ParseText(source)], refs,
    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
using var image = new MemoryStream();
var emission = compilation.Emit(image);
Check(emission.Success, string.Join(Environment.NewLine, emission.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
var assembly = Assembly.Load(image.ToArray());
var run = assembly.GetType("UiLifecycleChecks.TestRunner")!.GetMethod("RunAsync")!;
await (Task)run.Invoke(null, null)!;
LogViewScrollChecks.Run(root);
await RootManagerChecks.RunAsync(root);

var patchPaths = Directory.GetFiles(Path.Combine(root, "源码", "Pages"), "PatchPage*.cs");
var patchParts = patchPaths.Select(path => (Path: path, Class: LoadClassPath(path, "PatchPage"))).ToArray();
Check(patchParts.Length == 5, "PatchPage uses one common file and four feature files.");
foreach (var part in patchParts)
{
    Check(part.Class.Modifiers.Any(SyntaxKind.PartialKeyword), "PatchPage declarations remain partial.");
    if (Path.GetFileName(part.Path) == "PatchPage.xaml.cs") continue;
    Check(part.Class.Members.All(m => m is MethodDeclarationSyntax),
        "Feature partials contain methods only, preserving original field initialization order.");
}
var signatureGroups = patchParts.SelectMany(p => p.Class.Members.OfType<MethodDeclarationSyntax>())
    .GroupBy(m => m.Identifier.Text + m.TypeParameterList?.ToString() + m.ParameterList.ToString());
Check(signatureGroups.All(g => g.Count() == 1), "No PatchPage methods are duplicated by the split.");

var modulePage = LoadClass("Pages/PatchPage.Modules.cs", "PatchPage");
var removalReader = Method(modulePage, "ReadPendingRemovalAsync").ToFullString();
var applyReader = Method(modulePage, "ReadPendingApplyAsync").ToFullString();
var removalWriter = Method(modulePage, "MarkModuleForRemovalAsync").ToFullString();
var moduleSummary = Method(modulePage, "DescribeModules").ToFullString();
var moduleCountSummary = Method(modulePage, "GetModuleCountSummary").ToFullString();
var moduleAction = Method(modulePage, "OnModuleActionClick").ToFullString();
var moduleXaml = File.ReadAllText(Path.Combine(root, "源码", "Pages", "PatchPage.xaml"));
Check(removalReader.Contains("/remove", StringComparison.Ordinal) &&
      removalReader.Contains("TAO_REMOVE_PENDING", StringComparison.Ordinal) &&
      removalReader.Contains("TAO_REMOVE_CLEAR", StringComparison.Ordinal) &&
      removalReader.Contains("TAO_REMOVE_UNKNOWN", StringComparison.Ordinal) &&
      removalReader.Contains("id -u", StringComparison.Ordinal),
    "Module refresh distinguishes pending, clear, and unreadable remove-marker states.");
Check(removalWriter.Contains("pending != true", StringComparison.Ordinal) &&
      removalWriter.Contains("待重启卸载", StringComparison.Ordinal),
    "Module uninstall reports success only after the reboot-removal marker is verified.");
Check(moduleSummary.Contains("待重启卸载", StringComparison.Ordinal) &&
      moduleXaml.Contains("{x:Bind RemovalStatusText, Mode=OneWay}", StringComparison.Ordinal),
    "Pending module removal is visible in both the module summary and row UI.");
Check(applyReader.Contains("/data/adb/modules/", StringComparison.Ordinal) &&
      applyReader.Contains("/update", StringComparison.Ordinal) &&
      applyReader.Contains("TAO_APPLY_PENDING", StringComparison.Ordinal) &&
      applyReader.Contains("TAO_APPLY_CLEAR", StringComparison.Ordinal) &&
      moduleCountSummary.Contains("待重启生效", StringComparison.Ordinal) &&
      moduleXaml.Contains("{x:Bind ApplyStatusText, Mode=OneWay}", StringComparison.Ordinal),
    "KernelSU modules staged for install/update are labeled as pending reboot application.");
Check(moduleAction.Contains("ksud module action", StringComparison.Ordinal) &&
      moduleAction.Contains("RunToolStreaming", StringComparison.Ordinal) &&
      moduleAction.Contains("IsValidModuleId", StringComparison.Ordinal) &&
      moduleXaml.Contains("Click=\"OnModuleActionClick\"", StringComparison.Ordinal) &&
      moduleXaml.Contains("{x:Bind ActionVisibility, Mode=OneWay}", StringComparison.Ordinal),
    "Modules with action.sh expose a validated KernelSU action runner with streamed output.");
Console.WriteLine("PASS: UI lifecycle, PatchPage structure, pending reboot states, and module action button. No UI, ADB, or device processes started.");

string FindRepositoryRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "源码", "Pages", "LogcatPage.xaml.cs")))
        directory = directory.Parent;
    return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
}

ClassDeclarationSyntax LoadClass(string path, string name) => LoadClassPath(Path.Combine(root, "源码", path), name);

ClassDeclarationSyntax LoadClassPath(string path, string name)
{
    var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path);
    Check(!tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error), $"Valid C# syntax: {path}");
    return tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.Text == name);
}

MethodDeclarationSyntax Method(ClassDeclarationSyntax type, string name) =>
    type.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == name);

string ExtractMethods(ClassDeclarationSyntax type, params string[] names) =>
    string.Join(Environment.NewLine, names.Select(n => Method(type, n).ToFullString()));

void AssertEventWiring(ClassDeclarationSyntax type)
{
    var constructor = type.Members.OfType<ConstructorDeclarationSyntax>().Single();
    var hooks = constructor.DescendantNodes().OfType<AssignmentExpressionSyntax>().ToArray();
    Check(hooks.Any(a => a.Left.ToString() == "Loaded" && a.Right.ToString() == "OnLoaded"),
        $"{type.Identifier.Text} binds the named Loaded handler.");
    Check(hooks.Any(a => a.Left.ToString() == "Unloaded" && a.Right.ToString() == "OnUnloaded"),
        $"{type.Identifier.Text} binds the named Unloaded handler.");
}

void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static class HarnessText
{
    public const string Source = """
#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
namespace UiLifecycleChecks;

public sealed class RoutedEventArgs : EventArgs { }
public sealed class ScrollViewerViewChangedEventArgs : EventArgs { }
public sealed class TextState { public string Text = ""; }
public sealed class LogState { public void Log(string level, string message) { } }
public sealed class QueueState { public bool TryEnqueue(Action callback) { callback(); return true; } }
public sealed class WindowState { public object? Content; }
public static class App { public static WindowState? MainWindowInstance; }
public sealed class FrameworkElement
{
    public event Action<FrameworkElement, object>? ActualThemeChanged;
    public int Subscribers => ActualThemeChanged?.GetInvocationList().Length ?? 0;
    public void Raise() => ActualThemeChanged?.Invoke(this, EventArgs.Empty);
}
public sealed class ScrollViewer
{
    public event EventHandler<ScrollViewerViewChangedEventArgs>? ViewChanged;
    public int Subscribers => ViewChanged?.GetInvocationList().Length ?? 0;
    public void Raise() => ViewChanged?.Invoke(this, new());
}
public sealed class ThemeHarness
{
    private FrameworkElement? _themeRoot;
    private readonly QueueState _queue = new();
    public int ThemeUpdates;
    private void RefreshTheme() => ThemeUpdates++;
    private void RequestScrollToBottom() { }
    private void EnsureScroller() { }
    private void DetachScroller() { }
    public void Load() => OnLoaded(this, new());
    public void Unload() => OnUnloaded(this, new());
    /* THEME_METHODS */
}
public sealed class ScrollHarness
{
    private ScrollViewer? _previewScroll;
    private readonly object LogcatPreviewBox = new();
    public ScrollViewer? TemplateScroll;
    public int ScrollUpdates;
    private ScrollViewer? FindScrollViewer(object box) => TemplateScroll;
    private void OnPreviewScrollChanged(object? sender, ScrollViewerViewChangedEventArgs e) => ScrollUpdates++;
    public void Load() => OnLoaded(this, new());
    public void Unload() => OnUnloaded(this, new());
    /* SCROLL_METHODS */
}
public sealed class CaptureHarness
{
    public CancellationTokenSource? _logcatCts;
    public StreamWriter? _logcatWriter;
    public bool _logcatStarting;
    public bool _bugreportRunning;
    private readonly object _logcatLock = new();
    private readonly LogState Logs = new();
    public readonly TextState LogcatStatusText = new();
    public Func<CaptureHarness, Task<string?>> Next = _ => Task.FromResult<string?>(null);
    public bool Busy;
    public int Starts;
    public int Completions;
    private void SetCaptureUi(bool busy) => Busy = busy;
    private void CompleteLogcatCapture(string file) => Completions++;
    private Task<string?> StartLogcatCaptureAsync() { Starts++; return Next(this); }
    public Task StartAsync() => OnLogcatStart(this, new());
    /* CAPTURE_START */
}
public static class TestRunner
{
    public static async Task RunAsync()
    {
        var theme = new ThemeHarness();
        var firstRoot = new FrameworkElement();
        App.MainWindowInstance = new() { Content = firstRoot };
        theme.Load(); theme.Load();
        Check(firstRoot.Subscribers == 1, "Repeated loads must keep one theme subscription.");
        var before = theme.ThemeUpdates;
        firstRoot.Raise();
        Check(theme.ThemeUpdates == before + 1, "One theme event must produce one refresh.");
        theme.Unload();
        Check(firstRoot.Subscribers == 0, "Unload must detach the old theme root.");
        var secondRoot = new FrameworkElement();
        App.MainWindowInstance.Content = secondRoot;
        theme.Load();
        Check(firstRoot.Subscribers == 0 && secondRoot.Subscribers == 1, "Reload must track the new root.");
        theme.Unload();

        var firstScroll = new ScrollViewer();
        var scroll = new ScrollHarness() { TemplateScroll = firstScroll };
        scroll.Load(); scroll.Load(); firstScroll.Raise();
        Check(firstScroll.Subscribers == 1 && scroll.ScrollUpdates == 1, "Repeated cached-page loads must not duplicate scroll events.");
        scroll.Unload();
        Check(firstScroll.Subscribers == 0, "Unload must detach the cached page's scroll event.");
        var secondScroll = new ScrollViewer();
        scroll.TemplateScroll = secondScroll;
        scroll.Load();
        Check(firstScroll.Subscribers == 0 && secondScroll.Subscribers == 1, "Reload must bind the current control template.");
        scroll.Unload();

        foreach (var outcome in new[] { "missing-device", "missing-pid", "file-failure", "exception", "cancelled", "completed" })
        {
            var capture = new CaptureHarness();
            CancellationTokenSource? source = null;
            StreamWriter? writer = null;
            var path = Path.Combine(Path.GetTempPath(), "taocat-ui-lifecycle-" + Guid.NewGuid().ToString("N") + ".txt");
            capture.Next = async state =>
            {
                await Task.Yield();
                state.LogcatStatusText.Text = outcome;
                if (outcome == "missing-device") return null;
                state._logcatCts = source = new();
                state.Busy = true;
                if (outcome is "missing-pid" or "file-failure") return null;
                state._logcatWriter = writer = new(path);
                writer.WriteLine("buffered output");
                if (outcome == "exception") throw new IOException("synthetic startup failure");
                if (outcome == "cancelled") throw new OperationCanceledException();
                return path;
            };
            try
            {
                await capture.StartAsync();
                Check(!capture._logcatStarting && !capture.Busy, outcome + ": startup guard and UI must reset.");
                Check(capture._logcatCts is null && capture._logcatWriter is null, outcome + ": resources must be cleared.");
                Check(capture.Completions == (outcome == "completed" ? 1 : 0), outcome + ": preparation failures must not overwrite their status with completion.");
                if (outcome is "missing-device" or "missing-pid" or "file-failure")
                    Check(capture.LogcatStatusText.Text == outcome, outcome + ": preparation status must remain visible.");
                if (source is not null)
                {
                    try { _ = source.Token; throw new Exception(outcome + ": CTS was not disposed."); }
                    catch (ObjectDisposedException) { }
                }
                if (writer is not null)
                {
                    try { writer.WriteLine("should fail"); throw new Exception(outcome + ": writer was not disposed."); }
                    catch (ObjectDisposedException) { }
                    Check(File.ReadAllText(path).Contains("buffered output"), outcome + ": disposing must flush buffered output.");
                }
                capture.Next = _ => Task.FromResult<string?>(null);
                await capture.StartAsync();
                Check(capture.Starts == 2, outcome + ": a subsequent capture must be allowed.");
            }
            finally { File.Delete(path); }
        }

        var gate = new TaskCompletionSource<string?>();
        var guarded = new CaptureHarness { Next = _ => gate.Task };
        var active = guarded.StartAsync();
        await guarded.StartAsync();
        Check(guarded.Starts == 1, "A second click during startup must not start another capture.");
        gate.SetResult(null);
        await active;
        Check(!guarded._logcatStarting, "The guard must reset after the active startup completes.");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
""";
}
