// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.Utils;

/// <summary>
/// 文件名工具（忠实移植自原版 utils/FileNameUtil.kt）。
/// </summary>
public static class FileNameUtil
{
    /// <summary>取扩展名（不含点）。无扩展名返回 null。</summary>
    public static string? GetExtensionOrNull(string filename)
    {
        var idx = filename.LastIndexOf('.');
        if (idx < 0 || idx == filename.Length - 1) return null;
        var ext = filename[(idx + 1)..];
        return ext.Length == 0 ? null : ext;
    }

    /// <summary>若文件已存在则生成 name_1、name_2 … 直到不存在的第一个名字。</summary>
    public static string NumberedIfExists(string filename)
    {
        if (!File.Exists(filename)) return filename;
        var dir = Path.GetDirectoryName(filename) ?? "";
        var name = Path.GetFileNameWithoutExtension(filename);
        var ext = Path.GetExtension(filename); // 含点
        var counter = 1;
        while (true)
        {
            var candidate = Path.Combine(dir, $"{name}_{counter}{ext}");
            if (!File.Exists(candidate)) return candidate;
            counter++;
        }
    }

    /// <summary>
    /// 替换扩展名。若原文件无扩展名：appendIfNotExists=true 时追加 [.]newExtension，否则原样返回。
    /// </summary>
    public static string ReplaceExtension(string filename, string newExtension, bool appendIfNotExists = true)
    {
        var ext = GetExtensionOrNull(filename);
        if (ext is null)
            return appendIfNotExists ? $"{filename}.{newExtension}" : filename;
        return filename[..^ext.Length] + newExtension;
    }
}
