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
        _window.Activate();
        // 退出时释放 USB 事件监听，避免残留的 WMI watcher
        _window.Closed += (_, _) =>
        {
            try { RomExtractor.Services.DeviceMonitor.StopAutoPolling(); } catch { }
        };

        Task.Run(() =>
        {
            try { EncryptedLogger.StartSession(); } catch { }
            try { AutoCleanOldLogs(); } catch { }
            StartLogCleanTimer();
            RomExtractor.Services.DeviceMonitor.StartAutoPolling();
        });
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
}
