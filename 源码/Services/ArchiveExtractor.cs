using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using System.Text;
using ICSharpCode.SharpZipLib.Tar;

namespace RomExtractor.Services;

/// <summary>
/// 线刷包解压器：TAR/GZIP 使用流式管道和并行写出，其他格式使用多格式解码器。
///
/// GZIP 按顺序解码，文件内容使用大块读取；不再为大镜像逐个搬运 512 字节 TAR 块。
/// 本实现的管道策略：
///   · 读取线程顺序 inflate，TAR 头及 GNU/PAX 扩展仍由 SharpZipLib 解析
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

    private static readonly string[] SupportedExtensions = { ".tar.gz", ".tgz", ".tar", ".zip", ".7z", ".rar" };

    public static bool IsSupported(string path) =>
        SupportedExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Reads archive metadata (and scans TAR/TGZ headers) to estimate the logical output size
    /// before creating any extracted files. TAR.GZ must be decompressed once for this scan.
    /// </summary>
    public static Task<long> EstimateExpandedSizeAsync(string archivePath, string? password, CancellationToken ct) =>
        Task.Run(() => EstimateExpandedSize(archivePath, password, ct), ct);

    private static long EstimateExpandedSize(string archivePath, string? password, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(archivePath)) throw new FileNotFoundException("压缩包不存在", archivePath);
        var compressedSize = new FileInfo(archivePath).Length;
        if (IsOtherFormat(archivePath))
        {
            using var archive = SharpCompress.Archives.ArchiveFactory.OpenArchive(archivePath,
                new SharpCompress.Readers.ReaderOptions { Password = password, BufferSize = 1 << 20 });
            if (!archive.IsComplete) throw new InvalidDataException("压缩包不完整或缺少分卷。");
            long total = 0;
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsDirectory || entry.LinkTarget is not null) continue;
                if (entry.Size > 0) total = SaturatingAdd(total, entry.Size);
            }
            ArchiveExtractionLimits.CheckDeclaredTotal(compressedSize, total);
            return total;
        }

        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            1 << 20, FileOptions.SequentialScan);
        Span<byte> signature = stackalloc byte[2];
        var read = fs.Read(signature);
        fs.Position = 0;
        using Stream source = read == 2 && signature[0] == 0x1f && signature[1] == 0x8b
            ? new GZipStream(fs, CompressionMode.Decompress)
            : fs;
        using var tar = new BulkTarInputStream(source);
        long expanded = 0;
        while (tar.GetNextEntry() is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.TarHeader.TypeFlag is TarHeader.LF_NORMAL or TarHeader.LF_OLDNORM)
            {
                if (entry.Size < 0) throw new InvalidDataException("TAR 条目声明了无效文件大小。");
                expanded = SaturatingAdd(expanded, entry.Size);
                ArchiveExtractionLimits.CheckDeclaredTotal(compressedSize, expanded);
            }
        }
        return expanded;
    }

    private static bool IsOtherFormat(string path) =>
        new[] { ".zip", ".7z", ".rar" }.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    private static long SaturatingAdd(long value, long addition) =>
        addition <= 0 ? value : value > long.MaxValue - addition ? long.MaxValue : value + addition;

    /// <summary>默认解压目录：压缩包同名文件夹（去完整压缩后缀）。</summary>
    public static string DefaultDestDir(string archivePath)
    {
        var name = Path.GetFileName(archivePath);
        foreach (var suf in SupportedExtensions)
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

    /// <summary>线刷包只去掉唯一且直接包含 flash_all*.bat 的外层目录，保留 ROM 内部的相对路径。</summary>
    public static Task ExtractFlashPackageAsync(
        string archivePath,
        string destDir,
        Action<ProgressInfo> onProgress,
        Action<string>? onLog,
        CancellationToken ct) =>
        ExtractFlashPackageWithPasswordAsync(archivePath, destDir, null, onProgress, onLog, ct);

    public static async Task ExtractFlashPackageWithPasswordAsync(
        string archivePath,
        string destDir,
        string? password,
        Action<ProgressInfo> onProgress,
        Action<string>? onLog,
        CancellationToken ct)
    {
        if (!File.Exists(archivePath))
            throw new FileNotFoundException("压缩包不存在", archivePath);

        ct.ThrowIfCancellationRequested();
        var destRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destDir));
        var archiveFullPath = Path.GetFullPath(archivePath);
        EnsureDirectoryPath(destRoot);
        Directory.CreateDirectory(destRoot);
        // 独立暂存目录让判断只依赖本次归档，不会把用户原有文件夹当作包装层搬动。
        // 与最终目标同卷，整理目录用移动完成，不复制大镜像或额外生成中间 TAR。
        var stagingRoot = Path.Combine(destRoot, ".taocat-extract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingRoot);
        ProgressInfo? lastProgress = null;

        void Report(ProgressInfo progress)
        {
            try { onProgress(progress); } catch { }
        }
        void Log(string message)
        {
            try { onLog?.Invoke(message); } catch { }
        }

        try
        {
            void OnExtractProgress(ProgressInfo progress)
            {
                lastProgress = progress;
                Report(progress with
                {
                    Percent = Math.Min(progress.Percent, 99.9),
                    CurrentFile = progress.Percent == 100 ? "整理解压目录" : progress.CurrentFile
                });
            }
            if (IsOtherFormat(archivePath))
                await MultiFormatArchiveExtractor.ExtractAsync(archivePath, stagingRoot, password, OnExtractProgress, Log, ct).ConfigureAwait(false);
            else
                await ExtractAsync(archivePath, stagingRoot, OnExtractProgress, Log, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var contentRoot = stagingRoot;
            var topEntries = Directory.GetFileSystemEntries(stagingRoot);
            if (topEntries.Length == 1 && Directory.Exists(topEntries[0]) &&
                Directory.EnumerateFiles(topEntries[0], "flash_all*.bat", SearchOption.TopDirectoryOnly).Any())
            {
                contentRoot = topEntries[0];
                Log($"[*] 已去掉包内外层目录：{Path.GetFileName(contentRoot)}（保留脚本和镜像的相对路径）");
            }

            // 先检查整个合并范围，再覆盖任何同名文件，避免遇到类型冲突时先改掉已有 ROM。
            ValidateMerge(contentRoot, destRoot, stagingRoot, archiveFullPath, ct);
            MoveContents(contentRoot, destRoot, ct);
            if (!contentRoot.Equals(stagingRoot, StringComparison.OrdinalIgnoreCase))
                Directory.Delete(contentRoot);
            Directory.Delete(stagingRoot);
            ct.ThrowIfCancellationRequested();
            if (lastProgress is not null)
                Report(lastProgress with { Percent = 100, EtaSeconds = 0, CurrentFile = "解压完成" });
        }
        finally
        {
            // 只清理本次创建的暂存目录；目标里的无关文件和旧目录一律保留。
            try
            {
                if (ExistingAttributes(stagingRoot) is { } attributes &&
                    (attributes & FileAttributes.ReparsePoint) == 0)
                    Directory.Delete(stagingRoot, recursive: true);
            }
            catch (Exception ex) { Log($"[!] 暂存目录未能清理：{stagingRoot}（{ex.Message}）"); }
        }
    }

    private static FileAttributes? ExistingAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void EnsureDirectoryPath(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (ExistingAttributes(current) is not { } attributes) continue;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"目标路径包含符号链接或重解析点，已停止解压：{current}");
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException($"目标目录被同名文件占用：{current}");
        }
    }

    private static void ValidateMerge(string sourceDir, string destDir, string stagingRoot, string archivePath, CancellationToken ct)
    {
        foreach (var source in Directory.EnumerateFileSystemEntries(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.Combine(destDir, Path.GetFileName(source));
            if (target.Equals(stagingRoot, StringComparison.OrdinalIgnoreCase) ||
                target.Equals(archivePath, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"解压条目与压缩包或暂存路径冲突：{target}");
            var sourceAttributes = File.GetAttributes(source);
            var targetAttributes = ExistingAttributes(target);
            if ((sourceAttributes & FileAttributes.ReparsePoint) != 0 ||
                targetAttributes is { } existing && (existing & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"解压路径包含符号链接或重解析点：{target}");
            var isDirectory = (sourceAttributes & FileAttributes.Directory) != 0;
            if (targetAttributes is { } attributes &&
                isDirectory != ((attributes & FileAttributes.Directory) != 0))
                throw new IOException($"文件与目录类型冲突，尚未覆盖目标文件：{target}");
            if (isDirectory) ValidateMerge(source, target, stagingRoot, archivePath, ct);
        }
    }

    private static void MoveContents(string sourceDir, string destDir, CancellationToken ct)
    {
        foreach (var source in Directory.EnumerateFileSystemEntries(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.Combine(destDir, Path.GetFileName(source));
            if (Directory.Exists(source))
            {
                if (Directory.Exists(target))
                {
                    MoveContents(source, target, ct);
                    Directory.Delete(source);
                }
                else Directory.Move(source, target);
            }
            else File.Move(source, target, overwrite: true);
        }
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
        if (IsOtherFormat(archivePath))
        {
            await MultiFormatArchiveExtractor.ExtractAsync(archivePath, destDir, null, onProgress, onLog, ct).ConfigureAwait(false);
            return;
        }
        if (!File.Exists(archivePath))
            throw new FileNotFoundException("压缩包不存在", archivePath);

        Directory.CreateDirectory(destDir);
        var destRoot = Path.GetFullPath(destDir);

        var totalSize = new FileInfo(archivePath).Length;
        using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pipelineToken = pipelineCts.Token;
        ExceptionDispatchInfo? writerFailure = null;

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

        void Report(bool force, bool completed = false)
        {
            if (!force && (DateTime.UtcNow - lastUi).TotalMilliseconds < 100) return;
            lastUi = DateTime.UtcNow;
            var readCompressed = srcFs?.Position ?? 0;
            var pct = totalSize > 0 ? readCompressed * 100.0 / totalSize : 0;
            var speed = Interlocked.Read(ref written) / Math.Max(0.5, sw.Elapsed.TotalSeconds) / (1024.0 * 1024.0);
            var eta = pct > 0.5 && pct < 100 ? (100 - pct) / Math.Max(0.5, pct) * sw.Elapsed.TotalSeconds : 0;
            try { onProgress(new ProgressInfo(completed ? 100 : Math.Min(pct, 99.9), totalSize, readCompressed, Interlocked.Read(ref written), speed, completed ? 0 : eta, currentFile)); }
            catch { }
        }

        var expandedLimit = ArchiveExtractionLimits.GetMaximumExpandedBytes(totalSize);
        try { onLog?.Invoke($"[*] 解压输出限制：{expandedLimit / (1024.0 * 1024):0.###} MiB（最大压缩比 {ArchiveExtractionLimits.MaxExpansionRatio:0}：1）"); } catch { }

        // 并行写出线程：小条目落盘（≤8 线程，SSD 上 I/O 并行使尾部文件密集段明显提速）
        var workers = Math.Clamp(Environment.ProcessorCount, 2, 8);
        var workerTasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            try
            {
                await foreach (var (path, data) in channel.Reader.ReadAllAsync(pipelineToken).ConfigureAwait(false))
                {
                    await File.WriteAllBytesAsync(path, data, pipelineToken).ConfigureAwait(false);
                    Interlocked.Add(ref written, data.Length);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 任一写出失败都必须唤醒正在等待有界队列的读取线程。
                Interlocked.CompareExchange(ref writerFailure, ExceptionDispatchInfo.Capture(ex), null);
                channel.Writer.TryComplete(ex);
                pipelineCts.Cancel();
                throw;
            }
        }, CancellationToken.None)).ToArray();

        try
        {
            await using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
            srcFs = fs;
            var signature = new byte[2];
            var signatureLength = await fs.ReadAsync(signature, pipelineToken).ConfigureAwait(false);
            fs.Position = 0;
            var isGzip = signatureLength == 2 && signature[0] == 0x1f && signature[1] == 0x8b;
            using Stream src = isGzip ? new GZipStream(fs, CompressionMode.Decompress) : fs;

            // SharpZipLib 支持 GNU base-256 大文件尺寸；.NET 8 TarReader 在 >8GiB 的 super.img 头上会报数字解析失败。
            using var reader = new BulkTarInputStream(src);
            byte[]? copyBuffer = null;
            while (await reader.GetNextEntryAsync(pipelineToken).ConfigureAwait(false) is { } entry)
            {
                pipelineToken.ThrowIfCancellationRequested();

                var entryName = (entry.Name ?? "").Replace('\\', '/');
                if (entryName.Length == 0) continue;

                if (entry.IsDirectory)
                {
                    var dir = SafeResolve(destRoot, entryName, onLog);
                    if (dir is not null) Directory.CreateDirectory(dir);
                    continue;
                }

                if (entry.TarHeader.TypeFlag is not (TarHeader.LF_NORMAL or TarHeader.LF_OLDNORM))
                {
                    onLog?.Invoke($"[!] 跳过不支持的条目类型 {entry.TarHeader.TypeFlag}：{entryName}");
                    var skipBuf = new byte[81920];
                    while (await reader.ReadAsync(skipBuf.AsMemory(), pipelineToken).ConfigureAwait(false) > 0)
                        Report(false);
                    continue;
                }

                var target = SafeResolve(destRoot, entryName, onLog);
                if (target is null) continue;
                // tar 允许只列文件而不列父目录，不能依赖 Directory 条目预先出现。
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                currentFile = Path.GetFileName(entryName);
                var size = entry.Size;

                if (size <= InlineThreshold)
                {
                    // 小条目：读满进内存 → 派发并行写出
                    var data = new byte[size];
                    await reader.ReadExactlyAsync(data.AsMemory(), pipelineToken).ConfigureAwait(false);
                    await channel.Writer.WriteAsync((target, data), pipelineToken).ConfigureAwait(false);
                    Interlocked.Increment(ref fileCount);
                }
                else
                {
                    // 大条目：读取线程流式直写（不占内存），字节实时计入
                    await using var outFs = new FileStream(target, FileMode.Create, FileAccess.Write,
                        FileShare.None, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var buf = copyBuffer ??= new byte[1 << 20];
                    long copied = 0;
                    int n;
                    while ((n = await reader.ReadAsync(buf.AsMemory(), pipelineToken).ConfigureAwait(false)) > 0)
                    {
                        await outFs.WriteAsync(buf.AsMemory(0, n), pipelineToken).ConfigureAwait(false);
                        copied += n;
                        Interlocked.Add(ref written, n);
                        ArchiveExtractionLimits.CheckWritten(totalSize, Interlocked.Read(ref written));
                        Report(false);
                    }
                    if (copied != size)
                        throw new InvalidDataException($"条目数据不完整：{entryName}（应为 {size} 字节，实际 {copied} 字节）");
                    Interlocked.Increment(ref fileCount);
                }
                Report(false);
            }

            channel.Writer.TryComplete();
            await Task.WhenAll(workerTasks).ConfigureAwait(false);
            if (fileCount == 0)
                throw new InvalidDataException("压缩包中没有可解压的普通文件，请确认这是完整的线刷 tar/tgz 包。");
            Report(true, completed: true);
        }
        catch
        {
            writerFailure?.Throw();
            throw;
        }
        finally
        {
            channel.Writer.TryComplete();
            pipelineCts.Cancel();
            try { await Task.WhenAll(workerTasks).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }
    }

    /// <summary>
    /// SharpZipLib 1.4.2 exposes the current entry offset but copies payload through 512-byte blocks.
    /// A one-block metadata buffer cannot read ahead into file data, so whole payload blocks can be
    /// read directly. Partial blocks stay with the base reader, preserving padding and skipped-entry
    /// behavior, GNU base-256 sizes, checksums, long names and PAX parsing without another TAR parser.
    /// </summary>
    private sealed class BulkTarInputStream : TarInputStream
    {
        private readonly Stream _source;
        public BulkTarInputStream(Stream source) : base(source, 1, Encoding.UTF8) => _source = source;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (buffer.IsEmpty || entryOffset >= entrySize) return 0;
            if (readBuffer is not null)
                return await base.ReadAsync(buffer[..Math.Min(buffer.Length, TarBuffer.BlockSize)], ct).ConfigureAwait(false);
            var count = (int)Math.Min(entrySize - entryOffset, buffer.Length);
            var aligned = count - count % TarBuffer.BlockSize;
            if (aligned == 0) return await base.ReadAsync(buffer, ct).ConfigureAwait(false);
            await _source.ReadExactlyAsync(buffer[..aligned], ct).ConfigureAwait(false);
            entryOffset += aligned;
            return aligned;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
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
