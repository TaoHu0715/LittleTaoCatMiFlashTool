using Microsoft.Win32;

namespace RomExtractor.Services;

/// <summary>统一下载/产物/修补路径。</summary>
public static class TaoCatPaths
{
    /// <summary>用户自定义 ABK 产物根目录（null/空 = 默认 下载文件夹\TaoCat\ABK\）。</summary>
    public static string? CustomAbkRoot { get; set; }

    private static string AbkRootStorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RomExtractor", "abk_dir.txt");

    public static string? LoadAbkRoot()
    {
        try
        {
            if (!File.Exists(AbkRootStorePath)) return null;
            var dir = File.ReadAllText(AbkRootStorePath).Trim();
            if (dir.Length == 0) return null;
            CustomAbkRoot = dir;
            return dir;
        }
        catch
        {
            return null;
        }
    }

    public static void SaveAbkRoot(string? dir)
    {
        try
        {
            var path = AbkRootStorePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, dir ?? "");
        }
        catch
        {
        }
    }

    /// <summary>真实下载文件夹（注册表 User Shell Folders，用户改过目录也读得到；失败回退 ~\Downloads）。</summary>
    public static string DownloadsRoot()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            var raw = key?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") as string;
            if (!string.IsNullOrEmpty(raw))
            {
                var expanded = Environment.ExpandEnvironmentVariables(raw);
                if (Directory.Exists(expanded)) return expanded;
            }
        }
        catch
        {
            // 注册表读取失败时回退
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>下载根：TaoCat\。</summary>
    public static string DownloadRoot() => Path.Combine(DownloadsRoot(), "TaoCat");

    public static string ManagedDownloadsDir() => Path.Combine(DownloadRoot(), "Downloads");

    public static string RootManagerDir() => Path.Combine(DownloadRoot(), "RootManagers");

    /// <summary>GKI/ABK 构建产物根目录：默认 下载文件夹\TaoCat\ABK\；用户自定义后为所选目录。</summary>
    public static string AbkRoot() => CustomAbkRoot is { Length: > 0 } d
        ? d.TrimEnd('\\', '/')
        : Path.Combine(DownloadRoot(), "ABK");

    /// <summary>GKI/ABK 构建产物目录：{产物根}\run{id}\（每个运行一个目录）。</summary>
    public static string AbkDir(long runId) => Path.Combine(AbkRoot(), $"run{runId}");

    /// <summary>镜像修补/替换产物目录：TaoCat\patched\。</summary>
    public static string PatchDir() => Path.Combine(DownloadRoot(), "patched");
}
