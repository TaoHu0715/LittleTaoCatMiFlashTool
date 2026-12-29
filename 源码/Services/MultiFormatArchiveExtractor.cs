using System.Diagnostics;
using SharpCompress.Archives;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;
using SharpCompress.Readers;
using SharpCompress.Readers.Zip;
using SharpCompress.Providers;
using SharpCompress.Providers.System;

namespace RomExtractor.Services;

public sealed class ArchivePasswordException : IOException
{
    public ArchivePasswordException(bool passwordWasProvided = false)
        : base(passwordWasProvided
            ? "解压密码不正确，或加密压缩包已损坏。请确认密码后重试。"
            : "此压缩包已加密，请输入解压密码。")
    { }
}

/// <summary>流式读取多格式归档；密码仅传给本次读取器，不记录或持久化。</summary>
public static class MultiFormatArchiveExtractor
{
    private static readonly CompressionProviderRegistry FastProviders =
        CompressionProviderRegistry.Default.With(new BoundedDeflateProvider());

    public static Task ExtractAsync(string archivePath, string destDir, string? password,
        Action<ArchiveExtractor.ProgressInfo> onProgress, Action<string>? onLog, CancellationToken ct) =>
        Task.Run(() => Extract(archivePath, destDir, password, onProgress, onLog, ct), CancellationToken.None);

    private static void Extract(string archivePath, string destDir, string? password,
        Action<ArchiveExtractor.ProgressInfo> onProgress, Action<string>? onLog, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(archivePath)) throw new FileNotFoundException("压缩包不存在", archivePath);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destDir));
        EnsureNoLinks(root, root);
        Directory.CreateDirectory(root);
        var compressedSize = new FileInfo(archivePath).Length;
        var clock = Stopwatch.StartNew();
        var lastReport = DateTime.MinValue;
        long written = 0;
        long totalUncompressed = 0;
        var completedFiles = 0;
        var totalFiles = 0;
        var encrypted = false;
        var writingFile = false;
        string currentFile = "";
        double lastPercent = 0;

        void Log(string message)
        {
            try { onLog?.Invoke(message); } catch { }
        }
        void Report(bool force, bool completed = false)
        {
            if (!force && (DateTime.UtcNow - lastReport).TotalMilliseconds < 100) return;
            lastReport = DateTime.UtcNow;
            var percent = totalUncompressed > 0 ? written * 100.0 / totalUncompressed :
                totalFiles > 0 ? completedFiles * 100.0 / totalFiles : 0;
            lastPercent = Math.Max(lastPercent, Math.Clamp(percent, 0, 99.9));
            var seconds = Math.Max(0.5, clock.Elapsed.TotalSeconds);
            var eta = lastPercent > 0.5 ? (100 - lastPercent) * seconds / lastPercent : 0;
            // 随机访问归档的文件指针会回跳，百分比按输出总量计算；压缩域读取量未知时不伪造。
            try
            {
                onProgress(new ArchiveExtractor.ProgressInfo(completed ? 100 : lastPercent, compressedSize,
                    0, written, written / seconds / (1024.0 * 1024.0), completed ? 0 : eta, currentFile));
            }
            catch { }
        }

        try
        {
            using var archive = ArchiveFactory.OpenArchive(archivePath, new ReaderOptions
            {
                Password = password,
                BufferSize = 1 << 20,
                Providers = FastProviders
            });
            var entries = archive.Entries.ToArray();
            ct.ThrowIfCancellationRequested();
            encrypted = entries.Any(entry => entry.IsEncrypted);
            if (encrypted && password is null) throw new ArchivePasswordException();
            if (!archive.IsComplete)
                throw new IncompleteArchiveException("Incomplete archive");
            foreach (var entry in entries)
            {
                if (entry.IsDirectory || IsLink(entry)) continue;
                totalFiles++;
                if (entry.Size > 0) totalUncompressed = SaturatingAdd(totalUncompressed, entry.Size);
            }
            ArchiveExtractionLimits.CheckDeclaredTotal(compressedSize, totalUncompressed);
            Log($"[*] 解压大小预检：压缩包 {compressedSize / (1024.0 * 1024):0.###} MiB，预计输出 {totalUncompressed / (1024.0 * 1024):0.###} MiB");

            long transferred = 0;
            archive.ReaderOptions.Progress = new InlineProgress(progress =>
            {
                ct.ThrowIfCancellationRequested();
                if (writingFile && progress.BytesTransferred > transferred)
                    written = SaturatingAdd(written, progress.BytesTransferred - transferred);
                transferred = Math.Max(transferred, progress.BytesTransferred);
                Report(false);
            });
            // ZIP 复用中央目录的条目尺寸，避免数据描述符丢失边界；固实 RAR 和 7z 顺序解码，
            // 避免对每个大镜像重复解压整个压缩块。
            using var zipSource = archive.Type == ArchiveType.Zip
                ? new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan)
                : null;
            using var reader = archive is ZipArchive zipArchive
                ? ZipReader.OpenReader(zipSource!, archive.ReaderOptions, zipArchive.Entries)
                : archive.IsSolid || archive.Type == ArchiveType.SevenZip
                    ? archive.ExtractAllEntries()
                    : ReaderFactory.OpenReader(archivePath, archive.ReaderOptions);
            using var cancellation = ct.Register(reader.Cancel);
            var options = new ExtractionOptions { Overwrite = true, CheckCrc = true, BufferSize = 1 << 20 };
            try
            {
                while (reader.MoveToNextEntry())
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = reader.Entry;
                    encrypted |= entry.IsEncrypted;
                    if (entry.IsEncrypted && password is null) throw new ArchivePasswordException();
                    transferred = 0;
                    var target = ResolvePath(root, entry.Key);
                    if (IsLink(entry) || target is null)
                    {
                        Log(IsLink(entry) ? "[!] 已跳过归档中的链接条目" : "[!] 已跳过不安全或无效的归档路径");
                        if (!entry.IsDirectory) reader.WriteEntryTo(Stream.Null);
                        continue;
                    }
                    EnsureNoLinks(root, target);
                    if (entry.IsDirectory)
                    {
                        Directory.CreateDirectory(target);
                        continue;
                    }
                    currentFile = Path.GetFileName(target);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    writingFile = true;
                    try { reader.WriteEntryToFile(target, options); }
                    finally { writingFile = false; }
                    var actualSize = new FileInfo(target).Length;
                    if (entry.Size >= 0 && actualSize != entry.Size)
                        throw new InvalidDataException("Archive entry size mismatch");
                    if (actualSize > transferred) written = SaturatingAdd(written, actualSize - transferred);
                    ArchiveExtractionLimits.CheckWritten(compressedSize, written);
                    completedFiles++;
                    Report(false);
                }
                ct.ThrowIfCancellationRequested();
                if (completedFiles == 0)
                    throw new InvalidDataException("压缩包中没有可解压的普通文件。");
                Report(true, completed: true);
            }
            catch
            {
                reader.Cancel();
                throw;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ReaderCancelledException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (ArchivePasswordException) { throw; }
        catch (SharpCompress.Common.CryptographicException) { throw new ArchivePasswordException(password is not null); }
        catch (System.Security.Cryptography.CryptographicException) { throw new ArchivePasswordException(password is not null); }
        catch (Exception ex) when (ex is IncompleteArchiveException or MultipartStreamRequiredException or MultiVolumeExtractionException)
        {
            throw new InvalidDataException("压缩包不完整或缺少分卷。请将全部分卷放在同一目录，并选择第一个分卷后重试。");
        }
        catch (NotSupportedException)
        {
            throw new NotSupportedException("压缩包使用了当前不支持的压缩或加密算法，请换用其他格式或压缩方式。");
        }
        catch (Exception ex) when (ex is InvalidDataException or SharpCompressException || ex.GetType().Name == "DataErrorException")
        {
            // 某些 AES ZIP 和 RAR 加密头在格式识别或读取条目之前就会因错误密码失败。
            if (encrypted || password is not null && HasEncryptedMetadata(archivePath, ct))
                throw new ArchivePasswordException(password is not null);
            throw new InvalidDataException("压缩包数据损坏、格式不支持或文件不完整，无法完成解压。");
        }
    }

    private static bool HasEncryptedMetadata(string archivePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var archive = ArchiveFactory.OpenArchive(archivePath, new ReaderOptions
            {
                Progress = new InlineProgress(_ => ct.ThrowIfCancellationRequested())
            });
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsEncrypted) return true;
            }
            return false;
        }
        catch (SharpCompress.Common.CryptographicException) { return true; }
        catch (System.Security.Cryptography.CryptographicException) { return true; }
        catch (Exception ex) when (ex is IOException or SharpCompressException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static long SaturatingAdd(long value, long addition) =>
        addition > long.MaxValue - value ? long.MaxValue : value + addition;

    private static bool IsLink(IEntry entry)
    {
        if (entry.LinkTarget is not null) return true;
        if (entry.Attrib is not { } attributes) return false;
        return (attributes & (int)FileAttributes.ReparsePoint) != 0 ||
            ((attributes >> 16) & 0xf000) == 0xa000 || (attributes & 0xf000) == 0xa000;
    }

    private static string? ResolvePath(string root, string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        var normalized = key.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains('\0')) return null;
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(part => part != ".").ToArray();
        if (parts.Length == 0) return null;
        foreach (var part in parts)
        {
            if (part == ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(c => char.IsControl(c) || "<>:\"|?*".Contains(c))) return null;
            var device = part.Split('.')[0];
            if (device.Equals("con", StringComparison.OrdinalIgnoreCase) ||
                device.Equals("prn", StringComparison.OrdinalIgnoreCase) ||
                device.Equals("aux", StringComparison.OrdinalIgnoreCase) ||
                device.Equals("nul", StringComparison.OrdinalIgnoreCase) ||
                device.Length == 4 && (device.StartsWith("com", StringComparison.OrdinalIgnoreCase) ||
                    device.StartsWith("lpt", StringComparison.OrdinalIgnoreCase)) && device[3] is >= '1' and <= '9') return null;
        }
        var target = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        return target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? target : null;
    }

    private static void EnsureNoLinks(string root, string target)
    {
        for (string? current = target; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("解压目标包含符号链接或重解析点，已停止解压。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private sealed class InlineProgress(Action<ProgressReport> callback) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value) => callback(value);
    }

    // The system inflater is faster, but a streaming ZIP data descriptor may omit the compressed
    // length. In that case retain the original inflater, which can return unused input bytes;
    // a native inflater reading ahead must not swallow the next entry or its descriptor.
    private sealed class BoundedDeflateProvider : CompressionProviderBase
    {
        private readonly SystemDeflateCompressionProvider _system = new();
        private readonly ICompressionProvider _compatible = CompressionProviderRegistry.Default.GetProvider(CompressionType.Deflate)!;
        public override CompressionType CompressionType => CompressionType.Deflate;
        public override bool SupportsCompression => false;
        public override bool SupportsDecompression => true;
        public override Stream CreateCompressStream(Stream destination, int compressionLevel) => throw new NotSupportedException();
        public override Stream CreateDecompressStream(Stream source) => _compatible.CreateDecompressStream(source);
        public override Stream CreateDecompressStream(Stream source, CompressionContext context) =>
            context.InputSize > 0 ? _system.CreateDecompressStream(source, context) : _compatible.CreateDecompressStream(source, context);
    }
}
