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

// 下面两个 DTO 必须是顶层 public：STJ 反序列化位置记录按「构造器参数名」绑定 JSON 属性，
// 之前是 private 嵌套类型，被混淆改成 P_0/P_1 参数后（属性名保留也没用）构建 JsonTypeInfo
// 直接抛异常——download_tasks.json 每次启动误报 corrupt、断点进度静默丢失的根因（2026-10-31）。
// public 走 KeepPublicApi 保护，与 DownloadHistoryRecord 同理；obfuscar 的 SkipType 对嵌套类型实测不生效。

/// <summary>download_tasks.json 的单条任务记录。</summary>
public sealed record TaskRecord(string Url, string OutDir, int Workers, long Id = 0, long ContentLength = -1, long Downloaded = 0, string FileName = "");

/// <summary>.abdm-part-*.json 的单段断点状态。</summary>
public sealed record PartStateDto(long From, long? To, long Current);

public static class DownloadManager
{
    public static ObservableCollection<DownloadTask> Tasks { get; } = new();

    /// <summary>内嵌的 AB Download 核心引擎（完全移植版）。</summary>
    public static AbDownloadManager Engine { get; } = new();

    static DownloadManager() => Engine.DedupName = DedupOutputName;

    /// <summary>输出路径去重（Add 与引擎探测改名共用）：同一「目录+文件名」已被其它任务占用时
    /// 加 " (2)" 后缀。引擎探测到的服务器文件名也走这里 —— 只在 Add 按 URL 名去重的话，
    /// 两任务服务器名撞车会写进同一个输出文件、完成时互相删除对方的成品。
    /// selfId = 正在改名的任务 id（Add 时任务尚未入列/未分配 id，传 -1）。</summary>
    private static string DedupOutputName(string folder, string name, long selfId)
    {
        try
        {
            var defaultRoot = TaoCatPaths.DownloadRoot();
            // 快照遍历 + 兜底返回原名：引擎探测线程会回调这里，Tasks 可能正被 UI 线程增删，
            // 直接枚举会抛「集合已修改」；去重失败退回旧行为（可能重名），不能因此中断下载
            var snapshot = Tasks.ToArray();
            string OutPathOf(DownloadTask t) =>
                Path.Combine(t.OutDir.Length > 0 ? t.OutDir : defaultRoot, t.FileName);
            bool Taken(string candidate) => snapshot.Any(t =>
                t.Job?.DownloadItem.Id != selfId &&
                string.Equals(OutPathOf(t), Path.Combine(folder, candidate), StringComparison.OrdinalIgnoreCase));
            if (!Taken(name)) return name;
            var stem = Path.GetFileNameWithoutExtension(name);
            var ext = Path.GetExtension(name);
            var n = 2;
            string next;
            do { next = $"{stem} ({n++}){ext}"; }
            while (Taken(next));
            return next;
        }
        catch { return name; }
    }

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
            WriteAtomic(path, dir ?? "");
        }
        catch { }
    }

    /// <summary>临时文件 + 原子替换写：崩溃/断电不会留下半写的 JSON（半写会让整个任务列表恢复失败）。
    /// tmp 带随机后缀：两个实例并发保存时共用同一 tmp 会写出交错损坏的内容。</summary>
    private static void WriteAtomic(string path, string content)
    {
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, content);
        try { File.Move(tmp, path, overwrite: true); }
        catch { try { File.Delete(tmp); } catch { } throw; }
    }

    private static bool _restored;

    /// <summary>最近一次 RestoreTasks 的恢复结果（>0 恢复数 / 0 无记录 / -1 读取失败）。下载页提示文案用。</summary>
    public static int LastRestoreCount { get; private set; }

    /// <summary>保存任务列表（URL/目录/线程数），重启后用于恢复未完成任务。</summary>
    public static void SaveTasks()
    {
        // 启动恢复完成前 Tasks 必然是空的：此刻写盘 = 拿空列表覆盖上次会话的记录（"半途下载重启就没了"的根因）
        if (!_restored) return;
        try
        {
            // 进度优先取任务字段：已完成记录无 Job，用 Job 会存成 -1/0 把记录写残
            var records = Tasks.Select(t => new TaskRecord(
                t.Url, t.OutDir, t.Workers,
                t.Job?.DownloadItem.Id ?? 0,
                t.TotalBytes > 0 ? t.TotalBytes : (t.Job?.DownloadItem.ContentLength ?? -1),
                t.DownloadedBytes > 0 ? t.DownloadedBytes : (t.Job?.GetDownloadedSize() ?? 0),
                t.FileName)).ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(TasksPath)!);
            WriteAtomic(TasksPath, JsonSerializer.Serialize(records));
        }
        catch { }
    }

    /// <summary>从保存的列表恢复任务记录：未完成 → 暂停待续；文件已完整 → 「已完成」记录，返回恢复数量。
    /// 幂等：App 启动时已恢复过则直接返回 0（下载页构造时不会重复入列）。</summary>
    public static int RestoreTasks(DispatcherQueue queue)
    {
        if (_restored) return 0;
        _restored = true;
        try
        {
            if (!File.Exists(TasksPath)) { LastRestoreCount = 0; return 0; }
            var records = JsonSerializer.Deserialize<List<TaskRecord>>(ReadAllTextShared(TasksPath)) ?? new();
            var restored = 0;
            foreach (var r in records)
            {
                // 单条坏记录只跳过自己：一条 URL 非法就把整个列表判死 = 全部任务丢失
                try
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
                    // 文件已完整（无断点，或大小达到预期）→ 恢复为「已完成」记录而非丢弃：
                    // 用户要下载记录跨会话保留；Add() 的重复检测豁免「已完成」，重下同 URL 不受阻
                    if (finalExists && (!hasParts || (r.ContentLength > 0 && finalFile!.Length >= r.ContentLength)))
                    {
                        var doneTask = new DownloadTask(r.Url, effectiveDir, queue, Math.Clamp(r.Workers, 1, 128), fileName);
                        doneTask.Status = "已完成";
                        doneTask.SetRestoredProgress(finalFile!.Length, finalFile.Length);
                        Tasks.Add(doneTask);
                        // 启动恢复出来的已完成任务也要补进历史：历史上只有「本次会话下载完成那一刻」
                        // 会写历史，之前会话下完、或那次写入被状态判定挡掉的任务，重启后就在任务列表里
                        // 却永远不进历史 —— 用户看到的就是「下完了历史里没有」
                        EnsureHistoryRecord(doneTask);
                        restored++;
                        continue;
                    }

                    var task = new DownloadTask(r.Url, effectiveDir, queue, Math.Clamp(r.Workers, 1, 128), fileName);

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
                    task.Status = "已暂停"; // 统一叫法（原「已暂停（待继续）」，一处状态一个词）
                    task.SetRestoredProgress(downloaded, total);
                    // 入列放最后：中途异常不留半成品任务
                    Tasks.Add(task);
                    restored++;
                }
                catch (Exception recEx)
                {
                    try { EncryptedLogger.Log("ERROR", "下载-恢复单条", $"url={r.Url} | {recEx}"); } catch { }
                }
            }
            LastRestoreCount = restored;
            return restored;
        }
        catch (Exception ex)
        {
            // 恢复失败不能静默：用户会以为任务全丢了。备份损坏文件并让调用方给出提示
            try
            {
                if (File.Exists(TasksPath))
                    File.Copy(TasksPath, TasksPath + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss"), true);
            }
            catch { }
            try { EncryptedLogger.Log("ERROR", "下载-恢复任务", ex.ToString()); } catch { }
            LastRestoreCount = -1;
            return -1;
        }
    }

    /// <summary>读 JSON 文件时允许并发读写：另一实例正在写也不至于共享冲突，把整个恢复打断。</summary>
    private static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd();
    }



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

    public static DownloadTask? Add(string url, DispatcherQueue queue, int workers = 8, string? outDir = null, string? fileName = null, bool save = true)
    {
        var existing = Tasks.FirstOrDefault(t =>
            string.Equals(t.Url, url, StringComparison.OrdinalIgnoreCase) && t.Status != "已完成");
        if (existing is not null) return null;

        var effectiveDir = (outDir ?? CustomOutDir ?? string.Empty).Trim();
        var task = new DownloadTask(url, effectiveDir, queue, workers, fileName);

        var folder = effectiveDir.Length > 0 ? effectiveDir : TaoCatPaths.DownloadRoot();

        // 防互删：两个不同 URL 若最终落到同一 输出目录+文件名，下载完成后会互相删除对方的成品——
        // 给新任务的文件名加 " (2)"、" (3)" 这类后缀让输出路径唯一（Windows 忽略大小写）。
        // 必须在 AttachJob/建 HttpDownloadItem 之前定名（job/item 用的都是 task.FileName）。
        // 此刻任务尚未入列且未分配 id，selfId 传 -1（引擎探测改名时传真实 id 以免排除自己失效）
        task.FileName = DedupOutputName(folder, task.FileName, -1);

        Tasks.Insert(0, task);

        var item = new HttpDownloadItem(url, NextFreeJobId(folder), folder, task.FileName)
        {
            PreferredConnectionCount = workers,
        };
        task.AttachJob(Engine.CreateJob(item));

        Enqueue(task);
        if (save) SaveTasks();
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

    /// <summary>
    /// 加入引擎下载并盯到终态（页面内"下整包"场景的统一入口）：
    /// 完成返回 (task, true)；失败返回 (task, false)（任务已从列表移除、断点已清理，调用方直接换下一个镜像）。
    /// 取消时先暂停任务保住断点，再抛 OperationCanceledException —— 沿用调用方现有「已取消」文案。
    /// 同 URL 已有非完成任务时复用（暂停/失败的先恢复继续）。onTick 每 ~400ms 回调一次，
    /// await 不 ConfigureAwait，回调落在调用方 UI 线程上，可直接改界面。
    /// </summary>
    public static async Task<(DownloadTask? task, bool ok)> AddAndWatchAsync(
        string url, DispatcherQueue queue, string? outDir, string? fileName,
        Action<DownloadTask>? onTick, CancellationToken ct)
    {
        var task = Tasks.FirstOrDefault(t =>
                      string.Equals(t.Url, url, StringComparison.OrdinalIgnoreCase) && t.Status != "已完成")
                  ?? Add(url, queue, 8, outDir, fileName);
        if (task is null) return (null, false);

        SetPriority(task, DownloadPriority.High);
        if (task.State is TaskState.Paused or TaskState.Failed) task.Resume();

        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                try
                {
                    if (task.State is TaskState.Added or TaskState.Waiting or TaskState.Downloading)
                        task.Pause();
                }
                catch { }
                ct.ThrowIfCancellationRequested();
            }
            if (task.State == TaskState.Finished) { onTick?.Invoke(task); return (task, true); }
            if (task.State == TaskState.Failed) { Remove(task); return (task, false); }
            onTick?.Invoke(task);
            await Task.Delay(400);
        }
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

    /// <summary>移除单个任务，并删除其已下载的成品文件与临时文件（.part/断点状态）。
    /// 两段式清理：先停引擎并从列表摘除，等引擎真正停稳（写句柄已释放）
    /// 再删文件 —— 立即删会因句柄未释放而失败（下载中删除尤其明显）。</summary>
    public static void Remove(DownloadTask task)
    {
        var job = task.Job;
        if (job is null)
        {
            lock (_queueLock) { _pending.Remove(task); _running.Remove(task); }
            Tasks.Remove(task);
            SaveTasks();
            // 无 Job（如恢复后从未启动的任务）也要清孤儿 .part（按文件名通配）+ 成品
            task.DeleteIncomplete();
            task.DeleteDownloadedFile();
            return;
        }

        job.Reset();
        lock (_queueLock) { _pending.Remove(task); _running.Remove(task); }
        Tasks.Remove(task);
        SaveTasks();

        if (job.DownloadItem.Status is DownloadStatus.Paused or DownloadStatus.Added or DownloadStatus.Completed)
        {
            // 已停稳（无活跃 parts）：直接清理
            try { task.DeleteIncomplete(); } catch { }
            task.DeleteDownloadedFile();
        }
        else
        {
            // 还在停：挂一次性钩子，等引擎报告暂停/完成后清理（避免删到被占用的文件）
            void OnStopped(DownloadJobStatus s)
            {
                if (s is DownloadJobStatus.Canceled or DownloadJobStatus.Finished)
                {
                    job.StatusChanged -= OnStopped;
                    try { task.DeleteIncomplete(); } catch { }
                    task.DeleteDownloadedFile();
                }
            }
            job.StatusChanged += OnStopped;
        }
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

    /// <summary>用户暂停：把任务从调度队列摘掉 —— 排队中的任务点暂停后若还留在 _pending，
    /// Shake 轮到它时会照常启动，把「已暂停」覆盖回「等待中/下载中」（暂停不粘的队列侧根源）。</summary>
    public static void OnTaskPaused(DownloadTask task)
    {
        lock (_queueLock) { _pending.Remove(task); _running.Remove(task); }
    }

    private static void Shake()
    {
        List<DownloadTask> toStart;
        lock (_queueLock)
        {
            toStart = new List<DownloadTask>();
            while (_running.Count < _maxConcurrent && _pending.Count > 0)
            {
                // 按优先级取（高>普通>低），同级保持先来后到——
                // 之前优先级只改了属性，调度完全不看，是个空承诺
                var best = 0;
                for (var i = 1; i < _pending.Count; i++)
                    if (_pending[i].Priority > _pending[best].Priority) best = i;
                var t = _pending[best];
                _pending.RemoveAt(best);
                if (t.Job is null) continue;
                _running.Add(t);
                toStart.Add(t);
            }
        }
        foreach (var t in toStart)
        {
            AbLog.I("queue.Shake", $"启动任务 name={t.FileName} priority={t.Priority}");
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
            // ResumeAsync 内部兜住了绝大多数异常，真正冒到这里的说明引擎没能给出结束事件
            task.MarkFailed(ex.Message);
        }
        finally
        {
            // 兜底状态收敛：DownloadFailedRetryOrPause 首探失败只调 Pause()（Pause 不发结束事件），
            // 引擎已补发 Canceled 事件走上面的失败分支。这里只兜"ResumeAsync 正常返回却仍停在
            // 等待中"的极端路径 —— 用同步字段判断（不碰异步落地的 Status/IsRunning，避免误标
            // 正常完成的任务）。
            if (task.State is TaskState.Waiting)
                task.MarkFailed(task.Job?.LastError ?? "下载未完成");
            OnTaskEnded(task);
        }
    }

    /// <summary>下载完成后处理：发完成通知；仅当设了期望哈希值时才做全量校验。
    /// 外壳改同步 void + fire-and-forget Task：async void 的异常会直接砸进进程级
    /// UnhandledException，这里统一兜住。</summary>
    public static void OnTaskCompleted(DownloadTask task) => _ = HandleTaskCompletedAsync(task);

    private static async Task HandleTaskCompletedAsync(DownloadTask task)
    {
        try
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
                    AbLog.E("queue.OnTaskCompleted", ex.ToString());
                }
            });
        }
        catch (Exception ex)
        {
            AbLog.E("queue.OnTaskCompleted", ex.ToString());
        }
        finally
        {
            // 写历史统一在此收口（Finish 分支不再直接 AddToHistory）：不管"跳过校验/无期望哈希/校验完"
            // 恰好写一次；它排在校验那次 RunOnUi 之后入同一 UI 队列，先进先出——写历史时 Hash/结论已就位
            task.AddToHistoryAfterVerify();
        }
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
            var task = Add(url, queue, workers, outDir, save: false);
            if (task is not null) count++;
        }
        // 批量导入只落盘一次：每个任务各写一次 JSON，50 个链接 = 50 次全量序列化+写盘
        if (count > 0) SaveTasks();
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
            WriteAtomic(HistoryPath, JsonSerializer.Serialize(History));
        }
        catch { }
    }

    public static void LoadHistory()
    {
        try
        {
            _historyLoaded = true;
            if (!File.Exists(HistoryPath)) return;
            History.Clear();
            var records = JsonSerializer.Deserialize<List<DownloadHistoryRecord>>(File.ReadAllText(HistoryPath));
            if (records is not null)
                foreach (var r in records) History.Add(r);
        }
        catch { }
    }

    private static bool _historyLoaded;

    /// <summary>添加到下载历史。</summary>
    public static void AddToHistory(DownloadTask task)
    {
        // 状态判定依赖状态文字（Status 以「已完成」开头）；这里打日志是为了下次「下完没进历史」
        // 能直接看出是没走到这里，还是被状态挡掉——此前整条链路的失败都是静默的
        try
        {
            AbLog.I("AddToHistory", $"file={task.FileName}, status={task.Status}, state={task.State}, dest={task.DestPath}");
        }
        catch { }

        if (task.State != TaskState.Finished)
        {
            // 兜底：任务实际已落盘完成、只是状态文字没归位时，不要丢记录
            if (File.Exists(task.DestPath) && task.TotalBytes > 0)
            {
                var len = new FileInfo(task.DestPath).Length;
                if (len == task.TotalBytes)
                {
                    try { AbLog.W("AddToHistory", $"状态非 Finished 但文件完整（{len}），仍写入历史 file={task.FileName}"); } catch { }
                }
                else
                {
                    try { AbLog.W("AddToHistory", $"跳过：状态={task.State}, 文件长 {len} != 总长 {task.TotalBytes}"); } catch { }
                    return;
                }
            }
            else
            {
                try { AbLog.W("AddToHistory", $"跳过：状态={task.State}, 文件不存在或无总长"); } catch { }
                return;
            }
        }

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

    /// <summary>把任务补进历史（幂等）。按「目标路径 + 文件名」去重，重复调用不会产生两条记录。
    /// 用于启动恢复这类「文件早就下完了，但当时没写历史」的场景。</summary>
    public static void EnsureHistoryRecord(DownloadTask task)
    {
        try
        {
            var dest = task.DestPath;
            if (string.IsNullOrEmpty(dest) || !File.Exists(dest)) return;
            // 历史未加载就先去重等于对着空表比较，必然重复 → 先按需加载
            if (!_historyLoaded) LoadHistory();
            if (History.Any(h => string.Equals(h.DestPath, dest, StringComparison.OrdinalIgnoreCase))) return;
            AddToHistory(task);
        }
        catch (Exception ex) { try { AbLog.E("EnsureHistoryRecord", ex.ToString()); } catch { } }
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
    /// <returns>Added=是否已加入列表；Canceled=用户关闭了弹窗（与「链接重复」区分，避免取消被误报为重复）。</returns>
    public static async Task<(bool Added, bool Canceled)> ShowAddDialogAsync(Microsoft.UI.Xaml.XamlRoot xamlRoot,
        string url, DispatcherQueue queue)
    {
        if (string.IsNullOrWhiteSpace(url)) return (false, true);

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
                        Text = "提示：支持断点续传——暂停后继续不会重头下载；每个任务可在列表里单独调整线程数。",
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
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return (false, true);

        var workers = double.IsNaN(workersBox.Value)
            ? Engine.Settings.DefaultThreadCount
            : (int)Math.Clamp(Math.Round(workersBox.Value), 1, 128);
        var outDir = outBox.Text.Trim();
        var task = Add(url.Trim(), queue, workers, outDir.Length > 0 ? outDir : null);
        return (task is not null, false);
    }
}
