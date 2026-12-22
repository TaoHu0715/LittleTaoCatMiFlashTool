using System.Diagnostics;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RomExtractor.Services;

namespace RomExtractor.Pages;

public sealed partial class ScrcpyPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private readonly DispatcherQueue _queue;
    private Process? _scrcpyProcess;
    private volatile bool _userStopped;
    private int _reconnectAttempts;
    private DateTime _castStartedAt = DateTime.UtcNow;
    private string _recordDir = "";
    private string? _castSerial;      // 本次投屏所用设备：重连目标（不跟选择器漂移）
    private string? _reconnectSerial; // 一次性：重连时临时顶替选择器，OnStart 读取后即清

    public ScrcpyPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        Loaded += (_, _) => RefreshDevicesAsync();
        RecordSwitch.Toggled += (_, _) =>
        {
            RecordFormatBox.IsEnabled = RecordSwitch.IsOn;
            RecordDirBox.IsEnabled = RecordSwitch.IsOn;
            ChooseDirBtn.IsEnabled = RecordSwitch.IsOn;
        };
        // 滑块值绑定
        BitRateSlider.ValueChanged += (_, e) => { BitRateValue.Text = $"{(int)e.NewValue} Mbps"; UpdatePreview(); };
        FpsSlider.ValueChanged += (_, e) => { FpsValue.Text = $"{(int)e.NewValue} fps"; UpdatePreview(); };
        ScaleSlider.ValueChanged += (_, e) => { ScaleValue.Text = ((int)e.NewValue == 0 ? "不限" : ((int)e.NewValue).ToString()); UpdatePreview(); };
        // 所有开关/选项变化时刷新命令预览
        TopMostSwitch.Toggled += (_, _) => UpdatePreview();
        FullscreenSwitch.Toggled += (_, _) => UpdatePreview();
        TurnOffSwitch.Toggled += (_, _) => UpdatePreview();
        NoControlSwitch.Toggled += (_, _) => UpdatePreview();
        AudioSwitch.Toggled += (_, _) => UpdatePreview();
        RecordSwitch.Toggled += (_, _) => UpdatePreview();
        WindowBorderSwitch.Toggled += (_, _) => UpdatePreview();
        ShowTouchesSwitch.Toggled += (_, _) => UpdatePreview();
        ClipboardSyncSwitch.Toggled += (_, _) => UpdatePreview();
        LockOrientationSwitch.Toggled += (_, _) => UpdatePreview();
        MirrorRotationSwitch.Toggled += (_, _) => UpdatePreview();
        VirtualDisplaySwitch.Toggled += (_, _) => UpdatePreview();
        VirtualAppBox.TextChanged += (_, _) => UpdatePreview();
        VirtualSizeBox.TextChanged += (_, _) => UpdatePreview();
        CustomOrientBox.ValueChanged += (_, _) => UpdatePreview();
        UpdatePreview();
        // 多应用同时投屏：订阅会话变化（可能在任意线程触发，调度回 UI 线程）
        CastSessionManager.SessionsChanged += OnCastSessionsChanged;
        UpdateMultiCastUI();
    }

    private void OnCastSessionsChanged()
    {
        _queue.TryEnqueue(UpdateMultiCastUI);
    }

    private void UpdateMultiCastUI()
    {
        if (MultiCastCountText is null || StopAllCastBtn is null) return;
        var n = CastSessionManager.Count;
        MultiCastCountText.Text = $"{n} 个窗口运行中";
        StopAllCastBtn.IsEnabled = n > 0;
    }

    /// <summary>多开投屏：按分隔符拆包名，每个应用各启动一个虚拟屏 scrcpy 窗口。</summary>
    private void OnMultiCast(object sender, RoutedEventArgs e)
    {
        var raw = MultiAppBox.Text ?? "";
        var pkgs = raw.Split(new[] { ',', ';', '，', '；', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                      .Select(p => p.Trim())
                      .Where(p => p.Length > 0)
                      .Distinct()
                      .ToList();
        if (pkgs.Count == 0)
        {
            StatusText.Text = "请输入至少一个包名";
            Logs.Log("warn", "[!] 多开投屏：未输入包名");
            return;
        }

        var serial = GetSelectedSerial();
        if (string.IsNullOrEmpty(serial))
        {
            StatusText.Text = "请先在左侧「设备选择」中选择设备";
            Logs.Log("warn", "[!] 多开投屏：未选择设备");
            return;
        }
        var scrcpyPath = AndroidTools.ToolPath("scrcpy.exe");
        if (scrcpyPath is null)
        {
            StatusText.Text = "未找到 scrcpy.exe（内置工具缺失）";
            Logs.Log("err", "[-] 未找到 scrcpy.exe");
            return;
        }

        int started = 0, dup = 0, fail = 0;
        foreach (var pkg in pkgs)
        {
            if (CastSessionManager.TryLaunch(scrcpyPath, serial, pkg, pkg, out var err))
            {
                started++;
                Logs.Log("ok", $"[+] 投屏窗口: {pkg}");
            }
            else if (err == "已在投屏")
            {
                dup++;
                Logs.Log("info", $"[*] {pkg} 已在投屏，跳过");
            }
            else
            {
                fail++;
                Logs.Log("err", $"[-] {pkg}: {err}");
            }
        }

        var msg = $"启动 {started} 个投屏窗口";
        if (dup > 0) msg += $"，{dup} 个已在投屏";
        if (fail > 0) msg += $"，{fail} 个失败";
        // 结果写顶部状态栏（页面是长列表，底部 LogStatusText 常常不在视口内）
        StatusText.Text = msg;
        LogStatusText.Text = msg;
        UpdateMultiCastUI();
    }

    /// <summary>停止全部多开投屏窗口。</summary>
    private void OnStopAllCast(object sender, RoutedEventArgs e)
    {
        var n = CastSessionManager.StopAll();
        UpdateMultiCastUI();
        var msg = n > 0 ? $"已停止 {n} 个投屏窗口" : "没有运行中的投屏窗口";
        StatusText.Text = msg;
        LogStatusText.Text = msg;
        Logs.Log(n > 0 ? "ok" : "info", n > 0 ? $"[+] 已停止全部 {n} 个投屏窗口" : "[*] 没有运行中的投屏窗口");
    }

    private void RefreshDevicesAsync()
    {
        UpdatePreview();
    }

    private string GetSelectedSerial()
    {
        // 重连场景下选择器可能已被防抖清空/换设备：优先用原投屏设备
        return _reconnectSerial ?? MainWindow.SelectedSerial ?? "";
    }

    private string GetOrientationArg()
    {
        if (Orient90.IsChecked == true) return " --orientation=90";
        if (Orient180.IsChecked == true) return " --orientation=180";
        if (Orient270.IsChecked == true) return " --orientation=270";
        var custom = (int)CustomOrientBox.Value;
        if (custom != 0) return $" --orientation={custom}";
        return "";
    }

    private string GetAudioSourceArg()
    {
        if (AudioMic.IsChecked == true) return " --audio-source=mic";
        if (AudioPlayback.IsChecked == true) return " --audio-source=playback";
        return "";
    }

    private string BuildCommand(string? targetSerial = null)
    {
        var sb = new StringBuilder();
        sb.Append("scrcpy.exe");

        var serial = targetSerial ?? GetSelectedSerial();
        if (!string.IsNullOrEmpty(serial))
            sb.Append($" -s {AndroidTools.OneArg(serial)}");

        var fps = (int)FpsSlider.Value;
        var bitRate = (int)BitRateSlider.Value;
        var scale = (int)ScaleSlider.Value;

        // 视频：虚拟屏幕 + 指定应用
        if (VirtualDisplaySwitch.IsOn)
        {
            var vSize = VirtualSizeBox.Text.Trim();
            var appPkg = VirtualAppBox.Text.Trim();
            if (!string.IsNullOrEmpty(appPkg))
            {
                // 包名格式校验：用户输入直接进 scrcpy 命令行，不校验可注入任意 scrcpy 选项
                if (!System.Text.RegularExpressions.Regex.IsMatch(appPkg, @"^[a-zA-Z0-9._]+$"))
                {
                    Logs.Log("warn", $"[!] 包名格式无效: {appPkg}（只允许字母/数字/点/下划线）");
                    appPkg = "";
                }
            }
            if (!string.IsNullOrEmpty(appPkg))
            {
                // 3.1: --new-display 只接受尺寸/dpi，应用启动用 --start-app
                if (!string.IsNullOrEmpty(vSize))
                    sb.Append($" --new-display={vSize}");
                else
                    sb.Append(" --new-display");
                sb.Append($" --start-app={appPkg}");
            }
            else if (!string.IsNullOrEmpty(vSize))
            {
                sb.Append($" --new-display={vSize}");
            }
            else
            {
                sb.Append(" --new-display");
            }
        }

        if (fps < 120) sb.Append($" --max-fps={fps}");
        if (bitRate != 8) sb.Append($" --video-bit-rate={bitRate}M");
        if (scale > 0) sb.Append($" --max-size={scale}");
        // scrcpy --orientation 覆盖显示旋转并固定录制方向；显式选“镜像旋转”时，
        // 用设备当前方向基础上顺时针旋转 180°，而不是把画面锁死在横屏的 180°。
        if (MirrorRotationSwitch.IsOn)
            sb.Append(" --capture-orientation=180");
        else
            sb.Append(GetOrientationArg());

        // 音频
        if (!AudioSwitch.IsOn)
        {
            sb.Append(" --no-audio");
        }
        else
        {
            sb.Append(GetAudioSourceArg());
        }

        // 窗口
        var title = TitleBox.Text.Trim();
        if (!string.IsNullOrEmpty(title))
            sb.Append($" --window-title=\"{title.Replace("\"", "\\\"")}\"");
        if (TopMostSwitch.IsOn) sb.Append(" --always-on-top");
        if (FullscreenSwitch.IsOn) sb.Append(" --fullscreen");
        if (TurnOffSwitch.IsOn) sb.Append(" --turn-screen-off");
        if (NoControlSwitch.IsOn) sb.Append(" --no-control");
        if (WindowBorderSwitch.IsOn) sb.Append(" --window-borderless");
        if (ShowTouchesSwitch.IsOn) sb.Append(" --show-touches");
        if (LockOrientationSwitch.IsOn) sb.Append(" --capture-orientation=@");
        if (MirrorRotationSwitch.IsOn) sb.Append(" --display-orientation=180");
        if (!ClipboardSyncSwitch.IsOn) sb.Append(" --no-clipboard-autosync");

        // 录制
        if (RecordSwitch.IsOn)
        {
            var fmt = "mp4";
            if (RecordFormatBox.SelectedItem is ComboBoxItem fmtItem)
                fmt = fmtItem.Tag?.ToString() ?? "mp4";
            var dir = _recordDir;
            if (string.IsNullOrEmpty(dir))
            {
                // 默认落「视频\TaoCat\」而不是应用工作目录：
                // 工作目录在安装目录下（Program Files 无写权限会静默失败），且用户根本找不到
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "TaoCat");
                try { Directory.CreateDirectory(dir); } catch { dir = Path.GetTempPath(); }
            }
            var recFile = Path.Combine(dir, $"scrcpy_recording_{DateTime.Now:yyyyMMdd_HHmmss}.{fmt}");
            sb.Append($" --record=\"{recFile}\"");
            sb.Append($" --record-format={fmt}");
        }

        return sb.ToString();
    }

    private void UpdatePreview()
    {
        if (CommandPreview is null) return;
        CommandPreview.Text = BuildCommand();
    }

    private async void OnChooseDir(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.VideosLibrary;
        picker.FileTypeFilter.Add("*");

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

        var folder = await picker.PickSingleFolderAsync();
        if (folder != null)
        {
            _recordDir = folder.Path;
            RecordDirBox.Text = folder.Path;
        }
    }

    private void OnStart(object sender, RoutedEventArgs e)
    {
        var serial = GetSelectedSerial();
        _reconnectSerial = null; // 一次性：读取后即清，避免污染后续手动启动
        if (string.IsNullOrEmpty(serial))
        {
            StatusText.Text = "请先选择设备";
            Logs.Log("warn", "[!] 请先选择设备");
            return;
        }

        var scrcpyPath = AndroidTools.ToolPath("scrcpy.exe");
        if (scrcpyPath is null)
        {
            StatusText.Text = "未找到 scrcpy.exe";
            Logs.Log("err", "[-] 未找到 scrcpy.exe");
            return;
        }

        var help = GetScrcpyHelp(scrcpyPath);
        var unsupported = GetUnsupportedOptions(help);
        if (unsupported.Count > 0)
        {
            StatusText.Text = "当前 scrcpy 版本不支持部分选项";
            Logs.Log("err", "[-] 当前 scrcpy 不支持这些已启用选项：" + string.Join(", ", unsupported));
            return;
        }

        var args = BuildCommand(serial)["scrcpy.exe".Length..].Trim();
        Logs.Log("info", $"[*] 启动投屏：{args}");
        try { EncryptedLogger.Log("INFO", "投屏-启动", $"serial={serial}, args={args}"); } catch { }
        _userStopped = false;
        _castStartedAt = DateTime.UtcNow;
        _castSerial = serial;

        try
        {
            var adbPath = AndroidTools.ToolPath("adb.exe");
            var psi = AndroidToolchain.CreateScrcpyStartInfo(scrcpyPath, args, adbPath);
            Logs.Log("info", $"[*] 共用 ADB：{adbPath}；投屏组件：{Path.GetDirectoryName(scrcpyPath)}");

            _scrcpyProcess = Process.Start(psi);
            if (_scrcpyProcess is null)
            {
                StatusText.Text = "启动失败";
                Logs.Log("err", "[-] 启动 scrcpy 进程失败");
                try { EncryptedLogger.Log("ERROR", "投屏-启动", "Process.Start 返回 null"); } catch { }
                return;
            }
            _scrcpyProcess.EnableRaisingEvents = true;

            StartBtn.IsEnabled = false;
            StopBtn.IsEnabled = true;
            StatusText.Text = "投屏中…";
            Logs.Log("ok", "[+] scrcpy 已启动");
            try { EncryptedLogger.Log("INFO", "投屏-启动结果", $"ok=true, pid={_scrcpyProcess.Id}"); } catch { }

            // 捕获本次进程引用：重连会替换 _scrcpyProcess，旧任务不得读新进程的管道
            var proc = _scrcpyProcess;

            // 异步消费 stdout（scrcpy 视频帧以二进制写 stdout，不读会阻塞进程）
            var stdoutTask = Task.Run(async () =>
            {
                try
                {
                    var stdout = proc.StandardOutput;
                    var buf = new char[4096];
                    while (!proc.HasExited)
                    {
                        var n = await stdout.ReadAsync(buf, 0, buf.Length);
                        if (n == 0) break;
                    }
                }
                catch { }
            });

            _ = Task.Run(async () =>
            {
                var tail = new Queue<string>();
                try
                {
                    var stderr = proc.StandardError;
                    var buffer = new char[4096];

                    while (true)
                    {
                        var read = await stderr.ReadAsync(buffer, 0, buffer.Length);
                        if (read == 0) break;
                        var msg = new string(buffer, 0, read).Trim();
                        if (!string.IsNullOrEmpty(msg))
                        {
                            lock (tail) { if (tail.Count >= 40) tail.Dequeue(); tail.Enqueue(msg); }
                            _queue.TryEnqueue(() =>
                            {
                                StatusText.Text = msg.Length > 80 ? msg[..80] + "…" : msg;
                                Logs.Log("info", $"[scrcpy] {msg}");
                            });
                        }
                    }

                    await stdoutTask;
                    var exitCode = -1;
                    try { exitCode = proc.ExitCode; } catch { }
                    try { proc.Dispose(); } catch { }
                    string tailStr;
                    lock (tail) tailStr = string.Join(" | ", tail);
                    if (tailStr.Length > 900) tailStr = tailStr[^900..];

                    // 瞬态连接类失败（USB 抖动/设备掉线）→ 2 秒后自动重连；用户停止/正常退出/非连接错误不重连
                    var reconnecting = false;
                    if (exitCode != 0 && !_userStopped && CastSessionManager.IsTransientExit(tailStr))
                    {
                        if (DateTime.UtcNow - _castStartedAt > TimeSpan.FromSeconds(20)) _reconnectAttempts = 0;
                        if (_reconnectAttempts < 15)
                        {
                            _reconnectAttempts++;
                            var attempt = _reconnectAttempts;
                            reconnecting = true;
                            try { EncryptedLogger.Log("INFO", "投屏-重连", $"attempt={attempt}/15, code={exitCode}, tail={tailStr}"); } catch { }
                            _queue.TryEnqueue(() =>
                            {
                                StatusText.Text = $"连接中断，2 秒后自动重连（{attempt}/15）";
                                Logs.Log("warn", $"[!] 投屏连接中断（代码 {exitCode}），2 秒后自动重连（{attempt}/15）");
                            });
                            await Task.Delay(2000);
                            // 等设备真正就绪（adb state=device；offline/拔线都算未就绪——盲重连会白烧预算）。
                            // 等待不占 15 次预算，期间用户可随时停止
                            var ser = _castSerial;
                            var ready = !string.IsNullOrEmpty(ser) &&
                                await CastSessionManager.WaitForDeviceReady(ser, TimeSpan.FromMinutes(10), () => _userStopped);
                            if (!_userStopped && ready)
                            {
                                _reconnectSerial = ser; // 选择器可能被防抖清空/换设备：用原投屏设备重启
                                _queue.TryEnqueue(() => OnStart(this, new RoutedEventArgs()));
                            }
                            else if (!_userStopped)
                            {
                                reconnecting = false; // 设备超时未恢复：回落到正常退出显示
                                try { EncryptedLogger.Log("WARN", "投屏-重连", "设备 10 分钟内未恢复，重连放弃"); } catch { }
                                _queue.TryEnqueue(() => Logs.Log("err", "[-] 设备长时间未恢复，自动重连已放弃"));
                            }
                        }
                        else
                        {
                            try { EncryptedLogger.Log("WARN", "投屏-重连", $"放弃: 已连续重连 {_reconnectAttempts} 次"); } catch { }
                        }
                    }

                    if (!reconnecting)
                    {
                        _queue.TryEnqueue(() =>
                        {
                            StatusText.Text = $"已退出（代码 {exitCode}）";
                            Logs.Log(exitCode == 0 ? "ok" : "warn", $"[*] scrcpy 已退出，代码 {exitCode}");
                            StartBtn.IsEnabled = true;
                            StopBtn.IsEnabled = false;
                        });
                    }
                }
                catch { }
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = $"启动异常：{ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 启动异常：{ex.Message}");
            try { EncryptedLogger.Log("ERROR", "投屏-启动", ex.ToString()); } catch { }
            StartBtn.IsEnabled = true;
            StopBtn.IsEnabled = false;
        }
    }

    private static string GetScrcpyHelp(string executable)
    {
        try
        {
            var psi = ProcessRunner.CreateStartInfo(executable, new[] { "--help" },
                Path.GetDirectoryName(Path.GetFullPath(executable))!, Encoding.UTF8);
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using var process = Process.Start(psi);
            if (process is null) return "";
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000)) { try { process.Kill(true); } catch { } return ""; }
            return stdout.GetAwaiter().GetResult() + "\n" + stderr.GetAwaiter().GetResult();
        }
        catch { return ""; }
    }

    private List<string> GetUnsupportedOptions(string help)
    {
        if (string.IsNullOrWhiteSpace(help)) return new List<string> { "无法读取 scrcpy 功能列表" };
        var options = new List<(bool Enabled, string Name)>
        {
            (TopMostSwitch.IsOn, "--always-on-top"),
            (FullscreenSwitch.IsOn, "--fullscreen"),
            (TurnOffSwitch.IsOn, "--turn-screen-off"),
            (NoControlSwitch.IsOn, "--no-control"),
            (WindowBorderSwitch.IsOn, "--window-borderless"),
            (ShowTouchesSwitch.IsOn, "--show-touches"),
            (LockOrientationSwitch.IsOn, "--capture-orientation"),
            (MirrorRotationSwitch.IsOn, "--capture-orientation"),
            (!ClipboardSyncSwitch.IsOn, "--no-clipboard-autosync"),
            (!AudioSwitch.IsOn, "--no-audio"),
            (AudioSwitch.IsOn && (AudioMic.IsChecked == true || AudioPlayback.IsChecked == true), "--audio-source"),
            (VirtualDisplaySwitch.IsOn, "--new-display"),
        };
        var selectedOrientation = Orient90.IsChecked == true || Orient180.IsChecked == true ||
            Orient270.IsChecked == true || (int)CustomOrientBox.Value != 0;
        if (selectedOrientation) options.Add((true, "--orientation"));
        return options.Where(o => o.Enabled && !help.Contains(o.Name, StringComparison.OrdinalIgnoreCase))
            .Select(o => o.Name).Distinct(StringComparer.Ordinal).ToList();
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _userStopped = true; // 手动停止：禁止自动重连接管
        try
        {
            if (_scrcpyProcess is { HasExited: false })
            {
                _scrcpyProcess.Kill(entireProcessTree: true);
                StatusText.Text = "已停止";
                Logs.Log("ok", "[+] 投屏已停止");
                try { EncryptedLogger.Log("INFO", "投屏-停止", "ok=true"); } catch { }
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"停止失败：{ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 停止失败：{ex.Message}");
            try { EncryptedLogger.Log("ERROR", "投屏-停止", ex.ToString()); } catch { }
        }
        finally
        {
            StartBtn.IsEnabled = true;
            StopBtn.IsEnabled = false;
        }
    }

    private async Task SendKeyAsync(string key)
    {
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { StatusText.Text = "未找到 adb.exe"; return; }
        var serial = GetSelectedSerial();
        var sArg = string.IsNullOrEmpty(serial) ? "" : $"-s {serial} ";
        try
        {
            await AndroidTools.RunToolLines(adb, $"{sArg}shell input keyevent {key}", CancellationToken.None, TimeSpan.FromSeconds(5));
        }
        catch { }
    }

    private async void OnKeyBack(object s, RoutedEventArgs e) => await SendKeyAsync("4");
    private async void OnKeyHome(object s, RoutedEventArgs e) => await SendKeyAsync("3");
    private async void OnKeyRecent(object s, RoutedEventArgs e) => await SendKeyAsync("187");
    private async void OnKeyPower(object s, RoutedEventArgs e) => await SendKeyAsync("26");
    private async void OnKeyVolUp(object s, RoutedEventArgs e) => await SendKeyAsync("24");
    private async void OnKeyVolDown(object s, RoutedEventArgs e) => await SendKeyAsync("25");
    private async void OnKeyMute(object s, RoutedEventArgs e) => await SendKeyAsync("164");
    private async void OnKeyScreenshot(object s, RoutedEventArgs e) => await SendKeyAsync("120");
}
