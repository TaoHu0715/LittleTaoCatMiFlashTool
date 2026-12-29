using Microsoft.UI.Dispatching;
using RomExtractor.AbDownload.DownloadItem;
using RomExtractor.AbDownload.DownloadItem.Http;
using RomExtractor.Models;
using RomExtractor.Services;

var sandbox = Path.Combine(Path.GetTempPath(), "taocat-download-completion-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(sandbox);
TaoCatPaths.Root = sandbox;
var tests = new (string Name, Action Run)[]
{
    ("Finished snapshots final bytes and archives once", FinishedArchivesOnce),
    ("Worker limits allow 512 concurrent connections", WorkerLimitAllows512),
    ("Progress and speed keep three decimal MB places", ProgressUsesThousandthMegabyte),
    ("Progress updates coalesce on the UI queue", ProgressCoalesces),
    ("Late events cannot regress completed state", LateEventsCannotRegress),
    ("Engine completion blocks pause and resume before UI finish", EngineCompletionBlocksControls),
    ("Paused 100 percent task can still resume", PausedFullProgressCanResume),
    ("Unknown and empty totals finish correctly", FinishedTotals),
    ("Default destination matches engine download root", DefaultDestination),
    ("Incomplete cleanup uses effective download directory", DefaultCleanup),
};

try
{
    foreach (var (name, run) in tests)
    {
        DownloadManager.Reset();
        run();
        Console.WriteLine("PASS " + name);
    }
    Console.WriteLine($"{tests.Length} offline download completion tests passed.");
}
finally
{
    Directory.Delete(sandbox, true);
}

static (DownloadTask Task, HttpDownloadJob Job) CreateTask(DispatcherQueue? queue = null)
{
    var task = new DownloadTask("https://example.invalid/rom.zip", "", queue ?? new(), fileName: "rom.zip");
    var job = new HttpDownloadJob { DownloadedSize = 1000 };
    job.DownloadItem.ContentLength = 1000;
    task.AttachJob(job);
    return (task, job);
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void AssertFinished(DownloadTask task)
{
    Assert(task.State == TaskState.Finished, "Task is no longer finished.");
    Assert(task.Progress == 100, "Finished progress must be 100.");
    Assert(task.DownloadedBytes == 1000 && task.TotalBytes == 1000, "Final byte counts regressed.");
    Assert(!task.IsRunning && !task.IsPausing && task.Speed == "", "Terminal flags were not cleared.");
}

static void FinishedArchivesOnce()
{
    var (task, job) = CreateTask();
    job.RaiseProgress(new(81, 810, 1000, 200, 1));
    task.IsRunning = true;
    var before = DateTime.Now;
    job.DownloadItem.Status = DownloadStatus.Completed;
    job.RaiseStatus(new DownloadJobStatus.Finished());
    var completedAt = task.CompletedAt;
    AssertFinished(task);
    Assert(completedAt >= before && completedAt <= DateTime.Now, "Completion time was not captured.");
    Assert(DownloadManager.Completed == 1 && DownloadManager.Archived == 1 && DownloadManager.Ended == 1,
        "Finished event did not invoke the completion pipeline exactly once.");
    job.RaiseStatus(new DownloadJobStatus.Finished());
    Assert(task.CompletedAt == completedAt, "Duplicate Finished changed completion time.");
    Assert(DownloadManager.Completed == 1 && DownloadManager.Archived == 1 && DownloadManager.Ended == 1,
        "Duplicate Finished repeated completion callbacks.");
}

static void WorkerLimitAllows512()
{
    var task = new DownloadTask("https://example.invalid/rom.zip", "", new(), fileName: "rom.zip");
    task.Workers = 512;
    Assert(task.Workers == 512, "A task could not be configured with 512 connections.");
    task.Workers = 513;
    Assert(task.Workers == 512, "Worker count exceeded the supported 512-connection cap.");
    task.Workers = 0;
    Assert(task.Workers == 1, "Worker count fell below the supported one-connection floor.");
}

static void ProgressUsesThousandthMegabyte()
{
    var (task, job) = CreateTask();
    job.RaiseProgress(new(12, 123456, 1_000_000, 12_345, 71));
    Assert(task.Progress == 12.3456, "Progress lost sub-percent precision.");
    Assert(task.StateText == "12.346%", "Progress badge is not displayed to three decimals.");
    Assert(task.Detail.StartsWith("123.456 KB / 1.000 MB", StringComparison.Ordinal),
        "Downloaded size is not displayed to 0.001 MB precision.");
    Assert(task.Speed == "▼ 0.012 MB/s", "Speed is not displayed to 0.001 MB/s precision.");
}

static void ProgressCoalesces()
{
    var queue = new DispatcherQueue { HasThreadAccess = false };
    var (task, job) = CreateTask(queue);
    job.RaiseProgress(new(10, 100, 1000, 100, 9));
    job.RaiseProgress(new(20, 200, 1000, 100, 8));
    job.RaiseProgress(new(30, 300, 1000, 100, 7));
    Assert(queue.PendingCount == 1, "Rapid engine ticks enqueued more than one UI callback.");
    queue.Drain();
    Assert(task.Progress == 30 && task.DownloadedBytes == 300,
        "The UI callback did not apply the newest coalesced progress snapshot.");
    Assert(queue.PendingCount == 0, "Draining progress left a stale callback queued.");
}

static void LateEventsCannotRegress()
{
    var (task, job) = CreateTask();
    job.DownloadItem.Status = DownloadStatus.Completed;
    job.RaiseStatus(new DownloadJobStatus.Finished());
    job.DownloadItem.Status = DownloadStatus.Paused;
    job.RaiseProgress(new(12, 120, 1000, 100, 8));
    job.RaiseStatus(new DownloadJobStatus.Canceled(new OperationCanceledException()));
    job.RaiseStatus(new DownloadJobStatus.Canceled(new IOException("late error")));
    job.RaiseStatus(new DownloadJobStatus.Downloading());
    task.MarkFailed("late failure");
    task.Pause();
    task.Resume();
    AssertFinished(task);
    Assert(job.PauseCalls == 0 && DownloadManager.Paused == 0 && DownloadManager.Enqueued == 0,
        "Completed task still accepted pause or resume.");
    Assert(DownloadManager.Ended == 1 && DownloadManager.Archived == 1, "Late events repeated terminal callbacks.");
}

static void EngineCompletionBlocksControls()
{
    var queue = new DispatcherQueue { HasThreadAccess = false };
    var (task, job) = CreateTask(queue);
    task.Status = "下载中";
    task.IsRunning = true;
    job.IsDownloadActive = true;
    job.RaiseProgress(new(99, 990, 1000, 100, 1));
    job.DownloadItem.Status = DownloadStatus.Completed;
    job.RaiseStatus(new DownloadJobStatus.Canceled(new OperationCanceledException()));
    task.MarkFailed("queued failure");
    task.Pause();
    task.Resume();
    Assert(job.PauseCalls == 0 && DownloadManager.Paused == 0 && DownloadManager.Enqueued == 0,
        "Controls did not respect engine completion while UI callbacks were pending.");
    queue.Drain();
    Assert(task.DownloadedBytes == 0 && task.Status == "下载中", "Queued events changed completed engine state.");
    job.RaiseStatus(new DownloadJobStatus.Finished());
    queue.Drain();
    AssertFinished(task);
    Assert(DownloadManager.Completed == 1 && DownloadManager.Archived == 1 && DownloadManager.Ended == 1,
        "Queued Finished did not complete exactly once.");
}

static void PausedFullProgressCanResume()
{
    var (task, job) = CreateTask();
    task.Status = "已暂停";
    task.SetRestoredProgress(1000, 1000);
    job.DownloadItem.Status = DownloadStatus.Paused;
    task.Resume();
    Assert(task.CompletedAt is null && DownloadManager.Enqueued == 1,
        "100 percent progress alone was mistaken for completed download.");
}

static void FinishedTotals()
{
    var (unknown, unknownJob) = CreateTask();
    unknownJob.DownloadItem.ContentLength = -1;
    unknownJob.DownloadedSize = 123;
    unknownJob.DownloadItem.Status = DownloadStatus.Completed;
    unknownJob.RaiseStatus(new DownloadJobStatus.Finished());
    Assert(unknown.DownloadedBytes == 123 && unknown.TotalBytes == 123, "Unknown total did not use final byte size.");
    var (empty, emptyJob) = CreateTask();
    emptyJob.DownloadItem.ContentLength = 0;
    emptyJob.DownloadedSize = 0;
    emptyJob.DownloadItem.Status = DownloadStatus.Completed;
    emptyJob.RaiseStatus(new DownloadJobStatus.Finished());
    Assert(empty.State == TaskState.Finished && empty.DownloadedBytes == 0 && empty.TotalBytes == 0,
        "Valid empty download could not finish.");
}

static void DefaultDestination()
{
    var (task, _) = CreateTask();
    Assert(task.DestPath == Path.Combine(TaoCatPaths.ManagedDownloadsDir(), "rom.zip"), "New task missed the dedicated default directory.");
    var explicitDir = Path.Combine(TaoCatPaths.DownloadRoot(), "explicit");
    var explicitTask = new DownloadTask("https://example.invalid/x", explicitDir, new(), fileName: "x.bin");
    Assert(explicitTask.DestPath == Path.Combine(explicitDir, "x.bin"), "Explicit output directory changed.");
}

static void DefaultCleanup()
{
    var root = Directory.CreateDirectory(TaoCatPaths.ManagedDownloadsDir()).FullName;
    var task = new DownloadTask("https://example.invalid/cleanup.bin", "", new(), fileName: "cleanup.bin");
    var partial = Path.Combine(root, "cleanup.bin.dl-17.abdm.part");
    File.WriteAllText(partial, "test data");
    task.DeleteParts();
    Assert(!File.Exists(partial), "Fallback partial cleanup ignored default directory.");
    var job = new HttpDownloadJob { IncompleteFilePath = partial };
    task.AttachJob(job);
    var state = Path.Combine(root, $".abdm-part-{job.DownloadItem.Id}.json");
    File.WriteAllText(partial, "test data");
    File.WriteAllText(state, "{}");
    task.DeleteIncomplete();
    Assert(!File.Exists(partial) && !File.Exists(state), "Default directory incomplete state was retained.");
}
