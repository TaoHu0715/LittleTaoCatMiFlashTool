using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using DownloadManagerCompletionTests;
using Microsoft.UI.Dispatching;
using RomExtractor.Models;
using RomExtractor.Services;

if (args.Length == 0)
{
    foreach (var scenario in new[]
    {
        "archive", "history-failure", "restore-deleted", "restore-failure",
        "late-hash", "legacy-history-corrupt", "legacy-default"
    })
    {
        var root = Path.Combine(Path.GetTempPath(), "taocat-manager-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var exitCode = await RunIsolatedProcess(scenario, root);
            if (exitCode != 0) return exitCode;
        }
        finally
        {
            // Configure validates ownership before any manager initialization or fixture cleanup.
            IsolatedEnvironment.Configure(root);
            Directory.Delete(root, recursive: true);
        }
    }
    Console.WriteLine("ALL MANAGER SCENARIOS PASSED. Only isolated temporary files; no real profile or network access.");
    return 0;
}

if (args.Length != 2) throw new ArgumentException("Expected scenario and owned temporary root.");
IsolatedEnvironment.Configure(args[1]);
var downloads = Path.Combine(args[1], "downloads");
Directory.CreateDirectory(downloads);
TaoCatPaths.Root = downloads;
var store = Path.Combine(args[1], "AppData", "RomExtractor");
var tasksPath = Path.Combine(store, "download_tasks.json");
var historyPath = Path.Combine(store, "download_history.json");
var queue = new DispatcherQueue();
var completedAt = new DateTime(2026, 11, 20, 12, 34, 56, DateTimeKind.Local);
var passed = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(args[0] + ": " + description);
    passed++;
    Console.WriteLine("PASS " + args[0] + ": " + description);
}
List<T> Read<T>(string path) => JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path))!;
DownloadTask CompletedTask()
{
    var task = new DownloadTask("https://example.invalid/firmware.tgz", downloads, queue, 8, "firmware.tgz")
    {
        Status = "已完成",
        CompletedAt = completedAt,
        FileHash = "abc123",
        HashStatus = "校验通过"
    };
    task.SetRestoredProgress(4, 4);
    return task;
}
void SeedCompletedRecord()
{
    Directory.CreateDirectory(store);
    var record = new TaskRecord("https://example.invalid/firmware.tgz", downloads, 8, 42, 4, 4,
        "firmware.tgz", Completed: true, CompletedAt: completedAt, Version: 1);
    File.WriteAllText(tasksPath, JsonSerializer.Serialize(new[] { record }));
}

switch (args[0])
{
    case "archive":
        {
            Check(DownloadManager.RestoreTasks(queue) == 0, "empty isolated store restores safely");
            var task = CompletedTask();
            var bytes = new byte[] { 1, 2, 3, 4 };
            File.WriteAllBytes(task.DestPath, bytes);
            var partial = task.DestPath + ".dl-42.abdm.part";
            var checkpoint = Path.Combine(downloads, ".abdm-part-42.json");
            File.WriteAllText(partial, "partial fixture");
            File.WriteAllText(checkpoint, "[]");
            DownloadManager.Tasks.Add(task);
            DownloadManager.SaveTasks();
            var saved = Read<TaskRecord>(tasksPath).Single();
            Check(saved.Completed && saved.CompletedAt == completedAt && saved.Version == 1, "completion evidence is persisted before archival");
            DownloadManager.ArchiveCompleted(task);
            Check(DownloadManager.Tasks.Count == 0 && Read<TaskRecord>(tasksPath).Count == 0, "archive removes the task from memory and persisted active tasks");
            Check(File.ReadAllBytes(task.DestPath).SequenceEqual(bytes), "archive preserves the completed file byte for byte");
            Check(File.Exists(partial) && File.Exists(checkpoint), "archive never invokes destructive incomplete-file cleanup");
            var history = Read<DownloadHistoryRecord>(historyPath).Single();
            Check(history.CompletedAt == completedAt && history.FileSize == 4 && history.Hash == "abc123" && history.HashVerified is true,
                "history persistence retains completion and verification metadata");
            DownloadManager.ArchiveCompleted(task);
            DownloadManager.ArchiveCompleted(task);
            DownloadManager.EnsureHistoryRecord(task);
            DownloadManager.EnsureHistoryRecord(task);
            Check(DownloadManager.History.Count == 1 && Read<DownloadHistoryRecord>(historyPath).Count == 1, "repeat archival/history callbacks do not duplicate records");
            Check(File.ReadAllBytes(task.DestPath).SequenceEqual(bytes), "repeated archival preserves the file");
            break;
        }
    case "history-failure":
        {
            DownloadManager.RestoreTasks(queue);
            DownloadManager.LoadHistory();
            Directory.CreateDirectory(historyPath);
            var task = CompletedTask();
            File.WriteAllText(task.DestPath, "data");
            DownloadManager.Tasks.Add(task);
            DownloadManager.ArchiveCompleted(task);
            Check(DownloadManager.Tasks.Contains(task) && task.State == TaskState.Finished, "history write failure retains the completed active task");
            var saved = Read<TaskRecord>(tasksPath).Single();
            Check(saved.Completed && saved.CompletedAt == completedAt, "history write failure persists completion instead of a paused task");
            Check(File.ReadAllText(task.DestPath) == "data", "history write failure preserves the completed file");
            Check(!File.Exists(historyPath) && Directory.GetFiles(store, "*.tmp").Length == 0, "failed atomic history move cleans only its temporary file");
            DownloadManager.ArchiveCompleted(task);
            Check(DownloadManager.Tasks.Count == 1 && DownloadManager.History.Count == 1, "repeat failures retain one task and one in-memory history record");
            Directory.Delete(historyPath);
            DownloadManager.ArchiveCompleted(task);
            Check(DownloadManager.Tasks.Count == 0 && Read<TaskRecord>(tasksPath).Count == 0, "successful retry finally removes the active task");
            Check(Read<DownloadHistoryRecord>(historyPath).Count == 1 && File.ReadAllText(task.DestPath) == "data", "successful retry writes one history record and preserves the file");
            break;
        }
    case "restore-deleted":
        {
            SeedCompletedRecord();
            var final = Path.Combine(downloads, "firmware.tgz");
            File.WriteAllText(final, "data");
            File.Delete(final);
            Check(DownloadManager.RestoreTasks(queue) == 1, "startup processes the saved completion after file deletion");
            Check(DownloadManager.Tasks.Count == 0 && !File.Exists(final), "deleted completed files never return as paused downloads");
            var history = Read<DownloadHistoryRecord>(historyPath).Single();
            Check(history.CompletedAt == completedAt && history.FileSize == 4, "startup migration persists completion time and size without the file");
            Check(Read<TaskRecord>(tasksPath).Count == 0, "startup removes archived completion from saved active tasks");
            Check(DownloadManager.RestoreTasks(queue) == 0 && DownloadManager.History.Count == 1, "repeated startup restoration is idempotent");
            break;
        }
    case "restore-failure":
        {
            SeedCompletedRecord();
            Directory.CreateDirectory(historyPath);
            Check(DownloadManager.RestoreTasks(queue) == 1, "startup retains saved completion when history cannot be written");
            var task = DownloadManager.Tasks.Single();
            Check(task.State == TaskState.Finished && task.CompletedAt == completedAt && task.Job is null, "failed startup archival creates a completed task without a resumable engine job");
            var saved = Read<TaskRecord>(tasksPath).Single();
            Check(saved.Completed && saved.CompletedAt == completedAt && saved.Downloaded == 4 && saved.ContentLength == 4, "failed startup archival preserves completion and progress in active storage");
            Check(!File.Exists(task.DestPath), "restoration never recreates a deleted completed file");
            Directory.Delete(historyPath);
            DownloadManager.ClearFinished();
            Check(DownloadManager.Tasks.Count == 0 && Read<DownloadHistoryRecord>(historyPath).Count == 1, "retry through clear-finished archives the retained task exactly once");
            DownloadManager.ClearFinished();
            Check(Read<TaskRecord>(tasksPath).Count == 0 && DownloadManager.History.Count == 1, "repeated clear-finished remains idempotent");
            break;
        }
    case "late-hash":
        {
            DownloadManager.RestoreTasks(queue);
            var task = CompletedTask();
            task.FileHash = task.HashStatus = "";
            task.IsVerifying = true;
            File.WriteAllText(task.DestPath, "data");
            DownloadManager.Tasks.Add(task);
            DownloadManager.ClearFinished();
            var initial = Read<DownloadHistoryRecord>(historyPath).Single();
            Check(DownloadManager.Tasks.Count == 0 && initial.Hash is null && initial.HashVerified is null,
                "clear-finished can archive while verification is still pending");
            task.FileHash = "after-verification";
            task.HashStatus = "校验通过";
            task.IsVerifying = false;
            task.AddToHistoryAfterVerify();
            var updated = Read<DownloadHistoryRecord>(historyPath).Single();
            Check(updated.Hash == "after-verification" && updated.HashVerified is true
                && updated.CompletedAt == completedAt && updated.FileSize == 4,
                "late verification callback enriches the matching archived history entry");
            task.AddToHistoryAfterVerify();
            Check(DownloadManager.Tasks.Count == 0 && DownloadManager.History.Count == 1
                && Read<DownloadHistoryRecord>(historyPath).Count == 1,
                "repeated late callbacks neither duplicate history nor recreate active tasks");
            DownloadManager.ClearHistory();
            task.AddToHistoryAfterVerify();
            Check(DownloadManager.History.Count == 0 && Read<DownloadHistoryRecord>(historyPath).Count == 0,
                "late verification never recreates history that the user cleared");
            var unrelated = new[]
            {
            initial with { Url = "https://example.invalid/other.tgz" },
            initial with { DestPath = Path.Combine(downloads, "other.tgz") },
            initial with { CompletedAt = completedAt.AddSeconds(-1) }
        };
            foreach (var entry in unrelated)
            {
                DownloadManager.ClearHistory();
                DownloadManager.History.Add(entry);
                Check(DownloadManager.SaveHistory(), "unrelated history fixture is persisted");
                task.AddToHistoryAfterVerify();
                Check(DownloadManager.History.Single() == entry && Read<DownloadHistoryRecord>(historyPath).Single() == entry,
                    "late callback requires the same URL, destination, and completion timestamp");
            }
            Check(File.ReadAllText(task.DestPath) == "data", "late verification and history clearing preserve the completed file");
            break;
        }
    case "legacy-default":
        {
            Directory.CreateDirectory(store);
            var legacy = new TaskRecord("https://example.invalid/firmware.tgz", "", 8, 42, 4096, 0, "firmware.tgz");
            File.WriteAllText(tasksPath, JsonSerializer.Serialize(new[] { legacy }));
            File.WriteAllText(Path.Combine(downloads, ".abdm-part-42.json"), "[{\"From\":0,\"To\":4095,\"Current\":128}]");
            Check(DownloadManager.RestoreTasks(queue) == 1, "legacy task restored");
            var old = DownloadManager.Tasks.Single();
            Check(old.DestPath == Path.Combine(downloads, legacy.FileName) && old.DownloadedBytes == 128 &&
                Read<TaskRecord>(tasksPath).Single().OutDir == downloads, "legacy default path and disk checkpoint survive migration");
            break;
        }
    case "legacy-history-corrupt":
        {
            Directory.CreateDirectory(store);
            var legacy = new TaskRecord("https://example.invalid/firmware.tgz", downloads, 8, 42, 4, 4, "firmware.tgz");
            File.WriteAllText(tasksPath, JsonSerializer.Serialize(new[] { legacy }));
            File.WriteAllText(historyPath, "invalid history JSON fixture");
            Check(DownloadManager.RestoreTasks(queue) == 1, "legacy task survives unreadable history");
            var task = DownloadManager.Tasks.Single();
            Check(task.PersistenceVersion == 0 && !task.CompletedAt.HasValue && !File.Exists(task.DestPath),
                "unconfirmed legacy completion keeps migration eligibility after its file was deleted");
            var saved = Read<TaskRecord>(tasksPath).Single();
            Check(saved.Version == 0 && !saved.Completed && saved.CompletedAt is null,
                "saving after history load failure does not upgrade the old task to version one");
            Check(File.ReadAllText(historyPath) == "invalid history JSON fixture",
                "unreadable history is not replaced by an empty history during task restoration");
            var repairedHistory = new DownloadHistoryRecord(legacy.Url, legacy.FileName, task.DestPath, 4, completedAt, "restored-hash", true);
            File.WriteAllText(historyPath, JsonSerializer.Serialize(new[] { repairedHistory }));
            Check(await RunIsolatedProcess("legacy-history-retry", args[1]) == 0,
                "a fresh process can migrate the saved legacy task after history becomes readable");
            break;
        }
    case "legacy-history-retry":
        {
            Check(Read<TaskRecord>(tasksPath).Single().Version == 0, "restart receives the preserved legacy record");
            Check(DownloadManager.RestoreTasks(queue) == 1, "readable matching history recovers legacy completion");
            Check(DownloadManager.Tasks.Count == 0 && Read<TaskRecord>(tasksPath).Count == 0,
                "recovered legacy completion is removed from active memory and storage");
            var history = Read<DownloadHistoryRecord>(historyPath).Single();
            Check(history.CompletedAt == completedAt && history.Hash == "restored-hash" && history.HashVerified is true,
                "legacy recovery preserves the existing completion and verification metadata");
            Check(!File.Exists(Path.Combine(downloads, "firmware.tgz")),
                "legacy recovery never recreates the deleted completed file");
            break;
        }
    default: throw new ArgumentException("Unknown scenario.");
}
Check(IsolatedEnvironment.FolderLookups > 0, "actual manager profile lookups all use the isolated alias");
Console.WriteLine($"{args[0]}: {passed} checks passed.");
return 0;

static async Task<int> RunIsolatedProcess(string scenario, string root)
{
    var start = new ProcessStartInfo(System.Environment.ProcessPath!)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true
    };
    if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    start.ArgumentList.Add(scenario);
    start.ArgumentList.Add(root);
    using var process = Process.Start(start)!;
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    Console.Write(await stdout);
    Console.Error.Write(await stderr);
    return process.ExitCode;
}
