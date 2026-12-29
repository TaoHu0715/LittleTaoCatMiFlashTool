using RomExtractor.Models;

namespace Microsoft.UI.Dispatching
{
    public sealed class DispatcherQueue
    {
        private readonly Queue<Action> _pending = new();
        public bool HasThreadAccess { get; set; } = true;
        public int PendingCount => _pending.Count;
        public bool TryEnqueue(Action callback)
        {
            _pending.Enqueue(callback);
            return true;
        }
        public void Drain()
        {
            var original = HasThreadAccess;
            HasThreadAccess = true;
            try
            {
                while (_pending.TryDequeue(out var action)) action();
            }
            finally { HasThreadAccess = original; }
        }
    }
}

namespace Microsoft.UI.Xaml.Media
{
    public sealed class Brush { }
}

namespace Microsoft.UI.Xaml
{
    public sealed class Application
    {
        public static Application Current { get; } = new();
        public Dictionary<string, object> Resources { get; } = new();
    }
}

namespace RomExtractor
{
    public static class MainWindow
    {
        public static FakeLog? GlobalLogs { get; } = new();
    }
    public sealed class FakeLog
    {
        public void Log(string level, string message) { }
    }
}

namespace RomExtractor.Services
{
    public static class TaoCatPaths
    {
        public static string Root { get; set; } = "";
        public static string DownloadRoot() => Root;
        public static string ManagedDownloadsDir() => Path.Combine(DownloadRoot(), "Downloads");
    }

    public static class DownloadManager
    {
        public static int Saves, Enqueued, Paused, Ended, Completed, Archived;
        public static void Reset() => Saves = Enqueued = Paused = Ended = Completed = Archived = 0;
        public static void SaveTasks() => Saves++;
        public static void Enqueue(DownloadTask task) => Enqueued++;
        public static void OnTaskPaused(DownloadTask task) => Paused++;
        public static void OnTaskEnded(DownloadTask task) => Ended++;
        public static void OnTaskCompleted(DownloadTask task)
        {
            Completed++;
            task.AddToHistoryAfterVerify();
        }
        public static void ArchiveCompleted(DownloadTask task) => Archived++;
    }
}

namespace RomExtractor.AbDownload.DownloadItem
{
    public enum DownloadStatus { Error, Added, Paused, Downloading, Completed }
    public abstract class DownloadJobStatus
    {
        public sealed class Finished : DownloadJobStatus { }
        public sealed class Canceled(Exception error) : DownloadJobStatus
        {
            public Exception Error { get; } = error;
        }
        public sealed class PreparingFile : DownloadJobStatus { }
        public sealed class Retrying : DownloadJobStatus { }
        public sealed class Resuming : DownloadJobStatus { }
        public sealed class Downloading : DownloadJobStatus { }
    }
}

namespace RomExtractor.AbDownload.DownloadItem.Http
{
    public sealed record DownloadProgress(int Percent, long DownloadedBytes, long TotalLength, double Speed, double EtaSec);
    public sealed class FakeDownloadItem
    {
        public int PreferredConnectionCount { get; set; }
        public DownloadStatus Status { get; set; } = DownloadStatus.Downloading;
        public int Id { get; set; } = 17;
        public long ContentLength { get; set; }
    }
    public sealed class FakePart
    {
        public long From { get; set; }
        public long? To { get; set; }
        public long Current { get; set; }
    }
    public sealed class HttpDownloadJob
    {
        public FakeDownloadItem DownloadItem { get; } = new();
        public bool IsDownloadActive { get; set; }
        public string? LastError { get; set; }
        public int PauseCalls { get; private set; }
        public long DownloadedSize { get; set; }
        public string? IncompleteFilePath { get; set; }
        public event Action<string>? FileNameDetected;
        public event Action<DownloadProgress>? Progress;
        public event Action<DownloadJobStatus>? StatusChanged;
        public void OnPreferredConnectionCountChanged() { }
        public void Pause() => PauseCalls++;
        public string? GetIncompleteFilePath() => IncompleteFilePath;
        public long GetDownloadedSize() => DownloadedSize;
        public List<FakePart> GetParts() => [];
        public void RaiseFileName(string name) => FileNameDetected?.Invoke(name);
        public void RaiseProgress(DownloadProgress progress) => Progress?.Invoke(progress);
        public void RaiseStatus(DownloadJobStatus status) => StatusChanged?.Invoke(status);
    }
}
