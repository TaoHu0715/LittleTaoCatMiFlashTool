// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using Microsoft.Win32.SafeHandles;
using RomExtractor.AbDownload.Part;
using RomExtractor.AbDownload.Utils;

namespace RomExtractor.AbDownload.Destination;

/// <summary>
/// 单文件下载目标（忠实移植自原版 destination/SimpleDownloadDestination.kt）。
/// 所有分段共用一个 SafeFileHandle，各自在偏移处直写。
/// </summary>
public sealed class SimpleDownloadDestination : DownloadDestination
{
    public bool AppendExtensionToIncompleteDownloads { get; }
    public long DownloadId { get; }
    private readonly Utils.EmptyFileCreator _emptyFileCreator;

    private string? _incompleteFile;
    public string IncompleteFile =>
        _incompleteFile ??= IncompleteFileUtil.AddIncompleteIndicator(OutputFile, DownloadId);

    private string FileToWrite => AppendExtensionToIncompleteDownloads ? IncompleteFile : OutputFile;

    private SafeFileHandle? _fileHandle;
    private readonly object _handleLock = new();

    private SafeFileHandle FileHandle
    {
        get
        {
            lock (_handleLock)
            {
                return _fileHandle ??= InitFileHandle();
            }
        }
    }

    private SafeFileHandle InitFileHandle()
    {
        var handle = File.OpenHandle(FileToWrite, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        _fileHandle = handle;
        return handle;
    }

    private void RemoveFileHandle()
    {
        lock (_handleLock)
        {
            try { _fileHandle?.Dispose(); } catch { }
            _fileHandle = null;
        }
    }

    public SimpleDownloadDestination(string file, Utils.EmptyFileCreator emptyFileCreator,
        bool appendExtensionToIncompleteDownloads, long downloadId) : base(file)
    {
        _emptyFileCreator = emptyFileCreator;
        AppendExtensionToIncompleteDownloads = appendExtensionToIncompleteDownloads;
        DownloadId = downloadId;
    }

    protected override void OnAllFilePartsRemoved()
    {
        base.OnAllFilePartsRemoved();
        RemoveFileHandle();
    }

    public override void OnAllPartsCompleted(Action<int?>? onProgressUpdate = null)
    {
        if (AppendExtensionToIncompleteDownloads)
        {
            if (!File.Exists(IncompleteFile)) return;
            RemoveFileHandle(); // 先释放句柄，否则 Windows 下无法改名
            var completeFile = OutputFile;
            if (File.Exists(completeFile)) File.Delete(completeFile);
            try { IncompleteFileUtil.AtomicMove(IncompleteFile, completeFile); }
            catch (Exception e)
            {
                throw new InvalidOperationException($"failed to move .part file to the actual output file! {e.Message}", e);
            }
        }
        base.OnAllPartsCompleted(onProgressUpdate);
    }

    public long OutputSize { get; set; } = -1;

    public override DestWriter GetWriterFor(IDownloadPart part)
    {
        if (!CanGetFileWriter())
            throw new InvalidOperationException("First check then ask for...");

        var existing = ReturnIfAlreadyHaveWriter(part.GetID());
        if (existing is not null) return existing;

        var writer = new DestWriter(part.GetID(), FileToWrite, part.Current, FileHandle);
        lock (this) FileParts.Add(writer);
        return writer;
    }

    public override void Flush()
    {
        lock (_handleLock)
        {
            try { if (_fileHandle is not null) RandomAccess.FlushToDisk(_fileHandle); } catch { }
        }
    }

    public void PrepareDestinationFolder() => PrepareDestinationFolder(FileToWrite);

    public override Task PrepareFile(Action<int?> onProgressUpdate)
    {
        var fileToWrite = FileToWrite;
        PrepareDestinationFolder(fileToWrite);
        return Task.Run(() => _emptyFileCreator.PrepareFile(fileToWrite, OutputSize, onProgressUpdate));
    }

    public override Task<bool> IsDownloadedPartsValid()
    {
        var targetFile = FileToWrite;
        var exists = File.Exists(targetFile);
        var equal = exists && new FileInfo(targetFile).Length == OutputSize;
        return Task.FromResult(exists && equal);
    }

    public override bool CanGetFileWriter() => true;

    public override void MoveOutput(string to)
    {
        if (AppendExtensionToIncompleteDownloads)
        {
            if (File.Exists(IncompleteFile))
            {
                try
                {
                    IncompleteFileUtil.AtomicMove(IncompleteFile,
                        IncompleteFileUtil.AddIncompleteIndicator(to, DownloadId));
                }
                catch (Exception e)
                {
                    throw new InvalidOperationException($"Failed to move .part file to the new destination: {e.Message}", e);
                }
            }
        }
        base.MoveOutput(to);
    }

    public override void CleanUpJunkFiles()
    {
        if (File.Exists(IncompleteFile)) File.Delete(IncompleteFile);
    }
}
