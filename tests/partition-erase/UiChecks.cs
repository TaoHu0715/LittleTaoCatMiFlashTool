using System.Reflection;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RomExtractor.Services;

public static class UiChecks
{
    // Called by the dynamically compiled UI harness; uses the actual service validation.
    public static string[] ValidateTargets(string serial, IEnumerable<string> partitions) =>
        FastbootPartitionEraser.ValidateTargets(serial, partitions);

    public static async Task<int> RunAsync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "源码", "Pages", "FastbootReadPage.cs")))
            root = root.Parent;
        if (root is null) throw new DirectoryNotFoundException("Repository root was not found.");
        var pagePath = Path.Combine(root.FullName, "源码", "Pages", "FastbootReadPage.cs");
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(pagePath));
        var page = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(c => c.Identifier.Text == "FastbootReadPage");
        var names = new[] { "ErasePartitionsAsync", "IsEraseTargetCurrent", "UpdateEraseAvailability", "SetBusy", "OnReadDetect", "OnReadInfo" };
        var methods = names.Select(name =>
        {
            var method = page.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == name);
            if (name is "OnReadDetect" or "OnReadInfo") method = method.WithReturnType(SyntaxFactory.ParseTypeName("Task"));
            return method.NormalizeWhitespace().ToFullString();
        });
        var source = HarnessSource.Replace("/* ACTUAL_METHODS */", string.Join(Environment.NewLine, methods), StringComparison.Ordinal);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(UiChecks).Assembly.Location).Distinct().Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("PartitionEraseUiChecks", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        if (!emitted.Success) throw new InvalidOperationException(string.Join(Environment.NewLine,
            emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        var assembly = Assembly.Load(image.ToArray());
        var run = assembly.GetType("PartitionEraseUiChecks.TestRunner")!.GetMethod("RunAsync")!;
        var count = await (Task<int>)run.Invoke(null, null)!;

        var xaml = XDocument.Load(Path.ChangeExtension(pagePath, ".xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var button = xaml.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "ReadEraseBatchBtn");
        if ((string?)button.Attribute("IsEnabled") != "False" || (string?)button.Attribute("Content") != "擦除勾选分区")
            throw new InvalidOperationException("The batch erase button must start disabled with its explicit label.");
        Console.WriteLine("PASS: batch erase entry is present and disabled until a valid target is available");
        return count + 1;
    }

    private const string HarnessSource = """
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
namespace PartitionEraseUiChecks;

public enum Visibility { Visible, Collapsed }
public enum TextWrapping { Wrap }
public enum ScrollBarVisibility { Auto }
public enum ContentDialogButton { Primary, Close }
public enum ContentDialogResult { None, Primary }
public sealed class RoutedEventArgs : EventArgs { }
public sealed class ButtonState { public bool IsEnabled = true; }
public sealed class TextBlock { public string Text = ""; public TextWrapping TextWrapping; }
public sealed class ProgressRing { public Visibility Visibility; }
public sealed class ProgressState { public bool IsIndeterminate; public Visibility Visibility; }
public sealed class StackPanel { public int Spacing, MaxWidth; public List<object> Children = new(); }
public sealed class ScrollViewer { public int MaxHeight; public ScrollBarVisibility VerticalScrollBarVisibility; public object? Content; }
public sealed class ContentDialog
{
    public string Title = "", PrimaryButtonText = "", CloseButtonText = "";
    public object? Content, XamlRoot;
    public ContentDialogButton DefaultButton;
    public static int Shows;
    public static Func<ContentDialog, Task<ContentDialogResult>> Show = _ => Task.FromResult(ContentDialogResult.Primary);
    public Task<ContentDialogResult> ShowAsync() { Shows++; return Show(this); }
}
public sealed class QueueState { public bool TryEnqueue(Action action) { action(); return true; } }
public sealed class LogState { public List<(string Level, string Text)> Lines = new(); public void Log(string level, string text) => Lines.Add((level, text)); }
public static class EncryptedLogger { public static void Log(string level, string message, string detail) { } }
public static class ErrorText { public static string Describe(Exception error) => error.Message; }
public static class MainWindow { public static string? SelectedSerial; }
public static class DeviceMonitor
{
    public static List<(string Serial, string Mode)> Devices = new();
    public static bool IsFastbootMode(string mode) => mode is "fastboot" or "fastbootd";
}
public static class AndroidTools
{
    public static string? Path;
    public static string? ToolPath(string name) => Path;
}
public static class FastbootPartitionEraser
{
    public sealed record Result(bool Success, int ExitCode);
    public static List<(string Serial, string Partition)> Calls = new();
    public static Func<string, Task<Result>> Execute = _ => Task.FromResult(new Result(true, 0));
    public static string[] ValidateTargets(string serial, IEnumerable<string> parts) => global::UiChecks.ValidateTargets(serial, parts);
    public static Task<Result> EraseAsync(string executable, string serial, string partition, Action<string> log)
    {
        Calls.Add((serial, partition));
        log("offline managed stub");
        return Execute(partition);
    }
}
public sealed class FbPartVm { public string Name = "boot_a"; public bool IsSelected; }
public sealed class Harness
{
    public bool _busy, _adbMode;
    public string? _serial = "SERIAL", _autoLoadedSerial;
    public List<FbPartVm> _parts = new();
    private ProgressRing? _busyRing;
    private readonly QueueState _queue = new();
    private readonly object XamlRoot = new();
    public readonly LogState Logs = new();
    public readonly TextBlock ReadStatusText = new();
    public readonly ProgressState ReadFlashBar = new();
    public readonly ButtonState ReadDetectBtn = new(), ReadInfoBtn = new(), ReadSelectAllBtn = new(), ReadUnselectBtn = new(),
        ReadActionBtn = new(), ReadBackBatchBtn = new(), ReadEraseBatchBtn = new(), ReadRebootBtn = new(), ReadRebootBox = new();
    public int ReadCalls;
    private void EnsureBusyRing() => _busyRing ??= new();
    private Task LoadReadAsync() { ReadCalls++; return Task.CompletedTask; }
    public Task Run(params string[] targets) => ErasePartitionsAsync(targets);
    public Task RunList(IEnumerable<string> targets) => ErasePartitionsAsync(targets);
    public Task Detect() => OnReadDetect(this, new());
    public Task ReadInfo() => OnReadInfo(this, new());
    public void Availability() => UpdateEraseAvailability();
    /* ACTUAL_METHODS */
}
public static class TestRunner
{
    public static async Task<int> RunAsync()
    {
        var checks = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException("FAIL: " + label);
            checks++; Console.WriteLine("PASS: " + label);
        }
        Harness New(string mode = "fastboot")
        {
            MainWindow.SelectedSerial = "SERIAL";
            DeviceMonitor.Devices = new() { ("SERIAL", mode) };
            AndroidTools.Path = "offline-ui-placeholder";
            ContentDialog.Shows = 0;
            ContentDialog.Show = _ => Task.FromResult(ContentDialogResult.Primary);
            FastbootPartitionEraser.Calls.Clear();
            FastbootPartitionEraser.Execute = _ => Task.FromResult(new FastbootPartitionEraser.Result(true, 0));
            return new Harness();
        }

        var page = New();
        var cancelPage = page;
        ContentDialog.Show = dialog =>
        {
            Check(cancelPage._busy && !cancelPage.ReadDetectBtn.IsEnabled && !cancelPage.ReadInfoBtn.IsEnabled,
                "confirmation owns busy state and disables both read controls");
            Check(dialog.DefaultButton == ContentDialogButton.Close && dialog.PrimaryButtonText == "擦除",
                "confirmation defaults to cancel and explicitly labels erase");
            var content = (StackPanel)dialog.Content!;
            Check(((TextBlock)content.Children[0]).Text.Contains("SERIAL") &&
                ((TextBlock)((ScrollViewer)content.Children[1]).Content!).Text == "boot_a\nboot_b",
                "confirmation displays the exact device and complete partition list");
            return Task.FromResult(ContentDialogResult.None);
        };
        await page.Run("boot_a", "boot_b");
        Check(FastbootPartitionEraser.Calls.Count == 0 && !page._busy && page.ReadDetectBtn.IsEnabled &&
            page.ReadStatusText.Text == "已取消擦除", "cancel sends no command and restores page controls");

        page = New();
        var answer = new TaskCompletionSource<ContentDialogResult>();
        ContentDialog.Show = _ => answer.Task;
        var pending = page.Run("boot_a");
        await page.Run("boot_b");
        await page.Detect(); await page.ReadInfo();
        Check(ContentDialog.Shows == 1 && page.ReadCalls == 0 && FastbootPartitionEraser.Calls.Count == 0 && page._busy,
            "repeated erase and read clicks cannot enter a pending confirmation");
        answer.SetResult(ContentDialogResult.None);
        await pending;

        foreach (var change in new Action<Harness>[] {
            _ => MainWindow.SelectedSerial = "OTHER",
            p => p._serial = "OTHER",
            p => p._adbMode = true,
            _ => DeviceMonitor.Devices.Clear(),
            _ => DeviceMonitor.Devices = new() { ("SERIAL", "adb") }
        })
        {
            page = New();
            var changingPage = page;
            ContentDialog.Show = _ => { change(changingPage); return Task.FromResult(ContentDialogResult.Primary); };
            await page.Run("boot_a");
            Check(FastbootPartitionEraser.Calls.Count == 0 && !page._busy && page.ReadStatusText.Text.Contains("已停止"),
                "device selection/mode/disconnection during confirmation prevents erase");
        }

        page = New("fastbootd");
        await page.Run("system_b");
        Check(FastbootPartitionEraser.Calls.SequenceEqual(new[] { ("SERIAL", "system_b") }) &&
            page.ReadStatusText.Text.Contains("擦除完成：1/1"), "Fastbootd erases the single exact target without slot expansion");

        page = New();
        var selection = new List<string> { "boot_a", "boot_b" };
        ContentDialog.Show = _ => { selection.Clear(); selection.Add("userdata"); return Task.FromResult(ContentDialogResult.Primary); };
        await page.RunList(selection);
        Check(FastbootPartitionEraser.Calls.Select(c => c.Partition).SequenceEqual(new[] { "boot_a", "boot_b" }),
            "editing a selection after confirmation opens cannot change its captured targets");

        page = New();
        FastbootPartitionEraser.Execute = part => Task.FromResult(new FastbootPartitionEraser.Result(part != "boot_b", part == "boot_b" ? 9 : 0));
        await page.Run("boot_a", "boot_b", "userdata");
        Check(FastbootPartitionEraser.Calls.Select(c => c.Partition).SequenceEqual(new[] { "boot_a", "boot_b" }) &&
            page.ReadStatusText.Text.Contains("成功 1/3") && page.ReadStatusText.Text.Contains("后续 1 个未执行"),
            "first batch failure stops later partitions and reports confirmed success/skipped counts");
        Check(!page._busy && page.ReadFlashBar.Visibility == Visibility.Collapsed, "failure restores busy and progress state");

        page = New();
        FastbootPartitionEraser.Execute = _ =>
        {
            MainWindow.SelectedSerial = "OTHER";
            return Task.FromResult(new FastbootPartitionEraser.Result(true, 0));
        };
        await page.Run("boot_a", "boot_b");
        Check(FastbootPartitionEraser.Calls.Count == 1 && page.ReadStatusText.Text.Contains("已完成 1/2"),
            "device selection is checked again before every batch command");

        page = New();
        FastbootPartitionEraser.Execute = _ => throw new TimeoutException("offline timeout: state unconfirmed");
        await page.Run("boot_a", "boot_b");
        Check(!page._busy && page.ReadFlashBar.Visibility == Visibility.Collapsed && FastbootPartitionEraser.Calls.Count == 1 &&
            page.ReadStatusText.Text.Contains("已确认成功 0/2") && page.ReadStatusText.Text.Contains("state unconfirmed"),
            "timeout restores controls, stops the batch and preserves unconfirmed device status");

        foreach (var setup in new Action<Harness>[] {
            _ => AndroidTools.Path = null, p => p._adbMode = true, p => p._serial = null
        })
        {
            page = New(); setup(page); await page.Run("boot_a");
            Check(ContentDialog.Shows == 0 && FastbootPartitionEraser.Calls.Count == 0 && !page._busy,
                "missing tool, ADB mode or missing device cannot open an erase confirmation");
        }
        page = New();
        await page.Run(); await page.Run("boot_a", "--slot=all");
        Check(ContentDialog.Shows == 0 && FastbootPartitionEraser.Calls.Count == 0,
            "empty or partly invalid selections are rejected before any dialog or erase");

        page = New();
        ContentDialog.Show = _ => throw new InvalidOperationException("dialog unavailable");
        await page.Run("boot_a");
        Check(!page._busy && page.ReadDetectBtn.IsEnabled && FastbootPartitionEraser.Calls.Count == 0,
            "confirmation startup failure releases busy state without a command");

        page = New();
        page._parts.Add(new() { IsSelected = true }); page.Availability();
        Check(page.ReadEraseBatchBtn.IsEnabled, "erase is enabled for a selected partition on the current Fastboot device");
        foreach (var invalidate in new Action<Harness>[] {
            p => p._busy = true, p => p._adbMode = true, p => p._parts.Clear(),
            _ => MainWindow.SelectedSerial = "OTHER", _ => DeviceMonitor.Devices.Clear()
        })
        {
            page = New(); page._parts.Add(new() { IsSelected = true }); invalidate(page); page.Availability();
            Check(!page.ReadEraseBatchBtn.IsEnabled, "erase availability rejects busy/ADB/empty/stale/disconnected targets");
        }
        return checks;
    }
}
""";
}
