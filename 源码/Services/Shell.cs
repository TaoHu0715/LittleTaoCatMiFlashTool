using System;
using System.Diagnostics;

namespace RomExtractor.Services;

/// <summary>打开 Windows 资源管理器的统一入口（各页面的「打开输出目录」都走这里）。</summary>
public static class Shell
{
    /// <summary>打开目录；selectFile 非空时打开所在目录并定位到该文件。</summary>
    public static void OpenDirectory(string? dir, string? selectFile = null)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(selectFile))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{selectFile}\"") { UseShellExecute = true });
            else if (!string.IsNullOrWhiteSpace(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir.TrimEnd('\\')}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            try { EncryptedLogger.Log("ERROR", "Shell-打开目录", ex.ToString()); } catch { }
        }
    }
}
