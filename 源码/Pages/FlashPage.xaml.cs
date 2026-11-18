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
    // 三种刷机模式各持一个取消令牌：共用一个会让「线刷进行中点开始卡刷」把线刷直接取消
    private CancellationTokenSource? _ctsLineFlash;
    private CancellationTokenSource? _ctsSideload;
    private CancellationTokenSource? _ctsFbUpdate;
    // 线刷包解压（.tgz/.tar）：与刷机流程互不干扰，独立令牌
    private CancellationTokenSource? _ctsTgz;
    private string _tgzDest = "";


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
            FlashDeviceText.Text = $"检测失败: {ErrorText.Describe(ex)}";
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
            CardDeviceText.Text = $"检测失败: {ErrorText.Describe(ex)}";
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

    // ═══ 线刷包解压（.tgz / .tar）═══

    private async void OnPickTgz(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择线刷压缩包", new[] { ".tgz", ".gz", ".tar" }).PickSingleFileAsync();
        if (file is null) return;
        if (!ArchiveExtractor.IsSupported(file.Path))
        {
            Logs.Log("warn", "[!] 不支持的压缩包格式（仅 .tgz / .tar.gz / .tar）");
            return;
        }
        TgzBox.Text = file.Path;
        _tgzDest = ArchiveExtractor.DefaultDestDir(file.Path);
        TgzDestBox.Text = _tgzDest;
        TgzStartBtn.IsEnabled = true;
        TgzOpenBtn.Visibility = Visibility.Collapsed;
    }

    private async void OnPickTgzDest(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var folder = await PickerHelper.NewFolderPicker(window, "选择解压目录").PickSingleFolderAsync();
        if (folder is null) return;
        _tgzDest = folder.Path;
        TgzDestBox.Text = _tgzDest;
    }

    private async void OnStartExtract(object sender, RoutedEventArgs e)
    {
        var archive = TgzBox.Text.Trim();
        if (archive.Length == 0 || !File.Exists(archive)) { Logs.Log("err", "[-] 请先选择压缩包"); return; }
        if (_tgzDest.Length == 0) { Logs.Log("err", "[-] 请先选择解压目录"); return; }

        // 磁盘空间预检：线刷包解出后体积约为压缩包的 2 倍上下（镜像占比越高越接近 2 倍）。
        // 解到 90% 盘满比一开始拒绝难受得多——低于 1.2 倍直接拒绝，低于 2.5 倍警告但放行
        var archiveSize = new FileInfo(archive).Length;
        var destDrive = Path.GetPathRoot(Path.GetFullPath(_tgzDest));
        if (destDrive is not null)
        {
            try
            {
                var drive = new DriveInfo(destDrive);
                if (drive.IsReady)
                {
                    var free = drive.AvailableFreeSpace;
                    if (free < archiveSize * 1.2)
                    {
                        Logs.Log("err", $"[-] 目标盘剩余空间不足（剩 {free / 1073741824.0:F1} GB，包 {archiveSize / 1073741824.0:F1} GB，解出约需 {archiveSize * 2 / 1073741824.0:F0} GB+），已取消");
                        return;
                    }
                    if (free < archiveSize * 2.5)
                        Logs.Log("warn", $"[!] 目标盘空间偏紧（剩 {free / 1073741824.0:F1} GB，解出约需 {archiveSize * 2 / 1073741824.0:F0} GB+），继续但请留意");
                }
            }
            catch { }
        }

        // 目标目录已有内容 → 明确确认（覆盖同名文件）
        if (Directory.Exists(_tgzDest) && Directory.EnumerateFileSystemEntries(_tgzDest).Any())
        {
            var dlg = new ContentDialog
            {
                Title = "解压目录已有内容",
                Content = $"{_tgzDest}\n\n同名文件将被覆盖，是否继续？",
                PrimaryButtonText = "覆盖解压",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        }

        var oldCts = Interlocked.Exchange(ref _ctsTgz, new CancellationTokenSource());
        oldCts?.Cancel();
        oldCts?.Dispose();
        var ct = _ctsTgz!.Token;

        TgzStartBtn.IsEnabled = false;
        TgzCancelBtn.Visibility = Visibility.Visible;
        TgzOpenBtn.Visibility = Visibility.Collapsed;
        TgzProgressRow.Visibility = Visibility.Visible;
        TgzProgress.Value = 0;

        var sizeGb = new FileInfo(archive).Length / (1024.0 * 1024.0 * 1024.0);
        Logs.Log("info", $"[*] 解压线刷包：{Path.GetFileName(archive)}（{sizeGb:F2} GB）→ {_tgzDest}");
        try { EncryptedLogger.Log("INFO", "线刷包解压", $"archive={archive}, dest={_tgzDest}"); } catch { }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await ArchiveExtractor.ExtractAsync(archive, _tgzDest,
                p => _queue.TryEnqueue(() =>
                {
                    TgzProgress.Value = p.Percent;
                    var eta = TimeSpan.FromSeconds(p.EtaSeconds).ToString("mm\\:ss");
                    TgzProgressText.Text =
                        $"{p.Percent,5:F1}% · 已出 {p.WrittenBytes / 1073741824.0:F2} GB · {p.SpeedMBps:F0} MB/s · 剩 {eta} · {p.CurrentFile}";
                }),
                msg => Logs.Log("warn", msg),
                ct);

            sw.Stop();
            Logs.Log("ok", $"[+] 解压完成：{sw.Elapsed.TotalSeconds:F1} 秒 → {_tgzDest}");
            try { EncryptedLogger.Log("INFO", "线刷包解压", "result=done"); } catch { }

            // 自动寻找 flash_all*.bat 填入线刷脚本（flash_all.bat 优先；lock 变体排最后——回锁脚本需主动确认）
            var bats = SafeFindBats(_tgzDest);
            if (bats.Count > 0)
            {
                var prefer = bats[0];
                SrcBox.Text = prefer;
                Logs.Log("info", $"[*] 已自动填入线刷脚本：{prefer}");
                if (await CheckScriptRisksAsync(prefer)) LoadVariants();
            }
            else
            {
                Logs.Log("warn", "[!] 未在解压结果里找到 flash_all*.bat（可能是卡刷包？）");
            }

            TgzOpenBtn.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            Logs.Log("warn", "[!] 解压已取消（目标目录可能不完整，可重新解压覆盖）");
            try { EncryptedLogger.Log("INFO", "线刷包解压", "result=cancelled"); } catch { }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 解压失败：{ex.Message}");
            try { EncryptedLogger.Log("ERROR", "线刷包解压", ex.ToString()); } catch { }
        }
        finally
        {
            TgzCancelBtn.Visibility = Visibility.Collapsed;
            TgzStartBtn.IsEnabled = true;
        }
    }

    /// <summary>在解压结果里找线刷脚本：flash_all.bat 最优先，lock 变体最后（回锁需主动选）。</summary>
    private static List<string> SafeFindBats(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "flash_all*.bat", SearchOption.AllDirectories)
                .OrderBy(b =>
                {
                    var n = Path.GetFileName(b);
                    if (n.Equals("flash_all.bat", StringComparison.OrdinalIgnoreCase)) return 0;
                    if (n.IndexOf("lock", StringComparison.OrdinalIgnoreCase) >= 0) return 2;
                    return 1;
                })
                .ToList();
        }
        catch { return new List<string>(); }
    }

    private void OnCancelExtract(object sender, RoutedEventArgs e)
    {
        _ctsTgz?.Cancel();
        Logs.Log("info", "[*] 正在取消解压…");
    }

    private void OnOpenTgzFolder(object sender, RoutedEventArgs e)
    {
        if (_tgzDest.Length > 0 && Directory.Exists(_tgzDest))
        {
            try { System.Diagnostics.Process.Start("explorer.exe", _tgzDest); } catch { }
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
            // 风险检查读不到脚本内容时不能静默放行（fail-open 会让回锁/清 data 脚本绕过提醒）：
            // 明确告知用户检查被跳过，由用户自行决定是否继续
            Logs.Log("warn", $"[!] 脚本读取失败，无法做风险检查: {ex.Message}");
            var dlg = new ContentDialog
            {
                Title = "无法检查脚本风险",
                Content = $"脚本内容读取失败（{ex.Message}）。\n\n将跳过「回锁 / 格式化 data」等高风险操作检查，是否仍使用该脚本？",
                PrimaryButtonText = "仍要使用",
                CloseButtonText = "取消选择",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            return await dlg.ShowAsync() == ContentDialogResult.Primary;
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
            // 进度只更新进度条文字，不刷日志（每个百分点一行太吵）
            _queue.TryEnqueue(() =>
            {
                if (ProgressBar.Visibility == Visibility.Visible && !ProgressBar.IsIndeterminate)
                {
                    if (int.TryParse(line[6..].Trim(), out var p))
                    {
                        p = Math.Clamp(p, 0, 100);
                        ProgressBar.Value = p;
                        ProgressText.Text = $"{p}%";
                    }
                }
            });
            return;
        }
        if (line.StartsWith("[spd]", StringComparison.Ordinal)) return;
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

    /// <summary>把 fastboot 进度快照贴到进度条上。事件从泵线程来，已在 _queue 里。
    /// 进度条以「当前分区刷写了多少」为主，全局百分比放进文字作辅助。</summary>
    private void ApplyProgress(FastbootProgress.Snapshot s)
    {
        if (ProgressBar.Visibility != Visibility.Visible) return; // 已收尾：丢弃迟到事件
        var v = s.PartPercent >= 0 ? s.PartPercent : s.Percent;
        if (v < 0)
        {
            // 分区/全局总量还没扫出来（或首段未标定）：维持不确定态，只换文字
            ProgressText.Text = s.Phase == "执行中" ? "刷机中…" : s.Phase;
            return;
        }
        if (ProgressBar.IsIndeterminate) ProgressBar.IsIndeterminate = false;
        ProgressBar.Value = s.Finished ? 100 : v;
        ProgressText.Text = FastbootProgress.FormatLine(s);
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
        // 防重入：禁用必须落在第一个 await 之前，否则探测/确认框窗口期内双击会并发跑两个刷写进程
        // （中途中断在写的 fastboot 有变砖风险）
        FlashStartBtn.IsEnabled = false;
        FlashDetectBtn.IsEnabled = false;
        Logs.Log("info", "[*] 检测 fastboot 设备…");
        var fLines = await AndroidTools.RunToolLines(fb, "devices", timeout: TimeSpan.FromSeconds(15));
        if (!fLines.Any(l => l.Contains("fastboot", StringComparison.OrdinalIgnoreCase) && !l.StartsWith("List", StringComparison.OrdinalIgnoreCase)))
        {
            Logs.Log("err", "[-] 未检测到 fastboot 设备，请先进入 fastboot 模式（关机后按住 音量下+电源）");
            FlashDeviceText.Text = "未检测到设备";
            // 提前 return 不走 finally，手动恢复（保持原语义：该分支按钮仍可用）
            FlashStartBtn.IsEnabled = true;
            FlashDetectBtn.IsEnabled = true;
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
        if (await dlg.ShowAsync() != ContentDialogResult.Primary)
        {
            // 取消确认不走 finally，手动恢复
            FlashStartBtn.IsEnabled = true;
            FlashDetectBtn.IsEnabled = true;
            return;
        }

        var cts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _ctsLineFlash, cts);
        oldCts?.Cancel();
        var ct = cts.Token;

        Logs.Clear();
        Logs.Log("info", $"[*] 开始线刷（{variant}）…");
        try { EncryptedLogger.Log("INFO", "开始线刷", $"variant={variant}, script={src}"); } catch { }
        BeginProgress(true);

        // 实时进度：FlashAsync 预扫刷写总量，逐行喂 fastboot 输出（Sending/Writing/OKAY）
        var progress = new FastbootProgress();
        progress.Updated += s => _queue.TryEnqueue(() => ApplyProgress(s));

        var flashLines = new List<string>();
        try
        {
            var ok = await FastbootFlasher.FlashAsync(src, variant, msg =>
            {
                LogLine(msg);
                if (!msg.StartsWith("[prog]", StringComparison.Ordinal) && !msg.StartsWith("[spd]", StringComparison.Ordinal))
                {
                    flashLines.Add(msg);
                    // 逐行实时落盘：刷机中途崩溃/断电时内存攒的输出全丢、结尾的 LogCommand
                    // 汇总也来不及写——只有这里有现场（进度行仍不落，避免几百条刷屏）
                    try { EncryptedLogger.Log("INFO", "线刷输出", msg); } catch { }
                }
            }, ct, progress);
            try { EncryptedLogger.LogCommand($"flash_{variant} ({Path.GetFileName(src)})", string.Join("\n", flashLines), ok ? 0 : 1, TimeSpan.Zero); } catch { }
            Logs.Log(ok ? "ok" : "err", ok ? "[+] 线刷完成！" : "[-] 线刷未成功（见日志）");
            try { EncryptedLogger.Log(ok ? "INFO" : "ERROR", "线刷结果", $"ok={ok}, variant={variant}"); } catch { }
        }
        catch (OperationCanceledException)
        {
            Logs.Log("warn", "[!] 已取消");
            try { EncryptedLogger.Log("WARN", "线刷结果", "用户取消"); } catch { }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "线刷", ex.ToString()); } catch { }
        }
        finally
        {
            FlashStartBtn.IsEnabled = VariantBox.Items.Count > 0;
            FlashDetectBtn.IsEnabled = true;
            EndProgress();
        }
    }

    // ==================== 脚本分析 → 单镜像刷入 ====================

    private enum ScriptKind { Flash, Erase, Reboot, SetActive, Oem, Check }

    private static string KindTag(ScriptKind k) => k switch
    {
        ScriptKind.Flash => "刷写",
        ScriptKind.Erase => "擦除",
        ScriptKind.Reboot => "重启",
        ScriptKind.SetActive => "切槽",
        ScriptKind.Check => "校验",
        _ => "OEM",
    };

    /// <summary>脚本里解析出的一条 fastboot 指令。Flash：Partition=分区、ImagePath=镜像；
    /// Erase：Partition=分区；Reboot：Partition=system|bootloader；SetActive：Partition=槽位；
    /// Oem：Partition=原始子命令；Check：Partition=变量名、Flags=期望值（空=含 bat 变量无法解析，仅展示）、ImagePath=原始行。
    /// ImagePath/Size/Missing 可变：Flash 条目的镜像路径允许用户修改（改错会即时标缺失并联动勾选）。</summary>
    private sealed class ScriptEntry
    {
        public ScriptKind Kind { get; init; }
        public string Partition { get; init; } = "";
        public string Flags { get; init; } = "";
        public string ImagePath { get; set; } = "";
        public long Size { get; set; }
        public bool Missing { get; set; }
        /// <summary>展示用路径：脚本里写法（如 images\xbl.mbn）或绝对路径，随用户修改更新。</summary>
        public string DisplayPath { get; set; } = "";
    }

    /// <summary>bat 重定向尾巴（2>&1 / 2>nul / 1> / 2>> 等）——剥离防止粘进指令参数。</summary>
    private static bool IsRedirectTail(string token)
        => token == "2>&1" || System.Text.RegularExpressions.Regex.IsMatch(token, @"^[12]?(>>|>)(nul|\S+)?$");

    /// <summary>getvar + findstr 管道 = 机型/防回滚校验行。findstr 模式里能提出字面期望值
    /// （如 product: *houji$ → houji）就真执行 getvar 比对；含 bat 变量（%1 等）则仅展示。</summary>
    private static ScriptEntry ParseCheckLine(string origin)
    {
        var varM = System.Text.RegularExpressions.Regex.Match(origin, @"getvar\s+(\S+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var patM = System.Text.RegularExpressions.Regex.Match(origin, @"/c:""?([^""]+)""?");
        // 清理 findstr 模式 → 字面期望值：去锚点、findstr 的"空格+*"是可选空格
        var expected = patM.Success ? patM.Groups[1].Value : "";
        expected = expected.TrimStart('^').TrimEnd('$').Replace(" *", " ").Replace("*", "").Trim();
        var resolvable = varM.Success && expected.Length > 0
            && !expected.Contains('%') && !expected.Contains('*')
            && !expected.Contains('[') && !expected.Contains('.');
        return resolvable
            ? new ScriptEntry { Kind = ScriptKind.Check, Partition = varM.Groups[1].Value, Flags = expected, ImagePath = DisplayCheck(origin), DisplayPath = DisplayCheck(origin) }
            : new ScriptEntry { Kind = ScriptKind.Check, Flags = "", ImagePath = DisplayCheck(origin), DisplayPath = DisplayCheck(origin) };
    }

    /// <summary>getvar + findstr 管道 = 机型/防回滚校验行：比较逻辑在 bat 里，脱离脚本无法执行 → 仅展示。</summary>
    private static string DisplayCheck(string origin)
    {
        var s = origin.Replace("\r", " ").Replace("\t", " ").Trim();
        return s.Length > 110 ? s[..110] + "…" : s;
    }

    private readonly List<(CheckBox Cb, ScriptEntry Entry)> _flashSel = new();
    private bool _flashSelRunning;
    private string _flashScriptDir = ""; // 脚本所在目录：相对路径修改的解析基准

    /// <summary>解析 flash_all*.bat：抓取 fastboot 指令（按脚本顺序）——
    /// flash <分区> <镜像> / erase <分区> / reboot[-bootloader] / set_active·--set-active / oem·flashing 子命令。
    /// %* / getvar 等只读指令 / if 判断全部忽略；镜像路径按脚本同目录解析（支持 %~dp0）。</summary>
    private static List<ScriptEntry> AnalyzeFlashScript(string batPath, out int skipped)
    {
        skipped = 0;
        var list = new List<ScriptEntry>();
        var dir = Path.GetDirectoryName(batPath) ?? "";
        foreach (var raw in File.ReadLines(batPath))
        {
            var line = raw.Trim();
            var origin = line;
            // 去掉 bat 错误处理尾巴：... || goto :error / & echo ...
            var cut = line.IndexOfAny(new[] { '|', '&' });
            if (cut >= 0) line = line[..cut].Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('@')) line = line[1..].Trim();
            if (!line.StartsWith("fastboot", StringComparison.OrdinalIgnoreCase)) { skipped++; continue; }
            // 机型/防回滚校验行：getvar + findstr 的管道比较——提取期望值后真执行比对
            if (origin.Contains("findstr", StringComparison.OrdinalIgnoreCase)
                && origin.Contains("getvar", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(ParseCheckLine(origin));
                continue;
            }
            var tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            // 剥尾部重定向记号（2>&1 / 2>nul …）：不剥会粘进 oem/flash 的参数（如 "oem lock 2>"）
            while (tokens.Length > 0 && IsRedirectTail(tokens[^1]))
                tokens = tokens[..^1];
            if (tokens.Length == 0) { skipped++; continue; }

            // ---- flash 指令优先（既有逻辑）：行里存在独立 "flash" 词即按刷写解析 ----
            var fi = Array.FindIndex(tokens, t => t.Equals("flash", StringComparison.OrdinalIgnoreCase));
            if (fi >= 0)
            {
                var flags = new List<string>();
                string? part = null, img = null;
                for (var i = fi + 1; i < tokens.Length; i++)
                {
                    var t = tokens[i];
                    if (part is null)
                    {
                        if (t.StartsWith('-'))
                        {
                            flags.Add(t);
                            // --slot 这类带值的开关：其值（all/a/b/current）也不是分区，一并吞掉
                            if (t.Equals("--slot", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Length)
                                flags.Add(tokens[++i]);
                            continue;
                        }
                        part = t;
                        continue;
                    }
                    img = t.Trim('"');
                    break;
                }
                if (part is null || img is null || part.StartsWith('%')) { skipped++; continue; }
                // %~dp0 / %~sdp0 在 bat 里就是脚本所在目录 → 剥掉前缀变成脚本同目录的相对路径
                // （真实小米 flash_all.bat 的镜像都写成 %~dp0images\xbl.mbn，不处理会整脚本解析为零条）
                foreach (var pfx in new[] { "%~dp0", "%~sdp0", "%~d0\\" })
                {
                    if (img.StartsWith(pfx, StringComparison.OrdinalIgnoreCase))
                    {
                        img = img[pfx.Length..];
                        break;
                    }
                }
                if (img.StartsWith('%')) { skipped++; continue; } // 其它变量无法静态解析
                var path = Path.Combine(dir, img);
                var missing = !File.Exists(path);
                var size = missing ? 0 : new FileInfo(path).Length;
                list.Add(new ScriptEntry { Kind = ScriptKind.Flash, Partition = part, Flags = string.Join(' ', flags), ImagePath = path, Size = size, Missing = missing, DisplayPath = img });
                continue;
            }

            // ---- 其它指令分类：找 fastboot 后第一个有效子命令 ----
            string? cmd = null;
            var ci = -1;
            for (var i = 1; i < tokens.Length; i++)
            {
                var t = tokens[i];
                if (t.StartsWith('%')) continue;
                if (t.StartsWith('-') && !t.StartsWith("--set-active", StringComparison.OrdinalIgnoreCase)) continue;
                cmd = t;
                ci = i;
                break;
            }
            if (cmd is null) { skipped++; continue; }
            string? Next(int from) => from < tokens.Length ? tokens[from] : null;

            if (cmd.Equals("erase", StringComparison.OrdinalIgnoreCase))
            {
                var pt = Next(ci + 1);
                if (pt is null || pt.StartsWith('%') || pt.StartsWith('-')) { skipped++; continue; }
                list.Add(new ScriptEntry { Kind = ScriptKind.Erase, Partition = pt });
            }
            else if (cmd.Equals("reboot-bootloader", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new ScriptEntry { Kind = ScriptKind.Reboot, Partition = "bootloader" });
            }
            else if (cmd.Equals("reboot", StringComparison.OrdinalIgnoreCase))
            {
                var nx = Next(ci + 1);
                var target = nx is not null && nx.Equals("bootloader", StringComparison.OrdinalIgnoreCase)
                    ? "bootloader" : "system";
                list.Add(new ScriptEntry { Kind = ScriptKind.Reboot, Partition = target });
            }
            else if (cmd.Equals("set_active", StringComparison.OrdinalIgnoreCase))
            {
                var slot = Next(ci + 1);
                if (slot is null || slot.StartsWith('%')) { skipped++; continue; }
                list.Add(new ScriptEntry { Kind = ScriptKind.SetActive, Partition = slot });
            }
            else if (cmd.StartsWith("--set-active", StringComparison.OrdinalIgnoreCase))
            {
                var slot = cmd.Contains('=') ? cmd[(cmd.IndexOf('=') + 1)..] : (Next(ci + 1) ?? "");
                if (slot.Length == 0 || slot.StartsWith('%')) { skipped++; continue; }
                list.Add(new ScriptEntry { Kind = ScriptKind.SetActive, Partition = slot });
            }
            else if (cmd.Equals("oem", StringComparison.OrdinalIgnoreCase) || cmd.Equals("flashing", StringComparison.OrdinalIgnoreCase))
            {
                // 原样保留子命令（oem lock / flashing unlock / oem device-info …）
                list.Add(new ScriptEntry { Kind = ScriptKind.Oem, Partition = string.Join(' ', tokens.Skip(ci)) });
            }
            else { skipped++; continue; } // getvar 等只读指令
        }
        return list;
    }

    private void OnAnalyzeScript(object sender, RoutedEventArgs e)
    {
        var src = SrcBox.Text.Trim();
        if (src.Length == 0 || !File.Exists(src)) { Logs.Log("warn", "[!] 请先选择线刷包内的 flash_all*.bat"); return; }

        List<ScriptEntry> entries;
        int skipped;
        try { entries = AnalyzeFlashScript(src, out skipped); }
        catch (Exception ex) { Logs.Log("err", $"[-] 脚本解析失败: {ex.Message}"); return; }

        _flashSel.Clear();
        FlashPartList.Children.Clear();
        _flashScriptDir = Path.GetDirectoryName(src) ?? "";
        // 表头（列定义与数据行一致，保证跨行对齐；参考各家线刷工具的表格清单布局）
        var header = CreateScriptListGrid();
        AddHeaderText(header, 1, "命令");
        AddHeaderText(header, 2, "分区");
        AddHeaderText(header, 3, "大小");
        AddHeaderText(header, 4, "文件路径（可修改）");
        FlashPartList.Children.Add(header);

        foreach (var en in entries)
        {
            var row = CreateScriptListGrid();
            var cb = new CheckBox { MinWidth = 0, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center, IsChecked = true };
            var cmdTb = CellText(KindTag(en.Kind), 13);
            var partTb = CellText(en.Partition, 13);
            var sizeTb = CellText("—", 12);
            var browse = new Button { Content = "…", Padding = new Thickness(7, 2, 7, 2), FontSize = 12 };
            FrameworkElement pathElem = DashCell();
            string tooltip = "";
            TextBlock? linkTb = null;

            switch (en.Kind)
            {
                case ScriptKind.Flash:
                    cb.IsChecked = !en.Missing;
                    cb.IsEnabled = !en.Missing;
                    sizeTb.Text = en.Missing ? "缺失" : FmtBytes(en.Size);
                    if (en.Missing) sizeTb.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
                    // 文件路径渲染成跳转链接：点击打开所在文件夹并选中该文件；改路径走行尾 …
                    linkTb = new TextBlock
                    {
                        Text = en.DisplayPath,
                        FontSize = 12,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Foreground = en.Missing
                            ? (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"]
                            : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
                    };
                    var linkBtn = new Button
                    {
                        // TextButtonStyle 键在 WinUI 里不存在（强转会炸）——自包含透明文字按钮
                        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(0),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Content = linkTb
                    };
                    linkBtn.Click += (_, _) =>
                    {
                        try
                        {
                            if (!File.Exists(en.ImagePath))
                            {
                                Logs.Log("warn", $"[!] 文件不存在，无法定位: {en.ImagePath}");
                                return;
                            }
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                                "explorer.exe", $"/select,\"{en.ImagePath}\"") { UseShellExecute = true });
                        }
                        catch { }
                    };
                    pathElem = linkBtn;
                    tooltip = en.Missing ? "镜像文件不存在——点行尾 … 选择有效镜像" : "点击打开所在文件夹并选中该文件";
                    break;
                case ScriptKind.Erase:
                    cmdTb.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
                    tooltip = "将擦除该分区全部数据";
                    break;
                case ScriptKind.Reboot:
                    partTb.Text = en.Partition == "bootloader" ? "bootloader" : "system";
                    break;
                case ScriptKind.SetActive:
                    cmdTb.Text = "切槽";
                    break;
                case ScriptKind.Check:
                    cmdTb.Text = "校验";
                    if (en.Flags.Length > 0)
                    {
                        tooltip = $"实际执行 getvar {en.Partition} 并比对期望值；脚本内原文: {en.ImagePath}";
                    }
                    else
                    {
                        cb.IsChecked = false;
                        cb.IsEnabled = false;
                        cmdTb.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
                        partTb.Text = "getvar（期望值含 bat 变量）";
                        partTb.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
                        pathElem = RawCell(en.ImagePath);
                        tooltip = "期望值来自 %1 等命令行变量，无法静态解析；机型以「设备详情」页读到的代号为准";
                    }
                    break;
                default: // Oem
                    var isLock = en.Partition.Contains("lock", StringComparison.OrdinalIgnoreCase);
                    // 默认勾选（脚本语义如此）；执行到该指令时另有二次确认弹窗拦一道
                    if (isLock)
                    {
                        cmdTb.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
                        partTb.Text = en.Partition + "（执行时会再确认）";
                        partTb.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
                    }
                    break;
            }

            Grid.SetColumn(cb, 0);
            Grid.SetColumn(cmdTb, 1);
            Grid.SetColumn(partTb, 2);
            Grid.SetColumn(sizeTb, 3);
            Grid.SetColumn(pathElem, 4);
            row.Children.Add(cb);
            row.Children.Add(cmdTb);
            row.Children.Add(partTb);
            row.Children.Add(sizeTb);
            row.Children.Add(pathElem);
            if (en.Kind == ScriptKind.Flash)
            {
                Grid.SetColumn(browse, 5);
                browse.Tapped += (_, e2) => e2.Handled = true;
                browse.Click += async (_, _) =>
                {
                    var window = App.MainWindowInstance;
                    if (window is null) return;
                    var file = await PickerHelper.NewFilePicker(window, $"选择 {en.Partition} 的镜像",
                        new[] { ".img", ".mbn", ".bin", ".elf" }).PickSingleFileAsync();
                    if (file is null) return;
                    en.ImagePath = file.Path;
                    en.DisplayPath = file.Path;
                    en.Missing = false;
                    en.Size = new FileInfo(file.Path).Length;
                    sizeTb.Text = FmtBytes(en.Size);
                    sizeTb.Foreground = null;
                    if (linkTb is not null)
                    {
                        linkTb.Text = file.Path;
                        linkTb.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
                    }
                    cb.IsChecked = true;
                    cb.IsEnabled = true;
                };
                row.Children.Add(browse);
            }
            // 每行之间分割线（行尾 1px 分隔）
            var wrapped = new Border
            {
                Child = row,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(0, 0, 0, 2),
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["RowBaseBrush"],
            };
            // 行悬停变色（笔刷走 App.xaml 的 ThemeResource，亮暗主题自动切换）
            wrapped.PointerEntered += (_, _) => wrapped.Background =
                (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["RowHoverBrush"];
            wrapped.PointerExited += (_, _) => wrapped.Background =
                (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["RowBaseBrush"];
            // 点行任意处切换勾选（链接按钮/浏览按钮自身的点击已标记 handled）
            row.Tapped += (_, e2) =>
            {
                if (e2.OriginalSource is Button) return;
                if (cb.IsEnabled) cb.IsChecked = !(cb.IsChecked == true);
            };
            if (tooltip.Length > 0) ToolTipService.SetToolTip(wrapped, tooltip);
            FlashPartList.Children.Add(wrapped);
            _flashSel.Add((cb, en));
        }
        FlashPartPanel.Visibility = entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (entries.Count > 0)
        {
            var byKind = entries.GroupBy(x => x.Kind).Select(g => $"{KindTag(g.Key)} {g.Count()}");
            Logs.Log("ok", $"[+] 解析出 {entries.Count} 条指令（{string.Join(" · ", byKind)}；跳过 {skipped} 行非执行指令）。默认勾选除 OEM 锁定外的全部条目，按需调整后点「刷入勾选镜像」");
        }
        else
            Logs.Log("warn", $"[-] 脚本里没有解析到 fastboot 指令（跳过 {skipped} 行）");
    }

    private void OnFlashSelAll(object sender, RoutedEventArgs e)
    {
        foreach (var (cb, _) in _flashSel)
            if (cb.IsEnabled) cb.IsChecked = true;
    }

    private void OnFlashSelNone(object sender, RoutedEventArgs e)
    {
        foreach (var (cb, _) in _flashSel) cb.IsChecked = false;
    }

    /// <summary>逐项执行勾选的指令：按脚本顺序；失败立即停止。</summary>
    private async void OnFlashSelected(object sender, RoutedEventArgs e)
    {
        if (_flashSelRunning) return;
        var sel = _flashSel.Where(x => x.Cb.IsChecked == true).Select(x => x.Entry).ToList();
        if (sel.Count == 0) { Logs.Log("warn", "[!] 没有勾选要执行的指令"); return; }
        if (sel.Any(x => x.Kind == ScriptKind.Flash && x.Missing)) { Logs.Log("err", "[-] 勾选里存在文件缺失的刷写条目"); return; }
        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (fb is null) { Logs.Log("err", "[-] 未找到 fastboot.exe"); return; }

        // 先弹提醒（用户要求）：单独刷入丢掉了 %* 参数、脚本内等待时序与逐条错误校验，
        // 官方流程保证不完整——不确定自己在做什么就该去用整包 bat
        var remindDlg = new ContentDialog
        {
            Title = "建议直接执行 bat 刷入",
            Content = "「单独刷入」只执行你勾选的指令：脚本通过 %* 接收的官方参数（如 --skip-reboot）、"
                + "内置的等待时序与逐条错误校验都不会生效，镜像与系统版本的配套性也没有整包脚本保证。\n\n"
                + "除非你清楚自己在做什么（例如只补刷某一个分区），否则建议点「取消」后直接用「开始线刷」执行完整脚本。\n\n仍要单独刷入吗？",
            PrimaryButtonText = "仍要单独刷入",
            CloseButtonText = "取消，去用 bat",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        FlashSelGoBtn.IsEnabled = false;
        if (await remindDlg.ShowAsync() != ContentDialogResult.Primary)
        {
            Logs.Log("info", "[*] 已取消单独刷入（建议改用「开始线刷」执行完整 bat）");
            FlashSelGoBtn.IsEnabled = true;
            return;
        }
        Logs.Log("info", "[*] 检测 fastboot 设备…");
        var fLines = await AndroidTools.RunToolLines(fb, "devices", timeout: TimeSpan.FromSeconds(15));
        var serial = fLines.Where(l => l.Contains('\t')).Select(l => l.Split('\t')[0].Trim()).FirstOrDefault();
        if (serial is null)
        {
            Logs.Log("err", "[-] 未检测到 fastboot 设备（关机后按住 音量下+电源 进入）");
            FlashSelGoBtn.IsEnabled = true;
            return;
        }

        // 确认弹窗：按类别汇总，擦除/锁定单独立警示
        var desc = string.Join("、", sel.Select(DescribeEntry).Take(14)) + (sel.Count > 14 ? "…" : "");
        var eraseParts = sel.Where(x => x.Kind == ScriptKind.Erase).Select(x => x.Partition).ToList();
        var oemOps = sel.Where(x => x.Kind == ScriptKind.Oem).Select(x => x.Partition).ToList();
        var warn = "";
        if (eraseParts.Count > 0) warn += $"\n⚠ 包含擦除操作：{string.Join("、", eraseParts)}——被擦分区数据全部丢失！";
        if (oemOps.Count > 0) warn += $"\n⚠⚠ 包含 OEM 锁定/解锁：{string.Join("、", oemOps)}——锁定失败或状态不符可能变砖，解锁会清空数据！";
        var dlg = new ContentDialog
        {
            Title = "确认执行脚本指令",
            Content = $"将按脚本顺序执行 {sel.Count} 项：{desc}\n{warn}\n镜像版本与设备当前系统需一致；刷机途中切勿断开 USB！",
            PrimaryButtonText = "开始执行",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary)
        {
            FlashSelGoBtn.IsEnabled = true;
            return;
        }

        _flashSelRunning = true;
        Logs.Clear();
        try { EncryptedLogger.Log("INFO", "线刷-脚本指令", $"serial={serial}, count={sel.Count}, erase={eraseParts.Count}, oem={oemOps.Count}"); } catch { }
        BeginProgress(true);
        var done = 0;
        var aborted = false;
        try
        {
            foreach (var en in sel)
            {
                Logs.Log("info", $"[*]（{done + 1}/{sel.Count}）{DescribeEntry(en)}");
                var ok = true;
                var actual = ""; // 校验类指令的设备实际值（getvar 输出），供失败弹窗展示
                var skipItem = false;
                switch (en.Kind)
                {
                    case ScriptKind.Flash:
                    {
                        // 逐分区进度：总量=镜像文件大小，分母精确（「某分区刷写了多少」同款引擎）
                        var p = new FastbootProgress();
                        p.SetKnownTotal(en.Size);
                        p.BeginFile(en.Partition, en.Size);
                        p.Updated += s => _queue.TryEnqueue(() => ApplyProgress(s));
                        var flags = en.Flags.Length > 0 ? en.Flags + " " : "";
                        var lines = new List<string>();
                        await AndroidTools.RunToolStreaming(fb,
                            $"-s {serial} {flags}flash {en.Partition} \"{en.ImagePath}\"",
                            l => { LogLine(l); lines.Add(l); });
                        ok = lines.Any(l => l.Contains("OKAY", StringComparison.OrdinalIgnoreCase))
                          && !lines.Any(l => l.Contains("FAILED", StringComparison.OrdinalIgnoreCase)
                                          || l.Contains("error", StringComparison.OrdinalIgnoreCase));
                        break;
                    }
                    case ScriptKind.Erase:
                    {
                        var lines = await AndroidTools.RunToolLines(fb, $"-s {serial} erase {en.Partition}",
                            ct: CancellationToken.None, timeout: TimeSpan.FromSeconds(120));
                        ok = lines.Any(l => l.Contains("OKAY", StringComparison.OrdinalIgnoreCase))
                          && !lines.Any(l => l.Contains("FAILED", StringComparison.OrdinalIgnoreCase));
                        break;
                    }
                    case ScriptKind.Reboot when en.Partition == "bootloader":
                    {
                        await AndroidTools.RunToolLines(fb, "reboot-bootloader", ct: CancellationToken.None, timeout: TimeSpan.FromSeconds(20));
                        // 等设备以 fastboot 重新枚举（最多 60 秒），后面的指令才有目标
                        for (var w = 0; w < 60; w++)
                        {
                            await Task.Delay(1000, CancellationToken.None);
                            var devs = await AndroidTools.RunToolLines(fb, "devices", ct: CancellationToken.None, timeout: TimeSpan.FromSeconds(10), logCmd: false);
                            if (devs.Any(l => l.Contains('\t') && !l.StartsWith("List", StringComparison.OrdinalIgnoreCase))) break;
                        }
                        var again = await AndroidTools.RunToolLines(fb, "devices", ct: CancellationToken.None, timeout: TimeSpan.FromSeconds(10), logCmd: false);
                        ok = again.Any(l => l.Contains('\t') && !l.StartsWith("List", StringComparison.OrdinalIgnoreCase));
                        if (!ok) Logs.Log("err", "[-] 重启后 60 秒内未等回 fastboot 设备");
                        break;
                    }
                    case ScriptKind.Reboot:
                        // 最后一步的重启系统：输出无 OKAY 也不算失败
                        await AndroidTools.RunToolLines(fb, "reboot", ct: CancellationToken.None, timeout: TimeSpan.FromSeconds(20));
                        break;
                    case ScriptKind.SetActive:
                    {
                        var lines = await AndroidTools.RunToolLines(fb, $"-s {serial} set_active {en.Partition}",
                            ct: CancellationToken.None, timeout: TimeSpan.FromSeconds(60));
                        ok = lines.Any(l => l.Contains("OKAY", StringComparison.OrdinalIgnoreCase))
                          && !lines.Any(l => l.Contains("FAILED", StringComparison.OrdinalIgnoreCase));
                        break;
                    }
                    default: // Oem
                    {
                        var raw = en.Partition;
                        var isUnlock = raw.Contains("unlock", StringComparison.OrdinalIgnoreCase);
                        var isLock = !isUnlock && raw.Contains("lock", StringComparison.OrdinalIgnoreCase);
                        if (isUnlock || isLock)
                        {
                            // 执行到回锁/解锁指令跟前再弹一次：开头提醒过"建议用 bat"，这里给最后一道闸
                            var kind = isUnlock ? "解锁" : "回锁";
                            var lockWarn = isUnlock
                                ? "解锁会清除设备全部数据，且设备安全性降低。"
                                : "回锁前请确认设备各分区均为官方原版（含 vbmeta）：锁定失败或状态不符可能直接变砖，锁定后将无法引导第三方系统。";
                            var lockDlg = new ContentDialog
                            {
                                Title = $"即将执行{kind}指令",
                                Content = $"即将执行: fastboot {raw}\n\n{lockWarn}\n\n确认执行吗？",
                                PrimaryButtonText = "确认执行",
                                SecondaryButtonText = "跳过此项",
                                CloseButtonText = "中止后续",
                                DefaultButton = ContentDialogButton.Close,
                                XamlRoot = XamlRoot
                            };
                            var lr = await lockDlg.ShowAsync();
                            if (lr == ContentDialogResult.None)
                            {
                                aborted = true;
                                Logs.Log("warn", "[!] 已在锁定/解锁指令处中止：后续指令不再执行");
                                ok = true;
                                break;
                            }
                            if (lr == ContentDialogResult.Secondary)
                            {
                                Logs.Log("warn", $"[!] 已跳过: {raw}");
                                skipItem = true;
                                ok = true;
                                break;
                            }
                            Logs.Log("warn", $"[!] 用户确认执行{kind}: {raw}");
                        }
                        var lines = await AndroidTools.RunToolLines(fb, $"-s {serial} {raw}",
                            ct: CancellationToken.None, timeout: TimeSpan.FromSeconds(60));
                        ok = lines.Any(l => l.Contains("OKAY", StringComparison.OrdinalIgnoreCase))
                          && !lines.Any(l => l.Contains("FAILED", StringComparison.OrdinalIgnoreCase));
                        break;
                    }
                    case ScriptKind.Check:
                    {
                        // 真校验：getvar 取实际值，与脚本期望比对——不等价于 findstr 的正则细节，
                        // 但「product 是不是这台设备的代号」这类判断语义完全一致
                        var lines2 = await AndroidTools.RunToolLines(fb, $"-s {serial} getvar {en.Partition}",
                            ct: CancellationToken.None, timeout: TimeSpan.FromSeconds(30), logCmd: false);
                        foreach (var l in lines2) Logs.Log("info", $"[getvar] {l}");
                        var valLine = lines2.FirstOrDefault(l => l.Contains(':'));
                        actual = valLine is null ? "" : valLine[(valLine.IndexOf(':') + 1)..].Trim();
                        ok = actual.Contains(en.Flags, StringComparison.OrdinalIgnoreCase);
                        if (ok)
                            Logs.Log("ok", $"[+] 校验通过: {en.Partition} = {actual}（期望含 \"{en.Flags}\"）");
                        else
                            Logs.Log("err", $"[-] 校验失败: 期望含 \"{en.Flags}\"，实际 {(actual.Length > 0 ? actual : "（无输出）")}——脚本在此处会 exit /B 1，已停止");
                        break;
                    }
                }
                if (aborted) break; // 用户在弹窗里选择中止后续
                if (skipItem)
                {
                    skipItem = false;
                    continue; // 跳过项不计入完成数
                }
                if (!ok)
                {
                    aborted = true;
                    Logs.Log("err", $"[-] {DescribeEntry(en)} 执行失败，已停止（完成 {done}/{sel.Count}）");
                    try { EncryptedLogger.Log("ERROR", "线刷-脚本指令", $"kind={en.Kind}, part={en.Partition} failed at {done}/{sel.Count}"); } catch { }

                    // 校验类失败（机型不匹配 / 防回滚降级）是变砖级风险，必须弹窗强提醒，不能只写日志
                    string title;
                    string msg;
                    if (en.Kind == ScriptKind.Check && en.Partition.Equals("product", StringComparison.OrdinalIgnoreCase))
                    {
                        title = "机型校验未通过";
                        msg = $"脚本期望机型代号含 \"{en.Flags}\"，设备实际 product = {(actual.Length > 0 ? actual : "（无输出）")}。\n\n" +
                              "刷错机型的线刷包会直接变砖！已停止执行后续指令。\n\n" +
                              "请换用与本机 product 代号一致的线刷包。";
                    }
                    else if (en.Kind == ScriptKind.Check)
                    {
                        title = "版本降级风险（防回滚校验未通过）";
                        msg = $"设备 {en.Partition} = {(actual.Length > 0 ? actual : "（无输出）")}，该线刷包要求 {en.Flags}。\n\n" +
                              "设备的防回滚版本高于线刷包允许的版本：继续刷入等效版本降级，会被厂商反降级保护拦截，部分机型直接变砖！\n\n" +
                              "已停止执行后续指令。请获取防回滚版本 ≤ 设备当前值的线刷包（同机型更新版本的卡刷包内 anti 值更高）。";
                    }
                    else
                    {
                        title = $"{DescribeEntry(en)} 执行失败";
                        msg = $"在第 {done + 1}/{sel.Count} 项失败，已停止执行后续指令。\n\n详见下方日志；产物与断点文件已保留，可重新勾选剩余项继续。";
                    }
                    var blockDlg = new ContentDialog
                    {
                        Title = title,
                        Content = msg,
                        PrimaryButtonText = "重启回系统",
                        CloseButtonText = "知道了",
                        DefaultButton = ContentDialogButton.Close,
                        XamlRoot = XamlRoot
                    };
                    if (await blockDlg.ShowAsync() == ContentDialogResult.Primary)
                    {
                        try
                        {
                            Logs.Log("info", "[*] 重启回系统…");
                            await AndroidTools.RunToolLines(fb, "reboot", ct: CancellationToken.None, timeout: TimeSpan.FromSeconds(20));
                        }
                        catch { }
                    }
                    break;
                }
                done++;
                Logs.Log("ok", $"[+] {DescribeEntry(en)} 完成（{done}/{sel.Count}）");
            }
            if (!aborted && done == sel.Count)
            {
                Logs.Log("ok", $"[+] 全部执行完成（{done}/{sel.Count}）！");
                try { EncryptedLogger.Log("INFO", "线刷-脚本指令", $"ok=true, executed={done}"); } catch { }
                if (FlashSelReboot.IsChecked == true && sel[^1] is { Kind: ScriptKind.Reboot, Partition: "system" })
                { /* 脚本最后一条已是重启系统：不再补一次 */ }
                else if (FlashSelReboot.IsChecked == true)
                {
                    Logs.Log("info", "[*] 重启系统…");
                    await AndroidTools.RunToolLines(fb, "reboot", ct: CancellationToken.None, timeout: TimeSpan.FromSeconds(20));
                }
            }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "线刷-脚本指令", ex.ToString()); } catch { }
        }
        finally
        {
            _flashSelRunning = false;
            FlashSelGoBtn.IsEnabled = true;
            EndProgress();
        }
    }

    /// <summary>指令的短描述（确认弹窗与日志用）。</summary>
    private static string DescribeEntry(ScriptEntry en) => en.Kind switch
    {
        ScriptKind.Flash => $"刷写{en.Partition}",
        ScriptKind.Erase => $"擦除{en.Partition}",
        ScriptKind.Reboot => en.Partition == "bootloader" ? "重启→fastboot" : "重启→系统",
        ScriptKind.SetActive => $"切槽→{en.Partition}",
        _ => en.Partition,
    };

    private static string FmtBytes(long b) => b < 1024 ? $"{b} B"
        : b < 1048576 ? $"{b / 1024.0:0.#} KB"
        : b < 1073741824 ? $"{b / 1048576.0:0.#} MB"
        : $"{b / 1073741824.0:0.##} GB";

    /// <summary>清单表格的统一列定义（表头与数据行共用一套，保证跨行对齐）。</summary>
    private static Grid CreateScriptListGrid()
    {
        var g = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 1, 0, 1) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });   // 勾选
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });   // 命令
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) }); // 分区
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });   // 大小
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star) }); // 文件路径
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });   // 浏览
        return g;
    }

    private static void AddHeaderText(Grid g, int col, string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
        Grid.SetColumn(tb, col);
        g.Children.Add(tb);
    }

    private static TextBlock CellText(string text, double size)
        => new() { Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

    private static FrameworkElement DashCell() => new TextBlock
    {
        Text = "—",
        FontSize = 11,
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
    };

    private static FrameworkElement RawCell(string text) => new TextBlock
    {
        Text = text,
        FontSize = 11,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
    };

    private async void OnStartSideload(object sender, RoutedEventArgs e)
    {
        var zip = CardBox.Text.Trim();
        if (zip.Length == 0) return;

        // 先确认手机确实在 adb sideload 模式
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { Logs.Log("err", "[-] 未找到 adb"); return; }
        // 防重入：禁用必须落在第一个 await 之前，否则探测/确认框窗口期内双击会并发跑两个 sideload
        SideloadStartBtn.IsEnabled = false;
        CardDetectBtn.IsEnabled = false;
        Logs.Log("info", "[*] 检测 adb 设备…");
        var aLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(15));
        var inSideload = aLines.Any(l => l.Contains("sideload", StringComparison.OrdinalIgnoreCase));
        var anyDevice = aLines.Any(l => l.Contains('\t') && !l.StartsWith("List", StringComparison.OrdinalIgnoreCase));
        if (!inSideload && !anyDevice)
        {
            Logs.Log("err", "[-] 未检测到设备，请先在 recovery 里选 Apply update from ADB 再连接 USB");
            CardDeviceText.Text = "未检测到设备";
            // 提前 return 不走 finally，手动恢复（保持原语义：该分支按钮仍可用）
            SideloadStartBtn.IsEnabled = true;
            CardDetectBtn.IsEnabled = true;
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
        if (await dlg.ShowAsync() != ContentDialogResult.Primary)
        {
            // 取消确认不走 finally，手动恢复
            SideloadStartBtn.IsEnabled = true;
            CardDetectBtn.IsEnabled = true;
            return;
        }

        var cts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _ctsSideload, cts);
        oldCts?.Cancel();
        var ct = cts.Token;

        Logs.Clear();
        Logs.Log("info", "[*] 开始 adb sideload …");
        try { EncryptedLogger.Log("INFO", "开始sideload", $"zip={zip}"); } catch { }

        var sideLines = new List<string>();
        try
        {
            var ok = await FastbootFlasher.SideloadAsync(zip, msg =>
            {
                LogLine(msg);
                sideLines.Add(msg);
            }, ct);
            try { EncryptedLogger.LogCommand($"adb sideload {Path.GetFileName(zip)}", string.Join("\n", sideLines), ok ? 0 : 1, TimeSpan.Zero); } catch { }
            if (ok) Logs.Log("ok", "[+] 卡刷完成！recovery 中选 Reboot system now 重启");
            else Logs.Log("err", "[-] 卡刷未成功（见日志）");
            try { EncryptedLogger.Log(ok ? "INFO" : "ERROR", "卡刷结果", $"ok={ok}, zip={zip}"); } catch { }
        }
        catch (OperationCanceledException)
        {
            Logs.Log("warn", "[!] 已取消");
            try { EncryptedLogger.Log("WARN", "卡刷结果", "用户取消"); } catch { }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "卡刷", ex.ToString()); } catch { }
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
            FbUpdateDeviceText.Text = $"检测失败: {ErrorText.Describe(ex)}";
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
        // 防重入：禁用必须落在第一个 await 之前，否则探测/确认框窗口期内双击会并发跑两个刷写进程
        FbUpdateStartBtn.IsEnabled = false;
        FbUpdateDetectBtn.IsEnabled = false;
        Logs.Log("info", "[*] 检测 fastboot 设备…");
        var fLines = await AndroidTools.RunToolLines(fb, "devices", timeout: TimeSpan.FromSeconds(15));
        if (!fLines.Any(l => l.Contains("fastboot", StringComparison.OrdinalIgnoreCase) && !l.StartsWith("List", StringComparison.OrdinalIgnoreCase)))
        {
            Logs.Log("err", "[-] 未检测到 fastboot 设备，请先进入 fastboot 模式（关机后按住 音量下+电源）");
            FbUpdateDeviceText.Text = "未检测到设备";
            // 提前 return 不走 finally，手动恢复（保持原语义：该分支按钮仍可用）
            FbUpdateStartBtn.IsEnabled = true;
            FbUpdateDetectBtn.IsEnabled = true;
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
        if (await dlg.ShowAsync() != ContentDialogResult.Primary)
        {
            // 取消确认不走 finally，手动恢复
            FbUpdateStartBtn.IsEnabled = true;
            FbUpdateDetectBtn.IsEnabled = true;
            return;
        }

        var cts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _ctsFbUpdate, cts);
        oldCts?.Cancel();
        var ct = cts.Token;

        Logs.Clear();
        Logs.Log("info", "[*] 开始 fastboot update …");
        try { EncryptedLogger.Log("INFO", "开始fastboot update", $"zip={zip}, wipe={wipe}"); } catch { }
        BeginProgress(true);

        // 实时进度：预扫 zip 里镜像总量做分母，update 的每行输出喂进度解析器
        var progress = new FastbootProgress();
        progress.Updated += s => _queue.TryEnqueue(() => ApplyProgress(s));
        var zipTotal = FastbootFlasher.PrescanZipImageBytes(zip);
        if (zipTotal > 0) progress.SetKnownTotal(zipTotal);

        var fbLines = new List<string>();
        try
        {
            // 清除数据（可选）
            if (wipe)
            {
                Logs.Log("info", "[*] 执行 fastboot -w 清除数据…");
                var wipeLines = await AndroidTools.RunToolLines(fb, "-w", timeout: TimeSpan.FromMinutes(3), ct: ct);
                foreach (var line in wipeLines)
                {
                    Logs.Log("info", line);
                    fbLines.Add($"[wipe] {line}");
                }
                // RunToolLines 内部已自动留 CMD 日志（含真实退出码），原手工 LogCommand 是重复且写死 0 的
                Logs.Log("ok", "[+] 数据已清除");
            }

            // fastboot update 流式化：update 逐分区打 Sending/Writing 行，实时刷进进度条；
            // RunToolStreaming 内部自动留 CMD 日志（替代原手工 LogCommand）
            var lines = new List<string>();
            await AndroidTools.RunToolStreaming(fb, $"update \"{zip}\"", line =>
            {
                Logs.Log("info", line);
                lock (fbLines) fbLines.Add(line);
                lock (lines) lines.Add(line);
                progress.OnLine(line);
            }, ct: ct, timeout: TimeSpan.FromMinutes(10));
            List<string> upLines;
            lock (lines) upLines = lines.ToList();
            var updateOk = upLines.Count > 0 && !upLines.Any(l => l.Contains("FAILED", StringComparison.OrdinalIgnoreCase)
                                                              || l.Contains("ERROR", StringComparison.OrdinalIgnoreCase));
            progress.End(updateOk);
            Logs.Log(updateOk ? "ok" : "err", updateOk ? "[+] fastboot update 完成！" : "[-] fastboot update 未成功（见日志）");
            try { EncryptedLogger.Log(updateOk ? "INFO" : "ERROR", "fastboot update结果", $"ok={updateOk}, wipe={wipe}"); } catch { }
        }
        catch (OperationCanceledException)
        {
            Logs.Log("warn", "[!] 已取消");
            try { EncryptedLogger.Log("WARN", "fastboot update结果", "用户取消"); } catch { }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "fastboot update", ex.ToString()); } catch { }
        }
        finally
        {
            FbUpdateStartBtn.IsEnabled = true;
            FbUpdateDetectBtn.IsEnabled = true;
            EndProgress();
        }
    }
}
