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
    // 线刷包解压：与刷机流程互不干扰，独立令牌
    private CancellationTokenSource? _ctsTgz;
    private string _tgzDest = "";
    private XiaomiGptSelection[] _gptSelections = Array.Empty<XiaomiGptSelection>();
    private readonly List<(string Path, ComboBox Target)> _gptMappingControls = new();

    private static bool IsSupportedGptSelectionCount(int count) => count is 1 or 6;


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
        GptRestoreCard.Visibility = flash ? Visibility.Visible : Visibility.Collapsed;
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

    private async void OnRestoreGpt(object sender, RoutedEventArgs e)
    {
        if (FlashModeBtn.IsChecked != true) return;
        if (!IsSupportedGptSelectionCount(_gptSelections.Length))
        {
            Logs.Log("warn", "[!] 请选择一个 GPT 文件单独刷写，或选择六个文件完整恢复");
            return;
        }

        XiaomiGptRestorePlan plan;
        try
        {
            plan = XiaomiGptRestore.BuildPlan(_gptSelections);
        }
        catch (Exception ex)
        {
            RestoreGptBtn.IsEnabled = false;
            GptSourceStatusText.Text = "GPT 文件检查失败，请重新选择并核对文件映射。";
            Logs.Log("err", $"[-] 无法建立分区表恢复清单：{ErrorText.Describe(ex)}");
            return;
        }

        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (fb is null)
        {
            Logs.Log("err", "[-] 未找到内置 fastboot");
            return;
        }

        string serial;
        string deviceProduct;
        try
        {
            var devices = await AndroidTools.RunToolLines(fb, "devices", timeout: TimeSpan.FromSeconds(15));
            var connected = devices
                .Where(line => !line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                .Select(line => Regex.Match(line, @"^\s*(?<serial>\S+)\s+fastboot\s*$", RegexOptions.IgnoreCase))
                .Where(match => match.Success)
                .Select(match => match.Groups["serial"].Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (connected.Length != 1)
                throw new InvalidOperationException(connected.Length == 0
                    ? "未检测到 fastboot 设备。请让手机进入 fastboot 模式后重试。"
                    : "检测到多台 fastboot 设备。请只连接目标手机后重试。");
            serial = connected[0];
            var productOutput = await AndroidTools.RunToolLines(fb, $"-s {serial} getvar product",
                timeout: TimeSpan.FromSeconds(15));
            deviceProduct = XiaomiGptRestore.ReadDeviceProduct(productOutput);
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] GPT 恢复前检查失败：{ErrorText.Describe(ex)}");
            return;
        }

        var imageSummary = string.Join("\n", plan.Images.Select(image =>
            $"• fastboot flash {image.Target}  {Path.GetFileName(image.Path)}  ({new FileInfo(image.Path).Length / 1024.0:F0} KiB)"));
        var confirmBox = new TextBox
        {
            PlaceholderText = $"输入 {deviceProduct} 确认已核对 GPT 来源机型",
            MinWidth = 360,
            MaxLength = 80
        };
        var confirmContent = new StackPanel { Spacing = 10 };
        confirmContent.Children.Add(new TextBlock
        {
            Text = $"设备：{serial}\n设备 product：{deviceProduct}\nGPT 文件目录：{Path.GetDirectoryName(plan.Images[0].Path)}\n\n将写入：\n{imageSummary}\n\nGPT 二进制文件本身无法可靠确认适用机型。请确认所选文件来自适配 product={deviceProduct} 的线刷包，并确认映射正确。写入会覆盖对应 GPT 分区表数据，可能使现有分区边界和数据不可访问。",
            TextWrapping = TextWrapping.Wrap
        });
        confirmContent.Children.Add(new TextBlock { Text = "确认已核对 GPT 来源适配此设备后，输入上方 device product：", TextWrapping = TextWrapping.Wrap });
        confirmContent.Children.Add(confirmBox);
        var confirm = new ContentDialog
        {
            Title = "确认恢复分区表",
            Content = confirmContent,
            PrimaryButtonText = "写入 GPT",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        confirm.Opened += (_, _) => confirmBox.Focus(FocusState.Programmatic);
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        if (!confirmBox.Text.Trim().Equals(deviceProduct, StringComparison.OrdinalIgnoreCase))
        {
            Logs.Log("warn", "[!] product 确认不匹配，未写入分区表");
            return;
        }

        RestoreGptBtn.IsEnabled = false;
        FlashStartBtn.IsEnabled = false;
        FlashDetectBtn.IsEnabled = false;
        GptPickImagesBtn.IsEnabled = false;
        BeginProgress(true);
        var succeeded = false;
        var completed = 0;
        try
        {
            Logs.Log("warn", $"[!] 开始写入 {plan.Images.Count} 个 GPT 镜像：设备 {deviceProduct}，文件来自 {Path.GetDirectoryName(plan.Images[0].Path)}");
            for (var i = 0; i < plan.Images.Count; i++)
            {
                var image = plan.Images[i];
                Logs.Log("info", $"[*]（{i + 1}/{plan.Images.Count}）fastboot flash {image.Target} {Path.GetFileName(image.Path)}");
                var lines = new List<string>();
                var exitCode = await AndroidTools.RunToolStreaming(fb,
                    $"-s {serial} flash {image.Target} \"{image.Path}\"",
                    line => { LogLine(line); lock (lines) lines.Add(line); },
                    timeout: TimeSpan.FromMinutes(3));
                var ok = exitCode == 0
                    && lines.Any(line => line.Contains("OKAY", StringComparison.OrdinalIgnoreCase))
                    && !lines.Any(line => line.Contains("FAILED", StringComparison.OrdinalIgnoreCase));
                if (!ok) throw new IOException($"{Path.GetFileName(image.Path)} 写入 {image.Target} 未确认成功，已停止后续操作；请保留设备在 fastboot 模式并检查日志。");
                completed++;
            }
            succeeded = true;
            Logs.Log("ok", plan.Images.Count == 1
                ? $"[+] 已单独写入 {plan.Images[0].Target} 的 GPT 镜像。"
                : "[+] GPT 分区表完整恢复完成。请继续执行这份固件对应的完整线刷脚本。");
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] GPT 恢复中止（已完成 {completed}/{plan.Images.Count} 个 LUN）：{ErrorText.Describe(ex)}");
        }
        finally
        {
            RestoreGptBtn.IsEnabled = IsSupportedGptSelectionCount(_gptSelections.Length);
            FlashStartBtn.IsEnabled = VariantBox.Items.Count > 0;
            FlashDetectBtn.IsEnabled = true;
            GptPickImagesBtn.IsEnabled = true;
            EndProgress();
        }

        await ShowFlashResultAsync(succeeded ? (plan.Images.Count == 1 ? "单分区 GPT 写入完成" : "分区表恢复完成") : "GPT 写入未完成",
            succeeded
                ? plan.Images.Count == 1
                    ? $"已按映射写入 {plan.Images[0].Target}。其他分区未改动。请确保后续操作与此镜像来源及机型匹配。"
                    : "GPT 已按所选镜像写入。请继续刷入这些镜像对应的完整线刷脚本。"
                : $"GPT 恢复未完整完成（已完成 {completed}/{plan.Images.Count} 个 LUN）。请查看日志；不要断开 USB 或尝试刷入其他机型的固件。");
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

    private async void OnPickGptImages(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var files = await PickerHelper.NewFilePicker(window, "选择 1 个单独刷写，或选择 6 个完整恢复的 GPT 文件", new[] { ".bin" }).PickMultipleFilesAsync();
        if (files.Count == 0) return;

        ResetGptMappingRows();
        GptImagesBox.Text = string.Join("、", files.Select(file => file.Name));
        if (!IsSupportedGptSelectionCount(files.Count))
        {
            Logs.Log("warn", $"[!] 请选择一个文件单独刷写，或选择六个文件完整恢复；当前选择了 {files.Count} 个");
            GptSourceStatusText.Text = $"当前选择 {files.Count} 个文件。请选择 1 个单独刷写，或选择 6 个文件完整恢复。";
            return;
        }

        try
        {
            var paths = files.Select(file => Path.GetFullPath(file.Path)).ToArray();
            if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
                throw new InvalidDataException("同一个文件被重复选择。");
            var folder = Path.GetDirectoryName(paths[0]);
            if (paths.Any(path => !Path.GetDirectoryName(path)!.Equals(folder, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("所选 GPT 文件必须来自同一个文件夹，避免混用不同线刷包。");

            GptMappingsRowsPanel.Children.Add(new TextBlock
            {
                Text = paths.Length == 1
                    ? "为这个文件指定目标分区。标准 gpt_bothN.bin 会自动填入 N；其他文件名请按来源映射手动选择。"
                    : "逐个指定文件对应的目标分区。标准 gpt_bothN.bin 会自动填入 N；其他文件名请按来源映射手动选择。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11
            });

            foreach (var path in paths)
            {
                var combo = new ComboBox { Width = 160, HorizontalAlignment = HorizontalAlignment.Right };
                combo.Items.Add(new ComboBoxItem { Content = "选择目标…", Tag = -1 });
                foreach (var lun in Enumerable.Range(0, 6))
                    combo.Items.Add(new ComboBoxItem { Content = $"partition:{lun}", Tag = lun });

                var match = Regex.Match(Path.GetFileName(path), @"^gpt_both(?<lun>[0-5])\.bin$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                combo.SelectedIndex = match.Success ? int.Parse(match.Groups["lun"].Value) + 1 : 0;
                combo.SelectionChanged += OnGptMappingChanged;

                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var name = new TextBlock
                {
                    Text = Path.GetFileName(path),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(name, 0);
                Grid.SetColumn(combo, 1);
                row.Children.Add(name);
                row.Children.Add(combo);
                GptMappingsRowsPanel.Children.Add(row);
                _gptMappingControls.Add((path, combo));
            }

            GptMappingsPanel.Visibility = Visibility.Visible;
            GptSourceStatusText.Text = "请依据对应固件包的可信说明映射；不要根据文件选择顺序猜测。刷写前仍需核实文件来源机型。";
            RefreshGptMappingPlan();
        }
        catch (Exception ex)
        {
            ResetGptMappingRows();
            GptSourceStatusText.Text = "GPT 文件检查失败；请选择同一文件夹中的 1 个或 6 个 .bin 文件，并核对映射。";
            Logs.Log("err", $"[-] GPT 镜像选择无效：{ErrorText.Describe(ex)}");
        }
    }

    private void OnGptMappingChanged(object sender, SelectionChangedEventArgs e) => RefreshGptMappingPlan();

    private void ResetGptMappingRows()
    {
        _gptSelections = Array.Empty<XiaomiGptSelection>();
        RestoreGptBtn.IsEnabled = false;
        _gptMappingControls.Clear();
        GptMappingsRowsPanel.Children.Clear();
        GptMappingsPanel.Visibility = Visibility.Collapsed;
    }

    private void RefreshGptMappingPlan()
    {
        RestoreGptBtn.IsEnabled = false;
        _gptSelections = Array.Empty<XiaomiGptSelection>();
        try
        {
            var selections = _gptMappingControls.Select(row => new XiaomiGptSelection(
                row.Path,
                (row.Target.SelectedItem as ComboBoxItem)?.Tag is int lun ? lun : -1));
            var plan = XiaomiGptRestore.BuildPlan(selections);
            _gptSelections = plan.Images.Select(image => new XiaomiGptSelection(image.Path, image.Lun)).ToArray();
            GptImagesBox.Text = string.Join("；", plan.Images.Select(image =>
                $"{image.Target} ← {Path.GetFileName(image.Path)}"));
            GptSourceStatusText.Text = plan.Images.Count == 1
                ? $"映射有效：1 个文件 → {plan.Images[0].Target}。刷写前仍需核实文件来源机型。"
                : "映射有效：六个文件对应 partition:0–5。刷写前仍需核实文件来源机型。";
            RestoreGptBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            GptSourceStatusText.Text = $"映射尚未完成或无效：{ErrorText.Describe(ex)}";
        }
    }

    // ═══ 线刷包解压 ═══

    private async void OnPickTgz(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择线刷压缩包", new[] { ".tgz", ".gz", ".tar", ".zip", ".7z", ".rar" }).PickSingleFileAsync();
        if (file is null) return;
        if (!ArchiveExtractor.IsSupported(file.Path))
        {
            Logs.Log("warn", "[!] 不支持的压缩包格式（支持 .tgz / .tar.gz / .tar / .zip / .7z / .rar）");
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

    private async Task<string?> RequestArchivePasswordAsync(string archivePath, bool retry)
    {
        var passwordBox = new PasswordBox
        {
            PlaceholderText = "压缩包密码",
            MinWidth = 280
        };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock
        {
            Text = Path.GetFileName(archivePath),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(new TextBlock
        {
            Text = retry ? "密码未能解开此压缩包，请重新输入。" : "此压缩包已加密，请输入解压密码。",
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(passwordBox);
        var dialog = new ContentDialog
        {
            Title = retry ? "重新输入解压密码" : "压缩包需要密码",
            Content = content,
            PrimaryButtonText = "解压",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        dialog.Opened += (_, _) => passwordBox.Focus(FocusState.Programmatic);
        var result = await dialog.ShowAsync();
        var password = result == ContentDialogResult.Primary ? passwordBox.Password : null;
        passwordBox.Password = "";
        return password;
    }

    private async void OnStartExtract(object sender, RoutedEventArgs e)
    {
        var archive = TgzBox.Text.Trim();
        var destination = _tgzDest;
        if (archive.Length == 0 || !File.Exists(archive)) { Logs.Log("err", "[-] 请先选择压缩包"); return; }
        if (destination.Length == 0) { Logs.Log("err", "[-] 请先选择解压目录"); return; }

        // 预读归档条目真实声明大小，而不是用压缩包体积乘经验系数猜测。
        var destDrive = Path.GetPathRoot(Path.GetFullPath(destination));
        TgzStartBtn.IsEnabled = false;
        TgzPickBtn.IsEnabled = false;
        TgzDestPickBtn.IsEnabled = false;
        TgzProgressRow.Visibility = Visibility.Visible;
        TgzProgress.Value = 0;
        TgzProgressText.Text = "正在读取压缩包目录并估算解压大小…";
        long expandedSize;
        string? archivePassword = null;
        try
        {
            while (true)
            {
                try
                {
                    expandedSize = await ArchiveExtractor.EstimateExpandedSizeAsync(archive, archivePassword, CancellationToken.None);
                    break;
                }
                catch (ArchivePasswordException)
                {
                    archivePassword = await RequestArchivePasswordAsync(archive, archivePassword is not null);
                    if (archivePassword is null) throw new OperationCanceledException("已取消输入解压密码");
                }
            }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 无法预检压缩包：{ex.Message}");
            TgzStartBtn.IsEnabled = true;
            TgzPickBtn.IsEnabled = true;
            TgzDestPickBtn.IsEnabled = true;
            TgzProgressRow.Visibility = Visibility.Collapsed;
            return;
        }
        var expandedText = expandedSize / (1024.0 * 1024 * 1024);
        if (destDrive is not null)
        {
            try
            {
                var drive = new DriveInfo(destDrive);
                if (drive.IsReady)
                {
                    var free = drive.AvailableFreeSpace;
                    var required = expandedSize;
                    Logs.Log("info", $"[*] 解压空间预检：压缩包 {new FileInfo(archive).Length / (1024.0 * 1024 * 1024):F2} GiB，条目预计输出 {expandedText:F2} GiB，目标盘可用 {free / (1024.0 * 1024 * 1024):F2} GiB");
                    if (free < required)
                    {
                        Logs.Log("err", $"[-] 目标盘空间不足：预计需 {expandedText:F2} GiB，当前可用 {free / (1024.0 * 1024 * 1024):F2} GiB，已取消解压");
                        TgzStartBtn.IsEnabled = true;
                        TgzPickBtn.IsEnabled = true;
                        TgzDestPickBtn.IsEnabled = true;
                        TgzProgressRow.Visibility = Visibility.Collapsed;
                        return;
                    }
                    if (free - required < 2L * 1024 * 1024 * 1024)
                        Logs.Log("warn", "[!] 解压后目标盘预计剩余空间不足 2 GiB，实际还会受文件系统开销和其他程序写入影响");
                }
            }
            catch (Exception ex) { Logs.Log("warn", $"[!] 无法读取目标盘剩余空间：{ex.Message}"); }
        }

        TgzStartBtn.IsEnabled = true;
        TgzPickBtn.IsEnabled = true;
        TgzDestPickBtn.IsEnabled = true;
        TgzProgressRow.Visibility = Visibility.Collapsed;

        // 目标目录已有内容 → 明确确认（覆盖同名文件）
        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
        {
            var dlg = new ContentDialog
            {
                Title = "解压目录已有内容",
                Content = $"{destination}\n\n同名文件将被覆盖，是否继续？",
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

        TgzCancelBtn.Visibility = Visibility.Visible;
        TgzOpenBtn.Visibility = Visibility.Collapsed;

        var sizeGb = new FileInfo(archive).Length / (1024.0 * 1024.0 * 1024.0);
        Logs.Log("info", $"[*] 解压线刷包：{Path.GetFileName(archive)}（{sizeGb:F2} GB，预计输出 {expandedText:F2} GiB）→ {destination}");
        try { EncryptedLogger.Log("INFO", "线刷包解压", $"archive={archive}, dest={destination}"); } catch { }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            string? password = archivePassword;
            while (true)
            {
                try
                {
                    await ArchiveExtractor.ExtractFlashPackageWithPasswordAsync(archive, destination, password,
                        p => _queue.TryEnqueue(() =>
                        {
                            TgzProgress.Value = p.Percent;
                            var eta = TimeSpan.FromSeconds(p.EtaSeconds).ToString("mm\\:ss");
                            TgzProgressText.Text =
                                $"{p.Percent,5:F1}% · 已出 {p.WrittenBytes / 1073741824.0:F2} GB · {p.SpeedMBps:F0} MB/s · 剩 {eta} · {p.CurrentFile}";
                        }),
                        msg => Logs.Log("warn", msg),
                        ct);
                    break;
                }
                catch (ArchivePasswordException)
                {
                    ct.ThrowIfCancellationRequested();
                    var enteredPassword = await RequestArchivePasswordAsync(archive, password is not null);
                    if (enteredPassword is null) throw new OperationCanceledException("已取消输入解压密码", ct);
                    password = enteredPassword;
                    TgzProgress.Value = 0;
                    TgzProgressText.Text = "正在使用密码重新解压…";
                }
            }
            password = null;

            sw.Stop();
            Logs.Log("ok", $"[+] 解压完成：{sw.Elapsed.TotalSeconds:F1} 秒 → {destination}");
            try { EncryptedLogger.Log("INFO", "线刷包解压", "result=done"); } catch { }

            // 自动寻找 flash_all*.bat，按内容检查结果排序后填入；执行前仍重新检查并确认。
            var bats = SafeFindBats(destination);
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
            TgzPickBtn.IsEnabled = true;
            TgzDestPickBtn.IsEnabled = true;
        }
    }

    /// <summary>按脚本内容排列解压结果，优先展示未检出清数据和回锁指令的脚本。</summary>
    private static List<string> SafeFindBats(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "flash_all*.bat", SearchOption.AllDirectories)
                .Select(path => new { Path = path, Analysis = FlashScriptAnalyzer.AnalyzeToolInvocation(path) })
                .OrderBy(item => item.Analysis.HasRelock ? 3 :
                    !item.Analysis.IsComplete ? 2 : item.Analysis.HasDataWipe ? 1 : 0)
                .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                .Select(item => item.Path)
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
    private async Task<bool> CheckScriptRisksAsync(string batPath, FlashScriptAnalysis? analysis = null)
    {
        try
        {
            analysis ??= FlashScriptAnalyzer.AnalyzeToolInvocation(batPath);
            var fileName = Path.GetFileName(batPath);
            var risks = new List<string>();
            if (analysis.HasRelock)
                risks.Add("包含 Bootloader 回锁指令：执行后会重新锁定设备，请确认全部分区均为本机适配的官方原版");
            if (analysis.HasDataWipe)
                risks.Add("包含可能清空或破坏用户数据的指令：涉及擦除、格式化、刷入数据分区或解锁等操作");
            if (!analysis.IsComplete)
                risks.Add("部分脚本内容无法确认，不能保证保留数据或不回锁");

            if (risks.Count == 0) return true;

            var evidence = analysis.Evidence.Count > 0
                ? "\n\n指令依据：\n" + string.Join("\n", analysis.Evidence.Take(8)) : "";
            var uncertain = analysis.Uncertainties.Count > 0
                ? "\n\n未确认内容：\n" + string.Join("\n", analysis.Uncertainties.Take(5)) : "";
            Logs.Log("warn", $"[!] {fileName}：{analysis.Description}；{string.Join("；", risks)}");
            foreach (var item in analysis.Evidence) Logs.Log("warn", $"[!] {item}");
            foreach (var item in analysis.Uncertainties) Logs.Log("warn", $"[?] {item}");
            var dlg = new ContentDialog
            {
                Title = "脚本风险提醒",
                Content = $"{fileName}\n{analysis.Description}\n\n• {string.Join("\n• ", risks)}{evidence}{uncertain}\n\n条件分支中的指令也会列入提醒，实际是否执行取决于脚本运行情况。是否继续使用该脚本？",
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
        {
            var src = SrcBox.Text.Trim();
            if (!src.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                SrcBox.Text = FastbootFlasher.ResolveScriptPath(src, variant);
                vi.Content = $"{variant}（{FastbootFlasher.DescribeVariant(SrcBox.Text)}）";
            }
            // 旧解析清单属于上一个脚本，切换后必须重新分析。
            _flashSel.Clear();
            FlashPartList.Children.Clear();
            FlashPartPanel.Visibility = Visibility.Collapsed;
            Logs.Log("info", $"[*] 刷入方式: {vi.Content}");
        }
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

    private void BeginProgress(bool indeterminate, bool showOverall = false)
    {
        _queue.TryEnqueue(() =>
        {
            OverallProgressBar.IsIndeterminate = indeterminate;
            OverallProgressBar.Value = 0;
            OverallProgressBar.Visibility = showOverall ? Visibility.Visible : Visibility.Collapsed;
            OverallProgressText.Text = "总刷写：准备中…";
            OverallProgressText.Visibility = showOverall ? Visibility.Visible : Visibility.Collapsed;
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
            ProgressBar.IsIndeterminate = true;
            // 分区/全局总量还没扫出来（或首段未标定）：维持不确定态，只换文字
            ProgressText.Text = s.Phase == "执行中" ? "刷机中…" : s.Phase;
            return;
        }
        if (ProgressBar.IsIndeterminate) ProgressBar.IsIndeterminate = false;
        ProgressBar.Value = s.Finished ? 100 : v;
        ProgressText.Text = FastbootProgress.FormatLine(s);
    }

    /// <summary>完整线刷的全局进度条；原进度条继续显示当前分区进度。</summary>
    private void ApplyOverallProgress(FastbootProgress.Snapshot s)
    {
        if (OverallProgressBar.Visibility != Visibility.Visible) return;
        if (s.Percent < 0)
        {
            OverallProgressBar.IsIndeterminate = true;
            OverallProgressText.Text = s.Phase == "执行中" ? "总刷写：正在计算进度…" : $"总刷写：{s.Phase}";
        }
        else
        {
            if (OverallProgressBar.IsIndeterminate) OverallProgressBar.IsIndeterminate = false;
            OverallProgressBar.Value = s.Finished ? 100 : s.Percent;
            OverallProgressText.Text = $"总刷写：{(s.Finished ? 100 : s.Percent):0}%";
        }
    }

    private void EndProgress()
    {
        _queue.TryEnqueue(() =>
        {
            OverallProgressBar.Visibility = Visibility.Collapsed;
            OverallProgressText.Visibility = Visibility.Collapsed;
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

        // 防重入，同时在读取风险提示前固定最终选中的脚本。
        FlashStartBtn.IsEnabled = false;
        FlashDetectBtn.IsEnabled = false;
        FlashScriptAnalysis scriptAnalysis;
        try
        {
            src = FastbootFlasher.ResolveScriptPath(src, variant);
            scriptAnalysis = FlashScriptAnalyzer.AnalyzeToolInvocation(src);
            vi.Content = $"{variant}（{scriptAnalysis.Description}）";
            if (!await CheckScriptRisksAsync(src, scriptAnalysis))
            {
                FlashStartBtn.IsEnabled = true;
                FlashDetectBtn.IsEnabled = true;
                return;
            }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 无法选择线刷脚本：{ex.Message}");
            FlashStartBtn.IsEnabled = true;
            FlashDetectBtn.IsEnabled = true;
            return;
        }

        // 先确认手机确实在 fastboot 模式
        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (fb is null)
        {
            Logs.Log("err", "[-] 未找到 fastboot");
            FlashStartBtn.IsEnabled = true;
            FlashDetectBtn.IsEnabled = true;
            return;
        }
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
            Content = $"将执行线刷：{Path.GetFileName(src)}\n脚本内容检查：{scriptAnalysis.Description}\n\n将按脚本顺序执行指令，条件分支及设备端行为以实际执行为准。\n刷机途中切勿断开 USB！",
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
        BeginProgress(true, showOverall: true);

        // 实时进度：FlashAsync 预扫刷写总量，逐行喂 fastboot 输出（Sending/Writing/OKAY）
        var progress = new FastbootProgress();
        progress.Updated += s => _queue.TryEnqueue(() =>
        {
            ApplyProgress(s);
            ApplyOverallProgress(s);
        });

        var flashLines = new List<string>();
        var resultTitle = "线刷未成功";
        var resultMessage = "脚本未能成功执行完毕，请查看下方日志确认失败原因。";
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
            resultTitle = ok ? "线刷完成" : "线刷未成功";
            resultMessage = ok
                ? $"线刷脚本 {Path.GetFileName(src)} 已执行完成。\n\n如设备正在启动，请耐心等待首次开机。"
                : $"线刷脚本 {Path.GetFileName(src)} 未能成功执行完毕。\n\n请查看下方日志确认失败原因。";
        }
        catch (OperationCanceledException)
        {
            Logs.Log("warn", "[!] 已取消");
            try { EncryptedLogger.Log("WARN", "线刷结果", "用户取消"); } catch { }
            resultTitle = "线刷已取消";
            resultMessage = "线刷已取消，部分分区可能已写入。\n\n请查看下方日志确认执行到哪一步。";
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "线刷", ex.ToString()); } catch { }
            resultMessage = $"线刷过程中发生异常：{ErrorText.Describe(ex)}\n\n请查看下方日志确认执行结果。";
        }
        finally
        {
            FlashStartBtn.IsEnabled = VariantBox.Items.Count > 0;
            FlashDetectBtn.IsEnabled = true;
            EndProgress();
        }
        await ShowFlashResultAsync(resultTitle, resultMessage);
    }

    private async Task ShowFlashResultAsync(string title, string message)
    {
        try
        {
            var root = XamlRoot ?? App.MainWindowInstance?.Content?.XamlRoot;
            if (root is null) return;
            var resultDialog = new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = "知道了",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = root
            };
            await resultDialog.ShowAsync();
        }
        catch (Exception ex)
        {
            Logs.Log("warn", $"[!] 无法显示线刷结果提示：{ex.Message}");
            try { EncryptedLogger.Log("WARN", "线刷结果弹窗", ex.ToString()); } catch { }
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
                                "explorer.exe", $"/select,\"{en.ImagePath}\"")
                            { UseShellExecute = true });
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
        string? resultTitle = null;
        string? resultMessage = null;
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
                            p.Updated += s => _queue.TryEnqueue(() => ApplyProgress(s));
                            p.SetKnownTotal(en.Size);
                            p.BeginFile(en.Partition, en.Size);
                            var flags = en.Flags.Length > 0 ? en.Flags + " " : "";
                            var lines = new List<string>();
                            try
                            {
                                var exitCode = await AndroidTools.RunToolStreaming(fb,
                                    $"-s {serial} {flags}flash {en.Partition} \"{en.ImagePath}\"",
                                    l => { LogLine(l); lock (lines) lines.Add(l); p.OnLine(l); });
                                ok = exitCode == 0 && !p.Current.Failed
                                  && lines.Any(l => l.Contains("OKAY", StringComparison.OrdinalIgnoreCase));
                                p.End(ok);
                            }
                            catch { p.End(false); throw; }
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
                                    resultTitle = "执行已中止";
                                    resultMessage = $"已执行 {done}/{sel.Count} 项指令，后续指令未执行。\n\n请查看下方日志确认已完成的操作。";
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
                resultTitle = "刷入完成";
                resultMessage = $"所选的 {done} 项指令已全部执行完成。\n\n如设备正在启动，请耐心等待首次开机。";
            }
            else if (!aborted)
            {
                resultTitle = "执行结束";
                resultMessage = $"已完成 {done}/{sel.Count} 项指令，跳过 {sel.Count - done} 项。\n\n请查看下方日志确认跳过的操作。";
            }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "线刷-脚本指令", ex.ToString()); } catch { }
            resultTitle = "执行异常";
            resultMessage = $"已完成 {done}/{sel.Count} 项指令。\n\n{ErrorText.Describe(ex)}\n\n请查看下方日志确认执行结果。";
        }
        finally
        {
            _flashSelRunning = false;
            FlashSelGoBtn.IsEnabled = true;
            EndProgress();
        }
        if (resultTitle is not null && resultMessage is not null)
            await ShowFlashResultAsync(resultTitle, resultMessage);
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
            var updateExitCode = await AndroidTools.RunToolStreaming(fb, $"update \"{zip}\"", line =>
            {
                Logs.Log("info", line);
                lock (fbLines) fbLines.Add(line);
                lock (lines) lines.Add(line);
                progress.OnLine(line);
            }, ct: ct, timeout: TimeSpan.FromMinutes(10));
            List<string> upLines;
            lock (lines) upLines = lines.ToList();
            var updateOk = updateExitCode == 0 && upLines.Count > 0 && !progress.Current.Failed
                && !upLines.Any(FastbootProgress.IsFailureLine);
            progress.End(updateOk);
            Logs.Log(updateOk ? "ok" : "err", updateOk ? "[+] fastboot update 完成！" : "[-] fastboot update 未成功（见日志）");
            try { EncryptedLogger.Log(updateOk ? "INFO" : "ERROR", "fastboot update结果", $"ok={updateOk}, wipe={wipe}"); } catch { }
        }
        catch (OperationCanceledException)
        {
            progress.End(false);
            Logs.Log("warn", "[!] 已取消");
            try { EncryptedLogger.Log("WARN", "fastboot update结果", "用户取消"); } catch { }
        }
        catch (Exception ex)
        {
            progress.End(false);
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
