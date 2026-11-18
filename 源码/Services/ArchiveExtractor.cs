using System.Diagnostics;
using System.IO.Compression;
using System.Threading.Channels;

namespace RomExtractor.Services;

/// <summary>
/// 线刷包（.tgz / .tar.gz / .tar）解压器：流式管道 + 并行写出。
///
/// 物理限制说明：gzip 是单条 deflate 流，条目在流里交错，无法按条目并行解压
/// （Bandizip 的多核加速主要吃在 zip 这类可随机访问的格式上，对 tgz 同样受此限制）。
/// 本实现的并行化策略：
///   · 读取线程顺序 inflate（.NET 8 DeflateStream 底层 zlib-ng，吞吐足够吃满 SSD）
///   · ≤16MB 的条目读入内存，经有界 Channel 派发给 N 个并行写出线程——线刷包尾部的
///     bat/元数据/小镜像全部并行落盘
///   · >16MB 的大镜像（boot/super/userdata，体积大头）在读取线程流式直写，
///     不缓冲不占内存，写出字节实时计入进度
/// 进度百分比以压缩包已读字节为准（单调精确），速度以输出字节计。
/// </summary>
public static class ArchiveExtractor
{
    private const int InlineThreshold = 16 * 1024 * 1024; // 小条目并行派发阈值

    public sealed record ProgressInfo(
        double Percent,        // 0-100（按压缩包已读字节）
        long TotalBytes,       // 压缩包总大小
        long ReadBytes,        // 已读（压缩域）
        long WrittenBytes,     // 已写出（解压域）
        double SpeedMBps,      // 输出 MB/s
        double EtaSeconds,     // 剩余秒（按读速率外推）
        string CurrentFile);

    public static bool IsSupported(string path) =>
        path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".tar", StringComparison.OrdinalIgnoreCase);

    /// <summary>默认解压目录：压缩包同名文件夹（去 .tgz/.tar.gz/.tar 后缀）。</summary>
    public static string DefaultDestDir(string archivePath)
    {
        var name = Path.GetFileName(archivePath);
        foreach (var suf in new[] { ".tar.gz", ".tgz", ".tar" })
        {
            if (name.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^suf.Length];
                break;
            }
        }
        if (name.Length == 0) name = "extracted";
        return Path.Combine(Path.GetDirectoryName(archivePath) ?? ".", name);
    }

    /// <summary>
    /// 解压 archivePath 到 destDir（存在同名文件则覆盖）。
    /// onProgress 回调在后台线程触发（调用方自行调度 UI）；onLog 收跳过/告警类消息。
    /// 取消抛 OperationCanceledException；目录结构保持包内原样。
    /// </summary>
    public static async Task ExtractAsync(
        string archivePath,
        string destDir,
        Action<ProgressInfo> onProgress,
        Action<string>? onLog,
        CancellationToken ct)
    {
        if (!File.Exists(archivePath))
            throw new FileNotFoundException("压缩包不存在", archivePath);

        Directory.CreateDirectory(destDir);
        var destRoot = Path.GetFullPath(destDir);

        var totalSize = new FileInfo(archivePath).Length;
        var isGzip = !archivePath.EndsWith(".tar", StringComparison.OrdinalIgnoreCase);

        // 有界队列（容量 4 × 16MB = 最多 64MB 在途内存）：读取快于写出时背压等待
        var channel = Channel.CreateBounded<(string Path, byte[] Data)>(new BoundedChannelOptions(4)
        {
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        long written = 0;
        int fileCount = 0;
        string currentFile = "";
        var lastUi = DateTime.MinValue;
        var sw = Stopwatch.StartNew();

        // 进度必须按底层 FileStream 实际消费的压缩字节计：条目尺寸是解压域的字节，
        // 对高压缩包（比 ~2:1）拿它除以压缩包大小会在真进度 55% 时就虚跑到 99%
        FileStream? srcFs = null;

        void Report(bool force)
        {
            if (!force && (DateTime.UtcNow - lastUi).TotalMilliseconds < 100) return;
            lastUi = DateTime.UtcNow;
            var readCompressed = srcFs?.Position ?? 0;
            var pct = totalSize > 0 ? readCompressed * 100.0 / totalSize : 0;
            var speed = Interlocked.Read(ref written) / Math.Max(0.5, sw.Elapsed.TotalSeconds) / (1024.0 * 1024.0);
            var eta = pct > 0.5 && pct < 100 ? (100 - pct) / Math.Max(0.5, pct) * sw.Elapsed.TotalSeconds : 0;
            try { onProgress(new ProgressInfo(Math.Min(pct, 99.9), totalSize, readCompressed, Interlocked.Read(ref written), speed, eta, currentFile)); }
            catch { }
        }

        // 并行写出线程：小条目落盘（≤8 线程，SSD 上 I/O 并行使尾部文件密集段明显提速）
        var workers = Math.Clamp(Environment.ProcessorCount, 2, 8);
        var workerTasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            await foreach (var (path, data) in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await File.WriteAllBytesAsync(path, data, ct).ConfigureAwait(false);
                Interlocked.Add(ref written, data.Length);
            }
        }, CancellationToken.None)).ToArray();

        try
        {
            await using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
            srcFs = fs;
            using Stream src = isGzip ? new GZipStream(fs, CompressionMode.Decompress) : fs;

            using var reader = new System.Formats.Tar.TarReader(src, leaveOpen: false);
            // copyData:false = 不把条目数据缓冲进内存，DataStream 直接从压缩流上读（大镜像必需）
            while (await reader.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
            {
                ct.ThrowIfCancellationRequested();

                var entryName = (entry.Name ?? "").Replace('\\', '/');
                if (entryName.Length == 0) continue;

                if (entry.EntryType == System.Formats.Tar.TarEntryType.Directory)
                {
                    var dir = SafeResolve(destRoot, entryName, onLog);
                    if (dir is not null) Directory.CreateDirectory(dir);
                    continue;
                }

                if (entry.EntryType != System.Formats.Tar.TarEntryType.RegularFile)
                {
                    onLog?.Invoke($"[!] 跳过不支持的条目类型 {entry.EntryType}：{entryName}");
                    // 跳过条目也必须把数据流读完，否则后续条目错位
                    if (entry.DataStream is not null)
                    {
                        var skipBuf = new byte[81920];
                        int sn;
                        while ((sn = await entry.DataStream.ReadAsync(skipBuf.AsMemory(), ct).ConfigureAwait(false)) > 0)
                        {
                            Report(false);
                        }
                    }
                    continue;
                }

                var target = SafeResolve(destRoot, entryName, onLog);
                if (target is null) continue;

                currentFile = Path.GetFileName(entryName);
                var size = entry.Length;

                if (size <= InlineThreshold)
                {
                    // 小条目：读满进内存 → 派发并行写出
                    var data = new byte[size];
                    if (entry.DataStream is not null)
                        await entry.DataStream.ReadExactlyAsync(data.AsMemory(), ct).ConfigureAwait(false);
                    await channel.Writer.WriteAsync((target, data), ct).ConfigureAwait(false);
                    Interlocked.Increment(ref fileCount);
                }
                else
                {
                    // 大条目：读取线程流式直写（不占内存），字节实时计入
                    await using var outFs = new FileStream(target, FileMode.Create, FileAccess.Write,
                        FileShare.None, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var buf = new byte[1 << 20];
                    if (entry.DataStream is not null)
                    {
                        int n;
                        while ((n = await entry.DataStream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                        {
                            await outFs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                            Interlocked.Add(ref written, n);
                            Report(false);
                        }
                    }
                    Interlocked.Increment(ref fileCount);
                }
                Report(false);
            }

            channel.Writer.TryComplete();
            await Task.WhenAll(workerTasks).ConfigureAwait(false);
            Report(true);
        }
        finally
        {
            channel.Writer.TryComplete();
            try { await Task.WhenAll(workerTasks).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }
    }

    /// <summary>防 zip-slip：条目路径解析后必须仍在解压根目录内，逃逸的跳过并告警。</summary>
    private static string? SafeResolve(string destRoot, string entryName, Action<string>? onLog)
    {
        try
        {
            // 统一斜杠后按 '/' 逐段裁掉非法段（".."、盘符、绝对路径根），再拼接
            var parts = entryName.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var rel = new List<string>();
            foreach (var p in parts)
            {
                if (p == "." || p.Length == 0) continue;
                if (p == "..") { onLog?.Invoke($"[!] 跳过路径逃逸条目：{entryName}"); return null; }
                rel.Add(p.Replace(':', '_'));
            }
            if (rel.Count == 0) return null;
            var full = Path.GetFullPath(Path.Combine(destRoot, Path.Combine([.. rel])));
            if (!full.StartsWith(destRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !full.Equals(destRoot, StringComparison.OrdinalIgnoreCase))
            {
                onLog?.Invoke($"[!] 跳过路径逃逸条目：{entryName}");
                return null;
            }
            return full;
        }
        catch
        {
            return null;
        }
    }
}
