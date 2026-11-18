// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using Microsoft.Win32.SafeHandles;

namespace RomExtractor.AbDownload.Destination;

/// <summary>
/// 独立写缓冲（忠实移植自原版 destination/DestWriter.kt）。
/// 通过共享的 SafeFileHandle + RandomAccess 在指定偏移写入。
/// </summary>
public sealed class DestWriter : IDisposable
{
    public long Id { get; }
    public string File { get; }
    public long SeekPos { get; set; }
    public SafeFileHandle Handle { get; }

    private enum WriterStatus { NotPrepared, Preparing, Prepared, Writing, Finished }
    private WriterStatus _status = WriterStatus.NotPrepared;

    public DestWriter(long id, string file, long seekPos, SafeFileHandle handle)
    {
        Id = id;
        File = file;
        SeekPos = seekPos;
        Handle = handle;
    }

    public void Prepare()
    {
        if (_status != WriterStatus.NotPrepared)
            throw new InvalidOperationException($"already prepared : status={_status}");
        if (!System.IO.File.Exists(File))
            throw new InvalidOperationException("file not exists, can't prepare file");
        _status = WriterStatus.Preparing;
        _status = WriterStatus.Prepared;
    }

    public void Release()
    {
        _status = WriterStatus.NotPrepared;
    }

    public void Write(ReadOnlySpan<byte> buffer)
    {
        var current = _status;
        if (current == WriterStatus.NotPrepared) throw new InvalidOperationException("first prepare");
        if (current == WriterStatus.Finished) throw new InvalidOperationException("finished still writing?");
        if (current == WriterStatus.Prepared) _status = WriterStatus.Writing;

        RandomAccess.Write(Handle, buffer, SeekPos);
        SeekPos += buffer.Length;
    }

    public void Use(Action<DestWriter> block)
    {
        Prepare();
        try
        {
            block(this);
        }
        finally
        {
            try { Release(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_status != WriterStatus.NotPrepared) Release();
    }
}
