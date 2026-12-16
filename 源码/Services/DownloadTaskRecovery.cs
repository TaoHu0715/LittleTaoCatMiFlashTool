using RomExtractor.AbDownload.Destination;

namespace RomExtractor.Services;

/// <summary>下载完成记录；成品文件删除后仍保留。</summary>
public sealed record DownloadHistoryRecord(
    string Url, string FileName, string DestPath, long FileSize, DateTime CompletedAt,
    string? Hash = null, bool? HashVerified = null)
{
    public string SizeText =>
        FileSize > 0 ? (FileSize >= 1_000_000_000
            ? $"{FileSize / 1_000_000_000.0:0.##} GB"
            : $"{FileSize / 1_000_000.0:0.##} MB") : "";

    public string CompletedText => CompletedAt.ToString("yyyy-MM-dd HH:mm");
}

// DTO 保持顶层 public，避免混淆修改构造器参数名后破坏 JSON 反序列化。
public sealed record TaskRecord(
    string Url, string OutDir, int Workers, long Id = 0, long ContentLength = -1,
    long Downloaded = 0, string FileName = "", bool Completed = false,
    DateTime? CompletedAt = null, int Version = 0);

public sealed record PartStateDto(long From, long? To, long Current);

/// <summary>恢复完成状态，不以进度计数代替引擎的完成结果。</summary>
public static class DownloadTaskRecovery
{
    public static DownloadHistoryRecord? FindCompletedRecord(
        TaskRecord record, string finalPath, IEnumerable<DownloadHistoryRecord> history)
    {
        var previous = history.FirstOrDefault(h =>
            string.Equals(h.Url, record.Url, StringComparison.Ordinal) &&
            string.Equals(h.DestPath, finalPath, StringComparison.OrdinalIgnoreCase) &&
            (!record.CompletedAt.HasValue || h.CompletedAt == record.CompletedAt.Value));

        if (record.Completed || record.CompletedAt.HasValue)
        {
            if (previous is not null) return previous;
            return new DownloadHistoryRecord(record.Url, Path.GetFileName(finalPath), finalPath,
                Math.Max(0, record.ContentLength >= 0 ? record.ContentLength : record.Downloaded),
                record.CompletedAt ?? DateTime.Now);
        }

        // 新版记录明确保存完成状态：同路径的旧历史不能吞掉后来创建、尚未开始的任务。
        if (record.Version > 0 || HasResumeData(record, finalPath)) return null;
        if (previous is not null) return previous;
        if (!File.Exists(finalPath)) return null;

        var file = new FileInfo(finalPath);
        if (record.ContentLength >= 0 ? file.Length != record.ContentLength : file.Length <= 0)
            return null;
        return new DownloadHistoryRecord(record.Url, Path.GetFileName(finalPath), finalPath,
            file.Length, file.LastWriteTime);
    }

    private static bool HasResumeData(TaskRecord record, string finalPath)
    {
        var folder = Path.GetDirectoryName(finalPath)!;
        if (record.Id > 0)
        {
            return File.Exists(Path.Combine(folder, $".abdm-part-{record.Id}.json"))
                || File.Exists(IncompleteFileUtil.AddIncompleteIndicator(finalPath, record.Id));
        }
        return Directory.Exists(folder) &&
            Directory.EnumerateFiles(folder, Path.GetFileName(finalPath) + ".dl-*.abdm.part").Any();
    }
}
