using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.UI.Dispatching;
using RomExtractor.AbDownload.DownloadItem;
using RomExtractor.AbDownload.DownloadItem.Http;
using RomExtractor.Services;

namespace RomExtractor.Models;

/// <summary>
/// 下载任务：底层由完整移植自 ABDownload 的 C# 引擎（RomExtractor.AbDownload）驱动。
/// 支持动态分段、断点续传、限速、队列（maxConcurrent）。
/// </summary>
/// <summary>任务状态枚举（供列表筛选 / 状态徽章）。</summary>
public enum TaskState
{
    Added, Waiting, Downloading, Paused, Finished, Failed,
}

/// <summary>下载优先级。</summary>
public enum DownloadPriority
{
    Low = 0,
    Normal = 1,
    High = 2
}

public sealed class DownloadTask : INotifyPropertyChanged
{
    public const int MinWorkers = 1;
    public const int MaxWorkers = 512;

    public string Url { get; }
    // internal set：DownloadManager.Add 做"同输出路径去重"时给新任务改名（防互删），其余改名仍走本类
    public string FileName { get; internal set; }
    public string OutDir { get; }
    private string EffectiveOutDir => string.IsNullOrEmpty(OutDir) ? TaoCatPaths.ManagedDownloadsDir() : OutDir;
    public string DestPath => Path.Combine(EffectiveOutDir, FileName);
    public DateTime? CompletedAt { get; internal set; }
    internal int PersistenceVersion { get; set; } = 1;

    /// <summary>贴入 ABDownload 引擎任务（由 DownloadManager 统一创建并附加）。</summary>
    public HttpDownloadJob? Job { get; private set; }

    private bool IsDownloadCompleted => CompletedAt.HasValue
        || Job?.DownloadItem.Status == DownloadStatus.Completed
        || _status.StartsWith("已完成", StringComparison.Ordinal);
    private bool _completionHandled;

    private readonly DispatcherQueue _queue;
    private int _workers;
    private readonly object _progressLock = new();
    private bool _hasPendingProgress;
    private DownloadProgress _pendingProgress = default!;
    private bool _progressQueued;
    private long _lastPartsRefreshTicks;

    public DownloadTask(string url, string outDir, DispatcherQueue queue, int workers = 8, string? fileName = null)
    {
        Url = url;
        OutDir = outDir;
        _queue = queue;
        _workers = Math.Clamp(workers, MinWorkers, MaxWorkers);
        if (!string.IsNullOrEmpty(fileName))
        {
            FileName = fileName;
        }
        else
        {
            string name;
            try
            {
                name = Path.GetFileName(new Uri(url).AbsolutePath);
                if (name.Contains('%')) name = Uri.UnescapeDataString(name);
            }
            catch { name = ""; }
            FileName = string.IsNullOrWhiteSpace(name) ? "rom.bin" : SanitizeName(name);
        }
    }

    /// <summary>本任务线程数（1-512），可随时改；正在下载时修改会补足新连接，已有连接退出后收敛到新上限。</summary>
    public int Workers
    {
        get => _workers;
        set
        {
            var v = Math.Clamp(value, MinWorkers, MaxWorkers);
            if (_workers == v) return;
            _workers = v;
            if (Job is not null)
            {
                Job.DownloadItem.PreferredConnectionCount = v;
                if (Job.IsDownloadActive) Job.OnPreferredConnectionCountChanged();
                OnProp();
            }
        }
    }

    /// <summary>分段信息（用于分段进度条可视化）。</summary>
    public ObservableCollection<PartInfo> Parts { get; } = new();

    private DownloadPriority _priority = DownloadPriority.Normal;
    /// <summary>下载优先级</summary>
    public DownloadPriority Priority
    {
        get => _priority;
        set
        {
            if (_priority == value) return;
            _priority = value;
            OnProp();
            OnProp(nameof(PriorityText));
            OnProp(nameof(HasPriorityTag));
        }
    }

    /// <summary>优先级文本</summary>
    public string PriorityText => Priority switch
    {
        DownloadPriority.High => "高",
        DownloadPriority.Low => "低",
        _ => "普通"
    };

    /// <summary>是否显示优先级徽标（普通级不显示，避免视觉噪音）</summary>
    public bool HasPriorityTag => Priority != DownloadPriority.Normal;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnProp([CallerMemberName] string? n = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    /// <summary>
    /// 把属性写入切回 UI 线程。校验在 Task.Run 里跑，直接改绑定属性会跨线程通知
    /// PropertyChanged，WinUI 下会抛 COMException。
    /// </summary>
    private void RunOnUi(Action action)
    {
        if (_queue is null || _queue.HasThreadAccess)
        {
            action();
            return;
        }
        if (!_queue.TryEnqueue(() => action()))
            action();
    }

    private double _progress;
    public double Progress
    {
        get => _progress;
        set
        {
            if (_progress == value) return; // 引擎 500ms 一跳，没变就别刷 6 个属性通知
            _progress = value;
            OnProp();
            OnProp(nameof(State));
            OnProp(nameof(StateText));
            OnProp(nameof(StateBrush));
            OnProp(nameof(StateBgBrush));
            OnProp(nameof(PauseResumeGlyph));
        }
    }

    private string _speed = "";
    public string Speed
    {
        get => _speed;
        set
        {
            if (_speed == value) return;
            _speed = value;
            OnProp();
        }
    }

    /// <summary>速度历史记录（MB/s）</summary>
    public ObservableCollection<double> SpeedHistory { get; } = new();

    /// <summary>最大速度（用于图表缩放）</summary>
    public double MaxSpeedInHistory => SpeedHistory.Count > 0 ? Math.Max(1, SpeedHistory.Max()) : 10;

    /// <summary>速度图表数据点（逗号分隔的坐标）</summary>
    public string SpeedChartData
    {
        get
        {
            if (SpeedHistory.Count < 2) return "";
            var max = MaxSpeedInHistory;
            var points = SpeedHistory.Select((v, i) => $"{i},{v / max * 100}").ToArray();
            return string.Join(" ", points);
        }
    }

    private string _status = "等待中";
    public string Status
    {
        get => _status;
        set
        {
            _status = value;
            OnProp();
            OnProp(nameof(State));
            OnProp(nameof(StateText));
            OnProp(nameof(StateBrush));
            OnProp(nameof(StateBgBrush));
            OnProp(nameof(PauseResumeGlyph));
        }
    }

    /// <summary>暂停/继续按钮图标：暂停类状态显示"继续"▶，暂停收尾中保持"暂停"⏸（点了也不会响应）。</summary>
    public string PauseResumeGlyph =>
        !IsPausing && State is TaskState.Paused or TaskState.Failed or TaskState.Added ? "\uE768" : "\uE769";

    /// <summary>恢复任务时设置已下载进度（跨重启显示）。</summary>
    public void SetRestoredProgress(long downloaded, long total)
    {
        _downloadedBytes = downloaded;
        _totalBytes = total;
        OnProp(nameof(DownloadedBytes));
        OnProp(nameof(TotalBytes));
        OnProp(nameof(ProgressText));
        if (total > 0) _progress = Math.Clamp(downloaded * 100.0 / total, 0, 100);
        OnProp(nameof(Progress));
        OnProp(nameof(State));
        OnProp(nameof(PauseResumeGlyph));
        Detail = (total > 0 ? $"{Fmt(downloaded)} / {Fmt(total)}" : Fmt(downloaded))
            + (total > 0 && downloaded > total ? " ⚠ 已超出总长（数据异常）" : "");
    }

    /// <summary>任务状态（列表筛选 / 徽章）。</summary>
    public TaskState State
    {
        get
        {
            if (_status.StartsWith("已完成", StringComparison.Ordinal)) return TaskState.Finished;
            if (_status.StartsWith("失败", StringComparison.Ordinal)) return TaskState.Failed;
            if (_status.Contains("暂停", StringComparison.Ordinal) || _status.Contains("等待", StringComparison.Ordinal))
            {
                return Progress > 0 ? TaskState.Paused : TaskState.Added;
            }
            return TaskState.Downloading;
        }
    }

    /// <summary>进度文本（已下载/总大小）。</summary>
    public string ProgressText
    {
        get
        {
            if (TotalBytes <= 0) return "";
            return $"{Fmt(DownloadedBytes)} / {Fmt(TotalBytes)}";
        }
    }

    private long _totalBytes;
    public long TotalBytes => _totalBytes;

    private long _downloadedBytes;
    public long DownloadedBytes => _downloadedBytes;

    /// <summary>状态徽章文本（下载中显示百分比）。</summary>
    public string StateText
    {
        get
        {
            var s = _status;
            if (s.StartsWith("下载中", StringComparison.Ordinal))
            {
                return $"{Progress:0.000}%";
            }
            // 统一叫法：一处状态一个词（此前「等待中」在徽章上又显示成「排队中」，同一状态两个名字）
            return s;
        }
    }

    /// <summary>状态徽章前景色（按状态取主题资源）。</summary>
    public Microsoft.UI.Xaml.Media.Brush StateBrush
    {
        get
        {
            var res = Microsoft.UI.Xaml.Application.Current.Resources;
            return State switch
            {
                TaskState.Finished => (Microsoft.UI.Xaml.Media.Brush)res["SystemFillColorSuccessBrush"],
                TaskState.Failed => (Microsoft.UI.Xaml.Media.Brush)res["SystemFillColorCriticalBrush"],
                TaskState.Paused => (Microsoft.UI.Xaml.Media.Brush)res["SystemFillColorCautionBrush"],
                TaskState.Added or TaskState.Waiting => (Microsoft.UI.Xaml.Media.Brush)res["TextFillColorSecondaryBrush"],
                _ => (Microsoft.UI.Xaml.Media.Brush)res["AccentTextFillColorPrimaryBrush"],
            };
        }
    }

    /// <summary>状态徽章背景色（浅色淡彩）。</summary>
    public Microsoft.UI.Xaml.Media.Brush StateBgBrush
    {
        get
        {
            var res = Microsoft.UI.Xaml.Application.Current.Resources;
            return State switch
            {
                TaskState.Finished => (Microsoft.UI.Xaml.Media.Brush)res["SystemFillColorSuccessBackgroundBrush"],
                TaskState.Failed => (Microsoft.UI.Xaml.Media.Brush)res["SystemFillColorCriticalBackgroundBrush"],
                TaskState.Paused => (Microsoft.UI.Xaml.Media.Brush)res["SystemFillColorCautionBackgroundBrush"],
                _ => (Microsoft.UI.Xaml.Media.Brush)res["SubtleFillColorSecondaryBrush"],
            };
        }
    }

    /// <summary>文件图标（Segoe Fluent/seg uk 字体字形，按扩展名）。</summary>
    public string IconGlyph
    {
        get
        {
            var ext = Path.GetExtension(FileName).ToLowerInvariant();
            return ext switch
            {
                ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".tgz" => "\uE7B8", // 压缩/归档
                ".img" or ".bin" => "\uEA60",                                     // 镜像
                ".apk" => "\uEB05",
                ".exe" or ".msi" => "\uEA61",
                ".pdf" => "\uEA90",
                ".jpg" or ".png" or ".webp" => "\uEB9F",
                _ => "\uE8A5",                                                    // 通用文件
            };
        }
    }

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        set { _isRunning = value; OnProp(); }
    }

    private string _detail = "";
    /// <summary>「已下载/总大小 · 剩余时间」等附加信息。</summary>
    public string Detail
    {
        get => _detail;
        set { _detail = value; OnProp(); }
    }

    /// <summary>由 DownloadManager 创建引擎任务后附加到本模型（供队列调度）。</summary>
    public void AttachJob(HttpDownloadJob job)
    {
        Job = job;
        job.FileNameDetected += SetServerFileName;
        job.Progress += OnProgress;
        job.StatusChanged += OnStatusChanged;
    }

    /// <summary>探测到服务器文件名后更新任务名（仅在下载未开始时由引擎触发）。</summary>
    private void SetServerFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        RunOnUi(() =>
        {
            if (string.Equals(FileName, name, StringComparison.OrdinalIgnoreCase)) return;
            FileName = name;
            OnProp(nameof(FileName));
            OnProp(nameof(DestPath));
            OnProp(nameof(IconGlyph));
            DownloadManager.SaveTasks();
        });
    }

    /// <summary>加入队列继续下载（暂停后/失败后）。</summary>
    public void Resume()
    {
        if (IsDownloadCompleted) return;
        // 暂停收尾期间引擎还在停段/存断点，此时入队会被引擎静默跳过、任务卡死在「等待中」——
        // 把「继续」挂起，收尾完成后自动执行
        if (IsPausing) { _resumeRequested = true; return; }
        DownloadManager.Enqueue(this);
    }

    private bool _pausing;
    /// <summary>暂停收尾中（引擎停段/保存断点）。期间暂停/继续按钮不响应点击。</summary>
    public bool IsPausing
    {
        get => _pausing;
        private set
        {
            if (_pausing == value) return;
            _pausing = value;
            OnProp();
            OnProp(nameof(PauseResumeGlyph));
        }
    }

    private bool _resumeRequested;

    /// <summary>兜底置为失败：引擎在未发任何结束事件的情况下终止（如首探失败、异常逃逸），
    /// 否则任务永远停在「等待中」无法收敛。仅当当前状态仍未收敛时生效，不覆盖已填的 Detail。
    /// 幂等：重复调用不会重复入队 OnTaskEnded。</summary>
    public void MarkFailed(string? reason)
    {
        RunOnUi(() =>
        {
            if (IsDownloadCompleted) return;
            // 已收到引擎结束事件（已完成/失败/暂停）就不动了
            var s = Status;
            if (s.StartsWith("已完成", StringComparison.Ordinal) ||
                s.StartsWith("失败", StringComparison.Ordinal) ||
                s.Contains("暂停", StringComparison.Ordinal)) return;

            Status = "失败";
            if (string.IsNullOrWhiteSpace(Detail))
                Detail = string.IsNullOrWhiteSpace(reason) ? "下载异常终止" : reason;
            IsRunning = false;
            IsPausing = false;
            Speed = "";
            DownloadManager.SaveTasks();
            DownloadManager.OnTaskEnded(this);
        });
    }

    /// <summary>暂停（保留断点，可续传）。</summary>
    public void Pause()
    {
        if (IsDownloadCompleted) return;
        // 先出队：排队中的任务点暂停后若还留在队列里，Shake 轮到它会照常启动，暂停被覆盖
        DownloadManager.OnTaskPaused(this);
        if (Job is { IsDownloadActive: true })
        {
            // 引擎真在跑：进入收尾态，等 Canceled 事件落断点后转「已暂停」
            Job.Pause();
            IsPausing = true;
            Status = "暂停中…";
            IsRunning = false;
        }
        else
        {
            // 引擎没在跑（排队中/本来已停）：没有收尾事件会来，直接置已暂停，
            // 否则 IsPausing 永远不清、后续「继续」被永久挂起
            Job?.Pause();
            IsPausing = false;
            Status = "已暂停";
            IsRunning = false;
        }
    }

    /// <summary>删除未完成的不完整文件（.dl-*.abdm.part）。
    /// 优先用引擎精确构造的 IncompleteFile 路径（含真实 id，超长名截断也不漏）；
    /// 无 Job 时退回按 FileName 通配。</summary>
    public void DeleteParts()
    {
        var exact = Job?.GetIncompleteFilePath();
        if (exact is not null)
        {
            try { File.Delete(exact); } catch { }
            return;
        }
        var dir = EffectiveOutDir;
        if (Directory.Exists(dir))
        {
            foreach (var f in Directory.GetFiles(dir, FileName + ".dl-*"))
            {
                try { File.Delete(f); } catch { }
            }
        }
    }

    /// <summary>已停稳后清理：删断点状态文件 .abdm-part-{id}.json + 不完整文件。
    /// 由 Remove 在引擎 StatusChanged 收到暂停/失败（写句柄已释放）后调用，避免删到被占用的文件。</summary>
    public void DeleteIncomplete()
    {
        DeleteParts();
        if (Job is not null)
        {
            try { File.Delete(Path.Combine(EffectiveOutDir, $".abdm-part-{Job.DownloadItem.Id}.json")); } catch { }
        }
    }

    /// <summary>删除已下载完成的成品文件（DestPath）。删任务时一并清掉，文件不存在时静默跳过。</summary>
    public void DeleteDownloadedFile()
    {
        try
        {
            if (DestPath.Length > 0 && File.Exists(DestPath)) File.Delete(DestPath);
        }
        catch { }
    }

    /// <summary>打开所在文件夹。目录不存在时给出可见反馈（原样静默 return 会让用户以为程序坏了）。</summary>
    public void OpenFolder()
    {
        var dir = EffectiveOutDir;
        if (Directory.Exists(dir))
        {
            try { System.Diagnostics.Process.Start("explorer.exe", $"\"{dir}\""); } catch { }
        }
        else
        {
            try { MainWindow.GlobalLogs?.Log("warn", $"[!] 文件夹不存在，可能已被移动或删除: {dir}"); } catch { }
        }
    }

    #region 文件校验
    private string _hashStatus = "";
    /// <summary>校验状态文本</summary>
    public string HashStatus
    {
        get => _hashStatus;
        set { _hashStatus = value; OnProp(); }
    }

    private string _fileHash = "";
    /// <summary>文件哈希值</summary>
    public string FileHash
    {
        get => _fileHash;
        set { _fileHash = value; OnProp(); }
    }

    private string _expectedHash = "";
    /// <summary>期望的哈希值（用于校验比对）</summary>
    public string ExpectedHash
    {
        get => _expectedHash;
        set { _expectedHash = value; OnProp(); }
    }

    private HashAlgorithmName _hashAlgorithm = HashAlgorithmName.MD5;
    /// <summary>使用的哈希算法</summary>
    public HashAlgorithmName HashAlgorithmName
    {
        get => _hashAlgorithm;
        set { _hashAlgorithm = value; OnProp(); }
    }

    private bool _autoVerify = true;
    /// <summary>下载完成后是否自动校验</summary>
    public bool AutoVerify
    {
        get => _autoVerify;
        set { _autoVerify = value; OnProp(); }
    }

    private bool _isVerifying;
    /// <summary>是否正在校验中</summary>
    public bool IsVerifying
    {
        get => _isVerifying;
        set { _isVerifying = value; OnProp(); }
    }

    /// <summary>计算文件哈希值</summary>
    public async Task<string> CalculateFileHashAsync(HashAlgorithmName? algorithm = null, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(DestPath))
            throw new FileNotFoundException("文件不存在", DestPath);

        var algoName = algorithm ?? _hashAlgorithm;
        using var hasher = CreateHasher(algoName);
        await using var fs = new FileStream(DestPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
        var buffer = new byte[81920];
        long read = 0;
        var total = fs.Length;
        int n;
        while ((n = await fs.ReadAsync(buffer, ct)) > 0)
        {
            hasher.TransformBlock(buffer, 0, n, buffer, 0);
            read += n;
            if (total > 0) progress?.Report(read * 100.0 / total);
        }
        hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return BitConverter.ToString(hasher.Hash!).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>按算法名创建哈希器（HashAlgorithm.Create(string) 自 .NET 5 起已过时且可空）。</summary>
    private static HashAlgorithm CreateHasher(HashAlgorithmName algorithm) => algorithm.Name switch
    {
        "MD5" => MD5.Create(),
        "SHA1" => SHA1.Create(),
        "SHA256" => SHA256.Create(),
        "SHA384" => SHA384.Create(),
        "SHA512" => SHA512.Create(),
        _ => throw new NotSupportedException($"不支持的哈希算法：{algorithm.Name}"),
    };

    /// <summary>自动校验文件（下载完成后调用）</summary>
    public async Task<bool> VerifyFileAsync(CancellationToken ct = default)
    {
        if (!AutoVerify || !File.Exists(DestPath)) return true;

        RunOnUi(() => { IsVerifying = true; HashStatus = "校验中..."; });
        try
        {
            var hash = await CalculateFileHashAsync(progress: null, ct: ct);
            RunOnUi(() => FileHash = hash);

            if (!string.IsNullOrWhiteSpace(ExpectedHash))
            {
                var match = string.Equals(hash, ExpectedHash.Trim(), StringComparison.OrdinalIgnoreCase);
                RunOnUi(() => HashStatus = match ? "校验通过 ✓" : "校验失败 ✗");
                return match;
            }
            else
            {
                RunOnUi(() => HashStatus = $"哈希值: {hash[..16]}...");
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            RunOnUi(() => HashStatus = "校验已取消");
            return false;
        }
        catch (Exception ex)
        {
            RunOnUi(() => HashStatus = $"校验出错: {ex.Message}");
            return false;
        }
        finally
        {
            RunOnUi(() => IsVerifying = false);
        }
    }

    /// <summary>归档到下载历史（由 DownloadManager.HandleTaskCompletedAsync 在校验结论落定后调用，
    /// Finished 分支不再过早写——那时 Hash/HashStatus 还是空的）。
    /// 挂到 UI 队列末尾执行：校验的 FileHash/HashStatus 同样经 RunOnUi 排队落地，
    /// 同一队列先进先出，保证归档时 Hash/校验结论已就位。</summary>
    public void AddToHistoryAfterVerify() => RunOnUi(() => DownloadManager.ArchiveCompleted(this));

    /// <summary>是否设置了期望哈希值（决定校验结果要不要报「不匹配」）。</summary>
    public bool HasExpectedHash => !string.IsNullOrWhiteSpace(ExpectedHash);

    /// <summary>设置期望的哈希值（从外部粘贴）。长度对不上任何已知算法时拒绝设置：
    /// 之前会带着错误长度静默沿用 MD5，校验永远「失败」且用户不知道为什么。</summary>
    public bool SetExpectedHash(string hash)
    {
        hash = hash?.Trim() ?? "";
        if (hash.Length == 0) { ExpectedHash = ""; return true; }
        var isHex = hash.All("0123456789abcdefABCDEF".Contains);
        if (isHex && hash.Length == 32) _hashAlgorithm = HashAlgorithmName.MD5;
        else if (isHex && hash.Length == 64) _hashAlgorithm = HashAlgorithmName.SHA256;
        else if (isHex && hash.Length == 40) _hashAlgorithm = HashAlgorithmName.SHA1;
        else if (isHex && hash.Length == 128) _hashAlgorithm = HashAlgorithmName.SHA512;
        else
        {
            RunOnUi(() => HashStatus = $"哈希格式无法识别（长度 {hash.Length}，应为 32/40/64/128 位十六进制）");
            return false;
        }
        ExpectedHash = hash;
        return true;
    }
    #endregion

    private void OnProgress(DownloadProgress u)
    {
        // A 10 ms engine tick must not enqueue 100 UI callbacks per second per
        // task. Keep only the newest snapshot; the UI drains at its own pace.
        lock (_progressLock)
        {
            _pendingProgress = u;
            _hasPendingProgress = true;
            if (_progressQueued) return;
            _progressQueued = true;
        }
        RunOnUi(DrainPendingProgress);
    }

    private void DrainPendingProgress()
    {
        while (true)
        {
            DownloadProgress next;
            lock (_progressLock)
            {
                if (!_hasPendingProgress)
                {
                    _progressQueued = false;
                    return;
                }
                next = _pendingProgress;
                _hasPendingProgress = false;
            }
            ApplyProgress(next);
        }
    }

    private void ApplyProgress(DownloadProgress u)
    {
        if (IsDownloadCompleted) return;
        if (u.TotalLength > 0)
        {
            Progress = Math.Clamp(u.DownloadedBytes * 100.0 / u.TotalLength, 0, 100);
            var st = $"下载中 {Progress:0.0}%";
            if (Status != st) Status = st;
        }
        else if (u.Percent >= 0)
        {
            Progress = u.Percent;
            var st = $"下载中 {Progress:0.0}%";
            if (Status != st) Status = st;
        }
        _downloadedBytes = u.DownloadedBytes;
        _totalBytes = u.TotalLength;
        OnProp(nameof(DownloadedBytes));
        OnProp(nameof(TotalBytes));
        OnProp(nameof(ProgressText));
        if (u.Speed > 0)
        {
            Speed = $"▼ {u.Speed / 1e6:0.000} MB/s";
            var mbps = u.Speed / 1e6;
            if (SpeedHistory.Count > 0 && SpeedHistory[^1] == mbps)
            {
                // Keep the text current without adding duplicate chart points.
            }
            else
            {
                SpeedHistory.Add(mbps);
                if (SpeedHistory.Count > 60) SpeedHistory.RemoveAt(0);
                OnProp(nameof(SpeedChartData));
                OnProp(nameof(MaxSpeedInHistory));
            }
        }
        else
        {
            Speed = "";
        }
        var total = u.TotalLength > 0 ? Fmt(u.TotalLength) : "?";
        var done = Fmt(u.DownloadedBytes);
        var detail = u.EtaSec > 0 && u.Speed > 0
            ? $"{done} / {total} · 剩余 {TimeSpan.FromSeconds(u.EtaSec):hh\\:mm\\:ss}"
            : $"{done} / {total}";
        // 已下载超出总长 = 布局/断点异常（进度条会被钳到 100% 掩盖，这里显式提示）
        if (u.TotalLength > 0 && u.DownloadedBytes > u.TotalLength)
            detail += " ⚠ 已超出总长（数据异常）";
        if (Detail != detail) Detail = detail;
        // A 10 ms top-level refresh stays cheap even for 512 workers. Rebuilding
        // the 512-row part list does not need the same cadence.
        var nowTicks = System.Environment.TickCount64;
        if (nowTicks - _lastPartsRefreshTicks >= 100)
        {
            _lastPartsRefreshTicks = nowTicks;
            UpdateParts();
        }
    }

    /// <summary>把引擎分段快照同步到 UI（供展开查看每段进度）。有变化的段才发通知；结构变化走增量 diff，不整体 Clear 重建。</summary>
    private void UpdateParts()
    {
        if (Job is null) return;
        var jobParts = Job.GetParts();

        // 快路径：结构一致（段只增不减、按 From 排序），按下标原地更新值
        var structural = Parts.Count != jobParts.Count;
        if (!structural)
        {
            for (var i = 0; i < jobParts.Count; i++)
            {
                if (Parts[i].From != jobParts[i].From) { structural = true; break; }
            }
        }
        if (!structural)
        {
            for (var i = 0; i < jobParts.Count; i++)
            {
                var p = Parts[i];
                var src = jobParts[i];
                if (p.From == src.From && p.To == src.To && p.Current == src.Current) continue;
                p.To = src.To;
                p.Current = src.Current;
                p.Refresh();
            }
            return;
        }

        // 结构变化（动态拆分插入新段等）：按 From 增量同步——只删/插真正变化的段，避免 Clear() 全量重建
        // （全量重建会让分段面板整体重排，与嵌套虚拟化叠加会触发 LayoutCycle）
        for (var i = Parts.Count - 1; i >= 0; i--)
        {
            var from = Parts[i].From;
            var exists = false;
            for (var k = 0; k < jobParts.Count; k++)
            {
                if (jobParts[k].From == from) { exists = true; break; }
            }
            if (!exists) Parts.RemoveAt(i);
        }
        for (var j = 0; j < jobParts.Count; j++)
        {
            var src = jobParts[j];
            var idx = -1;
            for (var k = 0; k < Parts.Count; k++)
            {
                if (Parts[k].From == src.From) { idx = k; break; }
            }
            if (idx < 0)
            {
                Parts.Insert(Math.Min(j, Parts.Count),
                    new PartInfo { From = src.From, To = src.To, Current = src.Current });
            }
            else
            {
                var p = Parts[idx];
                if (p.To == src.To && p.Current == src.Current) continue;
                p.To = src.To;
                p.Current = src.Current;
                p.Refresh();
            }
        }
    }

    private void OnStatusChanged(DownloadJobStatus s)
    {
        RunOnUi(() =>
        {
            if (s is not DownloadJobStatus.Finished && IsDownloadCompleted) return;
            switch (s)
            {
                case DownloadJobStatus.Finished:
                    if (_completionHandled) return;
                    _completionHandled = true;
                    CompletedAt ??= DateTime.Now;
                    _resumeRequested = false;
                    if (Job is { } completedJob)
                    {
                        _downloadedBytes = completedJob.GetDownloadedSize();
                        _totalBytes = completedJob.DownloadItem.ContentLength >= 0
                            ? completedJob.DownloadItem.ContentLength : _downloadedBytes;
                        OnProp(nameof(DownloadedBytes));
                        OnProp(nameof(TotalBytes));
                        OnProp(nameof(ProgressText));
                    }
                    Status = "已完成";
                    Progress = 100;
                    Speed = "";
                    Detail = $"已保存到 {DestPath}";
                    IsRunning = false;
                    IsPausing = false;
                    DownloadManager.SaveTasks();
                    // 历史记录不在此处写：此刻 VerifyFileAsync 还没跑完，写进去 Hash/校验结论全是空。
                    // 改由 DownloadManager.HandleTaskCompletedAsync 在校验结论落定后调 AddToHistoryAfterVerify()
                    DownloadManager.OnTaskCompleted(this);
                    DownloadManager.OnTaskEnded(this);
                    break;

                case DownloadJobStatus.Canceled c:
                    if (c.Error is OperationCanceledException)
                    {
                        Status = "已暂停";
                        Detail = _downloadedBytes > 0 ? $"{Fmt(_downloadedBytes)} · 断点已保留，可续传" : "";
                        IsPausing = false;
                        // 暂停收尾期间用户点过「继续」：现在断点保存完了，自动接着下
                        if (_resumeRequested)
                        {
                            _resumeRequested = false;
                            Resume();
                        }
                    }
                    else
                    {
                        Status = "失败";
                        Detail = Job?.LastError ?? c.Error.Message;
                        IsPausing = false;
                    }
                    Speed = "";
                    IsRunning = false;
                    DownloadManager.SaveTasks();
                    DownloadManager.OnTaskEnded(this);
                    break;

                case DownloadJobStatus.PreparingFile:
                    Status = "准备中…";
                    IsRunning = true;
                    break;

                case DownloadJobStatus.Retrying:
                    Status = "重试中…";
                    break;

                case DownloadJobStatus.Resuming:
                case DownloadJobStatus.Downloading:
                    Status = "下载中…";
                    IsRunning = true;
                    break;
            }
        });
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "rom.bin" : cleaned;
    }

    private static string Fmt(double bytes)
    {
        if (bytes >= 1e6) return $"{bytes / 1e6:0.000} MB";
        if (bytes >= 1e3) return $"{bytes / 1e3:0.000} KB";
        return $"{bytes:0} B";
    }

    /// <summary>Filters 用的辅助：是否匹配某筛选状态。</summary>
    public bool Matches(string filter, string? keyword)
    {
        if (!string.IsNullOrWhiteSpace(keyword)
            && FileName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }
        var st = State;
        return filter switch
        {
            "all" => true,
            "active" => st == TaskState.Added || st == TaskState.Waiting || st == TaskState.Downloading,
            "finished" => st == TaskState.Finished,
            "paused" => st == TaskState.Paused,
            "failed" => st == TaskState.Failed,
            _ => true,
        };
    }
}

/// <summary>分段信息（供展开查看每段进度）。</summary>
public sealed class PartInfo : INotifyPropertyChanged
{
    public long From { get; set; }
    public long? To { get; set; }
    public long Current { get; set; }
    // 盲段（To 未知）总长不可知：返回 -1 而不是 (0-From+1)（From>0 时是负数、From=0 时是假 1）
    public long Length => To is null ? -1 : To.Value - From + 1;
    public long Downloaded => Current - From;
    // 盲段（To 未知）总长算不准，除出来是假 100%（"1.2 GB / 1 B" 也显示满进度）——未知且未完成先返回 0
    public double Percent => To is null ? 0
        : Length > 0 ? Math.Clamp(Downloaded * 100.0 / Length, 0, 100) : 0;
    public bool IsCompleted => To.HasValue && Current >= To.Value + 1;
    private static string Fmt(long b) => b >= 1_000_000 ? $"{b / 1_000_000.0:0.000} MB"
        : b >= 1_000 ? $"{b / 1_000.0:0.000} KB" : $"{b} B";

    /// <summary>人类可读标签（原样是字节区间 "0–104857600"，对用户无意义）。
    /// 盲段没有分母，只显示已下载量，不再拼 "1.2 GB / -1023 B"。</summary>
    public string Label => IsCompleted ? "已完成"
        : To is null ? $"{Fmt(Downloaded)} / -"
        : $"{Fmt(Downloaded)} / {Fmt(Length)}";
    public string PercentText => $"{Percent:0}%";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Current)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Downloaded)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Percent)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCompleted)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PercentText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
    }
}
