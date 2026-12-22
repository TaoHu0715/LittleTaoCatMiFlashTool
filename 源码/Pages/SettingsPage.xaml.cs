using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using RomExtractor.Services;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RomExtractor.Pages;

public sealed partial class SettingsPage : Page
{
    private bool _loading;
    private static int _autoUpdateCheckStarted;

    public SettingsPage()
    {
        InitializeComponent();
        LoadTheme();
        LoadRetentionPolicy();
        RefreshLogStats();
        BuildAboutInfo();
        BuildLicenses();
        AutoCheckUpdatesBox.IsChecked = AppSettings.GetBool("AutoCheckUpdates", true);
        // 自定义 su 路径：先填初值再挂事件，避免程序化赋值被当成用户改动
        SuPathBox.Text = AppSettings.GetString("SuPath") ?? "";
        SuPathBox.TextChanged += OnSuPathChanged;
    }

    #region Root / su

    private void OnSuPathChanged(object sender, TextChangedEventArgs e)
    {
        // 实时落盘 + 清 su 风格缓存（下次命令按新路径重新探测；清缓存无副作用）
        AppSettings.Set("SuPath", SuPathBox.Text.Trim());
        AndroidTools.ResetSuStyle();
    }

    #endregion

    private void OnPageLoaded(object sender, RoutedEventArgs e) { }

    private void OnAutoCheckUpdatesChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettings.Set("AutoCheckUpdates", AutoCheckUpdatesBox.IsChecked == true);
    }

    /// <summary>Quiet startup check: only query signed-release metadata; never download or launch an installer.</summary>
    public static async Task CheckForUpdatesQuietlyAsync()
    {
        if (!AppSettings.GetBool("AutoCheckUpdates", true) ||
            Interlocked.Exchange(ref _autoUpdateCheckStarted, 1) != 0) return;

        try
        {
            var architecture = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.Arm64 => "arm64",
                _ => null
            };
            if (architecture is null) return;
            var currentVersion = GetCurrentVersionText();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var update = await AppUpdateService.CheckAsync(currentVersion, architecture, timeout.Token);
            if (update is null) return;
            var dispatcher = App.MainWindowInstance?.DispatcherQueue;
            dispatcher?.TryEnqueue(() =>
            {
                if (App.MainWindowInstance?.Content is not FrameworkElement root || root.XamlRoot is null) return;
                var dialog = new ContentDialog
                {
                    Title = $"发现新版本 {update.Version}",
                    Content = $"当前版本：{currentVersion}\n发现更新：{update.Version}"
                              + (update.IsPrerelease ? "（预发布版）" : "")
                              + "\n\n是否立即打开设置页面的联网更新下载入口？不会自动下载或安装。",
                    PrimaryButtonText = "查看更新",
                    CloseButtonText = "稍后",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = root.XamlRoot
                };
                _ = ShowQuietUpdatePromptAsync(dialog);
            });
        }
        catch (Exception ex)
        {
            try { EncryptedLogger.Log("WARN", "自动更新检查", ErrorText.Describe(ex)); } catch { }
        }
    }

    private static async Task ShowQuietUpdatePromptAsync(ContentDialog dialog)
    {
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                var main = App.MainWindowInstance as MainWindow;
                main?.NavigateFromUpdatePrompt();
            }
        }
        catch (Exception ex)
        {
            try { EncryptedLogger.Log("WARN", "自动更新提示", ErrorText.Describe(ex)); } catch { }
        }
    }

    #region 日志管理

    private void RefreshLogStats()
    {
        var dir = EncryptedLogger.LogDir;
        LogPathText.Text = dir;
        try
        {
            var files = Directory.GetFiles(dir, "session_*.log");
            var totalSize = files.Sum(f => new FileInfo(f).Length);
            var sizeStr = totalSize > 1024 * 1024
                ? $"{totalSize / 1024.0 / 1024.0:F1} MB"
                : $"{totalSize / 1024.0:F0} KB";
            LogStatsText.Text = $"{files.Length} 个文件，共 {sizeStr}";
        }
        catch
        {
            LogStatsText.Text = "无法读取";
        }
    }

    private void LoadRetentionPolicy()
    {
        _loading = true;
        try
        {
            var days = AppSettings.LogRetentionDays;
            for (int i = 0; i < RetentionDaysBox.Items.Count; i++)
            {
                if ((RetentionDaysBox.Items[i] as ComboBoxItem)?.Tag?.ToString() == days.ToString())
                {
                    RetentionDaysBox.SelectedIndex = i;
                    break;
                }
            }
        }
        catch { RetentionDaysBox.SelectedIndex = 2; }
        _loading = false;
    }

    private void OnRetentionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var tag = (RetentionDaysBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "30";
        try
        {
            AppSettings.LogRetentionDays = int.Parse(tag);
        }
        catch { }
    }

    private async void OnCleanNow(object sender, RoutedEventArgs e)
    {
        var dir = EncryptedLogger.LogDir;
        var currentFile = EncryptedLogger.CurrentFile;
        int deleted = 0;
        long freed = 0;

        try
        {
            foreach (var f in Directory.GetFiles(dir, "session_*.log"))
            {
                // 当前会话正在写的日志不能删：删了本次日志断档，文件句柄占用还可能让删除失败
                if (!string.IsNullOrEmpty(currentFile) &&
                    string.Equals(f, currentFile, StringComparison.OrdinalIgnoreCase))
                    continue;
                var size = new FileInfo(f).Length;
                File.Delete(f);
                freed += size;
                deleted++;
            }
        }
        catch { }

        RefreshLogStats();

        var dialog = new ContentDialog
        {
            Title = deleted > 0 ? "清理完成" : "没有可清理的日志",
            Content = deleted > 0
                ? $"已删除 {deleted} 个日志文件，释放 {(freed / 1024.0):F0} KB 空间（当前会话日志保留）"
                : "没有可清理的历史日志（当前会话日志保留）",
            CloseButtonText = "确定",
            XamlRoot = XamlRoot
        };
        await dialog.ShowAsync();
    }

    private async void OnOpenLogFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri(EncryptedLogger.LogDir));
        }
        catch { }
    }

    #endregion

    private void LoadTheme()
    {
        _loading = true;
        var root = App.MainWindowInstance?.Content as FrameworkElement;
        if (root is null) { _loading = false; return; }
        ThemeBox.SelectedIndex = root.RequestedTheme switch
        {
            ElementTheme.Light => 1,
            ElementTheme.Dark => 2,
            _ => 0
        };
        // 材质固定为亚克力（选择器已按需求移除，旧配置 none/mica 由 ApplyBackdrop 归一）
        AccentBox.SelectedIndex = AppSettings.GetString("AccentMode") == "monet" ? 1 : 0;
        ReextractAccentBtn.Visibility = AccentBox.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        AccentStatusText.Text = Services.MonetAccent.LastStatus;
        _loading = false;
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var root = App.MainWindowInstance?.Content as FrameworkElement;
        if (root is null) return;
        var tag = (ThemeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        // "跟随系统"立即落成明确的浅/深（Default 模糊态会让材质层/内容主题混搭成糊——实证）
        root.RequestedTheme = tag switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => MainWindow.ResolveSystemTheme()
        };
        try
        {
            AppSettings.Theme = tag ?? AppSettings.DefaultTheme;
        }
        catch { }
    }

    private void OnAccentChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var tag = (AccentBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "system";
        try
        {
            AppSettings.Set("AccentMode", tag);
            (App.MainWindowInstance as MainWindow)?.ApplyAccent(tag);
            ReextractAccentBtn.Visibility = tag == "monet" ? Visibility.Visible : Visibility.Collapsed;
            AccentStatusText.Text = Services.MonetAccent.LastStatus;
        }
        catch { }
    }

    private void OnReextractAccent(object sender, RoutedEventArgs e)
    {
        try
        {
            (App.MainWindowInstance as MainWindow)?.ApplyAccent("monet");
            AccentStatusText.Text = Services.MonetAccent.LastStatus;
        }
        catch { }
    }

    private void BuildAboutInfo()
    {
        AddInfoRow(AboutStack, "版本", GetCurrentVersionText());
        AddInfoRow(AboutStack, "作者", "Little TaoCat Mi Flash Tool");
        AddInfoRow(AboutStack, "运行时", $"{RuntimeInformation.FrameworkDescription} / WinUI 3 (Windows App SDK)");
        AddInfoRow(AboutStack, "运行模式", DetectRunMode());
    }

    private static string GetCurrentVersionText()
    {
        // InformationalVersion retains the Beta suffix that AssemblyVersion omits.
        var path = System.Reflection.Assembly.GetEntryAssembly()?.Location;
        return (!string.IsNullOrEmpty(path) ? FileVersionInfo.GetVersionInfo(path).ProductVersion : null)
               ?? System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0";
    }

    private async void OnCheckUpdates(object sender, RoutedEventArgs e)
    {
        CheckUpdatesBtn.IsEnabled = false;
        UpdateStatusText.Text = "正在查询 GitHub Releases…";
        try
        {
            var architecture = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.Arm64 => "arm64",
                _ => throw new PlatformNotSupportedException("联网更新仅支持 x64 和 ARM64 Windows。")
            };
            var update = await AppUpdateService.CheckAsync(GetCurrentVersionText(), architecture);
            if (update is null)
            {
                UpdateStatusText.Text = "当前版本已是最新。";
                await ShowUpdateMessageAsync("已是最新版本",
                    $"当前版本：{GetCurrentVersionText()}\n\nGitHub Releases 中没有更高且通过签名校验配置检查的版本。");
                return;
            }

            UpdateStatusText.Text = $"发现新版本 {update.Version}";
            if (DetectRunMode().StartsWith("便携版", StringComparison.Ordinal))
            {
                var portableDialog = new ContentDialog
                {
                    Title = $"发现新版本 {update.Version}",
                    Content = "当前运行的是便携版。为避免覆盖正在运行的文件，便携版更新请打开 GitHub 发布页下载对应架构的 ZIP，再解压到新目录。",
                    PrimaryButtonText = "打开发布页",
                    CloseButtonText = "稍后",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = XamlRoot
                };
                if (await portableDialog.ShowAsync() == ContentDialogResult.Primary)
                    await Windows.System.Launcher.LaunchUriAsync(new Uri(update.ReleaseUrl));
                return;
            }

            var notes = string.IsNullOrWhiteSpace(update.ReleaseNotes)
                ? "此版本没有附带更新说明。"
                : update.ReleaseNotes.Trim();
            if (notes.Length > 1800) notes = notes[..1800] + "\n…";
            var downloadDialog = new ContentDialog
            {
                Title = $"发现新版本 {update.Version}",
                Content = $"当前版本：{GetCurrentVersionText()}\n更新版本：{update.Version}" +
                          (update.IsPrerelease ? "（预发布版）" : "") +
                          $"\n\n更新说明：\n{notes}\n\n下载完成后会先验证发布者签名和 SHA-256，再询问是否启动安装器。",
                PrimaryButtonText = "下载并验证",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (await downloadDialog.ShowAsync() != ContentDialogResult.Primary)
            {
                UpdateStatusText.Text = "已取消更新。";
                return;
            }

            var progress = new Progress<double>(percent =>
                UpdateStatusText.Text = $"正在下载并校验… {percent:0}%");
            var installerPath = await AppUpdateService.DownloadAndVerifyInstallerAsync(update, progress);
            UpdateStatusText.Text = "安装包签名清单和 SHA-256 校验通过。";
            var installDialog = new ContentDialog
            {
                Title = "安装包验证通过",
                Content = $"已验证：{Path.GetFileName(installerPath)}\n\n现在启动安装器吗？启动后安装器会关闭本程序以完成覆盖更新。",
                PrimaryButtonText = "启动安装器",
                SecondaryButtonText = "打开下载目录",
                CloseButtonText = "稍后",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            var choice = await installDialog.ShowAsync();
            if (choice == ContentDialogResult.Primary)
            {
                Process.Start(new ProcessStartInfo(installerPath) { UseShellExecute = true });
                UpdateStatusText.Text = "安装器已启动；本程序将在安装器确认后关闭。";
            }
            else if (choice == ContentDialogResult.Secondary)
            {
                Process.Start(new ProcessStartInfo(Path.GetDirectoryName(installerPath)!)
                    { UseShellExecute = true });
                UpdateStatusText.Text = "已打开经过校验的安装包所在目录。";
            }
            else
            {
                UpdateStatusText.Text = "安装包已验证并保存在临时更新目录，可稍后启动。";
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "更新检查失败。";
            await ShowUpdateMessageAsync("更新检查失败", ErrorText.Describe(ex));
        }
        finally
        {
            CheckUpdatesBtn.IsEnabled = true;
        }
    }

    private async Task ShowUpdateMessageAsync(string title, string content)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            CloseButtonText = "确定",
            XamlRoot = XamlRoot
        };
        await dialog.ShowAsync();
    }

    private static string DetectRunMode()
    {
        var baseDir = AppContext.BaseDirectory;
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (File.Exists(Path.Combine(baseDir, "unins000.exe"))
            || baseDir.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase)
            || baseDir.StartsWith(programFilesX86, StringComparison.OrdinalIgnoreCase))
        {
            return "安装版 (Installed)";
        }
        return "便携版 (Portable)";
    }

    private void OnOpenNotices(object sender, RoutedEventArgs e)
    {
        try
        {
            var md = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.md");
            if (File.Exists(md))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(md) { UseShellExecute = true });
                return;
            }
            var dir = Path.Combine(AppContext.BaseDirectory, "licenses");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch { }
    }

    private void BuildLicenses()
    {
        Brush sec = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        Brush ter = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
        Brush stroke = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];

        var items = new (string Name, string License, string Url)[]
        {
            ("Windows App SDK (WinUI 3)", "MIT License — © Microsoft Corporation", "https://github.com/microsoft/microsoft-ui-xaml"),
            (".NET Runtime", "MIT License — © .NET Foundation and Contributors", "https://github.com/dotnet/runtime"),
            ("Android Platform Tools 36.0.0-meowarch (fastboot / adb)", "AOSP / MeowArchMobile；原许可声明见 tools/platform-tools/NOTICE.txt", "https://developer.android.com/tools/releases/platform-tools"),
            ("scrcpy", "Apache License 2.0 — © Genymobile", "https://github.com/Genymobile/scrcpy"),
            ("FFmpeg", "LGPL / GPL — © FFmpeg Project", "https://ffmpeg.org"),
            ("SDL2", "zlib License — © Sam Lantinga / SDL Team", "https://github.com/libsdl-org/SDL"),
            ("SQLite3", "Public Domain — © D. Richard Hipp", "https://www.sqlite.org"),
            ("e2fsprogs / mke2fs", "GPLv2+ — © Theodore Ts'o", "https://github.com/tytso/e2fsprogs"),
            ("F2FS tools / make_f2fs", "GPLv2 — © Samsung Electronics", "https://android.googlesource.com/platform/external/f2fs-tools"),
            ("libusb", "LGPLv2.1", "https://github.com/libusb/libusb"),
            ("libwinpthread", "LGPL — © MinGW", "https://sourceforge.net/projects/mingw-w64"),
            ("AB Download Manager", "Apache License 2.0 — © amir1376", "https://github.com/amir1376/ab-download-manager"),
            ("Magisk / magiskboot", "GPL-3.0 — © topjohnwu", "https://github.com/topjohnwu/Magisk"),
            ("Magisk Alpha", "GPL-3.0 — © vvb2060", "https://github.com/vvb2060/Magisk"),
            ("KitsuneMagisk (Magisk Delta)", "GPL-3.0 — © HuskyDG / KitsuneMagisk", "https://github.com/Jordan231111/KitsuneMagisk"),
            ("KernelSU (ksud / ksuinit / LKM)", "GPL-3.0 — © tiann", "https://github.com/tiann/KernelSU"),
            ("SukiSU Nova", "GPL-3.0 — © SukiSU Team", "https://github.com/SukiSU-Nova/SukiSU-Nova"),
            ("BakaSU（原 ReSukiSU）", "GPL-3.0 — © BakaSU / ReSukiSU Team", "https://github.com/Baka-SU/BakaSU"),
            ("KernelPatch (kptools / kpimg)", "GPL-2.0 — © bmax121", "https://github.com/bmax121/KernelPatch"),
            ("APatch", "GPL-3.0 — © bmax121", "https://github.com/bmax121/APatch"),
            ("payload-dumper-go", "Apache License 2.0 — © ssut", "https://github.com/ssut/payload-dumper-go"),
            ("AOSP partition_tools (lpunpack / lpdumps / simg2img)", "Apache License 2.0 — © AOSP", "https://android.googlesource.com/platform/system/extras/"),
            ("BusyBox (busybox-w32)", "GPL-2.0 — © BusyBox / Rob Landley et al.", "https://github.com/rmyorston/busybox-w32"),
            ("AnyBase Kernel", "GPL-3.0 — © xingguangcuican6666", "https://github.com/xingguangcuican6666/ABK_repo"),
            ("BoringSSL", "ISC — © Google", "https://boringssl.googlesource.com/boringssl"),
            ("Expat XML Parser", "MIT License", "https://github.com/libexpat/libexpat"),
            ("Brotli", "MIT License — © Brotli Authors", "https://github.com/google/brotli"),
            ("ICU", "Unicode License V3 — © Unicode / IBM", "https://icu.unicode.org"),
            ("Qualcomm QDL 工具 (fh_loader / QSaharaServer)", "专有 — © Qualcomm Technologies, Inc.", "https://www.qualcomm.com"),
            ("OPLUS USB Driver", "专有 — © OPPO / OnePlus", "https://www.oppo.com"),
            ("Inno Setup", "Inno Setup License — © Jordan Russell", "https://jrsoftware.org/isinfo.php"),
        };

        foreach (var item in items)
        {
            AddLicenseEntry(LicensesStack, item.Name, item.License, item.Url);
        }
    }

    private static void AddInfoRow(StackPanel parent, string label, string value)
    {
        Brush sec = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = sec
        });
        var val = new TextBlock
        {
            Text = value,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        Grid.SetColumn(val, 1);
        row.Children.Add(val);
        parent.Children.Add(row);
    }

    private void AddLicenseEntry(StackPanel parent, string name, string license, string url)
    {
        Brush sec = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        Brush ter = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
        Brush stroke = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];

        if (parent.Children.Count > 0)
        {
            parent.Children.Add(new Border
            {
                Height = 1,
                Background = stroke,
                Margin = new Thickness(0, 0, 0, 10)
            });
        }

        parent.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 2)
        });
        parent.Children.Add(new TextBlock
        {
            Text = license,
            FontSize = 11,
            Foreground = sec,
            Margin = new Thickness(0, 0, 0, 2)
        });
        parent.Children.Add(new HyperlinkButton
        {
            Content = url,
            NavigateUri = new Uri(url),
            FontSize = 10,
            Foreground = ter,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Left
        });
    }
}
