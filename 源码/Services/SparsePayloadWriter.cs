using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace RomExtractor.Services;

/// <summary>
/// 已落盘区间记录（断点续取用）：存成 payload.bin 旁边的 ranges.json，
/// 保证第二次提另一个分区时只补缺的字节。
/// </summary>
public sealed class RangeMap
{
    public long Length { get; set; }
    public List<long[]> Ranges { get; set; } = new();

    private bool _dirty;

    public static RangeMap Load(string path, long expectedLength)
    {
        try
        {
            if (File.Exists(path))
            {
                var m = JsonSerializer.Deserialize<RangeMap>(File.ReadAllText(path));
                if (m is not null && m.Length == expectedLength && m.Ranges.Count > 0)
                {
                    m.Normalize();
                    return m;
                }
            }
        }
        catch { }
        return new RangeMap { Length = expectedLength };
    }

    public void Save(string path)
    {
        try
        {
            Normalize();
            // 原子写：先写临时文件再替换，崩溃/断电不会留下半写的区间记录
            //（半写的记录声称数据已落盘而实际丢失，后续提取会产出损坏的 payload）
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    /// <summary>记录 [start, end) 已落盘。</summary>
    public void Add(long start, long end)
    {
        if (end <= start) return;
        Ranges.Add(new[] { start, end });
        _dirty = true;
    }

    /// <summary>返回 [start, end) 中尚未落盘的子区间。</summary>
    public IEnumerable<(long start, long end)> Missing(long start, long end)
    {
        Normalize();
        var cur = start;
        foreach (var r in Ranges)
        {
            var (s, e) = (r[0], r[1]);
            if (e <= cur) continue;
            if (s >= end) break;
            if (s > cur) yield return (cur, Math.Min(s, end));
            cur = Math.Max(cur, e);
            if (cur >= end) break;
        }
        if (cur < end) yield return (cur, end);
    }

    private void Normalize()
    {
        if (!_dirty) return;
        Ranges = Merge(Ranges.Select(r => (r[0], r[1]))).Select(r => new[] { r.Item1, r.Item2 }).ToList();
        _dirty = false;
    }

    /// <summary>合并重叠/相邻区间（升序）。</summary>
    public static List<(long start, long end)> Merge(IEnumerable<(long start, long end)> ranges)
    {
        var sorted = ranges.Where(r => r.end > r.start).OrderBy(r => r.start).ToList();
        var merged = new List<(long start, long end)>();
        foreach (var r in sorted)
        {
            if (merged.Count > 0 && r.start <= merged[^1].end)
            {
                if (r.end > merged[^1].end) merged[^1] = (merged[^1].start, r.end);
            }
            else merged.Add(r);
        }
        return merged;
    }
}

/// <summary>
/// 稀疏 payload.bin 物化：按总长度建文件，只写入「清单区 + 所选分区的数据区间」，
/// 其余位置保持空洞（NTFS 稀疏，不占盘），再交给 payload-dumper-go 提取。
/// </summary>
public static class SparsePayloadWriter
{
    private const uint FsctlSetSparse = 0x000900C4;

    /// <summary>并发取数的区间数：实测单连接被 CDN 限速，并发能线性叠加。</summary>
    private const int MaxParallelRanges = 8;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint code, IntPtr inBuf, uint inSize,
        IntPtr outBuf, uint outSize, out uint returned, IntPtr overlapped);

    /// <summary>
    /// 确保 destFile 里包含 selected 分区（null = 全部分区）所需的数据。
    /// 返回 false 表示没做成（调用方回退整包下载）。
    /// </summary>
    public static async Task<bool> EnsureAsync(IRandomAccessSource src, PayloadIndex index,
        IReadOnlyList<string>? selected, string destFile, string rangesPath,
        Action<string> log, Action<int>? progress, CancellationToken ct)
    {
        var need = new List<(long start, long end)> { (0, index.HeaderLength) };
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in index.Partitions)
        {
            if (selected is not null && !selected.Contains(p.Name, StringComparer.Ordinal)) continue;
            matched.Add(p.Name);
            foreach (var op in p.Ops)
                if (op.DataLength > 0)
                    need.Add((op.DataOffset, op.DataOffset + op.DataLength));
        }

        if (selected is not null && matched.Count == 0)
        {
            log("[-] 所选分区在远端 payload 里不存在");
            return false;
        }

        var merged = RangeMap.Merge(need);
        var map = EnsureFile(src.Length, destFile, rangesPath);
        var missing = new List<(long start, long end)>();
        foreach (var (s, e) in merged)
            missing.AddRange(map.Missing(s, e));

        var totalMissing = missing.Sum(r => r.end - r.start);
        if (totalMissing <= 0)
        {
            log($"[*] 所需 {PayloadFormat.FormatSize(merged.Sum(r => r.end - r.start))} 已在本地缓存，无需再下载");
            progress?.Invoke(100);
            return true;
        }
        log($"[*] 本次需从远端取 {PayloadFormat.FormatSize(totalMissing)}（整包 {PayloadFormat.FormatSize(src.Length)}）");

        long doneBytes = 0;
        var sw = Stopwatch.StartNew();
        var lastTick = 0L;
        var gate = new object();
        try
        {
            using var fs = new FileStream(destFile, FileMode.Open, FileAccess.Write, FileShare.Read);
            // 并发取数：实测单连接被 CDN 限速（深处 73KB/s），8 并发能到 255KB/s，命中缓存时 3.8MB/s
            using var sem = new SemaphoreSlim(MaxParallelRanges);
            var jobs = new List<Task>();
            foreach (var (s, e) in missing)
            {
                var segStart = s;
                var segEnd = e;
                jobs.Add(Task.Run(async () =>
                {
                    await sem.WaitAsync(ct);
                    try
                    {
                        long writtenNow = 0;   // 本区间已落盘字节
                        long flushed = 0;      // 本区间已记账字节
                        await src.ReadToFileAsync(segStart, segEnd - segStart, fs, segStart, written =>
                        {
                            lock (gate)
                            {
                                var delta = written - writtenNow;
                                if (delta <= 0) return;
                                writtenNow = written;
                                doneBytes += delta;

                                // 每 4MB（或区间结束）先落盘再记账，保证记录不会超过真实数据；
                                // Flush(true) 强制写到物理盘，掉电后已记录的区间才真的在盘上
                                if (written - flushed >= 4 << 20 || written == segEnd - segStart)
                                {
                                    fs.Flush(true);
                                    map.Add(segStart + flushed, segStart + written);
                                    map.Save(rangesPath);
                                    flushed = written;
                                }

                                var percent = totalMissing > 0 ? (int)Math.Min(100, doneBytes * 100 / totalMissing) : 100;
                                progress?.Invoke(percent);

                                if (sw.ElapsedMilliseconds - lastTick >= 800)
                                {
                                    lastTick = sw.ElapsedMilliseconds;
                                    var mbps = doneBytes / 1024.0 / 1024.0 / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                                    log($"[spd]{mbps:0.0}");
                                }
                            }
                        }, ct);

                        lock (gate)
                        {
                            fs.Flush(true);
                            map.Add(segStart, segEnd);
                            map.Save(rangesPath);
                        }
                    }
                    finally { sem.Release(); }
                }, ct));
            }
            // 取消检查必须在收完全部 job 之后：放在调度循环里会在最多 8 个 job 在途时抛出，
            // using fs 提前 dispose 让在途 job 的 RandomAccess/Flush 以 ObjectDisposedException 故障
            await Task.WhenAll(jobs);
            ct.ThrowIfCancellationRequested();
            fs.Flush(true);
            progress?.Invoke(100);
            log($"[+] 远端 payload 数据已按需取回（{PayloadFormat.FormatSize(doneBytes)} / {sw.Elapsed.TotalSeconds:0.0}s）");
            return true;
        }
        catch (OperationCanceledException)
        {
            // Save 写共享的 path+".tmp" 再 move，必须持 gate 与在途 job 回调里的 Save 串行
            lock (gate) map.Save(rangesPath);
            throw;
        }
        catch (Exception ex)
        {
            lock (gate) map.Save(rangesPath);
            log($"[-] 取回远端 payload 数据失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>建（或复用）指定长度的目标文件，并尽量标记为稀疏。</summary>
    private static RangeMap EnsureFile(long length, string destFile, string rangesPath)
    {
        if (File.Exists(destFile) && new FileInfo(destFile).Length == length)
            return RangeMap.Load(rangesPath, length);

        using (var fs = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            TryMarkSparse(fs);
            fs.SetLength(length);
            fs.Flush();
        }
        return new RangeMap { Length = length };
    }

    private static void TryMarkSparse(FileStream fs)
    {
        try { DeviceIoControl(fs.SafeFileHandle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero); }
        catch { }
    }
}
