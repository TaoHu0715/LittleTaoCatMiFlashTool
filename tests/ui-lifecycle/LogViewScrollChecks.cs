using System.Reflection;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static class LogViewScrollChecks
{
    public static void Run(string root)
    {
        AssertLogTemplateWrapsLongLines(root);
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "源码/Controls/LogView.xaml.cs")));
        var control = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.Text == "LogView");
        var ignoredFields = new[] { "_themeRoot", "_lightBrushes", "_darkBrushes" };
        var fields = control.Members.OfType<FieldDeclarationSyntax>().Where(f => !f.Declaration.Variables.Any(v => ignoredFields.Contains(v.Identifier.Text)));
        var methodNames = new[] { "Flush", "EnsureScroller", "DetachScroller", "FindScroller", "RequestScrollToBottom", "Log", "Clear", "UpdateCount", "IsAtBottom" };
        var methods = control.Members.OfType<MethodDeclarationSyntax>().Where(m => methodNames.Contains(m.Identifier.Text) || m.Identifier.Text.StartsWith("OnLog", StringComparison.Ordinal));
        var properties = control.Members.OfType<PropertyDeclarationSyntax>();
        var constructor = control.Members.OfType<ConstructorDeclarationSyntax>().Single();
        var hooks = constructor.Body!.Statements.Where(s => s.ToString().StartsWith("LogList.AddHandler(", StringComparison.Ordinal) || s.ToString().StartsWith("LogList.LayoutUpdated +=", StringComparison.Ordinal));
        var source = Harness.Replace("/* FIELDS */", string.Join(Environment.NewLine, fields), StringComparison.Ordinal)
            .Replace("/* METHODS */", string.Join(Environment.NewLine, methods.Cast<SyntaxNode>().Concat(properties)), StringComparison.Ordinal)
            .Replace("/* HOOKS */", string.Join(Environment.NewLine, hooks), StringComparison.Ordinal);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("LogViewScrollChecks", [CSharpSyntaxTree.ParseText(source)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        if (!result.Success) throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        var assembly = Assembly.Load(image.ToArray());
        try { assembly.GetType("ScrollChecks.Runner")!.GetMethod("Run")!.Invoke(null, null); }
        catch (TargetInvocationException e) when (e.InnerException is not null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); }
    }

    private static void AssertLogTemplateWrapsLongLines(string root)
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var xaml = XDocument.Load(Path.Combine(root, "源码/Controls/LogView.xaml"));
        var list = xaml.Descendants(presentation + "ListView").Single();
        if ((string?)list.Attribute("ScrollViewer.HorizontalScrollBarVisibility") != "Disabled")
            throw new InvalidOperationException("The global log list must constrain its content width.");
        var template = list.Descendants(presentation + "DataTemplate").Single();
        var grid = template.Elements().Single();
        if (grid.Name != presentation + "Grid")
            throw new InvalidOperationException("The log row must use a constrained Grid layout.");
        var columns = grid.Element(presentation + "Grid.ColumnDefinitions")?
            .Elements(presentation + "ColumnDefinition").ToArray();
        var text = grid.Elements(presentation + "TextBlock")
            .Single(e => (string?)e.Attribute("Text") == "{Binding Text}");
        if (columns is not { Length: 2 } || (string?)columns[1].Attribute("Width") != "*"
            || (string?)text.Attribute("Grid.Column") != "1"
            || (string?)text.Attribute("TextWrapping") != "Wrap")
            throw new InvalidOperationException("Long log text must wrap in the constrained content column.");
    }

    private const string Harness = """
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
namespace ScrollChecks;
public enum DispatcherQueuePriority { Low }
public sealed class DispatcherQueue
{
    readonly Queue<Action> normal = new(), low = new();
    public bool HasThreadAccess { get; set; } = true;
    public bool TryEnqueue(Action callback) { normal.Enqueue(callback); return true; }
    public bool TryEnqueue(DispatcherQueuePriority priority, Action callback) { low.Enqueue(callback); return true; }
    public void Drain()
    {
        var count = 0;
        while (normal.Count + low.Count > 0)
        {
            if (++count > 50) throw new InvalidOperationException("Auto-scroll repeatedly queued without settling.");
            (normal.Count > 0 ? normal : low).Dequeue()();
        }
    }
}
public sealed class DispatcherQueueTimer { public void Start() { } public void Stop() { } }
public class DependencyObject { public List<DependencyObject> Children = new(); public DependencyObject? Parent; }
public class UIElement : DependencyObject
{
    public static readonly object PointerWheelChangedEvent = new(), PointerPressedEvent = new(), PointerReleasedEvent = new(), PointerCaptureLostEvent = new(), KeyDownEvent = new();
}
public static class VisualTreeHelper
{
    public static int GetChildrenCount(DependencyObject parent) => parent.Children.Count;
    public static DependencyObject GetChild(DependencyObject parent, int index) => parent.Children[index];
    public static DependencyObject? GetParent(DependencyObject child) => child.Parent;
}
public enum Orientation { Horizontal, Vertical }
public enum VirtualKey { Up, Down, PageUp, PageDown, Home, End, A }
public sealed class ScrollBar : DependencyObject { public Orientation Orientation = Orientation.Vertical; }
public sealed class PointerProperties { public int MouseWheelDelta; public bool IsHorizontalMouseWheel; }
public sealed class PointerPoint { public PointerProperties Properties = new(); }
public sealed class PointerRoutedEventArgs : EventArgs
{
    public object? OriginalSource; public PointerPoint Point = new();
    public PointerPoint GetCurrentPoint(object? relativeTo) => Point;
}
public sealed class KeyRoutedEventArgs : EventArgs { public VirtualKey Key; }
public delegate void PointerEventHandler(object sender, PointerRoutedEventArgs e);
public delegate void KeyEventHandler(object sender, KeyRoutedEventArgs e);
public sealed class ScrollViewerViewChangedEventArgs : EventArgs { public bool IsIntermediate; }
public sealed class ScrollViewer : DependencyObject
{
    public double ScrollableHeight { get; private set; } = 1000;
    public double VerticalOffset { get; private set; } = 1000;
    public event EventHandler<ScrollViewerViewChangedEventArgs>? ViewChanged;
    public event EventHandler<object>? DirectManipulationStarted, DirectManipulationCompleted;
    public int Subscribers => ViewChanged?.GetInvocationList().Length ?? 0;
    public void SetView(double height, double offset, bool notify = true) { ScrollableHeight = height; VerticalOffset = offset; if (notify) ViewChanged?.Invoke(this, new()); }
    public bool ChangeView(double? horizontal, double? vertical, float? zoom, bool disableAnimation)
    {
        if (vertical is not null && Math.Abs(VerticalOffset - vertical.Value) > .01) SetView(ScrollableHeight, vertical.Value);
        return true;
    }
    public void BeginTouch() => DirectManipulationStarted?.Invoke(this, EventArgs.Empty);
    public void EndTouch() => DirectManipulationCompleted?.Invoke(this, EventArgs.Empty);
}
public sealed class ListView : UIElement
{
    readonly Dictionary<object, Delegate> handlers = new();
    public ListView() { Children.Add(Scroll); Scroll.Parent = this; }
    public ScrollViewer Scroll = new();
    public bool IsLoaded = true; public double ActualHeight = 168;
    public event EventHandler<object>? LayoutUpdated;
    public void AddHandler(object routedEvent, object handler, bool handledEventsToo) => handlers.Add(routedEvent, (Delegate)handler);
    public void UpdateLayout() => LayoutUpdated?.Invoke(this, EventArgs.Empty);
    public void ScrollIntoView(object item) { }
    public void Wheel(int delta, bool horizontal = false) => Raise(PointerWheelChangedEvent, new PointerRoutedEventArgs { Point = new() { Properties = new() { MouseWheelDelta = delta, IsHorizontalMouseWheel = horizontal } } });
    public void PressBar() => Raise(PointerPressedEvent, new PointerRoutedEventArgs { OriginalSource = new ScrollBar { Parent = this } });
    public void ReleaseBar() => Raise(PointerReleasedEvent, new PointerRoutedEventArgs());
    public void Key(VirtualKey key) { if (handlers.TryGetValue(KeyDownEvent, out var h)) h.DynamicInvoke(this, new KeyRoutedEventArgs { Key = key }); }
    void Raise(object routedEvent, PointerRoutedEventArgs args) { if (handlers.TryGetValue(routedEvent, out var h)) h.DynamicInvoke(this, args); }
}
public sealed class LogEntry(string text, object brush, string level) { }
public sealed class TextState { public string Text = ""; }
public sealed class LogHarness
{
    /* FIELDS */
    public readonly ListView LogList = new();
    public readonly TextState LogCount = new();
    public bool IsLoaded = true;
    public LogHarness()
    {
        _queue = new(); _flush = new();
        /* HOOKS */
        _items.Add(new("existing", new(), "info"));
        EnsureScroller();
    }
    static object BrushOf(string level) => new();
    public void Pump() => _queue.Drain();
    public bool Follows => _stickBottom;
    public int Count => _items.Count;
    public void AddBatch(int count = 1) { for (var i = 0; i < count; i++) Log("info", "synthetic flashing output " + i); _queue.Drain(); Flush(); _queue.Drain(); }
    public void ClearAndLogFromWorker() { _queue.HasThreadAccess = false; Clear(); Log("info", "first line of a new operation"); _queue.HasThreadAccess = true; Pump(); Flush(); Pump(); }
    public void Unload() { IsLoaded = false; DetachScroller(); }
    public void Reload() { IsLoaded = true; EnsureScroller(); RequestScrollToBottom(); }
    /* METHODS */
}
public static class Runner
{
    static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }
    public static void Run()
    {
        var log = new LogHarness();
        log.LogList.Scroll.SetView(1000, 800); log.Pump();
        Check(log.Follows && log.LogList.Scroll.VerticalOffset == 1000, "A delayed layout offset correction does not stop automatic log following.");
        log.LogList.Wheel(120); log.LogList.Scroll.SetView(1000, 600); log.Pump();
        log.AddBatch(15); log.LogList.Scroll.SetView(1300, 600); log.Pump();
        Check(!log.Follows && log.LogList.Scroll.VerticalOffset == 600, "Scrolling up pauses following while later flash output arrives.");
        log.LogList.Scroll.SetView(1300, 1300); log.Pump();
        Check(log.Follows, "Manually returning to the bottom resumes log following.");
        log.LogList.Wheel(120, horizontal: true); log.LogList.Scroll.SetView(1450, 1300); log.Pump();
        Check(log.Follows && log.LogList.Scroll.VerticalOffset == 1450, "Horizontal scrolling does not disable vertical following.");
        log.LogList.Key(VirtualKey.Home); log.LogList.Scroll.SetView(1450, 0); log.Pump();
        Check(!log.Follows && log.LogList.Scroll.VerticalOffset == 0, "Keyboard history navigation is not pulled back to the last line.");
        log.LogList.Key(VirtualKey.End); log.Pump();
        Check(log.Follows && log.LogList.Scroll.VerticalOffset == 1450, "End restores following and scrolls to the actual bottom.");
        log.LogList.PressBar(); log.LogList.Scroll.SetView(1450, 1000); log.Pump(); log.LogList.ReleaseBar(); log.Pump();
        Check(!log.Follows && log.LogList.Scroll.VerticalOffset == 1000, "Dragging the scrollbar up pauses following.");
        log.Clear(); log.Pump(); log.LogList.Scroll.SetView(0, 0); log.AddBatch();
        log.LogList.Scroll.SetView(700, 0); log.Pump(); log.LogList.Scroll.SetView(700, 500); log.Pump();
        Check(log.Follows && log.Count == 1 && log.LogList.Scroll.VerticalOffset == 700, "Starting a fresh flash log restores following despite stale post-clear viewport events.");
        log.LogList.Scroll.BeginTouch(); log.LogList.Scroll.SetView(700, 350); log.Pump(); log.LogList.Scroll.EndTouch(); log.Pump();
        Check(!log.Follows && log.LogList.Scroll.VerticalOffset == 350, "Touch scrolling can pause the live log.");
        log.Clear(); log.Pump(); log.AddBatch(2100); log.LogList.Scroll.SetView(20000, 18000); log.Pump();
        Check(log.Follows && log.Count == 1100 && log.LogList.Scroll.VerticalOffset == 20000, "Trimming a high-volume flash log does not mistakenly disable following.");
        log.LogList.Scroll.SetView(20500, 20000, notify: false); log.LogList.UpdateLayout(); log.Pump();
        Check(log.LogList.Scroll.VerticalOffset == 20500, "A later layout pass follows the final extent even without another ViewChanged event.");
        log.LogList.PressBar(); log.LogList.ReleaseBar(); log.LogList.Scroll.SetView(20500, 18000); log.Pump();
        Check(!log.Follows && log.LogList.Scroll.VerticalOffset == 18000, "A deferred scrollbar release commits before follow mode is evaluated.");
        log.ClearAndLogFromWorker();
        Check(log.Follows && log.Count == 1, "A background clear keeps the first log line queued after the clear request.");
        log.LogList.Scroll.SetView(21000, 20500); log.Unload(); log.Pump();
        Check(log.LogList.Scroll.Subscribers == 0 && log.LogList.Scroll.VerticalOffset == 20500, "Unload detaches the scroller and cancels an already queued scroll attempt.");
        log.Reload(); log.Reload(); log.Pump();
        Check(log.LogList.Scroll.Subscribers == 1 && log.LogList.Scroll.VerticalOffset == 21000, "Reload attaches once and restores following on the current viewport.");
    }
}
""";
}
