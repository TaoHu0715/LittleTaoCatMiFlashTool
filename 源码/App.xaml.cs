using Microsoft.UI.Xaml;
using RomExtractor.Services;
using System.Threading;
using System.Threading.Tasks;

namespace RomExtractor;

public partial class App : Application
{
    public static Window? MainWindowInstance { get; private set; }

    /// <summary>链接解析页 → 提取页 的直链中转。</summary>
    public static string? PendingUrl { get; set; }

    /// <summary>GKI 内核页 → Root 修补页 的文件中转（boot.img / AK3 zip）。</summary>
    public static string? PendingPatchFile { get; set; }

    private Window? _window;
    private static Timer? _logCleanTimer;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            RomExtractor.Services.CrashLog.WriteException("UEX", e.Exception);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { EncryptedLogger.Close(); } catch { }
            RomExtractor.Services.DownloadManager.SaveTasks();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        MainWindowInstance = _window;
        _window.Closed += (_, _) =>
        {
            _logCleanTimer?.Dispose();
            _logCleanTimer = null;
            try { DeviceMonitor.StopDeviceWatch(); } catch { }
        };
        _window.Activate();

        // ═══ 应用保存的背景材质：必须在 Activate 之后，否则合成器背衬连接失败（实证） ═══
        try
        {
            ((MainWindow)_window).ApplyBackdrop(AppSettings.GetString("Backdrop"));
        }
        catch (Exception ex)
        {
            CrashLog.WriteException("StartupBackdrop", ex);
        }
        StartBackgroundServices();
    }

    private static void StartLogCleanTimer()
    {
        // 每小时检查一次，自动清理过期日志
        _logCleanTimer = new Timer(_ =>
        {
            try { AutoCleanOldLogs(); } catch { }
        }, null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
    }

    private static void AutoCleanOldLogs()
    {
        var days = AppSettings.LogRetentionDays;
        if (days >= 9999) return;

        var dir = EncryptedLogger.LogDir;
        var cutoff = DateTime.Now.AddDays(-days);
        foreach (var f in Directory.GetFiles(dir, "session_*.log"))
        {
            if (File.GetLastWriteTime(f) < cutoff)
                File.Delete(f);
        }
    }

    /// <summary>启动时清理历史残留的临时目录（如崩溃或异常断电留下的动辄数 GB 的 fbflash_*、ota_*、magisk_apk_* 目录）。</summary>
    private static void AutoCleanOrphanTempDirs()
    {
        try
        {
            var temp = Path.GetTempPath();
            var cutoff = DateTime.Now.AddHours(-2);
            var prefixes = new[] { "fbflash_", "ota_", "magisk_apk_", "romextractor_" };
            foreach (var d in Directory.GetDirectories(temp))
            {
                var name = Path.GetFileName(d);
                if (prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                {
                    try
                    {
                        if (Directory.GetLastWriteTime(d) < cutoff)
                            Directory.Delete(d, true);
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    private void StartBackgroundServices()
    {
        _ = Task.Run(() =>
        {
            try { EncryptedLogger.StartSession(); } catch { }
            try { DeviceMonitor.StartDeviceWatch(); }
            catch (Exception ex) { CrashLog.WriteException("StartupDeviceWatch", ex); }
            try { AutoCleanOldLogs(); } catch { }
            try { AutoCleanOrphanTempDirs(); } catch { }
            try { StartLogCleanTimer(); } catch { }
        });
        _ = Task.Run(async () =>
        {
            // Keep network work off the launch path so startup and device controls stay responsive.
            await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            await RomExtractor.Pages.SettingsPage.CheckForUpdatesQuietlyAsync().ConfigureAwait(false);
        });
    }
}
