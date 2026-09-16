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
    private string _recordDir = "";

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
    }

    private void RefreshDevicesAsync()
    {
        UpdatePreview();
    }

    private string GetSelectedSerial()
    {
        return MainWindow.SelectedSerial ?? "";
    }

    private string GetOrientationArg()
    {
        if (Orient90.IsChecked == true) return " --orientation=90";
        if (Orient180.IsChecked == true) return " --orientation=180";
        if (Orient270.IsChecked == true) return " --orientation=270";
        var custom = (int)CustomOrientBox.Value;
        if (custom != 0) return $" --angle={custom}";
        return "";
    }

    private string GetAudioSourceArg()
    {
        if (AudioMic.IsChecked == true) return " --audio-source=mic";
        if (AudioPlayback.IsChecked == true) return " --audio-source=playback";
        return "";
    }

    private string BuildCommand()
    {
        var sb = new StringBuilder();
        sb.Append("scrcpy.exe");

        var serial = GetSelectedSerial();
        if (!string.IsNullOrEmpty(serial))
            sb.Append($" -s {serial}");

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
            var dir = string.IsNullOrEmpty(_recordDir) ? "." : _recordDir;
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

        var args = BuildCommand().Replace("scrcpy.exe", "").Trim();
        Logs.Log("info", $"[*] 启动投屏：{args}");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = scrcpyPath,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            _scrcpyProcess = Process.Start(psi);
            if (_scrcpyProcess is null)
            {
                StatusText.Text = "启动失败";
                Logs.Log("err", "[-] 启动 scrcpy 进程失败");
                return;
            }
            _scrcpyProcess.EnableRaisingEvents = true;

            StartBtn.IsEnabled = false;
            StopBtn.IsEnabled = true;
            StatusText.Text = "投屏中…";
            Logs.Log("ok", "[+] scrcpy 已启动");

            // 异步消费 stdout（scrcpy 视频帧以二进制写 stdout，不读会阻塞进程）
            var stdoutTask = Task.Run(async () =>
            {
                try
                {
                    var stdout = _scrcpyProcess.StandardOutput;
                    var buf = new char[4096];
                    while (!_scrcpyProcess.HasExited)
                    {
                        var n = await stdout.ReadAsync(buf, 0, buf.Length);
                        if (n == 0) break;
                    }
                }
                catch { }
            });

            _ = Task.Run(async () =>
            {
                try
                {
                    var stderr = _scrcpyProcess.StandardError;
                    var buffer = new char[4096];

                    while (true)
                    {
                        var read = await stderr.ReadAsync(buffer, 0, buffer.Length);
                        if (read == 0) break;
                        var msg = new string(buffer, 0, read).Trim();
                        if (!string.IsNullOrEmpty(msg))
                        {
                            _queue.TryEnqueue(() =>
                            {
                                StatusText.Text = msg.Length > 80 ? msg[..80] + "…" : msg;
                                Logs.Log("info", $"[scrcpy] {msg}");
                            });
                        }
                    }

                    await stdoutTask;
                    _scrcpyProcess.Dispose();
                    var exitCode = 0;
                    _queue.TryEnqueue(() =>
                    {
                        StatusText.Text = $"已退出（代码 {exitCode}）";
                        Logs.Log(exitCode == 0 ? "ok" : "warn", $"[*] scrcpy 已退出，代码 {exitCode}");
                        StartBtn.IsEnabled = true;
                        StopBtn.IsEnabled = false;
                    });
                }
                catch { }
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = $"启动异常：{ex.Message}";
            Logs.Log("err", $"[-] 启动异常：{ex.Message}");
            StartBtn.IsEnabled = true;
            StopBtn.IsEnabled = false;
        }
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_scrcpyProcess is { HasExited: false })
            {
                _scrcpyProcess.Kill(entireProcessTree: true);
                StatusText.Text = "已停止";
                Logs.Log("ok", "[+] 投屏已停止");
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"停止失败：{ex.Message}";
            Logs.Log("err", $"[-] 停止失败：{ex.Message}");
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
