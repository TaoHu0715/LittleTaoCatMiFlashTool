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
        
        // ═══ 启动遮罩：在主窗口上加半透明遮罩，验证前不可操作 ═══
        var overlay = new Microsoft.UI.Xaml.Controls.Grid
        {
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(230, 32, 32, 32)),
            Opacity = 0
        };
        
        if (_window.Content is Microsoft.UI.Xaml.Controls.Grid rootGrid)
        {
            rootGrid.Children.Add(overlay);
            Microsoft.UI.Xaml.Controls.Grid.SetRowSpan(overlay, 999);
            Microsoft.UI.Xaml.Controls.Grid.SetColumnSpan(overlay, 999);
        }
        
        _window.Activate();
        
        // ═══ 应用保存的背景材质：必须在 Activate 之后，否则合成器背衬连接失败（实证） ═══
        if (_window is MainWindow mw)
        {
            mw.ApplyBackdrop(AppSettings.GetString("Backdrop"));
        }
        
        // 淡入遮罩动画
        var fadeIn = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(300)),
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut }
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fadeIn, overlay);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fadeIn, "Opacity");
        var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        sb.Children.Add(fadeIn);
        sb.Begin();
        
        // ═══ 启动密码验证：遮罩淡入后弹对话框；锁定态只给作者解锁入口 ═══
        _window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, async () =>
        {
            await Task.Delay(350); // 等待遮罩淡入完成

            if (AuthGate.IsLocked())
            {
                if (!await ShowLockedDialogAsync(_window))
                {
                    _window.Close();
                    await Task.Delay(100);
                    System.Diagnostics.Process.GetCurrentProcess().Kill();
                    return;
                }
                // 解锁成功，继续走正常密码验证
            }

            if (await ShowAuthDialogAsync(_window))
            {
                // 验证通过，淡出遮罩
                var fadeOut = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
                {
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(400)),
                    EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseInOut }
                };
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fadeOut, overlay);
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fadeOut, "Opacity");
                var sbOut = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
                sbOut.Children.Add(fadeOut);
                sbOut.Completed += (_, _) =>
                {
                    if (_window.Content is Microsoft.UI.Xaml.Controls.Grid grid)
                        grid.Children.Remove(overlay);
                };
                sbOut.Begin();
            }
            else
            {
                // 验证失败，退出
                _window.Close();
                await Task.Delay(100);
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            }
        });
        
        // 退出时释放 USB 事件监听
        _window.Closed += (_, _) =>
        {
            try { RomExtractor.Services.DeviceMonitor.StopDeviceWatch(); } catch { }
        };

        Task.Run(() =>
        {
            try { EncryptedLogger.StartSession(); } catch { }
            try { AutoCleanOldLogs(); } catch { }
            try { AutoCleanOrphanTempDirs(); } catch { }
            StartLogCleanTimer();
            RomExtractor.Services.DeviceMonitor.StartDeviceWatch();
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

    /// <summary>启动密码验证对话框。返回 true=通过，false=拒绝退出。</summary>
    private async Task<bool> ShowAuthDialogAsync(Window hostWindow)
    {
        // ═══ 预热：创建一个隐藏的 PasswordBox 解决 WinUI 3 首次实例化的 bug ═══
        var warmupBox = new Microsoft.UI.Xaml.Controls.PasswordBox { Visibility = Microsoft.UI.Xaml.Visibility.Collapsed };
        if (hostWindow.Content is Microsoft.UI.Xaml.Controls.Grid grid)
        {
            grid.Children.Add(warmupBox);
            await Task.Delay(50);
            grid.Children.Remove(warmupBox);
        }
        
        const int MaxAttempts = 3;
        int attempts = 0;

        while (attempts < MaxAttempts)
        {
            var passwordBox = new Microsoft.UI.Xaml.Controls.PasswordBox
            {
                PlaceholderText = "请输入密码",
                Width = 300
            };
            
            // 等待 PasswordBox 完全加载后再处理输入
            var loadedTcs = new TaskCompletionSource<bool>();
            passwordBox.Loaded += (_, _) => loadedTcs.TrySetResult(true);

            var tip = new Microsoft.UI.Xaml.Controls.TextBlock
            {
                Text = attempts == 0
                    ? "请输入密码以继续使用工具箱"
                    : $"密码错误，请重试（剩余 {MaxAttempts - attempts} 次机会）",
                Foreground = attempts == 0 
                    ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray)
                    : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                Margin = new Microsoft.UI.Xaml.Thickness(0, 0, 0, 12)
            };

            var panel = new Microsoft.UI.Xaml.Controls.StackPanel { Spacing = 8 };
            panel.Children.Add(tip);
            panel.Children.Add(passwordBox);

            var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
            {
                Title = "身份验证",
                Content = panel,
                PrimaryButtonText = "确定",
                CloseButtonText = attempts == 0 ? "退出" : "取消",
                DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Primary,
                XamlRoot = hostWindow.Content.XamlRoot
            };

            // 对话框打开后等待 PasswordBox Loaded 事件，然后聚焦
            dialog.Opened += async (_, _) =>
            {
                await loadedTcs.Task; // 等待 Loaded
                await Task.Delay(200); // 额外延迟确保输入系统就绪
                passwordBox.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            };

            var result = await dialog.ShowAsync();
            
            if (result != Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
                return false; // 用户点取消/退出

            if (AuthGate.Verify(passwordBox.Password))
                return true; // 验证通过

            attempts++;
            if (attempts >= MaxAttempts)
            {
                // 先落锁（双处标记，重装也无效——比卸载更强的防滥用），再做尽力清理
                AuthGate.SetLocked();
                try { EncryptedLogger.Log("WARN", "AuthGate", $"{MaxAttempts} 次密码全错：已写入锁定标记"); } catch { }

                var failDialog = new Microsoft.UI.Xaml.Controls.ContentDialog
                {
                    Title = "验证失败",
                    Content = $"密码错误已达 {MaxAttempts} 次，工具箱已锁定（重装无效，解锁请联系作者），并将清理本机副本。",
                    PrimaryButtonText = "确定",
                    DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Primary,
                    XamlRoot = hostWindow.Content.XamlRoot
                };
                await failDialog.ShowAsync();
                await UninstallSelfAsync();
                return false;
            }
        }
        return false;
    }

    /// <summary>锁定态对话框：展示机器码 + 本次随机请求码，等待作者签发的解锁码
    /// （ECDSA 签名绑定「机器码|请求码」，每次锁定签发的码互不相同）。解锁成功返回 true。</summary>
    private async Task<bool> ShowLockedDialogAsync(Window hostWindow)
    {
        var machineCode = AuthGate.GetMachineCode();
        var nonce = AuthGate.GetRequestNonce();
        var displayCode = string.Join('-',
            Enumerable.Range(0, 4).Select(i => machineCode.Substring(i * 8, 8)));
        var displayNonce = string.Join('-',
            Enumerable.Range(0, 2).Select(i => nonce.Substring(i * 12, Math.Min(12, nonce.Length - i * 12))));

        var errorText = new Microsoft.UI.Xaml.Controls.TextBlock
        {
            Text = "",
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap
        };

        var machineBox = new Microsoft.UI.Xaml.Controls.TextBox
        {
            Text = displayCode,
            IsReadOnly = true,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            Margin = new Microsoft.UI.Xaml.Thickness(0, 0, 0, 4)
        };

        var nonceBox = new Microsoft.UI.Xaml.Controls.TextBox
        {
            Text = displayNonce,
            IsReadOnly = true,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            Margin = new Microsoft.UI.Xaml.Thickness(0, 0, 0, 4)
        };

        var unlockBox = new Microsoft.UI.Xaml.Controls.TextBox
        {
            PlaceholderText = "粘贴解锁码",
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11
        };

        var panel = new Microsoft.UI.Xaml.Controls.StackPanel { Spacing = 6 };
        panel.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock
        {
            Text = "工具箱已锁定（密码错误次数过多，重装无效）。\n请把下方机器码和请求码一并发给作者，取得解锁码后粘贴验证。",
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            Margin = new Microsoft.UI.Xaml.Thickness(0, 0, 0, 8)
        });
        panel.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock { Text = "机器码", FontSize = 11 });
        panel.Children.Add(machineBox);
        panel.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock { Text = "请求码（每次锁定都不同）", FontSize = 11 });
        panel.Children.Add(nonceBox);
        panel.Children.Add(new Microsoft.UI.Xaml.Controls.TextBlock { Text = "解锁码", FontSize = 11 });
        panel.Children.Add(unlockBox);
        panel.Children.Add(errorText);

        var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
        {
            Title = "工具箱已锁定",
            Content = panel,
            PrimaryButtonText = "解锁",
            CloseButtonText = "退出",
            DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Primary,
            XamlRoot = hostWindow.Content.XamlRoot
        };

        dialog.Opened += async (_, _) =>
        {
            await Task.Delay(150);
            machineBox.Focus(Microsoft.UI.Xaml.FocusState.Programmatic); // 机器码框：方便全选复制
        };

        var result = await dialog.ShowAsync();
        if (result != Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
            return false; // 退出

        if (AuthGate.VerifyUnlockCode(machineCode, nonce, unlockBox.Text))
        {
            AuthGate.Unlock();
            return true;
        }
        // 解锁码错误：等 3 秒再循环（防爆破减速；这是作者通道）
        errorText.Text = "解锁码无效（须由作者的解锁脚本针对本机本次的机器码+请求码生成）";
        await Task.Delay(3000);
        return await ShowLockedDialogAsync(hostWindow);
    }

    /// <summary>
    /// 5 次密码全错的自毁，混合策略：
    /// ① 安装目录可写（自定义路径/D 盘/%TEMP% 等）→ 零 UAC 直接删：生成清理脚本等本进程
    ///    退出后删快捷方式/用户数据/注册表条目/整个目录（自己的 exe 被运行中进程锁定，必须由
    ///    外部进程在退出后补刀）
    /// ② 不可写（Program Files 默认位置）→ Inno 卸载器兜底（需一次 UAC，顺带清快捷方式注册表）
    /// 便携副本/开发目录与正式安装一视同仁——5 次全错就是 5 次全错。
    /// 全程写 Temp 追踪日志。
    /// </summary>
    private static async Task UninstallSelfAsync()
    {
        var trace = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "romextractor_uninst_debug.txt");
        void Log(string m)
        {
            try { File.AppendAllText(trace, $"[{DateTime.Now:HH:mm:ss.fff}] {m}\n"); }
            catch { }
        }

        var appDir = AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar);
        Log($"UninstallSelf start, appDir={appDir}");

        // ① 可写探测 → 直接删路线（零 UAC）
        bool writable = false;
        try
        {
            var probe = System.IO.Path.Combine(appDir, ".uninst_probe");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            writable = true;
        }
        catch { writable = false; }
        Log($"writable probe: {writable}");

        if (writable)
        {
            try
            {
                // 清理脚本写入 %TEMP%（UTF-8 BOM，PowerShell 5.1 才能正确解析中文路径）
                var myPid = Environment.ProcessId;
                var helper = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "romext_uninst_helper.ps1");
                var dirPs = appDir.Replace("'", "''");
                var content = $$"""
                    $ErrorActionPreference = 'SilentlyContinue'
                    $dir = '{{dirPs}}'
                    $end = (Get-Date).AddSeconds(40)
                    while ((Get-Date) -lt $end) {
                        if (-not (Get-Process -Id {{myPid}} -ErrorAction SilentlyContinue)) { break }
                        Start-Sleep -Milliseconds 500
                    }
                    Remove-Item "$env:APPDATA\RomExtractor" -Recurse -Force
                    Remove-Item 'C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Little Tao Cat Mi Flash Tool.lnk' -Force
                    Remove-Item 'C:\ProgramData\Microsoft\Windows\Start Menu\Programs\卸载 Little Tao Cat Mi Flash Tool.lnk' -Force
                    Remove-Item "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Little Tao Cat Mi Flash Tool.lnk" -Force
                    Remove-Item 'C:\Users\Public\Desktop\Little Tao Cat Mi Flash Tool.lnk' -Force
                    Remove-Item "$env:USERPROFILE\Desktop\Little Tao Cat Mi Flash Tool.lnk" -Force
                    Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' |
                        Where-Object { $_.GetValue('DisplayName') -like '*Little Tao Cat Mi Flash Tool*' } |
                        Remove-Item -Recurse -Force
                    Get-ChildItem 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' |
                        Where-Object { $_.GetValue('DisplayName') -like '*Little Tao Cat Mi Flash Tool*' } |
                        Remove-Item -Recurse -Force
                    $end2 = (Get-Date).AddSeconds(30)
                    while ((Get-Date) -lt $end2) {
                        try { Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction Stop; break }
                        catch { Start-Sleep -Seconds 1 }
                    }
                    """;
                File.WriteAllText(helper, content, new System.Text.UTF8Encoding(true));
                Log($"helper written: {helper}");

                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{helper}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                Log("direct-delete helper spawned");

                // 给自己留 2 秒收尾（日志/退出钩子），清理脚本等本进程退出后补刀
                await Task.Delay(2000);
                // 卸载时清理全部锁定标记（确保重装后不残留锁）
                try { AuthGate.Unlock(); } catch { }
                Log("direct route self kill now");
                System.Diagnostics.Process.GetCurrentProcess().Kill();
                return;
            }
            catch (Exception ex)
            {
                Log($"direct route failed: {ex.Message}，fallback to uninstaller");
            }
        }

        // ② 不可写/直接路线失败 → Inno 卸载器兜底
        try
        {
            string? uninstallCmd = null;

            // ① 注册表 UninstallString（Inno：PrivilegesRequired=admin → HKLM）
            foreach (var root in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
            {
                using var baseKey = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (baseKey is null) { Log("uninstall base key null"); continue; }
                foreach (var name in baseKey.GetSubKeyNames())
                {
                    using var k = baseKey.OpenSubKey(name);
                    var display = k?.GetValue("DisplayName") as string;
                    if (display is null ||
                        display.IndexOf("Little Tao Cat Mi Flash Tool", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    var us = k?.GetValue("UninstallString") as string;
                    if (!string.IsNullOrWhiteSpace(us)) { Log($"registry hit: {name} -> {us}"); uninstallCmd = us; break; }
                }
                if (uninstallCmd is not null) break;
            }

            // ② 兜底：安装目录里的 unins*.exe（取最新）
            string? exePath = null;
            if (uninstallCmd is not null)
            {
                exePath = uninstallCmd.Trim();
                if (exePath.StartsWith('"'))
                {
                    var end = exePath.IndexOf('"', 1);
                    if (end > 1) exePath = exePath[1..end];
                }
                else if (exePath.Contains(' ') && !File.Exists(exePath))
                {
                    Log("unquoted path with space not found as file -> fallback");
                    exePath = null;
                }
            }
            if (exePath is null)
            {
                var cand = Directory.GetFiles(AppContext.BaseDirectory, "unins*.exe")
                    .OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
                exePath = cand;
                if (cand is not null) Log($"fallback unins: {cand}");
            }

            if (exePath is null || !File.Exists(exePath))
            {
                Log($"no uninstaller (exePath={exePath}) - exit only, no dir delete");
                System.Diagnostics.Process.GetCurrentProcess().Kill();
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /FORCECLOSEAPPLICATIONS /LOG=" +
                            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "romextractor_uninst_inno.log"),
                UseShellExecute = true
            });
            Log($"uninstaller spawned: {exePath}");

            // 清理用户数据（日志/配置/下载记录），尽力而为——放在卸载器启动之后，别抢在前面毁证据
            // 卸载时清理全部锁定标记（确保重装后不残留锁）
            try { AuthGate.Unlock(); } catch { }
            try
            {
                Directory.Delete(System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RomExtractor"), true);
                Log("appdata deleted");
            }
            catch (Exception ex) { Log($"appdata delete failed: {ex.Message}"); }

            // 卸载器 FORCECLOSEAPPLICATIONS 会带走本进程；这里慢速兜底自退——
            // 实测自杀过快（1.5s）时卸载器没完成，延到 8s 给足它跑完的窗口
            for (var i = 0; i < 8; i++)
            {
                await Task.Delay(1000);
                Log($"t+{i + 1}s alive");
            }
            Log("self kill now");
        }
        catch (Exception ex)
        {
            Log("EXCEPTION: " + ex);
        }
        System.Diagnostics.Process.GetCurrentProcess().Kill();
    }
}
