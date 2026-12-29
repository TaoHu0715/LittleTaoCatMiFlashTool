// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using System.Text.Json;
using RomExtractor.Services;
using RomExtractor.AbDownload.Connection;
using RomExtractor.AbDownload.Destination;
using RomExtractor.AbDownload.DownloadItem;
using RomExtractor.AbDownload.Exceptions;
using RomExtractor.AbDownload.Part;
using RomExtractor.AbDownload.Utils;

namespace RomExtractor.AbDownload.DownloadItem.Http;

/// <summary>下载任务运行所需的宿主环境（对应原版 downloadManager 提供的能力）。</summary>
public interface IHttpJobHost
{
    EmptyFileCreator EmptyFileCreator { get; }
    SpeedLimiter GlobalSpeedLimiter { get; }
    bool AppendExtensionToIncompleteDownloads { get; }
    int DefaultThreadCount { get; }
    long MinPartSize { get; }
    int MaxDownloadRetryCount { get; }
    bool DynamicPartCreationMode { get; }
    bool UseServerLastModifiedTime { get; }

    /// <summary>探测改名时的输出文件名去重（宿主注入；未注入则原名返回）。
    /// Add() 的去重按 URL 名做，探测到的服务器文件名可能与别的任务撞车——不在这里去重，
    /// 两个任务会写进同一个输出文件、完成时互相删除对方的成品。</summary>
    string DedupOutputName(string folder, string name, long selfId);

    /// <summary>当前生效的下载客户端（代理设置变化后宿主会换新实例，job 每次取值都应拿最新的）。</summary>
    HttpDownloaderClient Client { get; }
}

/// <summary>
/// HTTP 下载任务（忠实移植自原版 downloaditem/http/HttpDownloadJob.kt）。
/// 负责：探测服务器 → 建段 → 准备目标文件 → 并发下载（含动态拆分/重试） → 完成改名。
/// 纯逻辑，不绑定 UI；通过事件向外汇报。
/// </summary>
public sealed class HttpDownloadJob
{
    public HttpDownloadItem DownloadItem { get; }
    private readonly IHttpJobHost _host;

    /// <summary>
    /// 每次都从宿主取当前 client，不存构造时的快照：UpdateProxy 重建客户端后，
    /// 旧 HttpClient 已不再被管理器引用，job 若还握着旧实例就会 ObjectDisposedException。
    /// </summary>
    private HttpDownloaderClient Client => _host.Client;

    private readonly List<RangedPart> _parts = new();
    private SimpleDownloadDestination? _destination;
    private string? _incompleteFilePath; // destination 创建时缓存的精确 .part 路径（改名后仍可命中）

    private bool? _supportsConcurrent;
    private long? _serverLastModified;

    private volatile bool _strictDownload = true;
    private int _failedDownloadTries;
    private long _downloadedSizeBeforeRetry;

    /// <summary>用户暂停意图（粘性）：Pause 置位、用户 Resume 清位。
    /// 自动重试 RetryAsync 的延迟窗口内 IsDownloadActive 为 false，若无此标志，
    /// 用户在窗口里点的暂停会被随后的自动重启静默撤销（任务又开始下载）。</summary>
    private volatile bool _pauseRequested;

    private readonly object _partSplitLock = new();
    private readonly object _partListLock = new();
    private readonly object _partsStateIoLock = new(); // 串行化断点文件读写，避免 Pause 与后台收尾并发写冲突
    private readonly Dictionary<long, HttpPartDownloader> _partDownloaders = new();
    private readonly SpeedLimiter _jobThrottler = new();
    private readonly TransferRateMeter _rateMeter = new(1.5);

    private CancellationTokenSource? _activeCts;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    public bool IsDownloadActive { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>进度：0-100。totalLength &lt;= 0 时为 -1。</summary>
    public event Action<int>? ProgressChanged;

    /// <summary>详细进度（含速度/ETA）。</summary>
    public event Action<DownloadProgress>? Progress;

    /// <summary>探测到服务器文件名后触发（下载未开始时）。</summary>
    public event Action<string>? FileNameDetected;
    /// <summary>状态变化（Downloading/PreparingFile/Retrying/Canceled/Idle/Finished）。</summary>
    public event Action<DownloadJobStatus>? StatusChanged;

    public HttpDownloadJob(HttpDownloadItem downloadItem, IHttpJobHost host)
    {
        DownloadItem = downloadItem;
        _host = host;
        _jobThrottler.BytesPerSecond(DownloadItem.SpeedLimit);
    }

    public IReadOnlyList<RangedPart> GetParts()
    {
        lock (_partListLock) return _parts.ToList();
    }

    public long GetDownloadedSize()
    {
        lock (_partListLock) return _parts.Sum(p => p.HowMuchProceed());
    }

    public int GetPercent()
    {
        var total = DownloadItem.ContentLength;
        if (total <= 0) return -1;
        return (int)Math.Clamp(GetDownloadedSize() * 100 / total, 0, 100);
    }

    private void InitializeDestination()
    {
        if (_destination is not null) return; // 暂停/继续复用同一目标，避免重复打开句柄
        var outFile = Path.Combine(DownloadItem.Folder, DownloadItem.Name);
        _destination = new SimpleDownloadDestination(
            outFile, _host.EmptyFileCreator,
            _host.AppendExtensionToIncompleteDownloads, DownloadItem.Id);
        // 缓存精确 .part 路径：探测改名（Name 变化）后，停稳清理仍需命中最初创建的那个文件
        _incompleteFilePath ??= _destination.IncompleteFile;
    }

    // ==================== 生命周期 ====================

    /// <summary>重置（对齐原版 reset）。</summary>
    public void Reset()
    {
        Pause();
        ClearPartDownloaderList();
        lock (_partListLock) _parts.Clear();
        DownloadItem.ContentLength = IDownloadItem.LengthUnknown;
        DownloadItem.ServerETag = null;
        DownloadItem.Status = DownloadStatus.Added;
        _strictDownload = true;
        _downloadedSizeBeforeRetry = 0;
        // 注意：这里不删 .part —— Pause 只发停止信号，parts 后台还在写，句柄未释放时
        // File.Delete 会静默失败。.part 删除由 DownloadTask.DeleteIncomplete 在停稳后做。
        _destination = null;
        DeletePartsStateFile();
    }

    /// <summary>精确的不完整文件（.part）路径。优先用 destination 创建时缓存的路径（改名后仍命中），
    /// 无 destination 时按 OutputFile+id 构造。供外部在引擎停稳后清理。</summary>
    public string GetIncompleteFilePath() =>
        _incompleteFilePath
        ?? _destination?.IncompleteFile
        ?? IncompleteFileUtil.AddIncompleteIndicator(
            Path.Combine(DownloadItem.Folder, DownloadItem.Name), DownloadItem.Id);

    /// <summary>开始/恢复下载（对齐原版 resume）。用户/队列主动恢复，重试计数清零。</summary>
    public Task ResumeAsync()
    {
        _pauseRequested = false; // 用户主动恢复：解除粘性暂停意图
        return ResumeCoreAsync(resetRetryState: true);
    }

    private async Task ResumeCoreAsync(bool resetRetryState)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (resetRetryState)
            {
                // 只有主动恢复才清零重试计数；自动重试路径若也清零，
                // _failedDownloadTries 永远到不了 MaxDownloadRetryCount → 每秒无限重试
                _failedDownloadTries = 0;
                _downloadedSizeBeforeRetry = 0;
            }
            await ResumeInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task ResumeInternalAsync()
    {
        if (IsDownloadActive) { AbLog.W("job.ResumeInternal", "已激活，跳过本次"); return; }
        IsDownloadActive = true;
        LastError = null;

        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;

        try
        {
            InitializeDestination();
            await StopAllPartsAsync().ConfigureAwait(false);
            if (_parts.Count == 0) LoadPartState();

            if (_parts.Count > 0 && _parts.All(p => p.IsCompleted))
            {
                AbLog.I("job.ResumeInternal", "所有分段已完成，直接收尾");
                OnDownloadFinished();
                return;
            }

            await FetchDownloadInfoAndValidateAsync(ct).ConfigureAwait(false);
            CreatePartsIfNotCreated();
            _supportsConcurrent = _parts.Count >= 2 ? true : null;

            await PrepareDestinationAsync(ct).ConfigureAwait(false);
            CreatePartDownloaderList();

            DownloadItem.Status = DownloadStatus.Downloading;
            StatusChanged?.Invoke(new DownloadJobStatus.Resuming());

            await DownloadAllPartsAsync(ct).ConfigureAwait(false);

            if (GetParts().All(p => p.IsCompleted))
            {
                OnDownloadFinished();
            }
            else if (ct.IsCancellationRequested)
            {
                AbLog.W("job.ResumeInternal", "被取消（暂停），保存断点");
                await StopAllPartsAsync().ConfigureAwait(false);
                SavePartsState();
                StatusChanged?.Invoke(new DownloadJobStatus.Canceled(new OperationCanceledException()));
            }
            else
            {
                LastError = "部分分段未能完成";
                AbLog.E("job.ResumeInternal", LastError);
                StatusChanged?.Invoke(new DownloadJobStatus.Canceled(new Exception(LastError)));
            }
        }
        catch (OperationCanceledException)
        {
            AbLog.W("job.ResumeInternal", "取消异常（暂停），保存断点");
            await StopAllPartsAsync().ConfigureAwait(false);
            SavePartsState();
            StatusChanged?.Invoke(new DownloadJobStatus.Canceled(new OperationCanceledException()));
        }
        catch (Exception e)
        {
            AbLog.E("job.ResumeInternal 异常", e.ToString());
            if (e is DownloadValidationException ve && ve.IsCritical())
            {
                LastError = e.Message;
                StatusChanged?.Invoke(new DownloadJobStatus.Canceled(e));
            }
            else
            {
                DownloadFailedRetryOrPause(e, isInFirstResume: true, ct);
            }
        }
        finally
        {
            IsDownloadActive = false;
        }
    }

    /// <summary>分段状态持久化文件（固定文件名，与 name 无关，避免探测改名后路径不一致）。</summary>
    private string? PartsStatePath
    {
        get
        {
            var folder = DownloadItem.Folder;
            if (string.IsNullOrEmpty(folder)) return null;
            return Path.Combine(folder, $".abdm-part-{DownloadItem.Id}.json");
        }
    }

    private sealed record PartRecord(long From, long? To, long Current);

    /// <summary>从磁盘恢复分段进度（跨重启断点续传）。</summary>
    private void LoadPartState()
    {
        lock (_partListLock)
        {
            _parts.Clear();
            try
            {
                var path = PartsStatePath;
                if (path is null || !File.Exists(path)) return;
                List<PartRecord>? list;
                lock (_partsStateIoLock)
                    list = JsonSerializer.Deserialize<List<PartRecord>>(File.ReadAllText(path));
                if (list is null) return;
                foreach (var r in list)
                {
                    // 已完成的段也恢复（Current == To+1），全部完成时 ResumeInternal 直接走收尾改名，
                    // 不再整包重下
                    _parts.Add(new RangedPart(r.From, r.To, r.Current));
                }
            }
            catch (Exception e)
            {
                AbLog.E("job.LoadParts", e.Message);
                _parts.Clear();
            }
            if (_parts.Count > 0)
                AbLog.I("job.LoadParts", $"恢复 {_parts.Count} 段，已下载={_parts.Sum(p => p.HowMuchProceed())} 字节");
        }
    }

    /// <summary>保存分段进度到磁盘（暂停时调用）。已完成段一并保存：
    /// 若暂停瞬间所有段恰好完成而把状态写成空数组，下次恢复会从 0 整包重下。</summary>
    private void SavePartsState()
    {
        try
        {
            var path = PartsStatePath;
            if (path is null) return;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            List<RangedPart> parts;
            lock (_partListLock) parts = _parts.ToList();
            var records = parts
                .Select(p => new PartRecord(p.From, p.To, p.Current))
                .ToList();
            // 串行 + 原子写：先写临时文件再替换，避免并发写冲突与半写文件
            var json = JsonSerializer.Serialize(records);
            lock (_partsStateIoLock)
            {
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, path, overwrite: true);
            }
            AbLog.I("job.SaveParts", $"已保存 {records.Count} 段，已下载={records.Sum(r => r.Current - r.From)} 字节");
        }
        catch (Exception e) { AbLog.E("job.SaveParts", e.Message); }
    }

    /// <summary>删除分段状态文件（完成/重置时）。</summary>
    private void DeletePartsStateFile()
    {
        try
        {
            var path = PartsStatePath;
            if (path is null) return;
            lock (_partsStateIoLock)
                if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private void OnDownloadFinished()
    {
        try
        {
            // 盲段回写最终长度
            if (DownloadItem.ContentLength == IDownloadItem.LengthUnknown)
            {
                var parts = GetParts();
                if (parts.Count == 1) DownloadItem.ContentLength = parts[0].HowMuchProceed();
            }

            var lastModified = _serverLastModified;
            if (_host.UseServerLastModifiedTime && lastModified is { } lm)
                _destination?.SetLastModified(lm);

            // 改名成"已完成"前强制刷盘：所有分段数据此刻还在 OS 写缓存里，
            // 不 Flush 就改名+持久化任务状态，断电/崩溃会留下"已完成"标记的截断文件
            _destination?.Flush();
            _destination?.OnAllPartsCompleted();
            DeletePartsStateFile(); // 完成，删除断点状态
            DownloadItem.Status = DownloadStatus.Completed;
            DownloadItem.CompleteTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ProgressChanged?.Invoke(100);
            StatusChanged?.Invoke(new DownloadJobStatus.Finished());
        }
        catch (Exception e)
        {
            LastError = e.Message;
            StatusChanged?.Invoke(new DownloadJobStatus.Canceled(e));
        }
    }

    /// <summary>暂停（对齐原版 pause）。立即返回，不阻塞调用线程。</summary>
    public void Pause()
    {
        AbLog.W("job.Pause", $"id={DownloadItem.Id} name={DownloadItem.Name}");
        _pauseRequested = true; // 先立暂停意图，挡住自动重试在延迟窗口内的自行重启
        try { _activeCts?.Cancel(); } catch { }
        StopAllParts(); // 只发停止信号，parts 在后台退出
        SavePartsState(); // 立即保存分段进度（跨重启续传）
        DownloadItem.Status = DownloadStatus.Paused;
    }

    // ==================== 探测 ====================

    private async Task FetchDownloadInfoAndValidateAsync(CancellationToken ct)
    {
        var response = await Client.TestAsync(DownloadItem, ct).ConfigureAwait(false);
        if (!response.IsSuccessFul)
        {
            var hint = response.StatusCode is 401 or 403 or 404
                ? "（链接可能已失效/过期，或需要登录、Referer、更换 UA）"
                : "";
            AbLog.E("job.FetchInfo",
                $"探测失败 HTTP {response.StatusCode} {response.Message} | url={DownloadItem.Link}");
            throw new UnSuccessfulResponseException(response.StatusCode, $"{response.Message}{hint} | {DownloadItem.Link}");
        }

        ApplyDetectedFileName(response.FileName);

        if (_supportsConcurrent == true && !response.ResumeSupport)
            throw new ServerResumeSupportChangeException();

        _supportsConcurrent = response.ResumeSupport;
        _serverLastModified = SafeLastModified(response.LastModified);

        if (response.IsWebPage)
        {
            if (DownloadItem.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                _strictDownload = false;
                _supportsConcurrent = false;
                DownloadItem.ContentLength = IDownloadItem.LengthUnknown;
                DownloadItem.ServerETag = null;
            }
            else
            {
                throw new FileChangedException.GotAWebPage();
            }
        }

        var totalLength = response.TotalLength;
        var oldETag = DownloadItem.ServerETag;
        var newETag = response.Etag;

        if (DownloadItem.ContentLength == IDownloadItem.LengthUnknown)
        {
            DownloadItem.ContentLength = totalLength ?? IDownloadItem.LengthUnknown;
            DownloadItem.ServerETag = newETag;
        }
        else
        {
            if (totalLength != DownloadItem.ContentLength)
                throw new FileChangedException.LengthChangedException(DownloadItem.ContentLength, totalLength ?? -1);
            if (oldETag is not null && newETag is not null && oldETag != newETag)
                throw new FileChangedException.ETagChangedException(oldETag, newETag);
        }
    }

    private static long? SafeLastModified(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        try { return TimeUtil.ConvertLastModifiedHeaderToTimestamp(header); }
        catch { return null; }
    }

    /// <summary>探测到更准确的文件名时更新条目名（此时尚未准备目标文件，安全）。</summary>
    private void ApplyDetectedFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(clean)) return;
        if (string.Equals(clean, DownloadItem.Name, StringComparison.OrdinalIgnoreCase)) return;
        // 服务器名也要走去重：Add() 只按 URL 名去重过，两任务服务器名撞车会写同一输出文件
        clean = _host.DedupOutputName(DownloadItem.Folder, clean, DownloadItem.Id);
        if (string.Equals(clean, DownloadItem.Name, StringComparison.OrdinalIgnoreCase)) return;
        DownloadItem.Name = clean;
        _destination = null; // 目标文件改名，需重建
        InitializeDestination();
        FileNameDetected?.Invoke(clean);
    }

    // ==================== 建段 ====================

    private void CreatePartsIfNotCreated()
    {
        lock (_partListLock)
        {
            if (_parts.Count > 0)
            {
                // 断点段布局必须与本次探测的总长一致；不一致说明恢复的断点不是本任务的
                // （如跨会话 id 撞上遗留断点文件），照旧下载会写出超总长的幽灵数据且永不完成
                var total = DownloadItem.ContentLength;
                if (total > 0 && _parts.Any(p => p.From >= total || ((p.To ?? total - 1) + 1) > total))
                {
                    AbLog.W("job.CreateParts",
                        $"分段布局与总长不符（总长={total}，段数={_parts.Count}），放弃旧断点重建分段");
                    _parts.Clear();
                }
                else
                {
                    return;
                }
            }

            if (DownloadItem.ContentLength == IDownloadItem.LengthUnknown)
            {
                _parts.Add(new RangedPart(0, null, 0));
            }
            else if (DownloadItem.ContentLength == 0)
            {
                // 0 字节空文件：不建任何段（Split 不接受 size=0），空段列表会让
                // 下载循环的 All(IsCompleted) 立即为真 → 直接走收尾改名出空文件
            }
            else if (_supportsConcurrent == true)
            {
                var ranges = SplitToRange.Split(DownloadItem.ContentLength, _host.MinPartSize, GetRequestedPartitionCount());
                foreach (var (from, to) in ranges)
                    _parts.Add(new RangedPart(from, to, from));
            }
            else
            {
                var to = DownloadItem.ContentLength - 1;
                _parts.Add(new RangedPart(0, to >= 0 ? to : null, 0));
            }
        }
    }

    private int GetRequestedPartitionCount() =>
        Math.Max(1, DownloadItem.PreferredConnectionCount ?? _host.DefaultThreadCount);

    // ==================== 目标文件 ====================

    private async Task PrepareDestinationAsync(CancellationToken ct)
    {
        if (_destination is null) return;
        _destination.OutputSize = _strictDownload && _supportsConcurrent != false
            ? DownloadItem.ContentLength
            : IDownloadItem.LengthUnknown;

        StatusChanged?.Invoke(new DownloadJobStatus.PreparingFile(0));

        if (!await _destination.IsDownloadedPartsValid().ConfigureAwait(false))
        {
            // 仅当 .dl 断点文件不存在（如被用户删除）时才重置分段进度，否则保留 Current 继续下载
            if (!File.Exists(_destination.IncompleteFile))
                lock (_partListLock) foreach (var p in _parts) p.ResetCurrent();
        }

        await _destination.PrepareFile(p => StatusChanged?.Invoke(new DownloadJobStatus.PreparingFile(p)))
            .ConfigureAwait(false);
    }

    // ==================== 并发下载 ====================

    private void CreatePartDownloaderList()
    {
        lock (_partListLock)
        {
            foreach (var part in _parts) GetOrCreatePartDownloader(part);
        }
    }

    private void ClearPartDownloaderList()
    {
        lock (_partListLock)
        {
            foreach (var part in _parts) DestroyPartDownloader(part);
        }
    }

    private HttpPartDownloader GetOrCreatePartDownloader(RangedPart part)
    {
        lock (_partDownloaders)
        {
            if (_partDownloaders.TryGetValue(part.From, out var existing)) return existing;

            var dest = _destination!;
            var dl = new HttpPartDownloader(
                DownloadItem,
                () => dest.GetWriterFor(part),
                part,
                () => Client,
                new List<SpeedLimiter> { _host.GlobalSpeedLimiter, _jobThrottler },
                _strictDownload,
                _partSplitLock);

            dl.OnTooManyErrors = e => OnPartHaveToManyError(e);
            part.StatusChanged += status => OnPartStatusChanged(dl, status);

            _partDownloaders[part.From] = dl;
            return dl;
        }
    }

    private void DestroyPartDownloader(RangedPart part)
    {
        lock (_partDownloaders) _partDownloaders.Remove(part.From);
    }

    private Task DownloadAllPartsAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource();
        // 保存注册句柄并在收尾时释放：不 Dispose 会随每次下载泄漏一个回调注册
        var reg = ct.Register(() => tcs.TrySetResult());

        void Check()
        {
            if (GetParts().All(p => p.IsCompleted)) tcs.TrySetResult();
        }

        BeginDownloadParts();
        Check();

        // 周期检查（应对动态拆分新增的段）+ 速度计算
        var rateClock = System.Diagnostics.Stopwatch.StartNew();
        _rateMeter.Reset();
        // The OS timer is not real-time; 16 ms is the closest stable cadence
        // without burning a core on Windows when 512 workers are active.
        const int PollMilliseconds = 16;
        const double SmoothingSeconds = 1.2;
        var lastSampleSeconds = 0.0;
        var smoothedSpeed = 0.0;
        var callbackBusy = 0;
        var timer = new System.Threading.Timer(_ =>
        {
            if (Interlocked.Exchange(ref callbackBusy, 1) != 0) return;
            try
            {
                if (ct.IsCancellationRequested) { tcs.TrySetResult(); return; }

                // 僵尸连接看门狗：30 秒没有任何字节流动的活跃分段 → 踢掉（Stop 会取消其 ReadAsync
                // 并释放槽位），下一轮 BeginDownloadParts 自动重连。
                List<HttpPartDownloader> stalled;
                lock (_partDownloaders)
                    stalled = _partDownloaders.Values.Where(d => d.Active && d.Stalled(30_000)).ToList();
                foreach (var d in stalled)
                {
                    AbLog.W("job.Watchdog", $"分段 from={d.Part.From} 停滞超过 30 秒（僵尸连接），断开重连");
                    d.Stop();
                }

                BeginDownloadParts();
                var nowBytes = GetDownloadedSize();
                var sampleSeconds = rateClock.Elapsed.TotalSeconds;
                var sampledSpeed = _rateMeter.Update(sampleSeconds, nowBytes);
                var sampleDt = Math.Max(0, sampleSeconds - lastSampleSeconds);
                if (sampleDt > 0)
                {
                    var smoothing = 1 - Math.Exp(-sampleDt / SmoothingSeconds);
                    smoothedSpeed += smoothing * (sampledSpeed - smoothedSpeed);
                }
                lastSampleSeconds = sampleSeconds;
                if (Math.Abs(smoothedSpeed) < 1 && sampledSpeed == 0) smoothedSpeed = 0;
                var speed = smoothedSpeed;
                var total = DownloadItem.ContentLength;
                var eta = speed > 1 && total > 0 ? (total - nowBytes) / speed : 0;
                var percent = GetPercent();
                ProgressChanged?.Invoke(percent);
                Progress?.Invoke(new DownloadProgress(percent, nowBytes, total, speed, eta));
                Check();
            }
            finally
            {
                Volatile.Write(ref callbackBusy, 0);
            }
        }, null, PollMilliseconds, PollMilliseconds);

        return tcs.Task.ContinueWith(t =>
        {
            timer.Dispose();
            reg.Dispose();
            StopAllParts();
        });
    }

    private void BeginDownloadParts()
    {
        int toCreate;
        List<RangedPart> inactive;
        lock (_partDownloaders)
        {
            var activeCount = _partDownloaders.Values.Count(d => d.Active);
            var requested = GetRequestedPartitionCount();
            toCreate = requested - activeCount;
            inactive = GetParts().Where(p => !p.IsCompleted &&
                !(_partDownloaders.TryGetValue(p.From, out var d) && d.Active)).ToList();
            if (toCreate > 0)
                AbLog.I("job.BeginParts", $"active={activeCount} requested={requested} toCreate={toCreate}");
        }

        for (var i = 0; i < toCreate; i++)
        {
            HttpPartDownloader? dl = null;
            RangedPart? newPart = null;

            // 优先未激活的既有段
            lock (_partDownloaders)
            {
                var candidate = inactive.FirstOrDefault(p => !p.IsCompleted &&
                    !(_partDownloaders.TryGetValue(p.From, out var d) && d.Active));
                if (candidate is not null)
                {
                    inactive.Remove(candidate);
                    dl = GetOrCreatePartDownloader(candidate);
                }
                else if (_supportsConcurrent == true && _host.DynamicPartCreationMode
                         && _parts.Count < GetRequestedPartitionCount() * 4)
                {
                    // 动态拆分最大的可拆段（段数上限 4×线程数，防止慢源下拆出海量碎段撑爆 UI）
                    var biggest = _partDownloaders.Values
                        .Where(d => d.CanBeSplit())
                        .OrderByDescending(d => d.Part.RemainingLength ?? 0)
                        .FirstOrDefault();
                    if (biggest is not null)
                    {
                        var split = biggest.SplitPart();
                        if (split is not null)
                        {
                            newPart = split;
                            lock (_partListLock)
                            {
                                _parts.Add(split);
                                _parts.Sort((a, b) => a.From.CompareTo(b.From));
                            }
                            dl = GetOrCreatePartDownloader(split);
                        }
                        else
                        {
                        }
                    }
                    else
                    {
                    }
                }
            }

            if (dl is null) break;
            if (dl.Part.IsCompleted) continue;
            dl.Start();
        }
    }

    private void StopAllParts()
    {
        List<HttpPartDownloader> list;
        lock (_partDownloaders) list = _partDownloaders.Values.ToList();
        foreach (var d in list) d.Stop();
    }

    private async Task StopAllPartsAsync()
    {
        List<HttpPartDownloader> list;
        lock (_partDownloaders) list = _partDownloaders.Values.ToList();
        foreach (var d in list) d.Stop();
        foreach (var d in list)
        {
            try { await d.JoinAsync().ConfigureAwait(false); } catch { }
        }
    }

    // ==================== 段状态回调 ====================

    private void OnPartStatusChanged(HttpPartDownloader partDownloader, PartDownloadStatus status)
    {
        switch (status)
        {
            case PartDownloadStatus.Canceled:
                _destination?.OnPartCancelled(partDownloader.Part);
                break;
            case PartDownloadStatus.Completed:
                _destination?.OnPartCancelled(partDownloader.Part);
                break;
        }
    }

    private void OnPartHaveToManyError(Exception throwable)
    {
        if (throwable is DownloadValidationException ve && ve.IsCritical())
        {
            Pause();
            return;
        }
        List<HttpPartDownloader> active;
        lock (_partDownloaders) active = _partDownloaders.Values.Where(d => d.Active).ToList();
        if (active.Count > 0 && active.All(d => d.Injured()))
        {
            DownloadFailedRetryOrPause(throwable, isInFirstResume: false, _activeCts?.Token ?? CancellationToken.None);
        }
    }

    // ==================== 重试 ====================

    private void DownloadFailedRetryOrPause(Exception e, bool isInFirstResume, CancellationToken ct)
    {
        if (isInFirstResume && _failedDownloadTries == 0)
        {
            // ObjectDisposedException 意味着底层资源已被释放，重试不可能自愈，与网络错误一样快速失败
            if (ExceptionUtils.IsNetworkError(e) || ExceptionUtils.IsResponseError(e) || e is ObjectDisposedException)
            {
                LastError = e.Message;
                // 首探失败前没有任何状态事件（任务还在「等待中」）：必须补发 Canceled，
                // 否则 UI 收不到结束信号、永远显示「等待中」——Pause 只停引擎不发事件
                StatusChanged?.Invoke(new DownloadJobStatus.Canceled(e));
                Pause();
                return;
            }
        }
        if (e is DownloadValidationException ve && ve.IsCritical())
        {
            LastError = e.Message;
            StatusChanged?.Invoke(new DownloadJobStatus.Canceled(e));
            Pause();
            return;
        }

        var downloadedSize = GetDownloadedSize();
        if (downloadedSize > _downloadedSizeBeforeRetry) _failedDownloadTries = 0;
        else _failedDownloadTries++;
        _downloadedSizeBeforeRetry = downloadedSize;

        var retriedCount = Math.Max(0, _failedDownloadTries - 1);
        if (retriedCount < _host.MaxDownloadRetryCount)
        {
            _ = RetryAsync(isInFirstResume);
        }
        else
        {
            LastError = e.Message;
            StatusChanged?.Invoke(new DownloadJobStatus.Canceled(new TooManyErrorException(e)));
        }
    }

    private async Task RetryAsync(bool isInFirstResume)
    {
        try
        {
            StatusChanged?.Invoke(new DownloadJobStatus.Retrying(PartDownloaderConst.RetryDelay));
            await StopAllPartsAsync().ConfigureAwait(false);
            await Task.Delay((int)PartDownloaderConst.RetryDelay).ConfigureAwait(false);
            IsDownloadActive = false;
            // 延迟期间用户点过暂停：不再自行重启（否则暂停被静默撤销），按已暂停收敛
            if (_pauseRequested)
            {
                AbLog.I("job.Retry", "重试延迟期间收到暂停请求，放弃自动重启");
                DownloadItem.Status = DownloadStatus.Paused;
                StatusChanged?.Invoke(new DownloadJobStatus.Canceled(new OperationCanceledException()));
                return;
            }
            // 自动重试不清重试计数，保证 _failedDownloadTries 能累加到 MaxDownloadRetryCount 上限
            await ResumeCoreAsync(resetRetryState: false).ConfigureAwait(false);
        }
        catch { }
    }

    /// <summary>运行时修改线程数（对齐原版 onPreferredConnectionCountChanged）。</summary>
    public void OnPreferredConnectionCountChanged()
    {
        if (!IsDownloadActive) return;

        var requested = GetRequestedPartitionCount();
        List<HttpPartDownloader> excess;
        lock (_partDownloaders)
        {
            var active = _partDownloaders.Values
                .Where(d => d.Active)
                // 优先停掉后面拆出来的段，尽量保留靠前的基础分段。
                .OrderByDescending(d => d.Part.From)
                .ToList();
            excess = active.Skip(requested).ToList();
        }

        if (excess.Count > 0)
        {
            AbLog.I("job.Connections",
                $"线程数调整为 {requested}，停止多余连接 {excess.Count} 个");
            foreach (var downloader in excess) downloader.Stop();
        }

        // 增加线程时立即补足；减少线程时等待被 Stop 的连接退出，
        // 后续 500ms 看门狗会再次调用 BeginDownloadParts，不会超额重启。
        BeginDownloadParts();
    }

    public void ApplySpeedLimit() => _jobThrottler.BytesPerSecond(DownloadItem.SpeedLimit);
}

/// <summary>详细进度载荷。</summary>
public readonly record struct DownloadProgress(
    int Percent, long DownloadedBytes, long TotalLength, double Speed, double EtaSec);
