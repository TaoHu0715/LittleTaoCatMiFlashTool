using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>
/// fastboot 输出阶段行 → 刷写进度快照（推送/写入、字节数、估算速率、当前分区刷写量）。
///
/// 优先使用 MeowArch 控制台进度和旧版补丁的真实字节/百分比；兼容 stock 阶段行。
/// sparse 的条表示当前传输块（逐块归零），字节数按分区累计。缺少实时数据时，
/// 历史速率估算会明确标注；传输 100% 不代表设备写入成功，最终结果由回执和退出码决定。
///
/// 线程模型：OnLine/BeginFile/SetKnownTotal/End 会被 stdout/stderr 两个泵线程并发调用，
/// 内部加锁；Updated 事件在锁内触发，处理器必须是非阻塞的（UI 侧一律 TryEnqueue）。
/// </summary>
public sealed class FastbootProgress
{
    public sealed record Snapshot(
        double Percent,       // 0..100；总量未知、也无任何完成段时为 -1
        string Phase,         // 「推送 boot」「写入 boot」「擦除 x」「完成」「失败」…
        string? Partition,    // 当前分区名
        long SentBytes,       // 已完成推送字节（不含当前段估算）
        long TotalBytes,      // 已知总量（预扫/清单）；未知时为动态下限
        double? RateBps,      // 标定速率 b/s（未标定为 null）
        bool Finished,
        bool Failed,
        double PartPercent,   // 当前分区已刷写百分比 0..100；擦除等无字节语义阶段为 -1
        long PartSentBytes,   // 当前分区已推送字节（含当前段估算，钳到总量内）
        long PartTotalBytes,  // 当前分区已知总量（sparse 按分块动态累加；0=未知）
        bool IsEstimated = false);

    // fastboot 36 的实际输出格式（见平台工具二进制字符串表）：
    //   Sending 'system' (65536 KB)...
    //   Sending sparse 'super' 2/4 (262144 KB)...
    //   Writing 'system'...
    //   Erasing 'userdata'... / Creating 'foo'... / Deleting 'foo'...
    //   OKAY [  1.234s] / FAILED (remote: '...') / Finished. Total time: 1.234s
    private static readonly Regex RxSend = new(@"^Sending '([^']+)' \((\d+) KB\)", RegexOptions.Compiled);
    private static readonly Regex RxSparse = new(@"^Sending sparse '([^']+)' (\d+)/(\d+) \((\d+) KB\)", RegexOptions.Compiled);
    private static readonly Regex RxWriting = new(@"^Writing '([^']+)'", RegexOptions.Compiled);
    private static readonly Regex RxErasing = new(@"^Erasing '([^']+)'", RegexOptions.Compiled);
    private static readonly Regex RxMisc = new(@"^(?:Creating|Deleting|Resizing) '([^']+)'", RegexOptions.Compiled);

    // 修改版 fastboot（35.0.2-eng，自带进度补丁）的实时进度行——\r 就地刷新，
    // 读行拆分后每帧一行。真字节 + 真百分比 + 真速度（实测格式，2026-10-31 真机日志验证）：
    //   boot_a: 3.5 MB/96.0 MB (3.6%) [raw] 34.65 MB/s
    //   super: 1.2 GB/8.0 GB (15.0%) [sparse] 45.67 MB/s
    private static readonly Regex RxProgress = new(
        @"^([^:\s][^:]*): ([0-9.]+) (KB|MB|GB)/([0-9.]+) (KB|MB|GB) \(([0-9.]+)%\) \[(sparse|raw)\] ([0-9.]+) MB/s$",
        RegexOptions.Compiled);

    // MeowArch 36: Sending [sparse] 'boot' ... [###>---]  50%  4.0 MiB/8.0 MiB 15.0 MiB/s ETA 0:00
    private static readonly Regex RxMeowProgress = new(
        @"\[[#>\-= ]+\]\s+(?<pct>\d+(?:\.\d+)?)%\s+(?<sent>\d+(?:\.\d+)?)\s*(?<su>B|KiB|MiB|GiB|TiB)/\s*(?<total>\d+(?:\.\d+)?)\s*(?<tu>B|KiB|MiB|GiB|TiB)(?:\s+(?<rate>\d+(?:\.\d+)?)\s*(?<ru>B|KiB|MiB|GiB|TiB)/s)?",
        RegexOptions.Compiled);
    private static readonly Regex RxOkay = new(@"(?:^|\s)OKAY(?:\s|\[|$)(?:\s*\[\s*(?<seconds>\d+(?:\.\d+)?)s\])?", RegexOptions.Compiled);
    private static readonly Regex RxFailed = new(@"(?:^|\s)FAILED(?:\s|$)|^fastboot:\s*error", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RxAnsi = new(@"\x1b\[[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)", RegexOptions.Compiled);

    private static double UnitMult(string u) => u switch
    {
        "B" => 1,
        "KB" or "KiB" => 1024,
        "GB" or "GiB" => 1073741824,
        "TiB" => 1099511627776,
        _ => 1024 * 1024,
    };

    private readonly object _lock = new();
    private readonly Stopwatch _segWatch = new(); // 当前推送段计时（速率估算用）

    private long _totalBytes;   // 预扫/清单总量；0 = 未知
    private long _floorBytes;   // 未知总量时的动态下限（只增不减）
    private long _doneBytes;    // 已完成推送字节
    private long _sendBytes;    // 当前段字节数
    private string? _part;
    private string _phase = "init"; // init/send/write/erase/misc/donepart
    private int _sparseIdx, _sparseCount;
    private bool _sending;
    private bool _finished, _failed;
    private double? _rate;
    private bool _rateReal;     // true = 速率来自本连接的实测段（OKAY 标定/累计均值），false = 纯估算
    private double _sentElapsed; // 累计推送段耗时（秒）：排除写入/擦除间隙，用于真实平均速度
    private double _shown;      // 显示过的最大百分比（单调不回退）

    // 当前分区维度（"某个分区刷写了多少"）：基准 = 本分区开始时的 _doneBytes
    private long _partBase;
    private long _partTotal;    // 当前分区已知总量；0 = 未知
    private double _partShown;  // 分区内显示过的最大百分比（单调，防估算抖动回退）
    private long _partAnnounced; // sparse 已宣布的分块字节累计（预估分区总量用）
    private long? _realSent;    // 修改版 fastboot 进度行的真已传字节
    private long? _realTotal;   // 修改版 fastboot 进度行的真总量字节
    private double? _barPct;    // 进度条跟随值：进度行的 (x%)——sparse=本块下载进度（每块重跑 0→100），raw=整镜像进度
    private bool _segmentAnnounced; // 同一 Sending 前缀随控制台重绘重复出现，只能入账一次
    private long _failedInFlight;

    /// <summary>进度快照更新（锁内触发，处理器只做 TryEnqueue 之类非阻塞操作）。</summary>
    public event Action<Snapshot>? Updated;

    /// <summary>设置已知总量（线刷包预扫 / 批量刷写清单）。只增不减，可多次调用。</summary>
    public void SetKnownTotal(long bytes)
    {
        if (bytes <= 0) return;
        lock (_lock)
        {
            if (bytes <= _totalBytes) return;
            _totalBytes = bytes;
            RaiseLocked();
        }
    }

    /// <summary>即将开始刷某个镜像（批量入口在拉起 fastboot 前调用，比等 Sending 行更早出进度）。</summary>
    public void BeginFile(string partition, long bytes)
    {
        lock (_lock)
        {
            _part = partition;
            _phase = "send";
            _sendBytes = Math.Max(0, bytes);
            _sparseIdx = _sparseCount = 0;
            _segmentAnnounced = false;
            _sending = true;
            _segWatch.Restart();
            BeginPartLocked(Math.Max(0, bytes));
            RaiseLocked();
        }
    }

    /// <summary>切换/重置当前分区维度。base 取此刻已完成字节，后续本分区的量 = _doneBytes - base。</summary>
    private void BeginPartLocked(long total)
    {
        _partBase = _doneBytes;
        _partTotal = total;
        _partShown = 0;
        _partAnnounced = 0;
        _realSent = null;
        _realTotal = null;
        _barPct = null;
    }

    /// <summary>喂一行 fastboot/脚本输出。解析不到的行静默忽略（脚本 echo 很多）。</summary>
    public void OnLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        line = RxAnsi.Replace(line, "").Trim();
        lock (_lock)
        {
            if (_finished || _failed) return;
            var recognized = false;
            if (RxProgress.Match(line) is { Success: true } mp)
            {
                if (!TryBytes(mp.Groups[2].Value, mp.Groups[3].Value, out var sent) ||
                    !TryBytes(mp.Groups[4].Value, mp.Groups[5].Value, out var total) || total == 0 ||
                    !TryNumber(mp.Groups[6].Value, out var pct) || pct > 100) return;
                var name = mp.Groups[1].Value.Trim();
                if (_part != name || _phase != "send" || !_segmentAnnounced)
                    StartSegmentLocked(name, total, 0, 0);
                ApplyBytesLocked(sent, total, pct, mp.Groups[8].Value, "MB");
                RaiseLocked();
                return;
            }
            if (RxSparse.Match(line) is { Success: true } ms)
            {
                if (!int.TryParse(ms.Groups[2].Value, out var index) ||
                    !int.TryParse(ms.Groups[3].Value, out var count) || index <= 0 || count < index ||
                    !TryBytes(ms.Groups[4].Value, "KB", out var bytes)) return;
                StartSegmentLocked(ms.Groups[1].Value, bytes, index, count);
                recognized = true;
            }
            else if (RxSend.Match(line) is { Success: true } mr)
            {
                if (!TryBytes(mr.Groups[2].Value, "KB", out var bytes)) return;
                StartSegmentLocked(mr.Groups[1].Value, bytes, 0, 0);
                recognized = true;
            }
            else if (RxWriting.Match(line) is { Success: true } mw)
            {
                if (_sending) CompleteSegmentLocked(calibrate: false); // 防御：个别版本 OKAY 缺失
                if (!string.Equals(mw.Groups[1].Value, _part, StringComparison.Ordinal))
                {
                    _part = mw.Groups[1].Value;
                    BeginPartLocked(0); // 未见过 Sending 的写入：分区总量未知，write 阶段按 100% 显示
                }
                _phase = "write";
                recognized = true;
            }
            else if (RxErasing.Match(line) is { Success: true } me)
            {
                if (_sending) CompleteSegmentLocked(calibrate: false);
                if (!string.Equals(me.Groups[1].Value, _part, StringComparison.Ordinal))
                {
                    _part = me.Groups[1].Value;
                    BeginPartLocked(0);
                }
                _phase = "erase";
                recognized = true;
            }
            else if (RxMisc.Match(line) is { Success: true } mm)
            {
                if (_sending) CompleteSegmentLocked(calibrate: false);
                if (!string.Equals(mm.Groups[1].Value, _part, StringComparison.Ordinal))
                {
                    _part = mm.Groups[1].Value;
                    BeginPartLocked(0);
                }
                _phase = "misc";
                recognized = true;
            }
            if (_sending && RxMeowProgress.Match(line) is { Success: true } bar &&
                TryNumber(bar.Groups["pct"].Value, out var barPct) && barPct <= 100 &&
                TryBytes(bar.Groups["sent"].Value, bar.Groups["su"].Value, out var barSent) &&
                TryBytes(bar.Groups["total"].Value, bar.Groups["tu"].Value, out var barTotal) && barTotal > 0)
            {
                ApplyBytesLocked(barSent, barTotal, barPct, bar.Groups["rate"].Value, bar.Groups["ru"].Value);
                recognized = true;
            }
            // A phase and its result often share one line. Never return before reading the result.
            if (RxFailed.IsMatch(line))
            {
                _partShown = Math.Max(0, ComputePartPercentLocked());
                _failedInFlight = InFlightBytesLocked();
                _segWatch.Stop();
                _failed = true;
                recognized = true;
            }
            else if (RxOkay.Match(line) is { Success: true } okay)
            {
                TryNumber(okay.Groups["seconds"].Value, out var seconds);
                if (_sending) CompleteSegmentLocked(calibrate: true, seconds);
                else if (_phase == "write") _phase = "donepart";
                recognized = true;
            }
            if (recognized) RaiseLocked();
            // 注意：bat 里每条 fastboot 命令都会打一行 "Finished. Total time: ..."，
            // 那是单命令收尾，不是整个脚本结束 —— 全局完成由调用方 End(bool) 决定，这里不处理
        }
    }

    private static bool TryNumber(string text, out double number) =>
        double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number) &&
        double.IsFinite(number) && number >= 0;

    public static bool IsFailureLine(string line) => RxFailed.IsMatch(RxAnsi.Replace(line, "").Trim());

    private static bool TryBytes(string text, string unit, out long bytes)
    {
        bytes = 0;
        if (!TryNumber(text, out var number) || number * UnitMult(unit) >= long.MaxValue) return false;
        bytes = (long)(number * UnitMult(unit));
        return true;
    }

    private void StartSegmentLocked(string name, long bytes, int index, int count)
    {
        if (_segmentAnnounced && _phase == "send" && _part == name &&
            _sparseIdx == index && _sparseCount == count && _sendBytes == bytes) return;
        if (_sending && _segmentAnnounced) CompleteSegmentLocked(calibrate: false);
        if (_part != name || (_phase is "write" or "donepart" && index <= 1))
        {
            _part = name;
            BeginPartLocked(0);
        }
        _phase = "send";
        _sparseIdx = index;
        _sparseCount = count;
        _sendBytes = bytes;
        _segmentAnnounced = true;
        _sending = true;
        _realSent = _realTotal = null;
        _barPct = null;
        _partShown = 0;
        if (count > 0)
        {
            _partAnnounced += bytes;
            var estimate = (long)Math.Min(long.MaxValue, (double)_partAnnounced * count / index);
            _partTotal = index == count ? _partAnnounced : Math.Max(_partTotal, estimate);
        }
        else _partTotal = bytes;
        _floorBytes = Math.Max(_floorBytes, _doneBytes + bytes);
        _segWatch.Restart();
    }

    private void ApplyBytesLocked(long sent, long total, double percent, string rate, string rateUnit)
    {
        _realSent = Math.Min(sent, _sendBytes > 0 ? _sendBytes : total);
        _realTotal = total;
        _barPct = percent;
        _partShown = percent;
        if (TryNumber(rate, out var speed) && speed > 0)
        {
            _rate = speed * UnitMult(rateUnit);
            _rateReal = true;
        }
    }

    /// <summary>进程结束时由调用方收敛：success=true 判完成（100%），否则判失败态。
    /// 成功时用「真实字节 ÷ 累计推送耗时」算出实测平均速度（排除写入/擦除间隙）；
    /// 调用方收尾时在途的最后一次推送（无 OKAY 收尾）也按真实字节/耗时入账。</summary>
    public void End(bool success)
    {
        lock (_lock)
        {
            success &= !_failed; // A script can exit 0 after an earlier fastboot FAILED.
            if (!success && !_failed)
            {
                _partShown = Math.Max(0, ComputePartPercentLocked());
                _failedInFlight = InFlightBytesLocked();
            }
            _segWatch.Stop();
            if (success && _sending && _sendBytes > 0)
                CompleteSegmentLocked(calibrate: true); // 在途段入账：进程结束时 fastboot 已传完（否则会报错）
            _sending = false;
            if (success)
            {
                _finished = true;
                _failed = false;
                if (_sentElapsed >= 0.2 && _doneBytes > 0)
                {
                    _rate = _doneBytes / _sentElapsed;
                    _rateReal = true;
                }
            }
            else if (!_finished) _failed = true;
            RaiseLocked();
        }
    }

    public Snapshot Current
    {
        get { lock (_lock) return BuildLocked(); }
    }

    private void CompleteSegmentLocked(bool calibrate, double reportedSeconds = 0)
    {
        _segWatch.Stop();
        var elapsed = reportedSeconds > 0 ? reportedSeconds : _segWatch.Elapsed.TotalSeconds;
        if (elapsed > 0) _sentElapsed += elapsed;
        if (calibrate && _sendBytes >= 512 * 1024 && elapsed >= 0.2)
        {
            // 只用「有体量、有耗时」的段标定，避免小段的启动开销把速率打飞；
            // EWMA 平滑（α=0.35），单次抖动不甩飞后续估算。标定段是真实传输测量，
            // 之后同连接的继承速率也视为实测（USB 速率不随分区切换改变）
            var inst = _sendBytes / elapsed;
            _rate = _rate is null ? inst : _rate.Value * 0.65 + inst * 0.35;
            _rateReal = true;
        }
        _doneBytes += _sendBytes;
        _floorBytes = Math.Max(_floorBytes, _doneBytes);
        _sending = false;
        _realSent = _realTotal = null;
        _barPct = 100;
        _partShown = 100;
        _segWatch.Reset();
    }

    private double ComputePercentLocked()
    {
        if (_finished) return 100;
        if (_failed) return _shown;
        var known = _totalBytes > 0 ? _totalBytes : _floorBytes;
        if (known <= 0) return -1;
        long est = _doneBytes;
        est += InFlightBytesLocked();
        if (est == 0 && _realSent is null && _rate is null) return -1;
        // 完成前封顶 99：总量是预扫估算，可能略小于真实值，不能让条中途撞满
        var pct = Math.Min(99.0, est * 100.0 / known);
        if (pct < _shown) pct = _shown; // 单调不回退（新分区宣布时分母可能变大）
        else _shown = pct;
        return pct;
    }

    /// <summary>当前分区已刷写百分比。修改版 fastboot 的进度行直接给真百分比（优先采用）；
    /// 推送中且无实时数据时按已推字节/分区总量（未标定速率时不造假百分比返回 -1），
    /// 写入阶段推送已完成视为 100%（设备侧落盘时长无法观测，字节意义上的"刷写"已完成）。</summary>
    private double ComputePartPercentLocked()
    {
        if (_finished) return 100;
        if (_failed) return _partShown; // 失败停在最后真实显示过的进度
        if (_phase is "erase" or "misc" or "init") return -1; // 擦除/杂项无字节语义
        // 修改版 fastboot 的进度行给了实时 (x%)：sparse=本块下载进度（每块 0→100 重跑，
        // 用户要求的分块进度条行为），raw=整镜像进度。直接跟随，不做单调钳位。
        if (_phase is "write" or "donepart")
        {
            // 原版 fastboot：推送完成即字节意义上刷完 → 100
            _partShown = 100;
            return 100;
        }
        if (_barPct is { } bp) return Math.Clamp(bp, 0, 100);
        if (_partTotal <= 0) return -1;
        var done = InFlightBytesLocked();
        // 推送中且尚无任何完成字节、速率也未标定：没有真实数据，返回 -1 让 UI 维持不确定态
        if (_sending && done <= 0) return -1;
        // 同全局：完成前封顶 99，等 End(success) 才给 100
        var pct3 = Math.Min(99.0, done * 100.0 / Math.Max(1, _sendBytes));
        if (pct3 < _partShown) pct3 = _partShown; // 单调不回退（sparse 分母随分块宣布长大）
        else _partShown = pct3;
        return pct3;
    }

    /// <summary>当前分区已推送字节（含当前段速率估算，钳在分区内、总量内）。</summary>
    private long ComputePartSentLocked()
    {
        var sent = _doneBytes - _partBase;
        if (sent < 0) sent = 0;
        sent += InFlightBytesLocked();
        if (_partTotal > 0 && sent > _partTotal) sent = _partTotal;
        return sent;
    }

    private long InFlightBytesLocked()
    {
        if (_failed) return _failedInFlight;
        if (!_sending) return 0;
        if (_realSent is { } sent) return Math.Clamp(sent, 0, Math.Max(_sendBytes, _realTotal ?? 0));
        return _sendBytes > 0 && _rate is > 0
            ? (long)Math.Min(_sendBytes, _rate.Value * _segWatch.Elapsed.TotalSeconds) : 0;
    }

    private string DescribeLocked()
    {
        if (_finished) return _rate is > 0 ? $"完成 · 实测平均 {FmtRate(_rate.Value)}" : "完成";
        if (_failed) return _part is null ? "失败" : $"失败（{_part}）";
        var text = _phase switch
        {
            "send" => _part is null ? "推送镜像" : $"推送 {_part}",
            "write" => $"写入 {_part}",
            "erase" => $"擦除 {_part}",
            "misc" => $"处理 {_part}",
            "donepart" => $"已写入 {_part}",
            _ => "执行中",
        };
        if (_sending && _segWatch.IsRunning)
        {
            var sb = new StringBuilder(text);
            if (_sparseCount > 0 && _sparseIdx > 0)
                sb.Append($"（分块 {_sparseIdx}/{_sparseCount}）");
            if (_rate is > 0)
            {
                sb.Append($" · {FmtRate(_rate.Value)}");
                // 诚实标注：sparse 分块 OKAY 标定出的速率是实测，同连接继承/单发段内估算不是
                sb.Append(_rateReal ? "" : "（估）");
            }
            var sec = _segWatch.Elapsed.TotalSeconds;
            if (sec >= 1) sb.Append($" · 已用 {sec:0}s");
            return sb.ToString();
        }
        return text;
    }

    private Snapshot BuildLocked()
    {
        var partSent = ComputePartSentLocked();
        if (_finished && _partTotal > 0 && partSent < _partTotal) partSent = _partTotal;
        return new(
            ComputePercentLocked(), DescribeLocked(), _part,
            _doneBytes, _totalBytes > 0 ? _totalBytes : _floorBytes,
            _rate, _finished, _failed,
            ComputePartPercentLocked(), partSent, _partTotal,
            _sending && !_failed && _barPct is null && _rate is > 0);
    }

    private void RaiseLocked() => Updated?.Invoke(BuildLocked());

    /// <summary>给 UI 的整行进度文案：阶段（含分区名/速率）+ 当前分区刷写量；
    /// 全局百分比只在与分区进度不重合时带出（单分区刷写时两者相同，避免重复信息）。</summary>
    public static string FormatLine(Snapshot s)
    {
        if (s.Finished) return s.RateBps is > 0 ? $"完成 · 实测平均 {FmtRate(s.RateBps.Value)}" : "完成";
        if (s.Failed) return s.Partition is null ? "失败" : $"失败（{s.Partition}）";
        var sb = new StringBuilder(s.Phase);
        if (s.PartPercent >= 0)
            sb.Append($" · {s.PartPercent:0}%{(s.IsEstimated ? "（估）" : "")}（{FmtBytes(s.PartSentBytes)}/{FmtBytes(s.PartTotalBytes)}）");
        if (s.Percent >= 0 && (s.PartPercent < 0 || Math.Abs(s.Percent - s.PartPercent) > 1.0))
            sb.Append($" · 全局 {s.Percent:0}%");
        return sb.ToString();
    }

    private static string FmtRate(double b) =>
        b >= 1024 * 1024 ? $"{b / 1024 / 1024:0.0} MB/s" : $"{b / 1024:0} KB/s";

    private static string FmtBytes(long b) =>
        b < 1024 ? $"{b} B"
        : b < 1048576 ? $"{b / 1024.0:0.#} KB"
        : b < 1073741824 ? $"{b / 1048576.0:0.#} MB"
        : $"{b / 1073741824.0:0.##} GB";
}
