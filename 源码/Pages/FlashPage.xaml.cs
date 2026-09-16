using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RomExtractor.Services;
using System.Text.RegularExpressions;

namespace RomExtractor.Pages;

public sealed partial class FlashPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private readonly DispatcherQueue _queue;
    private CancellationTokenSource? _cts;


    public FlashPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        FlashModeBtn.IsChecked = true;
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        var flash = FlashModeBtn.IsChecked == true;
        var fbUpdate = FastbootUpdateBtn.IsChecked == true;
        FlashCard.Visibility = flash ? Visibility.Visible : Visibility.Collapsed;
        FastbootUpdateCard.Visibility = fbUpdate ? Visibility.Visible : Visibility.Collapsed;
        SideloadCard.Visibility = (!flash && !fbUpdate) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnDetect(object sender, RoutedEventArgs e)
    {
        FlashDetectBtn.IsEnabled = false;
        FlashDeviceText.Text = "检测中…";
        try
        {
            var fb = AndroidTools.ToolPath("fastboot.exe");
            if (fb is null)
            {
                FlashDeviceText.Text = "内置 fastboot 缺失";
                return;
            }
            var lines = await AndroidTools.RunToolLines(fb, "devices", timeout: TimeSpan.FromSeconds(30));
            FlashDeviceText.Text = lines.Count == 0
                ? "未检测到设备 · 手机进 fastboot（关机后按住 音量下+电源）再连接 USB"
                : string.Join("  |  ", lines);
        }
        catch (Exception ex)
        {
            FlashDeviceText.Text = $"检测失败: {ex.Message}";
        }
        finally
        {
            FlashDetectBtn.IsEnabled = true;
        }
    }

    private async void OnDetectAdb(object sender, RoutedEventArgs e)
    {
        CardDetectBtn.IsEnabled = false;
        CardDeviceText.Text = "检测中…";
        try
        {
            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is null)
            {
                CardDeviceText.Text = "内置 adb 缺失";
                return;
            }
            var lines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(30));
            lines = lines.Where(l => !l.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)).ToList();
            CardDeviceText.Text = lines.Count == 0
                ? "未检测到设备 · recovery 里选 Apply update from ADB 后再连接 USB"
                : string.Join("  |  ", lines);
        }
        catch (Exception ex)
        {
            CardDeviceText.Text = $"检测失败: {ex.Message}";
        }
        finally
        {
            CardDetectBtn.IsEnabled = true;
        }
    }

    private async void OnPickZip(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择线刷脚本", new[] { ".bat" }).PickSingleFileAsync();
        if (file is not null)
        {
            SrcBox.Text = file.Path;
            if (!await CheckScriptRisksAsync(file.Path))
            {
                SrcBox.Text = "";
                Logs.Log("warn", "[!] 已取消选择（脚本含风险操作）");
                return;
            }
            LoadVariants();
        }
    }

    /// <summary>检查线刷脚本是否包含回锁或格式化 data 等风险指令。返回 true=可继续，false=用户取消选择。</summary>
    private async Task<bool> CheckScriptRisksAsync(string batPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(batPath);
            // 用 Latin-1 按字节解码，保证 ASCII 指令（oem lock / format ...）能被匹配，
            // 不受 GBK/UTF-8 中文注释乱码影响
            var text = System.Text.Encoding.Latin1.GetString(bytes);
            var fileName = Path.GetFileName(batPath);
            var risks = new List<string>();

            // 1) 回锁检测：oem lock 指令 或 文件名含 lock（如 flash_all_lock.bat / flash_all_except_storage_lock.bat）
            var hasLockCmd = System.Text.RegularExpressions.Regex.IsMatch(text, @"oem\s+lock", RegexOptions.IgnoreCase);
            var hasLockName = fileName.IndexOf("lock", StringComparison.OrdinalIgnoreCase) >= 0;
            if (hasLockCmd || hasLockName)
                risks.Add($"脚本包含「回锁」操作{(hasLockName ? $"（文件名 {fileName} 含 lock）" : "（fastboot oem lock）")}，刷完后 bootloader 会被重新锁定");

            // 2) 格式化 data 检测：format:ext4:userdata / format userdata / erase userdata
            var hasFormatData = System.Text.RegularExpressions.Regex.IsMatch(text,
                @"(?:fastboot\s+)?(?:format\s+[a-z0-9:]*userdata|format\s+userdata|format:ext4:userdata|erase\s+userdata)",
                RegexOptions.IgnoreCase);
            if (hasFormatData)
                risks.Add("脚本包含「格式化 data」操作，会清空手机全部用户数据（应用、照片、文件等）");

            // 3) 直接刷入数据分区检测：flash userdata / metadata / metadata_fixup 等同样会清空或破坏用户数据
            var hasFlashDataPartition = System.Text.RegularExpressions.Regex.IsMatch(text,
                @"(?:fastboot\s+)?flash\s+(?:userdata|metadata(?:_fixup)?)\b",
                RegexOptions.IgnoreCase);
            if (hasFlashDataPartition)
                risks.Add("脚本包含「直接刷入数据分区」（flash userdata / metadata 等），会清空用户数据或初始化手机存储");

            if (risks.Count == 0) return true;

            Logs.Log("warn", $"[!] {fileName} 检出 {risks.Count} 项风险：{string.Join("；", risks)}");
            var dlg = new ContentDialog
            {
                Title = "脚本风险提醒",
                Content = $"{fileName} 检出以下高风险操作：\n\n• {string.Join("\n• ", risks)}\n\n请确认你确实需要执行这些操作，是否继续使用该脚本？",
                PrimaryButtonText = "继续使用",
                CloseButtonText = "取消选择",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            return await dlg.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception ex)
        {
            Logs.Log("info", $"[*] 脚本读取失败，跳过风险检查: {ex.Message}");
            return true;
        }
    }

    private async void OnPickCard(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择卡刷包", new[] { ".zip", ".tgz" }).PickSingleFileAsync();
        if (file is not null)
        {
            CardBox.Text = file.Path;
            SideloadStartBtn.IsEnabled = true;
        }
    }

    private void LoadVariants()
    {
        VariantBox.Items.Clear();
        VariantBox.IsEnabled = false;
        FlashStartBtn.IsEnabled = false;
        var src = SrcBox.Text.Trim();
        if (src.Length == 0) return;
        Logs.Clear();
        Logs.Log("info", "[*] 读取线刷包脚本…");
        try
        {
            var items = FastbootFlasher.ListVariants(src, msg => Logs.Log("info", msg));
            foreach (var it in items)
            {
                var ci = new ComboBoxItem { Content = $"{it.Name}（{it.Desc}）", Tag = it.Name };
                VariantBox.Items.Add(ci);
            }
            if (VariantBox.Items.Count > 0)
            {
                var prefer = src.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetFileName(src) : null;
                for (var i = 0; i < VariantBox.Items.Count; i++)
                {
                    if (prefer is not null && (VariantBox.Items[i] as ComboBoxItem)?.Tag is string tag &&
                        tag.Equals(prefer, StringComparison.OrdinalIgnoreCase))
                    {
                        VariantBox.SelectedIndex = i;
                        break;
                    }
                }
                if (VariantBox.SelectedIndex < 0) VariantBox.SelectedIndex = 0;
                VariantBox.IsEnabled = true;
                FlashStartBtn.IsEnabled = true;
                Logs.Log("ok", $"[+] 找到 {items.Count} 种刷入方式");
            }
            else
            {
                Logs.Log("warn", "[!] 包内没有 flash_*.bat，确认是小米官方 fastboot 线刷包");
            }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 读取失败: {ex.Message}");
        }
    }

    private void OnVariantChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VariantBox.SelectedItem is ComboBoxItem vi && vi.Tag is string variant)
            Logs.Log("info", $"[*] 刷入方式: {variant}");
    }

    private void LogLine(string line)
    {
        if (line.StartsWith("[prog]", StringComparison.Ordinal))
        {
            // 进度直接打日志，不用进度条
            Logs.Log("info", $"[*] {line[6..].Trim()}%");
            return;
        }
        Logs.Log("info", line);
    }

    private void BeginProgress(bool indeterminate)
    {
        _queue.TryEnqueue(() =>
        {
            ProgressBar.IsIndeterminate = indeterminate;
            ProgressBar.Value = 0;
            ProgressBar.Visibility = Visibility.Visible;
            ProgressText.Text = indeterminate ? "刷机中…" : "0%";
            ProgressText.Visibility = Visibility.Visible;
        });
    }

    private void EndProgress()
    {
        _queue.TryEnqueue(() =>
        {
            ProgressBar.Visibility = Visibility.Collapsed;
            ProgressText.Visibility = Visibility.Collapsed;
        });
    }

    private async void OnStartFlash(object sender, RoutedEventArgs e)
    {
        var src = SrcBox.Text.Trim();
        if (src.Length == 0) return;
        if (VariantBox.SelectedItem is not ComboBoxItem vi || vi.Tag is not string variant)
        {
            Logs.Log("warn", "[!] 请选择刷入方式");
            return;
        }

        // 先确认手机确实在 fastboot 模式
        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (fb is null) { Logs.Log("err", "[-] 未找到 fastboot"); return; }
        Logs.Log("info", "[*] 检测 fastboot 设备…");
        var fLines = await AndroidTools.RunToolLines(fb, "devices", timeout: TimeSpan.FromSeconds(15));
        if (!fLines.Any(l => l.Contains("fastboot", StringComparison.OrdinalIgnoreCase) && !l.StartsWith("List", StringComparison.OrdinalIgnoreCase)))
        {
            Logs.Log("err", "[-] 未检测到 fastboot 设备，请先进入 fastboot 模式（关机后按住 音量下+电源）");
            FlashDeviceText.Text = "未检测到设备";
            return;
        }

        var dlg = new ContentDialog
        {
            Title = "确认线刷",
            Content = $"将执行线刷：{Path.GetFileName(src)}（{variant}）\n\n会按官方顺序刷入全部分区（含 bootloader/modem 等），是否清除数据以脚本为准。\n刷机途中切勿断开 USB！",
            PrimaryButtonText = "开始线刷",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        FlashStartBtn.IsEnabled = false;
        FlashDetectBtn.IsEnabled = false;
        Logs.Clear();
        Logs.Log("info", $"[*] 开始线刷（{variant}）…");
        try { EncryptedLogger.Log("INFO", "开始线刷", $"variant={variant}, script={src}"); } catch { }
        BeginProgress(true);

        try
        {
            var ok = await FastbootFlasher.FlashAsync(src, variant, msg => LogLine(msg), ct);
            Logs.Log(ok ? "ok" : "err", ok ? "[+] 线刷完成！" : "[-] 线刷未成功（见日志）");
        }
        catch (OperationCanceledException)
        {
            Logs.Log("warn", "[!] 已取消");
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {ex.Message}");
        }
        finally
        {
            FlashStartBtn.IsEnabled = VariantBox.Items.Count > 0;
            FlashDetectBtn.IsEnabled = true;
            EndProgress();
        }
    }

    private async void OnStartSideload(object sender, RoutedEventArgs e)
    {
        var zip = CardBox.Text.Trim();
        if (zip.Length == 0) return;

        // 先确认手机确实在 adb sideload 模式
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { Logs.Log("err", "[-] 未找到 adb"); return; }
        Logs.Log("info", "[*] 检测 adb 设备…");
        var aLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(15));
        var inSideload = aLines.Any(l => l.Contains("sideload", StringComparison.OrdinalIgnoreCase));
        var anyDevice = aLines.Any(l => l.Contains('\t') && !l.StartsWith("List", StringComparison.OrdinalIgnoreCase));
        if (!inSideload && !anyDevice)
        {
            Logs.Log("err", "[-] 未检测到设备，请先在 recovery 里选 Apply update from ADB 再连接 USB");
            CardDeviceText.Text = "未检测到设备";
            return;
        }

        var dlg = new ContentDialog
        {
            Title = "确认卡刷",
            Content = $"将卡刷：{Path.GetFileName(zip)}\n\n同版本卡刷会保留数据。进度中切勿断开 USB！",
            PrimaryButtonText = "开始卡刷",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        SideloadStartBtn.IsEnabled = false;
        CardDetectBtn.IsEnabled = false;
        Logs.Clear();
        Logs.Log("info", "[*] 开始 adb sideload …");
        try { EncryptedLogger.Log("INFO", "开始sideload", $"zip={zip}"); } catch { }

        try
        {
            var ok = await FastbootFlasher.SideloadAsync(zip, msg => LogLine(msg), ct);
            if (ok) Logs.Log("ok", "[+] 卡刷完成！recovery 中选 Reboot system now 重启");
            else Logs.Log("err", "[-] 卡刷未成功（见日志）");
        }
        catch (OperationCanceledException)
        {
            Logs.Log("warn", "[!] 已取消");
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {ex.Message}");
        }
        finally
        {
            SideloadStartBtn.IsEnabled = true;
            CardDetectBtn.IsEnabled = true;
        }
    }

    // ==================== fastboot update ====================

    private async void OnPickFbUpdateZip(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择 fastboot update zip 包", new[] { ".zip" }).PickSingleFileAsync();
        if (file is not null)
        {
            FbUpdateBox.Text = file.Path;
            FbUpdateStartBtn.IsEnabled = true;
        }
    }

    private async void OnDetectFbUpdate(object sender, RoutedEventArgs e)
    {
        FbUpdateDetectBtn.IsEnabled = false;
        FbUpdateDeviceText.Text = "检测中…";
        try
        {
            var fb = AndroidTools.ToolPath("fastboot.exe");
            if (fb is null)
            {
                FbUpdateDeviceText.Text = "内置 fastboot 缺失";
                return;
            }
            var lines = await AndroidTools.RunToolLines(fb, "devices", timeout: TimeSpan.FromSeconds(30));
            FbUpdateDeviceText.Text = lines.Count == 0
                ? "未检测到设备 · 手机进 fastboot（关机后按住 音量下+电源）再连接 USB"
                : string.Join("  |  ", lines);
        }
        catch (Exception ex)
        {
            FbUpdateDeviceText.Text = $"检测失败: {ex.Message}";
        }
        finally
        {
            FbUpdateDetectBtn.IsEnabled = true;
        }
    }

    private async void OnStartFbUpdate(object sender, RoutedEventArgs e)
    {
        var zip = FbUpdateBox.Text.Trim();
        if (zip.Length == 0) return;

        // 先确认 fastboot 设备在线
        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (fb is null) { Logs.Log("err", "[-] 未找到 fastboot"); return; }
        Logs.Log("info", "[*] 检测 fastboot 设备…");
        var fLines = await AndroidTools.RunToolLines(fb, "devices", timeout: TimeSpan.FromSeconds(15));
        if (!fLines.Any(l => l.Contains("fastboot", StringComparison.OrdinalIgnoreCase) && !l.StartsWith("List", StringComparison.OrdinalIgnoreCase)))
        {
            Logs.Log("err", "[-] 未检测到 fastboot 设备，请先进入 fastboot 模式（关机后按住 音量下+电源）");
            FbUpdateDeviceText.Text = "未检测到设备";
            return;
        }

        var wipe = FbUpdateWipeCheck.IsChecked == true;
        var dlg = new ContentDialog
        {
            Title = "确认 fastboot update",
            Content = $"将执行：fastboot update {Path.GetFileName(zip)}{(wipe ? "\n\n⚠️ 勾选了清除数据（fastboot -w），所有用户数据将被删除！" : "")}\n\n会自动解压 zip 并刷入全部分区。电量保持 30% 以上，刷机途中切勿断开 USB！",
            PrimaryButtonText = "开始刷入",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        FbUpdateStartBtn.IsEnabled = false;
        FbUpdateDetectBtn.IsEnabled = false;
        Logs.Clear();
        Logs.Log("info", "[*] 开始 fastboot update …");
        try { EncryptedLogger.Log("INFO", "开始fastboot update", $"zip={zip}, wipe={wipe}"); } catch { }
        BeginProgress(true);

        try
        {
            // 清除数据（可选）
            if (wipe)
            {
                Logs.Log("info", "[*] 执行 fastboot -w 清除数据…");
                var wipeLines = await AndroidTools.RunToolLines(fb, "-w", timeout: TimeSpan.FromMinutes(3), ct: ct);
                foreach (var line in wipeLines)
                    Logs.Log("info", line);
                Logs.Log("ok", "[+] 数据已清除");
            }

            // fastboot update
            var lines = await AndroidTools.RunToolLines(fb, $"update \"{zip}\"",
                timeout: TimeSpan.FromMinutes(10), ct: ct);
            foreach (var line in lines)
                Logs.Log("info", line);
            Logs.Log("ok", "[+] fastboot update 完成！");
        }
        catch (OperationCanceledException)
        {
            Logs.Log("warn", "[!] 已取消");
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {ex.Message}");
        }
        finally
        {
            FbUpdateStartBtn.IsEnabled = true;
            FbUpdateDetectBtn.IsEnabled = true;
            EndProgress();
        }
    }
}
