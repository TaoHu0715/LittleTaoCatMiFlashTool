global using Environment = DownloadManagerCompletionTests.IsolatedEnvironment;

namespace DownloadManagerCompletionTests
{
    // All source-linked manager folder lookups bind here, never to the user's profile.
    public static class IsolatedEnvironment
    {
        public enum SpecialFolder { ApplicationData }
        private static string? _appData;
        public static int FolderLookups { get; private set; }
        public static void Configure(string root)
        {
            var full = Path.GetFullPath(root);
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(temp, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(full).StartsWith("taocat-manager-test-", StringComparison.Ordinal))
                throw new InvalidOperationException("The manager fixture must use an owned temporary directory.");
            _appData = Path.Combine(full, "AppData");
        }
        public static string GetFolderPath(SpecialFolder folder)
        {
            if (folder != SpecialFolder.ApplicationData || _appData is null)
                throw new InvalidOperationException("Unexpected or unconfigured profile folder lookup.");
            FolderLookups++;
            return _appData;
        }
    }
}

namespace Microsoft.UI.Dispatching
{
    public sealed class DispatcherQueue
    {
        private readonly Queue<Action> _pending = new();
        public bool HasThreadAccess { get; set; } = true;
        public bool TryEnqueue(Action callback) { _pending.Enqueue(callback); return true; }
        public void Drain() { while (_pending.TryDequeue(out var action)) action(); }
    }
}

namespace Microsoft.UI.Xaml.Media { public sealed class Brush { } }

namespace Microsoft.UI.Xaml
{
    public enum HorizontalAlignment { Left }
    public enum TextWrapping { Wrap }
    public enum TextTrimming { CharacterEllipsis }
    public readonly record struct Thickness(double Left, double Top, double Right, double Bottom);
    public sealed class XamlRoot { }
    public sealed class Application
    {
        public static Application Current { get; } = new();
        public Dictionary<string, object> Resources { get; } = new();
    }
}

namespace Microsoft.UI.Xaml.Controls
{
    using Microsoft.UI.Xaml;
    using Microsoft.UI.Xaml.Media;
    public enum NumberBoxSpinButtonPlacementMode { Inline }
    public enum ContentDialogButton { Primary }
    public enum ContentDialogResult { None, Primary }
    public sealed class NumberBox
    {
        public object? Header { get; set; }
        public double Minimum { get; set; }
        public double Maximum { get; set; }
        public double Value { get; set; }
        public double SmallChange { get; set; }
        public NumberBoxSpinButtonPlacementMode SpinButtonPlacementMode { get; set; }
        public double Width { get; set; }
        public HorizontalAlignment HorizontalAlignment { get; set; }
    }
    public sealed class TextBox
    {
        public object? Header { get; set; }
        public string PlaceholderText { get; set; } = "";
        public bool IsReadOnly { get; set; }
        public string Text { get; set; } = "";
    }
    public sealed class Button
    {
        public object? Content { get; set; }
        public HorizontalAlignment HorizontalAlignment { get; set; }
        public Thickness Margin { get; set; }
        public event EventHandler? Click;
    }
    public sealed class TextBlock
    {
        public string Text { get; set; } = "";
        public TextWrapping TextWrapping { get; set; }
        public double FontSize { get; set; }
        public Brush? Foreground { get; set; }
        public int MaxLines { get; set; }
        public TextTrimming TextTrimming { get; set; }
    }
    public sealed class StackPanel
    {
        public double Spacing { get; set; }
        public List<object> Children { get; } = [];
    }
    public sealed class ContentDialog
    {
        public object? Title { get; set; }
        public object? Content { get; set; }
        public string PrimaryButtonText { get; set; } = "";
        public string CloseButtonText { get; set; } = "";
        public ContentDialogButton DefaultButton { get; set; }
        public XamlRoot? XamlRoot { get; set; }
        public Task<ContentDialogResult> ShowAsync() => throw new InvalidOperationException("UI paths are outside this test.");
    }
}

namespace RomExtractor
{
    public static class App { public static object? MainWindowInstance => null; }
    public static class MainWindow { public static FakeLog? GlobalLogs { get; } = new(); }
    public sealed class FakeLog { public void Log(string level, string message) { } }
}

namespace RomExtractor.Services
{
    public static class TaoCatPaths
    {
        public static string Root { get; set; } = "";
        public static string DownloadRoot() => Root.Length > 0 ? Root : throw new InvalidOperationException("Missing fixture download root.");
        public static string ManagedDownloadsDir() => Path.Combine(DownloadRoot(), "Downloads");
    }
    public static class EncryptedLogger { public static void Log(string level, string source, string message) { } }
    public static class NotificationManager
    {
        public static void NotifyDownloadComplete(string name, string? detail = null) { }
        public static void NotifyHashVerificationFailed(string name) { }
    }
    public static class PickerHelper
    {
        public static FakeFolderPicker NewFolderPicker(object window, string title) => throw new InvalidOperationException("UI paths are outside this test.");
    }
    public sealed class FakeFolderPicker { public Task<FakeFolder?> PickSingleFolderAsync() => throw new InvalidOperationException(); }
    public sealed class FakeFolder { public string Path { get; set; } = ""; }
}

namespace RomExtractor.AbDownload.Utils
{
    public static class AbLog
    {
        public static void W(string source, string message) { }
        public static void I(string source, string message) { }
        public static void E(string source, string message) { }
    }
}

namespace RomExtractor.AbDownload
{
    using RomExtractor.AbDownload.DownloadItem.Http;
    public sealed class AbDownloadManager
    {
        public Func<string, string, long, string>? DedupName { get; set; }
        public FakeSpeedLimiter GlobalSpeedLimiter { get; } = new();
        public FakeSettings Settings { get; } = new();
        public HttpDownloadJob CreateJob(HttpDownloadItem item) => new(item);
    }
    public sealed class FakeSpeedLimiter { public void BytesPerSecond(long value) { } }
    public sealed class FakeSettings { public int DefaultThreadCount => 8; }
}

namespace RomExtractor.AbDownload.DownloadItem
{
    public enum DownloadStatus { Error, Added, Paused, Downloading, Completed }
    public abstract class DownloadJobStatus
    {
        public sealed class Finished : DownloadJobStatus { }
        public sealed class Canceled(Exception error) : DownloadJobStatus { public Exception Error { get; } = error; }
        public sealed class PreparingFile : DownloadJobStatus { }
        public sealed class Retrying : DownloadJobStatus { }
        public sealed class Resuming : DownloadJobStatus { }
        public sealed class Downloading : DownloadJobStatus { }
    }
}

namespace RomExtractor.AbDownload.DownloadItem.Http
{
    public sealed record DownloadProgress(int Percent, long DownloadedBytes, long TotalLength, double Speed, double EtaSec);
    public sealed class HttpDownloadItem(string url, long id, string folder, string fileName)
    {
        public string Url { get; } = url;
        public long Id { get; } = id;
        public string Folder { get; } = folder;
        public string FileName { get; } = fileName;
        public int PreferredConnectionCount { get; set; }
        public DownloadStatus Status { get; set; } = DownloadStatus.Paused;
        public long ContentLength { get; set; } = -1;
    }
    public sealed class FakePart
    {
        public long From { get; set; }
        public long? To { get; set; }
        public long Current { get; set; }
    }
    public sealed class HttpDownloadJob(HttpDownloadItem item)
    {
        public HttpDownloadItem DownloadItem { get; } = item;
        public bool IsDownloadActive { get; set; }
        public string? LastError { get; set; }
        public long DownloadedSize { get; set; }
        public event Action<string>? FileNameDetected;
        public event Action<DownloadProgress>? Progress;
        public event Action<DownloadJobStatus>? StatusChanged;
        public void OnPreferredConnectionCountChanged() { }
        public void Pause() { }
        public void Reset() => throw new InvalidOperationException("Archive must never use the destructive Remove path.");
        public Task ResumeAsync() => throw new InvalidOperationException("Network/download execution is outside this test.");
        public string? GetIncompleteFilePath() => null;
        public long GetDownloadedSize() => DownloadedSize;
        public List<FakePart> GetParts() => [];
    }
}
