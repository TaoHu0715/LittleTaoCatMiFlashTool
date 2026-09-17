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
    public string Url { get; }
    public string FileName { get; private set; }
    public string OutDir { get; }
    public string DestPath => Path.Combine(OutDir, FileName);

    /// <summary>贴入 ABDownload 引擎任务（由 DownloadManager 统一创建并附加）。</summary>
    public HttpDownloadJob? Job { get; private set; }

    private readonly DispatcherQueue _queue;
    private int _workers;

    public DownloadTask(string url, string outDir, DispatcherQueue queue, int workers = 8, string? fileName = null)
    {
        Url = url;
        OutDir = outDir;
        _queue = queue;
        _workers = Math.Clamp(workers, 1, 128);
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

    /// <summary>本任务线程数（1-128），可随时改；正在下载时修改在下次启动（暂停后继续/重启）生效。</summary>
    public int Workers
    {
        get => _workers;
        set
        {
            var v = Math.Clamp(value, 1, 128);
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
        }
    }

    /// <summary>优先级文本</summary>
    public string PriorityText => Priority switch
    {
        DownloadPriority.High => "高",
        DownloadPriority.Low => "低",
        _ => "普通"
    };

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
            // 记录速度历史
            if (double.TryParse(value?.Replace("▼ ", "").Replace(" MB/s", ""), out var mbps))
            {
                SpeedHistory.Add(mbps);
                if (SpeedHistory.Count > 60) SpeedHistory.RemoveAt(0); // 保留最近60个点
                OnProp(nameof(SpeedHistory));
                OnProp(nameof(SpeedChartData));
                OnProp(nameof(MaxSpeedInHistory));
            }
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

    /// <summary>暂停/继续按钮图标：暂停类状态显示"继续"▶，否则显示"暂停"⏸。</summary>
    public string PauseResumeGlyph =>
        State is TaskState.Paused or TaskState.Failed or TaskState.Added ? "\uE768" : "\uE769";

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
        Detail = total > 0 ? $"{Fmt(downloaded)} / {Fmt(total)}" : Fmt(downloaded);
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
                return $"{Progress:0}%";
            }
            return s == "等待中" ? "排队中" : s;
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
        _queue.TryEnqueue(() =>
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
    public void Resume() => DownloadManager.Enqueue(this);

    /// <summary>暂停（保留断点，可续传）。</summary>
    public void Pause()
    {
        Job?.Pause();
        Status = "暂停中…";
        IsRunning = false;
    }

    /// <summary>删除未完成的不完整文件（.dl-*.abdm.part）。</summary>
    public void DeleteParts()
    {
        if (Directory.Exists(OutDir))
        {
            foreach (var f in Directory.GetFiles(OutDir, FileName + ".dl-*"))
            {
                try { File.Delete(f); } catch { }
            }
        }
    }

    /// <summary>打开所在文件夹。</summary>
    public void OpenFolder()
    {
        var dir = OutDir.Length > 0 ? OutDir : TaoCatPaths.DownloadRoot();
        if (Directory.Exists(dir))
        {
            System.Diagnostics.Process.Start("explorer.exe", $"\"{dir}\"");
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

    /// <summary>是否设置了期望哈希值（决定校验结果要不要报「不匹配」）。</summary>
    public bool HasExpectedHash => !string.IsNullOrWhiteSpace(ExpectedHash);

    /// <summary>设置期望的哈希值（从外部粘贴）</summary>
    public void SetExpectedHash(string hash)
    {
        hash = hash?.Trim() ?? "";
        // 自动检测算法
        if (hash.Length == 32 && hash.All("0123456789abcdefABCDEF".Contains))
        {
            _hashAlgorithm = HashAlgorithmName.MD5;
        }
        else if (hash.Length == 64 && hash.All("0123456789abcdefABCDEF".Contains))
        {
            _hashAlgorithm = HashAlgorithmName.SHA256;
        }
        else if (hash.Length == 40 && hash.All("0123456789abcdefABCDEF".Contains))
        {
            _hashAlgorithm = HashAlgorithmName.SHA1;
        }
        else if (hash.Length == 128 && hash.All("0123456789abcdefABCDEF".Contains))
        {
            _hashAlgorithm = HashAlgorithmName.SHA512;
        }
        ExpectedHash = hash;
    }
    #endregion

    private void OnProgress(DownloadProgress u)
    {
        _queue.TryEnqueue(() =>
        {
            if (u.Percent >= 0)
            {
                Progress = u.Percent;
                var st = $"下载中 {u.Percent}%";
                if (Status != st) Status = st;
            }
            _downloadedBytes = u.DownloadedBytes;
            _totalBytes = u.TotalLength;
            OnProp(nameof(DownloadedBytes));
            OnProp(nameof(TotalBytes));
            OnProp(nameof(ProgressText));
            Speed = u.Speed > 0 ? $"▼ {u.Speed / 1e6:0.0} MB/s" : "";
            var total = u.TotalLength > 0 ? Fmt(u.TotalLength) : "?";
            var done = Fmt(u.DownloadedBytes);
            var detail = u.EtaSec > 0 && u.Speed > 0
                ? $"{done} / {total} · 剩余 {TimeSpan.FromSeconds(u.EtaSec):hh\\:mm\\:ss}"
                : $"{done} / {total}";
            if (Detail != detail) Detail = detail;
            UpdateParts();
        });
    }

    /// <summary>把引擎分段快照同步到 UI（供展开查看每段进度）。有变化的段才发通知。</summary>
    private void UpdateParts()
    {
        if (Job is null) return;
        var jobParts = Job.GetParts();
        if (Parts.Count != jobParts.Count)
        {
            Parts.Clear();
            foreach (var p in jobParts)
                Parts.Add(new PartInfo { From = p.From, To = p.To, Current = p.Current });
        }
        else
        {
            for (var i = 0; i < jobParts.Count; i++)
            {
                var p = Parts[i];
                var src = jobParts[i];
                if (p.From == src.From && p.To == src.To && p.Current == src.Current) continue;
                p.From = src.From;
                p.To = src.To;
                p.Current = src.Current;
                p.Refresh();
            }
        }
    }

    private void OnStatusChanged(DownloadJobStatus s)
    {
        _queue.TryEnqueue(() =>
        {
            switch (s)
            {
                case DownloadJobStatus.Finished:
                    Status = "已完成";
                    Progress = 100;
                    Speed = "";
                    Detail = $"已保存到 {DestPath}";
                    IsRunning = false;
                    DownloadManager.SaveTasks();
                    DownloadManager.OnTaskCompleted(this);
                    DownloadManager.AddToHistory(this);
                    DownloadManager.OnTaskEnded(this);
                    break;

                case DownloadJobStatus.Canceled c:
                    if (c.Error is OperationCanceledException)
                    {
                        Status = "已暂停";
                        Detail = _downloadedBytes > 0 ? $"{Fmt(_downloadedBytes)} · 断点已保留，可续传" : "";
                    }
                    else
                    {
                        Status = "失败";
                        Detail = Job?.LastError ?? c.Error.Message;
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
        if (bytes >= 1e9) return $"{bytes / 1e9:0.00} GB";
        if (bytes >= 1e6) return $"{bytes / 1e6:0.0} MB";
        if (bytes >= 1e3) return $"{bytes / 1e3:0.0} KB";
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
    public long Length => (To ?? 0) - From + 1;
    public long Downloaded => Current - From;
    public double Percent => Length > 0 ? Math.Clamp(Downloaded * 100.0 / Length, 0, 100) : 0;
    public bool IsCompleted => To.HasValue && Current >= To.Value + 1;
    public string Label => To.HasValue ? $"{From}–{To}" : $"{From}–?";
    public string PercentText => $"{Percent:0}%";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Current)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Downloaded)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Percent)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCompleted)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PercentText)));
    }
}
