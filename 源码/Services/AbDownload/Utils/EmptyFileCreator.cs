// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using System.Runtime.InteropServices;

namespace RomExtractor.AbDownload.Utils;

/// <summary>
/// 稀疏文件创建器（忠实移植自原版 utils/EmptyFileCreator.kt）。
/// 支持磁盘空间检查、稀疏文件（Windows FSCTL_SET_SPARSE）、已存在文件按需扩容/截断。
/// </summary>
public sealed class EmptyFileCreator
{
    private const uint FSCTL_SET_SPARSE = 0x000900C4;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, uint nInBufferSize,
        IntPtr lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    /// <summary>
    /// 准备目标文件（对齐原版 prepareFile）。
    /// length == -1 表示未知长度（清空文件）；否则预分配到指定长度。
    /// onProgress(null) 表示走稀疏文件（无填充进度）。
    /// </summary>
    public void PrepareFile(string path, long length, Action<int?>? onProgress = null)
    {
        if (length < -1) throw new ArgumentOutOfRangeException(nameof(length));
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        onProgress?.Invoke(0);
        if (length == -1)
        {
            using (new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)) { }
            onProgress?.Invoke(100);
            return;
        }

        var remainingSpace = GetRemainingSpace(dir);
        if (File.Exists(path))
        {
            var currentLength = new FileInfo(path).Length;
            var required = length - currentLength;
            if (required > remainingSpace)
                throw new Exceptions.NoSpaceInStorageException(remainingSpace, required);

            if (currentLength > length)
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                fs.SetLength(length);
                onProgress?.Invoke(100);
                return;
            }
            if (currentLength < length)
            {
                // 已存在的文件（如续传的 .dl 断点）用追加扩展，保留已有数据，绝不截断
                FillOutput(path, length, onProgress);
                onProgress?.Invoke(100);
                return;
            }
            onProgress?.Invoke(100);
            return;
        }

        if (length > remainingSpace)
            throw new Exceptions.NoSpaceInStorageException(remainingSpace, length);

        if (TryCreateSparse(path))
        {
            onProgress?.Invoke(null);
            WriteAtLast(path, length);
        }
        else
        {
            using (new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)) { }
            FillOutput(path, length, onProgress);
        }
        onProgress?.Invoke(100);
    }

    private static bool TryCreateSparse(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            return DeviceIoControl(fs.SafeFileHandle.DangerousGetHandle(), FSCTL_SET_SPARSE,
                IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        catch { return false; }
    }

    private static void WriteAtLast(string path, long length)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        // 空文件（0 字节下载）的边界保护：TryCreateSparse 已建好 0 字节文件，无需再补尾字节；
        // 此时 Seek(length - 1) 即 Seek(-1) 会抛 ArgumentOutOfRangeException
        if (length <= 0) return;
        fs.Seek(length - 1, SeekOrigin.Begin);
        fs.WriteByte(0);
    }

    private static void FillOutput(string path, long length, Action<int?>? onProgress)
    {
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None, 1 << 20);
        var buffer = new byte[81920];
        var written = fs.Length;
        while (written < length)
        {
            var count = (int)Math.Min(buffer.Length, length - written);
            if (count <= 0) break;
            fs.Write(buffer, 0, count);
            written += count;
            onProgress?.Invoke((int)(written * 100 / length));
        }
    }

    private static long GetRemainingSpace(string? dir)
    {
        try
        {
            var root = string.IsNullOrEmpty(dir)
                ? Path.GetPathRoot(Environment.CurrentDirectory)!
                : Path.GetPathRoot(Path.GetFullPath(dir))!;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return long.MaxValue; }
    }
}
