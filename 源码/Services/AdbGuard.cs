using System.Diagnostics;

namespace RomExtractor.Services;

/// <summary>
/// 应用退出时清掉本副本拉起的 adb/fastboot/scrcpy 进程。一律按可执行文件路径圈定
/// （本目录 + %APPDATA%\RomExtractor 覆盖目录），绝不按名字全杀：adb server 是 5037
/// 端口单例，谁先拉起就落在谁家目录下——落在别的目录的 server 属于别的工具（或本工具
/// 另一份副本）人家可能正拿它跑推送/刷写，按名字全杀会打断在飞操作；本副本自己拉起的
/// server 必在本目录下，照常带走，别人下次调用 adb 会自动重建。
/// scrcpy 必须清：投屏窗口的看护/重连逻辑都在本进程里，宿主退出后窗口会成为无人管理的孤儿。
/// </summary>
internal static class AdbGuard
{
    public static void KillOurs()
    {
        try
        {
            var roots = new[]
            {
                AppContext.BaseDirectory,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RomExtractor"),
            };
            foreach (var name in new[] { "adb", "fastboot", "scrcpy" })
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        var path = p.MainModule?.FileName;
                        if (path is not null)
                            foreach (var r in roots)
                                if (path.StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                                {
                                    p.Kill(entireProcessTree: true);
                                    break;
                                }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
        }
        catch { }
    }
}
