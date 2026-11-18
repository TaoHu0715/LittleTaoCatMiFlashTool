// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using RomExtractor.AbDownload.Part;

namespace RomExtractor.AbDownload.Destination;

/// <summary>
/// 下载目标抽象（忠实移植自原版 destination/DownloadDestination.kt）。
/// </summary>
public abstract class DownloadDestination
{
    public string OutputFile { get; }
    protected readonly List<DestWriter> FileParts = new();
    protected bool AllPartsDownloaded;
    protected long? RequestedToChangeLastModified;

    protected DownloadDestination(string outputFile)
    {
        OutputFile = Path.GetFullPath(outputFile);
    }

    protected virtual void OnAllFilePartsRemoved() => UpdateLastModified();

    public virtual void OnAllPartsCompleted(Action<int?>? onProgressUpdate = null)
    {
        AllPartsDownloaded = true;
        CleanUpJunkFiles();
        UpdateLastModified();
    }

    public virtual void CleanUpJunkFiles() { }

    public abstract DestWriter GetWriterFor(IDownloadPart part);
    public abstract bool CanGetFileWriter();

    public DestWriter? ReturnIfAlreadyHaveWriter(long partId)
    {
        lock (this) return FileParts.FirstOrDefault(w => w.Id == partId);
    }

    public virtual void DeleteOutputFile()
    {
        if (File.Exists(OutputFile)) File.Delete(OutputFile);
    }

    public abstract Task PrepareFile(Action<int?> onProgressUpdate);
    public abstract Task<bool> IsDownloadedPartsValid();
    public abstract void Flush();

    public virtual void OnPartCancelled(IDownloadPart part)
    {
        lock (this)
        {
            var removed = FileParts.RemoveAll(w => w.Id == part.GetID());
            if (removed > 0 && FileParts.Count == 0) OnAllFilePartsRemoved();
        }
    }

    /// <summary>完成后要设置的 Last-Modified 时间戳（毫秒）。</summary>
    public void SetLastModified(long? timestamp) => RequestedToChangeLastModified = timestamp;

    protected virtual void UpdateLastModified()
    {
        try
        {
            if (RequestedToChangeLastModified is { } t && File.Exists(OutputFile))
                File.SetLastWriteTimeUtc(OutputFile, DateTimeOffset.FromUnixTimeMilliseconds(t).UtcDateTime);
        }
        catch { }
    }

    /// <summary>使用后本对象需重建（对齐原版 moveOutput）。</summary>
    public virtual void MoveOutput(string to)
    {
        if (File.Exists(OutputFile))
        {
            try { IncompleteFileUtil.AtomicMove(OutputFile, to); }
            catch (Exception e)
            {
                throw new InvalidOperationException($"Failed to move output file to the new destination: {e.Message}", e);
            }
        }
    }

    public static void PrepareDestinationFolder(string outputFile)
    {
        var parent = Path.GetDirectoryName(outputFile);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
            if (!Directory.Exists(parent))
                throw new IOException($"can't create folder for destination file {parent}");
        }
    }
}
