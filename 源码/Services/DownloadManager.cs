using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using RomExtractor.AbDownload;
using RomExtractor.AbDownload.DownloadItem;
using RomExtractor.AbDownload.DownloadItem.Http;
using RomExtractor.AbDownload.Utils;
using RomExtractor.Models;

namespace RomExtractor.Services;

/// <summary>下载历史记录（已下载完成的任务）。</summary>
public sealed record DownloadHistoryRecord(
    string Url,
    string FileName,
    string DestPath,
    long FileSize,
    DateTime CompletedAt,
    string? Hash = null,
    bool? HashVerified = null)
{
    /// <summary>人类可读的大小。</summary>
    public string SizeText =>
        FileSize > 0 ? (FileSize >= 1_000_000_000
            ? $"{FileSize / 1_000_000_000.0:0.##} GB"
            : $"{FileSize / 1_000_000.0:0.##} MB") : "";

    /// <summary>完成时间。</summary>
    public string CompletedText => CompletedAt.ToString("yyyy-MM-dd HH:mm");
}

public static class DownloadManager
{
    public static ObservableCollection<DownloadTask> Tasks { get; } = new();

    /// <summary>内嵌的 AB Download 核心引擎（完全移植版）。</summary>
    public static AbDownloadManager Engine { get; } = new();

    /// <summary>用户自定义下载目录（null/空 = 默认 下载文件夹\TaoCat\）。</summary>
    public static string? CustomOutDir { get; set; }

    private static long _globalSpeedLimit;

    /// <summary>全局下载速度限制（字节/秒，0 = 不限速），对所有任务生效。</summary>
    public static long GlobalSpeedLimit
    {
        get => _globalSpeedLimit;
        set
        {
            _globalSpeedLimit = Math.Max(0, value);
            Engine.GlobalSpeedLimiter.BytesPerSecond(_globalSpeedLimit);
        }
    }

    /// <summary>同时下载任务数。</summary>
    public static int MaxConcurrent
    {
        get => _maxConcurrent;
        set
        {
            lock (_queueLock) _maxConcurrent = Math.Max(1, value);
            Shake();
        }
    }

    private static string StorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RomExtractor", "download_dir.txt");

    private static string TasksPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RomExtractor", "download_tasks.json");

    private sealed record TaskRecord(string Url, string OutDir, int Workers, long Id = 0, long ContentLength = -1, long Downloaded = 0, string FileName = "");

    public static string? LoadOutDir()
    {
        try
        {
            if (!File.Exists(StorePath)) return null;
            var dir = File.ReadAllText(StorePath).Trim();
            if (dir.Length == 0) return null;
            CustomOutDir = dir;
            return dir;
        }
        catch { return null; }
    }

    public static void SaveOutDir(string? dir)
    {
        try
        {
            var path = StorePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, dir ?? "");
        }
        catch { }
    }

    /// <summary>保存任务列表（URL/目录/线程数），重启后用于恢复未完成任务。</summary>
    public static void SaveTasks()
    {
        try
        {
            var records = Tasks.Select(t => new TaskRecord(
                t.Url, t.OutDir, t.Workers,
                t.Job?.DownloadItem.Id ?? 0,
                t.Job?.DownloadItem.ContentLength ?? -1,
                t.Job?.GetDownloadedSize() ?? 0,
                t.FileName)).ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(TasksPath)!);
            File.WriteAllText(TasksPath, JsonSerializer.Serialize(records));
        }
        catch { }
    }

    /// <summary>从保存的列表恢复未完成任务（已完成/无断点的跳过），返回恢复数量。</summary>
    public static int RestoreTasks(DispatcherQueue queue)
    {
        try
        {
            if (!File.Exists(TasksPath)) return 0;
            var records = JsonSerializer.Deserialize<List<TaskRecord>>(File.ReadAllText(TasksPath)) ?? new();
            var restored = 0;
            foreach (var r in records)
            {
                if (string.IsNullOrWhiteSpace(r.Url)) continue;
                var effectiveDir = (r.OutDir ?? "").Trim();
                // 优先用持久化的真实文件名；旧记录没有则从 URL 推断
                var fileName = !string.IsNullOrWhiteSpace(r.FileName) ? r.FileName : SafeFileName(r.Url);
                var folder = effectiveDir.Length > 0 ? effectiveDir : TaoCatPaths.DownloadRoot();

                var finalPath = Path.Combine(folder, fileName);
                var hasParts = Directory.Exists(folder)
                              && Directory.GetFiles(folder, fileName + ".dl-*").Length > 0;
                var finalFile = File.Exists(finalPath) ? new FileInfo(finalPath) : null;
                var finalExists = finalFile is { Length: > 0 };
                if (finalExists && !hasParts) continue;
                // 已存在且大小达到预期 → 文件已完整，跳过，避免重复下载（遗留 .dl 视为垃圾）
                if (finalExists && r.ContentLength > 0 && finalFile!.Length >= r.ContentLength)
                    continue;

                var task = new DownloadTask(r.Url, effectiveDir, queue, Math.Clamp(r.Workers, 1, 128), fileName);
                Tasks.Add(task);

                // 用持久化的 id，保证 .dl 断点文件名跨重启不变
                var id = r.Id > 0 ? r.Id : Interlocked.Increment(ref _seqNextId);
                // 同步自增计数，避免之后新增任务的 id 与已恢复任务冲突（断点文件互相覆盖）
                if (id > _seqNextId) _seqNextId = id;

                // 记录里的进度可能过期（下载中直接关闭未保存），以磁盘断点状态为准
                var downloaded = r.Downloaded;
                var total = r.ContentLength;
                var (diskDone, diskTotal) = ReadPartsProgress(folder, id);
                if (diskDone > 0) downloaded = diskDone;
                if (diskTotal > 0) total = diskTotal;

                var item = new HttpDownloadItem(r.Url, id, folder, task.FileName)
                {
                    PreferredConnectionCount = task.Workers,
                };
                if (total > 0) item.ContentLength = total;
                task.AttachJob(Engine.CreateJob(item));
                task.Status = "已暂停（待继续）";
                task.SetRestoredProgress(downloaded, total);
                restored++;
            }
            return restored;
        }
        catch { return 0; }
    }

    private sealed record PartStateDto(long From, long? To, long Current);

    /// <summary>读取磁盘断点状态文件，计算已下载/总长度（恢复时显示真实进度用）。</summary>
    private static (long downloaded, long total) ReadPartsProgress(string folder, long id)
    {
        try
        {
            var path = Path.Combine(folder, $".abdm-part-{id}.json");
            if (!File.Exists(path)) return (0, -1);
            var list = JsonSerializer.Deserialize<List<PartStateDto>>(File.ReadAllText(path));
            if (list is null || list.Count == 0) return (0, -1);
            long downloaded = 0, total = 0;
            foreach (var p in list)
            {
                var end = p.To ?? p.Current; // 无 To 的盲段按当前进度计
                downloaded += Math.Max(0, Math.Min(p.Current, end + 1) - p.From);
                if (p.To is { } to && to + 1 > total) total = to + 1;
            }
            return (downloaded, total > 0 ? total : -1);
        }
        catch { return (0, -1); }
    }

    private static string SafeFileName(string url)
    {
        try
        {
            var uri = new Uri(url);
            // 优先取查询串里的 filename（CDN/网盘直链的真实文件名常在这里，路径末段只是 id）
            var name = "";
            var query = uri.Query;
            if (query.Length > 1)
            {
                foreach (var kv in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = kv.IndexOf('=');
                    if (eq <= 0) continue;
                    if (!kv[..eq].Equals("filename", StringComparison.OrdinalIgnoreCase)) continue;
                    name = Uri.UnescapeDataString(kv[(eq + 1)..].Replace('+', ' '));
                    break;
                }
            }
            if (string.IsNullOrWhiteSpace(name))
                name = Path.GetFileName(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(name) && name.Contains('%'))
                name = Uri.UnescapeDataString(name);
            if (string.IsNullOrWhiteSpace(name)) return "rom.bin";
            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
            return string.IsNullOrWhiteSpace(cleaned) ? "rom.bin" : cleaned;
        }
        catch { return "rom.bin"; }
    }

    public static DownloadTask? Add(string url, DispatcherQueue queue, int workers = 8, string? outDir = null, string? fileName = null)
    {
        var existing = Tasks.FirstOrDefault(t =>
            string.Equals(t.Url, url, StringComparison.OrdinalIgnoreCase) && t.Status != "已完成");
        if (existing is not null) return null;

        var effectiveDir = (outDir ?? CustomOutDir ?? string.Empty).Trim();
        var task = new DownloadTask(url, effectiveDir, queue, workers, fileName);
        Tasks.Insert(0, task);

        var folder = effectiveDir.Length > 0 ? effectiveDir : TaoCatPaths.DownloadRoot();
        var item = new HttpDownloadItem(url, NextFreeJobId(folder), folder, task.FileName)
        {
            PreferredConnectionCount = workers,
        };
        task.AttachJob(Engine.CreateJob(item));

        Enqueue(task);
        SaveTasks();
        return task;
    }

    /// <summary>
    /// 分配任务 id 时跳过磁盘上已存在断点状态文件的编号：
    /// id 是跨会话复用的小整数，若撞上历史会话遗留的 .abdm-part-{id}.json（任务已不在列表里），
    /// 新任务会被 LoadPartState 误恢复成别人的段布局，下载出超出总长的幽灵数据且永不完成。
    /// </summary>
    private static long NextFreeJobId(string folder)
    {
        long id;
        do
        {
            id = Interlocked.Increment(ref _seqNextId);
        } while (File.Exists(Path.Combine(folder, $".abdm-part-{id}.json")));
        return id;
    }

    /// <summary>全部暂停。</summary>
    public static void PauseAll()
    {
        foreach (var t in Tasks.Where(t => t.State is TaskState.Added or TaskState.Waiting or TaskState.Downloading).ToList())
        {
            t.Pause();
            lock (_queueLock) { _pending.Remove(t); _running.Remove(t); }
        }
    }

    /// <summary>全部继续（暂停/失败的可恢复任务入队）。</summary>
    public static void ResumeAll()
    {
        foreach (var t in Tasks.Where(t => t.State is TaskState.Paused or TaskState.Failed).ToList())
        {
            t.Resume();
        }
    }

    /// <summary>清除所有已完成任务（保留文件）。</summary>
    public static void ClearFinished()
    {
        var done = Tasks.Where(t => t.State == TaskState.Finished).ToList();
        foreach (var t in done) Tasks.Remove(t);
        SaveTasks();
    }

    /// <summary>移除单个任务（并清除不完整文件）。</summary>
    public static void Remove(DownloadTask task)
    {
        task.Pause();
        lock (_queueLock) { _pending.Remove(task); _running.Remove(task); }
        task.DeleteParts();
        Tasks.Remove(task);
        SaveTasks();
    }

    // ==================== 队列调度（maxConcurrent） ====================

    private static readonly object _queueLock = new();
    private static readonly List<DownloadTask> _pending = new();
    private static readonly HashSet<DownloadTask> _running = new();
    private static int _maxConcurrent = 3;

    /// <summary>把任务加入队列（暂停后再继续也走这里）。</summary>
    public static void Enqueue(DownloadTask task)
    {
        if (task.Job is null) { AbLog.W("queue.Enqueue", "Job 为 null，忽略"); return; }
        lock (_queueLock)
        {
            _running.Remove(task);
            if (!_pending.Contains(task)) _pending.Add(task);
        }
        task.Status = "等待中";
        AbLog.I("queue.Enqueue", $"name={task.FileName} state={task.State}");
        Shake();
    }

    /// <summary>任务结束时由 DownloadTask 回调，腾出并发位。</summary>
    public static void OnTaskEnded(DownloadTask task)
    {
        lock (_queueLock) _running.Remove(task);
        AbLog.I("queue.OnTaskEnded", $"name={task.FileName}");
        Shake();
    }

    private static void Shake()
    {
        List<DownloadTask> toStart;
        lock (_queueLock)
        {
            toStart = new List<DownloadTask>();
            while (_running.Count < _maxConcurrent && _pending.Count > 0)
            {
                var t = _pending[0];
                _pending.RemoveAt(0);
                if (t.Job is null) continue;
                _running.Add(t);
                toStart.Add(t);
            }
        }
        foreach (var t in toStart)
        {
            AbLog.I("queue.Shake", $"启动任务 name={t.FileName}");
            _ = RunTaskAsync(t);
        }
    }

    private static async Task RunTaskAsync(DownloadTask task)
    {
        AbLog.I("queue.RunTask", $"开始 name={task.FileName}");
        try
        {
            task.IsRunning = true;
            if (task.Job is not null) await task.Job.ResumeAsync().ConfigureAwait(false);
            AbLog.I("queue.RunTask", $"结束 name={task.FileName}");
        }
        catch (Exception ex)
        {
            AbLog.E("queue.RunTask 异常", $"{task.FileName} | {ex}");
        }
        finally
        {
            OnTaskEnded(task);
        }
    }

    /// <summary>下载完成后处理：发完成通知；仅当设了期望哈希值时才做全量校验。</summary>
    public static async void OnTaskCompleted(DownloadTask task)
    {
        if (!task.AutoVerify || !File.Exists(task.DestPath)) return;

        // 没有可比对的期望哈希时，全量重读几 GB 镜像只为算一个没人看的结果，纯浪费 IO
        if (!task.HasExpectedHash)
        {
            try { NotificationManager.NotifyDownloadComplete(task.FileName); } catch { }
            return;
        }

        await Task.Run(async () =>
        {
            try
            {
                // 用返回值判断结果：HashStatus 现在经 UI 队列异步落地，读它有竞态
                var ok = await task.VerifyFileAsync();
                if (ok) NotificationManager.NotifyDownloadComplete(task.FileName, "校验通过");
                else NotificationManager.NotifyHashVerificationFailed(task.FileName);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"校验出错: {ex.Message}");
            }
        });
    }

    /// <summary>批量导入链接。</summary>
    public static async Task<int> ImportLinksAsync(string text, DispatcherQueue queue, int workers = 8, string? outDir = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;

        var urls = text.Split(new[] { '\r', '\n', '\t', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                     || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .Select(u => u.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var count = 0;
        foreach (var url in urls)
        {
            var task = Add(url, queue, workers, outDir);
            if (task is not null) count++;
        }
        await Task.CompletedTask;
        return count;
    }

    /// <summary>下载历史记录。</summary>
    private static string HistoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RomExtractor", "download_history.json");

    public static System.Collections.ObjectModel.ObservableCollection<DownloadHistoryRecord> History { get; } = new();

    public static void SaveHistory()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
            File.WriteAllText(HistoryPath, JsonSerializer.Serialize(History));
        }
        catch { }
    }

    public static void LoadHistory()
    {
        try
        {
            if (!File.Exists(HistoryPath)) return;
            History.Clear();
            var records = JsonSerializer.Deserialize<List<DownloadHistoryRecord>>(File.ReadAllText(HistoryPath));
            if (records is not null)
                foreach (var r in records) History.Add(r);
        }
        catch { }
    }

    /// <summary>添加到下载历史。</summary>
    public static void AddToHistory(DownloadTask task)
    {
        if (task.State != TaskState.Finished) return;

        var record = new DownloadHistoryRecord(
            task.Url,
            task.FileName,
            task.DestPath,
            task.TotalBytes,
            DateTime.Now,
            string.IsNullOrEmpty(task.FileHash) ? null : task.FileHash,
            task.HashStatus.Contains("通过") ? true :
            task.HashStatus.Contains("失败") ? false : null);

        History.Insert(0, record);
        if (History.Count > 100) History.RemoveAt(History.Count - 1);
        SaveHistory();
    }

    public static void ClearHistory()
    {
        History.Clear();
        SaveHistory();
    }

    /// <summary>调整任务优先级。</summary>
    public static void SetPriority(DownloadTask task, DownloadPriority priority)
    {
        task.Priority = priority;
        SaveTasks();
    }

    public static void MoveToFront(DownloadTask task)
    {
        var index = Tasks.IndexOf(task);
        if (index > 0)
        {
            Tasks.Move(index, 0);
            SaveTasks();
        }
    }

    public static void MoveToBack(DownloadTask task)
    {
        var index = Tasks.IndexOf(task);
        if (index >= 0 && index < Tasks.Count - 1)
        {
            Tasks.Move(index, Tasks.Count - 1);
            SaveTasks();
        }
    }

    private static long _seqNextId;

    /// <summary>弹出「添加下载任务」对话框。</summary>
    public static async Task<bool> ShowAddDialogAsync(Microsoft.UI.Xaml.XamlRoot xamlRoot,
        string url, DispatcherQueue queue)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;

        var workersBox = new NumberBox
        {
            Header = "下载线程数（1-128）",
            Minimum = 1,
            Maximum = 128,
            Value = Engine.Settings.DefaultThreadCount,
            SmallChange = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Width = 200,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var outBox = new TextBox
        {
            Header = "保存到（留空 = 默认 下载文件夹\\TaoCat\\）",
            PlaceholderText = "默认：下载文件夹\\TaoCat\\",
            IsReadOnly = true,
            Text = CustomOutDir ?? ""
        };
        var pickBtn = new Button { Content = "选择文件夹…", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        var urlText = new TextBlock
        {
            Text = url,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        pickBtn.Click += async (_, _) =>
        {
            var window = App.MainWindowInstance;
            if (window is null) return;
            var folder = await PickerHelper.NewFolderPicker(window, "选择下载目录").PickSingleFolderAsync();
            if (folder is not null) outBox.Text = folder.Path;
        };

        var dialog = new ContentDialog
        {
            Title = "添加下载任务",
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    urlText,
                    workersBox,
                    outBox,
                    pickBtn,
                    new TextBlock
                    {
                        Text = "提示：下载引擎为完整移植版 ABDownload（动态分段 + 断点续传 + 稀疏预分配），任务列表中每个任务也可随时单独改线程。",
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                    }
                }
            },
            PrimaryButtonText = "添加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;

        var workers = double.IsNaN(workersBox.Value)
            ? Engine.Settings.DefaultThreadCount
            : (int)Math.Clamp(Math.Round(workersBox.Value), 1, 128);
        var outDir = outBox.Text.Trim();
        var task = Add(url.Trim(), queue, workers, outDir.Length > 0 ? outDir : null);
        return task is not null;
    }
}
