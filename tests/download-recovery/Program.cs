using System.Text.Json;
using RomExtractor.AbDownload.Destination;
using RomExtractor.Services;

var passed = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    passed++;
    Console.WriteLine("PASS " + description);
}

var root = Path.Combine(Path.GetTempPath(), "taocat-download-recovery-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var finalPath = Path.Combine(root, "firmware.tgz");
const string url = "https://example.invalid/firmware.tgz";
var completedAt = new DateTime(2026, 11, 20, 12, 34, 56, DateTimeKind.Local);
var record = new TaskRecord(url, root, 8, 42, 1024, 1024, "firmware.tgz");
var history = new DownloadHistoryRecord(url, "firmware.tgz", finalPath, 1024, completedAt, "abc123", true);

void CreateFile(string path, long length)
{
    using var file = File.Create(path);
    file.SetLength(length);
}

DownloadHistoryRecord? Find(TaskRecord saved, IEnumerable<DownloadHistoryRecord>? previous = null, string? path = null) =>
    DownloadTaskRecovery.FindCompletedRecord(saved, path ?? finalPath, previous ?? []);

try
{
    var legacyJson = JsonSerializer.Serialize(new
    {
        Url = url,
        OutDir = root,
        Workers = 8,
        Id = 42,
        ContentLength = 1024,
        Downloaded = 1024,
        FileName = "firmware.tgz"
    });
    var legacy = JsonSerializer.Deserialize<TaskRecord>(legacyJson)!;
    Check(!legacy.Completed && legacy.CompletedAt is null && legacy.Version == 0, "legacy task JSON defaults to an unconfirmed completion state");

    var marked = record with { Completed = true, CompletedAt = completedAt, Version = 1 };
    var roundTrip = JsonSerializer.Deserialize<TaskRecord>(JsonSerializer.Serialize(marked))!;
    Check(roundTrip.Completed && roundTrip.CompletedAt == completedAt && roundTrip.Version == 1, "the completed state, timestamp, and version survive JSON round-trip");
    var recovered = Find(roundTrip);
    Check(recovered is not null && recovered.Url == url && recovered.DestPath == finalPath,
        "a persisted completed task is archived even when its final file was deleted");
    Check(recovered!.FileSize == 1024 && recovered.CompletedAt == completedAt,
        "archiving a deleted completed file retains its size and completion time");
    var timestampOnly = record with { CompletedAt = completedAt, Version = 1 };
    recovered = Find(timestampOnly);
    Check(recovered is not null && recovered.CompletedAt == completedAt && recovered.FileSize == 1024,
        "a saved completion timestamp is authoritative even without the completed flag");

    Check(Find(legacy) is null, "a missing file with a 100 percent saved counter is not proof of completion");
    Check(Find(record with { Downloaded = 4096 }) is null, "an overflowing saved counter cannot prove completion");
    Check(Find(record with { ContentLength = -1, Downloaded = 1024 }) is null,
        "an unknown-length missing file is not inferred to be complete");

    recovered = Find(legacy, [history]);
    Check(recovered is not null, "legacy completed history prevents a deleted file from restoring as paused");
    Check(recovered == history, "legacy history migration retains its existing completion time and verification result");
    Check(Find(legacy, [history with { Url = "https://example.invalid/different.tgz" }]) is null,
        "a history entry for another URL does not complete this missing task");
    Check(Find(legacy, [history with { DestPath = Path.Combine(root, "elsewhere.tgz") }]) is null,
        "a history entry at another destination does not complete this missing task");
    var newActive = record with { Version = 1 };
    Check(Find(newActive, [history]) is null,
        "a new uncompleted task at an older completed destination is not swallowed by history");

    var partState = Path.Combine(root, ".abdm-part-42.json");
    File.WriteAllText(partState, "[{\"From\":0,\"To\":1023,\"Current\":256}]");
    Check(Find(legacy, [history]) is null, "current task checkpoint data takes precedence over an older completed history entry");
    CreateFile(finalPath, 1024);
    Check(Find(legacy) is null, "an exact-size final file with current checkpoint data stays resumable");
    Check(Find(marked) is not null, "an explicit persisted completion marker is authoritative despite stale checkpoint data");
    Check(Find(timestampOnly) is not null, "a saved completion timestamp is authoritative despite stale checkpoint data");
    File.Delete(partState);

    var partPath = IncompleteFileUtil.AddIncompleteIndicator(finalPath, record.Id);
    CreateFile(partPath, 1024);
    Check(Find(legacy) is null, "a preallocated full-size partial file is never treated as a finished download");
    Check(Find(legacy, [history]) is null, "a new partial download at a previously completed path stays in the active list");
    File.Delete(partPath);

    recovered = Find(legacy);
    Check(recovered is not null && recovered.FileSize == 1024,
        "a legacy exact-size final file with no resume data can migrate to history");
    Check(Find(record with { ContentLength = -1 }) is not null,
        "a legacy unknown-length final file with no resume data can migrate to history");
    Check(Find(newActive) is null,
        "a new uncompleted task is not completed by an existing exact-size destination file");
    Check(Find(newActive, [history]) is null,
        "an existing file and matching older history do not complete a new active task");
    CreateFile(finalPath, 512);
    Check(Find(legacy) is null, "a truncated final file is not archived as complete");
    CreateFile(finalPath, 2048);
    Check(Find(legacy) is null, "an oversized final file is not archived as complete");
    File.Delete(finalPath);

    CreateFile(Path.Combine(root, ".abdm-part-99.json"), 1);
    Check(Find(legacy, [history]) is not null, "another task's checkpoint does not block completed history migration");
    CreateFile(IncompleteFileUtil.AddIncompleteIndicator(finalPath, 99), 1024);
    Check(Find(legacy, [history]) is not null, "another task's partial file does not block completed history migration");

    var longNameLength = Math.Max(32, Math.Min(220, 247 - root.Length - 1));
    var longName = new string('a', longNameLength - 4) + ".tgz";
    var longFinal = Path.Combine(root, longName);
    var longRecord = record with { FileName = longName };
    var longPart = IncompleteFileUtil.AddIncompleteIndicator(longFinal, longRecord.Id);
    CreateFile(longFinal, 1024);
    CreateFile(longPart, 1024);
    Check(Find(longRecord, path: longFinal) is null,
        "the engine's exact partial filename blocks completion for long destination names");
    if (OperatingSystem.IsWindows())
        Check(longPart != longFinal + ".dl-42.abdm.part", "the long-path regression exercises a truncated partial filename");

    Console.WriteLine($"ALL {passed} CHECKS PASSED. Isolated temporary files only; no network or user downloads were accessed.");
}
finally
{
    var resolved = Path.GetFullPath(root);
    var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    if (!resolved.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
        || !Path.GetFileName(resolved).StartsWith("taocat-download-recovery-", StringComparison.Ordinal))
        throw new InvalidOperationException("Unexpected test cleanup path");
    Directory.Delete(resolved, recursive: true);
}
