// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.Destination;

/// <summary>
/// 不完整文件工具（忠实移植自原版 destination/IncompleteFileUtil.kt）。
/// 下载中的文件加后缀 .dl-{id}.abdm.part，完成后原子改名。
/// </summary>
public static class IncompleteFileUtil
{
    private const int SystemMaximumFileLength = 255;
    private const int SystemMaximumFullPathLength = 259;

    private static string CreateExtension(long id) => $".dl-{id}.abdm.part";

    /// <summary>给文件加上不完整标记（超长路径会截断，对齐原版）。</summary>
    public static string AddIncompleteIndicator(string file, long id)
    {
        var ext = CreateExtension(id);
        var dir = Path.GetDirectoryName(file) ?? "";
        var name = Path.GetFileName(file);
        if (name.EndsWith(ext, StringComparison.Ordinal)) return file;

        string trimmed;
        if (OperatingSystem.IsWindows())
        {
            var parentPathLength = dir.Length + 1;
            var take = Math.Max(0, SystemMaximumFullPathLength - (parentPathLength + ext.Length));
            trimmed = name[..Math.Min(take, name.Length)];
        }
        else
        {
            trimmed = name[..Math.Min(Math.Max(0, SystemMaximumFileLength - ext.Length), name.Length)];
        }
        return Path.Combine(dir, trimmed + ext);
    }

    /// <summary>原子移动：同分区直接重命名，跨分区复制+删除。</summary>
    public static void AtomicMove(string source, string destination)
    {
        var sourceDir = Path.GetDirectoryName(Path.GetFullPath(source));
        var destDir = Path.GetDirectoryName(Path.GetFullPath(destination));
        if (string.Equals(sourceDir, destDir, StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(destination)) File.Delete(destination);
            File.Move(source, destination);
        }
        else
        {
            if (File.Exists(destination)) File.Delete(destination);
            File.Copy(source, destination, true);
            File.Delete(source);
        }
    }
}
