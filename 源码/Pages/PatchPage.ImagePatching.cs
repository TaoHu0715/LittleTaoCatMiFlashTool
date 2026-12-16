using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using RomExtractor.Models;
using RomExtractor.Services;

namespace RomExtractor.Pages;

public sealed partial class PatchPage
{

    private async void OnDetectKmi(object sender, RoutedEventArgs e)
    {
        var path = ImageBox.Text.Trim();
        if (path.Length == 0 || !File.Exists(path))
        {
            Logs.Log("warn", "[!] 请先输入或选择一个有效的镜像文件路径");
            return;
        }
        Logs.Log("info", $"[*] 正在检测 KMI: {path}");
        await DetectKmiFromFile(path);
    }

    private async Task DetectKmiFromFile(string path)
    {
        try
        {
            if (await TryDetectKmiFromDeviceAsync()) return;

            var info = BootImageProbe.Probe(path);
            if (info is null)
            {
                Logs.Log("warn", "[!] 无法识别镜像格式（不是 boot/init_boot/vendor_boot）");
                return;
            }

            if (info.Kind is "init_boot" or "boot")
            {
                if (info.Kind == "boot")
                {
                    await AutoDetectKmiFromBootAsync(path);
                    return;
                }
                await DetectKmiFromInitBootHeader(path);
                return;
            }

            Logs.Log("warn", $"[!] 镜像类型 {info.Kind} 不含内核，无法提取 KMI，请手动选择");
        }
        catch (Exception ex) { Logs.Log("err", $"[-] KMI 检测异常: {ex.Message}"); }
    }

    /// <summary>从 boot 镜像内核提取 KMI（magiskboot 解包内核 → linux_banner）。</summary>
    private async Task AutoDetectKmiFromBootAsync(string path)
    {
        Logs.Log("info", "[*] 从内核提取 KMI…");
        var kmi = await BootImageProbe.DetectKmiFromBootAsync(path, m => Logs.Log("info", m));
        if (string.IsNullOrEmpty(kmi))
        {
            Logs.Log("warn", "[!] 未能从内核提取 KMI，请手动选择");
            return;
        }
        Logs.Log("info", $"[*] 从内核提取到 KMI: {kmi}");
        AutoSelectKmi(kmi);
    }

    private async Task<bool> TryDetectKmiFromDeviceAsync()
    {
        try
        {
            var serial = MainWindow.SelectedSerial;
            if (string.IsNullOrEmpty(serial)) return false;
            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is null) return false;
            var lines = await AndroidTools.RunToolLines(adb, $"-s {serial} shell uname -r", timeout: TimeSpan.FromSeconds(8));
            var uname = lines.FirstOrDefault()?.Trim() ?? "";
            var kmi = AndroidTools.KmiFromUname(uname, out var exact);
            if (kmi is null) return false;
            if (exact)
                Logs.Log("info", $"[*] 从设备内核直读 (uname -r = {uname}) → KMI {kmi}");
            else
                Logs.Log("warn", $"[!] 自定义内核（uname -r = {uname}）无 -androidNN- 标识，按内核版本推断 KMI {kmi}；若不符请手动改选");
            AutoSelectKmi(kmi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task DetectKmiFromInitBootHeader(string path)
    {
        try
        {
            // init_boot 只有 ramdisk、没有内核；优先从同目录的 boot 镜像读取真实内核版本
            // （自定义 ROM 的 OS 版本常被抬高，而内核代际不变，按 OS 推断会出错）
            if (await TryDetectKmiFromSiblingBootAsync(path)) return;

            var info = BootImageProbe.Probe(path);
            if (info?.Kind != "init_boot")
            {
                Logs.Log("warn", "[!] 不是有效的 init_boot 镜像，请重新选择文件");
                return;
            }
            var bytes = File.ReadAllBytes(path);
            var headerVersion = info.HeaderVersion;
            var osVersion = info.OsVersion;
            Logs.Log("info", $"[*] init_boot header v{headerVersion}, os_version=0x{osVersion:X8}");
            var text = System.Text.Encoding.ASCII.GetString(bytes);

            var sysMajor = (int)((osVersion >> 25) & 0x7F);
            if (sysMajor > 0)
                Logs.Log("info", $"[*] 系统构建: header os_version → Android {sysMajor}");
            var sysFp = System.Text.RegularExpressions.Regex.Match(text,
                @"com\.android\.build\.init_boot\.fingerprint[\x00-\x20]{0,16}[\x20-\x7E]{10,200}");
            if (sysFp.Success)
            {
                var verM = System.Text.RegularExpressions.Regex.Match(sysFp.Value, @":(\d+)/");
                if (verM.Success && int.TryParse(verM.Groups[1].Value, out var ver))
                {
                    sysMajor = ver;
                    Logs.Log("info", $"[*] 系统构建: init_boot.fingerprint → Android {ver}");
                }
            }
            if (sysMajor == 0)
            {
                var m = System.Text.RegularExpressions.Regex.Match(text,
                    @"com\.android\.build\.init_boot\.os_version[\x00-\x20]{0,8}(\d+)");
                if (m.Success && int.TryParse(m.Groups[1].Value, out var ver))
                {
                    sysMajor = ver;
                    Logs.Log("info", $"[*] 系统构建: os_version 属性 → Android {ver}");
                }
            }

            var facMajor = 0;
            var facFp = System.Text.RegularExpressions.Regex.Match(text,
                @"ro\.bootimage\.build\.fingerprint[\x00-\x20]{0,16}[\x20-\x7E]{10,200}");
            if (facFp.Success)
            {
                var verM = System.Text.RegularExpressions.Regex.Match(facFp.Value, @":(\d+)/");
                if (verM.Success && int.TryParse(verM.Groups[1].Value, out var ver))
                {
                    facMajor = ver;
                    Logs.Log("info", $"[*] 出厂 fingerprint → Android {ver}");
                }
            }
            if (facMajor == 0)
            {
                var buildProp = await Task.Run(() => TryExtractRamdiskBuildProp(path));
                if (!string.IsNullOrEmpty(buildProp))
                {
                    var bm = System.Text.RegularExpressions.Regex.Match(buildProp,
                        @"ro\.bootimage\.build\.fingerprint[=\s]+([\x20-\x7E]{10,200})");
                    if (bm.Success)
                    {
                        var verM = System.Text.RegularExpressions.Regex.Match(bm.Groups[1].Value, @":(\d+)/");
                        if (verM.Success && int.TryParse(verM.Groups[1].Value, out var ver))
                        {
                            facMajor = ver;
                            Logs.Log("info", $"[*] 出厂 fingerprint（解包 build.prop）→ Android {ver}");
                        }
                    }
                }
            }

            var androidMajor = 0;
            if (facMajor > 0 && sysMajor > 0 && facMajor != sysMajor)
            {
                Logs.Log("warn", $"[!] 系统构建 Android {sysMajor} ≠ 出厂 Android {facMajor}：");
                Logs.Log("warn", "[!] 内核代际通常跟随出厂版本（GKI 内核一般不随系统升级替换）");
                Logs.Log("warn", $"[!] 按出厂 Android {facMajor} 选择 KMI；若刷过自定义内核请手动改选，或连接设备后再检测（直读内核最准）");
                androidMajor = facMajor;
            }
            else
            {
                androidMajor = facMajor > 0 ? facMajor : sysMajor;
            }

            if (androidMajor == 0)
            {
                Logs.Log("warn", "[!] 无法从 init_boot 推断内核代际，请手动选择 KMI");
                return;
            }

            var candidates = androidMajor switch
            {
                12 => new[] { "android12-5.10" },
                13 => new[] { "android13-5.15", "android13-5.10" },
                14 => new[] { "android14-6.1", "android14-5.15" },
                15 => new[] { "android15-6.6" },
                16 => new[] { "android16-6.12" },
                17 => new[] { "android17-6.18" },
                _ => Array.Empty<string>()
            };

            if (candidates.Length == 0)
            {
                Logs.Log("warn", $"[!] 无法从 Android {androidMajor} 推断 KMI");
                return;
            }

            var available = candidates
                .Where(c => KmiBox.Items.Cast<ComboBoxItem>().Any(i => i.Tag?.ToString() == c))
                .ToList();
            if (available.Count == 0)
            {
                Logs.Log("warn", $"[!] Android {androidMajor} 对应 KMI（{string.Join(" / ", candidates)}）均不在下拉框中，请手动选择");
                return;
            }

            if (candidates.Length > 1)
            {
                Logs.Log("warn", $"[!] Android {androidMajor} 一代存在多个内核版本: {string.Join(" / ", candidates)}，init_boot 里无法区分");
                var chosen = await AskKmiChoiceAsync(androidMajor, available);
                if (chosen is not null)
                {
                    AutoSelectKmi(chosen);
                    return;
                }
                Logs.Log("warn", "[!] 未选择，请手动在下拉框选择 KMI");
                return;
            }

            AutoSelectKmi(available[0]);
        }
        catch (Exception ex) { Logs.Log("err", $"[-] header 解析异常: {ex.Message}"); }
    }

    /// <summary>
    /// init_boot 无内核。在镜像同目录找对应的 boot 镜像（init_boot_a.img → boot_a.img，
    /// 或目录中唯一的 boot*.img），用 BootImageProbe 读出真实 KMI。避免按 OS 版本误判。
    /// </summary>
    private async Task<bool> TryDetectKmiFromSiblingBootAsync(string initBootPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(initBootPath);
            if (string.IsNullOrEmpty(dir)) return false;
            var name = Path.GetFileName(initBootPath);
            var candidates = new List<string>();

            // 1) 精确同源：把文件名里的 init_boot 换成 boot（保留 _a/_b 后缀）
            var bootName = Regex.Replace(name, "init_boot", "boot", RegexOptions.IgnoreCase);
            if (!string.Equals(bootName, name, StringComparison.OrdinalIgnoreCase))
            {
                var p = Path.Combine(dir, bootName);
                if (File.Exists(p)) candidates.Add(p);
            }

            // 2) 目录里唯一的 boot*.img（排除 init_boot / vendor_boot）
            if (candidates.Count == 0)
            {
                var boots = Directory.GetFiles(dir, "boot*.img")
                    .Where(f =>
                    {
                        var fn = Path.GetFileName(f);
                        return !fn.Contains("init_boot", StringComparison.OrdinalIgnoreCase)
                            && !fn.Contains("vendor_boot", StringComparison.OrdinalIgnoreCase);
                    })
                    .ToList();
                if (boots.Count == 1) candidates.Add(boots[0]);
            }

            foreach (var boot in candidates)
            {
                var info = BootImageProbe.Probe(boot);
                if (info?.Kind != "boot") continue;
                var kmi = await BootImageProbe.DetectKmiFromBootAsync(boot, m => Logs.Log("info", m));
                if (!string.IsNullOrEmpty(kmi))
                {
                    Logs.Log("info", $"[*] init_boot 不含内核，改从同目录 boot 镜像（{Path.GetFileName(boot)}）读取 KMI: {kmi}");
                    AutoSelectKmi(kmi);
                    return true;
                }
            }
        }
        catch (Exception ex) { Logs.Log("warn", $"[!] 同目录 boot 镜像检测失败: {ex.Message}"); }
        return false;
    }

    private async Task<string?> AskKmiChoiceAsync(int androidMajor, List<string> options)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = $"检测到内核代际 Android {androidMajor}，这一代存在多个内核版本，init_boot 里无法区分。请按设备实际内核版本选择：",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13
        });
        panel.Children.Add(new TextBlock
        {
            Text = "最可靠的方式：连接设备后重新检测（直读内核 100% 准确），或到手机 设置→我的设备→详细规格 查看「内核版本」。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        var group = $"kmi_{Guid.NewGuid():N}";
        var radios = new List<RadioButton>();
        foreach (var o in options)
        {
            var rb = new RadioButton { Content = o, Tag = o, GroupName = group };
            panel.Children.Add(rb);
            radios.Add(rb);
        }
        radios[0].IsChecked = true;
        var dlg = new ContentDialog
        {
            Title = "选择内核版本 (KMI)",
            Content = panel,
            PrimaryButtonText = "使用所选",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        var res = await dlg.ShowAsync();
        if (res != ContentDialogResult.Primary) return null;
        return radios.FirstOrDefault(r => r.IsChecked == true)?.Tag as string;
    }

    private static string? TryExtractRamdiskBuildProp(string imagePath)
    {
        var mb = ToolsUpdateService.ResolveFile("magiskboot\\magiskboot.exe");
        if (!File.Exists(mb)) return null;
        var tmp = Path.Combine(Path.GetTempPath(), "taocat_kmi_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            var img = Path.Combine(tmp, "boot.img");
            File.Copy(imagePath, img, true);
            var psi = new ProcessStartInfo
            {
                FileName = mb,
                Arguments = "unpack boot.img",
                WorkingDirectory = tmp,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var proc = Process.Start(psi))
            {
                if (proc is null) return null;
                var drain = Task.Run(async () =>
                {
                    try { await proc.StandardOutput.ReadToEndAsync(); } catch { }
                    try { await proc.StandardError.ReadToEndAsync(); } catch { }
                });
                if (!proc.WaitForExit(15000)) { try { proc.Kill(true); } catch { } return null; }
                try { drain.Wait(2000); } catch { }
            }
            var cpio = Path.Combine(tmp, "ramdisk.cpio");
            if (!File.Exists(cpio)) return null;
            var root = Path.Combine(tmp, "root");
            Directory.CreateDirectory(root);
            var psi2 = new ProcessStartInfo
            {
                FileName = "tar.exe",
                Arguments = $"-xf \"{cpio}\" -C \"{root}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var proc = Process.Start(psi2))
            {
                if (proc is null) return null;
                var drain = Task.Run(async () =>
                {
                    try { await proc.StandardOutput.ReadToEndAsync(); } catch { }
                    try { await proc.StandardError.ReadToEndAsync(); } catch { }
                });
                if (!proc.WaitForExit(15000)) { try { proc.Kill(true); } catch { } return null; }
                try { drain.Wait(2000); } catch { }
            }
            var bp = Path.Combine(root, "system", "etc", "ramdisk", "build.prop");
            return File.Exists(bp) ? File.ReadAllText(bp) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    private void AutoSelectKmi(string kmi)
    {
        for (var i = 0; i < KmiBox.Items.Count; i++)
        {
            if (KmiBox.Items[i] is ComboBoxItem item && item.Tag?.ToString() == kmi)
            {
                KmiBox.SelectedIndex = i;
                Logs.Log("info", $"[*] 自动推断 KMI: {kmi}");
                return;
            }
        }
        Logs.Log("warn", $"[!] 推断 KMI={kmi}，但下拉框中无匹配项");
    }

    private static bool IsMagiskFamilyProvider(string? tag)
        => tag is "magisk" or "magisk-alpha" or "magisk-delta";

    private async void OnPickMagiskApk(object sender, RoutedEventArgs e) => await PickMagiskApkAsync(oneKey: false);

    private async void OnPickRootMagiskApk(object sender, RoutedEventArgs e) => await PickMagiskApkAsync(oneKey: true);

    private async Task PickMagiskApkAsync(bool oneKey)
    {
        var error = oneKey ? RootMagiskApkError : MagiskApkError;
        string? candidate = null;
        try
        {
            var window = App.MainWindowInstance ?? throw new InvalidOperationException("主窗口尚未就绪");
            var file = await PickerHelper.NewFilePicker(window, "选择 Magisk APK", ".apk").PickSingleFileAsync();
            if (file is null) return;
            candidate = file.Name;
            var path = file.Path;
            MagiskBootPatcher.ValidateApk(path);
            var label = $"{candidate}（{new FileInfo(path).Length / 1024.0 / 1024.0:F1} MB）";
            if (oneKey)
            {
                _rootCustomMagiskApk = path;
                RootMagiskApkText.Text = $"Magisk APK：{label}";
                RootMagiskApkClearBtn.Visibility = Visibility.Visible;
            }
            else
            {
                _customMagiskApk = path;
                MagiskApkText.Text = label;
                MagiskApkClearBtn.Visibility = Visibility.Visible;
            }
            error.Visibility = Visibility.Collapsed;
            Logs.Log("info", $"[*] 修补将使用本地 Magisk APK: {path}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            var message = candidate is null ? "无法打开 APK 选择器" : $"无法读取 {candidate}";
            error.Text = $"{message}：{ex.Message}";
            error.Visibility = Visibility.Visible;
            Logs.Log("err", $"[-] {error.Text}");
        }
    }

    private void OnClearMagiskApk(object sender, RoutedEventArgs e) => ClearMagiskApk();

    private void ClearMagiskApk()
    {
        _customMagiskApk = null;
        MagiskApkText.Text = "默认：内置清单版本";
        MagiskApkClearBtn.Visibility = Visibility.Collapsed;
        MagiskApkError.Visibility = Visibility.Collapsed;
    }

    private void OnClearRootMagiskApk(object sender, RoutedEventArgs e) => ClearRootMagiskApk();

    private void ClearRootMagiskApk()
    {
        _rootCustomMagiskApk = null;
        RootMagiskApkText.Text = "Magisk APK：默认内置清单版本";
        RootMagiskApkClearBtn.Visibility = Visibility.Collapsed;
        RootMagiskApkError.Visibility = Visibility.Collapsed;
    }

    private async void OnPickAk3(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择 AnyKernel3 zip 包", ".zip").PickSingleFileAsync();
        if (file is not null) Ak3Box.Text = file.Path;
    }

    private async void OnPickImage(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择 boot/init_boot 镜像", ".img").PickSingleFileAsync();
        if (file is null) return;
        ImageBox.Text = file.Path;
        ImageLabel.Text = "boot/init_boot 镜像";
        var info = BootImageProbe.Probe(file.Path);
        try
        {
            var kind = info?.Kind ?? "unknown";
            var label = kind switch
            {
                "boot" => "✓ 已识别：boot 镜像（含内核）",
                "init_boot" => "✓ 已识别：init_boot 镜像（无内核，仅 ramdisk）",
                "vendor_boot" => "✓ 已识别：vendor_boot 镜像（含 vendor ramdisk，不含内核）",
                "sparse" => "✓ 已识别：sparse 稀疏镜像",
                "elf-kernel" => "✗ 这是 ELF 内核（zImage），不是 boot 镜像",
                _ => "✗ 无法识别该镜像格式",
            };
            var ver = info is not null && info.HeaderVersion > 0 ? $" · header v{info.HeaderVersion}" : "";
            ImageLabel.Text = label + ver;

            var isAk3Now = (ModeBox.SelectedItem as ComboBoxItem)?.Tag as string == "ak3";
            var providerNow = (ProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "kernelsu";
            if (!isAk3Now && _providers[providerNow].NeedsKmi)
            {
                if (kind == "boot") await AutoDetectKmiFromBootAsync(file.Path);
                else if (kind == "init_boot") await DetectKmiFromInitBootHeader(file.Path);
            }
            else
            {
                Logs.Log("info", "[*] 当前方案不需要 KMI，跳过内核版本检测");
            }
        }
        catch (Exception ex) { Logs.Log("err", $"[-] 镜像识别失败: {ex.Message}"); }
    }

    private async void OnPickOut(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var folder = await PickerHelper.NewFolderPicker(window, "选择输出目录").PickSingleFolderAsync();
        if (folder is not null) OutBox.Text = folder.Path;
    }

    private async Task PromptFlashAsync(string image, string originalImage, string provider)
    {
        if (string.IsNullOrWhiteSpace(image) || !image.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
            return;
        var expectedPartition = RootImageSelection.ResolveTarget(originalImage, provider).Partition;
        var detect = RootImageSelection.ValidatePatchedImage(image, provider, expectedPartition);
        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (fb is null)
        {
            Logs.Log("warn", "[!] 未找到 fastboot.exe，无法刷入（产物已保存在: " + image + "）");
            return;
        }
        var part = detect.Partition;
        var dlg = new ContentDialog
        {
            Title = "修补完成，是否刷入？",
            Content = $"产物: {image}\n\n已确认与输入镜像分区一致: {part}（{detect.Reason}）\n\n刷入前请确保设备处于 fastboot 模式！",
            PrimaryButtonText = $"刷入 {part}",
            CloseButtonText = "稍后再说",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        await FlashPatchedAsync(fb, part, image);
    }

    /// <summary>把已验证与输入类型一致的修补产物刷入对应分区。</summary>
    private async Task FlashPatchedAsync(string fb, string partition, string image)
    {
        StatusText.Text = $"正在刷入 {partition}…";
        Logs.Log("warn", $"[!] 执行: fastboot flash {partition} \"{image}\"");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct2 = cts.Token;
            var lines = await AndroidTools.RunToolLines(fb, $"flash {partition} \"{image}\"", ct2, TimeSpan.FromSeconds(30));
            foreach (var l in lines) Logs.Log("info", l);
            var hasError = lines.Any(l => l.Contains("FAILED", StringComparison.OrdinalIgnoreCase)
                || l.Contains("error", StringComparison.OrdinalIgnoreCase));
            if (hasError)
            {
                StatusText.Text = $"{partition} 刷入可能失败（见日志）";
                Logs.Log("err", $"[-] fastboot flash {partition} 输出包含错误");
            }
            else
            {
                StatusText.Text = $"{partition} 刷入完成";
                Logs.Log("ok", $"[+] fastboot flash {partition} 执行完成");
            }
        }
        catch (TimeoutException)
        {
            StatusText.Text = $"刷入超时（30 秒），请检查设备连接";
            Logs.Log("err", $"[-] fastboot flash {partition} 超时 30 秒，已终止");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "刷入已取消";
            Logs.Log("warn", "[!] 刷入已取消");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"刷入失败: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] fastboot flash {partition} 失败: {ex.Message}");
        }
    }

    private void OnOpenPatchOut(object sender, RoutedEventArgs e)
    {
        var p = ResultBox.Text.Trim();
        if (p.Length == 0) return;
        p = p.Split('\n')[0].Trim();
        if (p.Length == 0) return;
        Shell.OpenDirectory(Path.GetDirectoryName(p), p);
    }

    private async void OnGo(object sender, RoutedEventArgs e)
    {
        var isAk3 = (ModeBox.SelectedItem as ComboBoxItem)?.Tag as string == "ak3";
        var image = ImageBox.Text.Trim();
        if (image.Length == 0) return;
        var outDir = OutBox.Text.Trim();

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        GoButton.IsEnabled = false;
        CancelBtn.Visibility = Visibility.Visible;
        ResultBox.Text = "";
        ResultBorder.Visibility = Visibility.Collapsed;
        StatusText.Text = isAk3 ? "AK3 内核替换中…" : "修补中…";
        Logs.Clear();

        try
        {
            if (isAk3)
            {
                var ak3 = Ak3Box.Text.Trim();
                if (ak3.Length == 0) return;
                Logs.Log("info", $"[*] AK3 内核替换: {ak3} → {image}");
                try { EncryptedLogger.Log("INFO", "AK3内核替换", $"ak3={ak3}, boot={image}"); } catch { }
                var result = await Ak3Patcher.ApplyAsync(ak3, image, outDir,
                    msg => Logs.Log("info", msg), ct);
                try { EncryptedLogger.Log("INFO", "AK3内核替换结果", $"ok={result.Ok}, out={result.OutputPath}"); } catch { }
                if (!result.Ok || result.OutputPath is null)
                {
                    StatusText.Text = "AK3 替换失败（见日志）";
                    Logs.Log("err", $"[-] {result.Message}");
                }
                else
                {
                    StatusText.Text = "AK3 内核替换完成（可用 fastboot 刷入）";
                    ResultBorder.Visibility = Visibility.Visible;
                    ResultBox.Text = result.OutputPath;
                    Logs.Log("ok", "[+] AK3 内核替换完成");
                    await PromptFlashAsync(result.OutputPath, image, "ak3");
                }
                return;
            }

            var provider = (ProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "kernelsu";
            var imageTarget = RootImageSelection.ResolveTarget(image, provider);
            Logs.Log("info", $"[*] 修补输入分区: {imageTarget.Partition}（{imageTarget.Reason}）");
            var meta = _providers[provider];
            var kmi = (KmiBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            var skey = SkeyBox.Password;

            if (meta.NeedsKmi && string.IsNullOrEmpty(kmi))
            {
                StatusText.Text = "正在自动检测 KMI…";
                Logs.Log("info", "[*] KMI 未指定，正在自动检测…");
                await DetectKmiFromFile(image);
                kmi = (KmiBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
                if (string.IsNullOrEmpty(kmi))
                {
                    StatusText.Text = "无法自动检测 KMI，请手动选择";
                    Logs.Log("err", "[-] 无法自动检测 KMI，请在下拉框中手动选择");
                    return;
                }
                Logs.Log("info", $"[*] 自动检测到 KMI: {kmi}");
                try { EncryptedLogger.Log("INFO", "KMI自动检测", $"result={kmi}"); } catch { }
            }

            // KernelSU / SukiSU Nova / BakaSU 均为 ramdisk 注入 LKM
            // （内嵌 magiskboot，显式指定各分支的 LKM 与 ksuinit）
            if (provider is "kernelsu" or "sukisu" or "resukisu")
            {
                await RunKsudBootPatchAsync(provider, image, kmi, outDir, ct);
                return;
            }

            // Magisk 官方用 magiskboot + APK 二进制，按 boot_patch.sh 流程修补
            if (provider == "magisk")
            {
                await RunMagiskBootPatchAsync(image, outDir, ct);
                return;
            }

            // APatch：官方 kptools 直接修补内核（内置 kpimg + superkey）
            if (provider == "apatch")
            {
                await RunApatchPatchAsync(image, skey, outDir, ct);
                return;
            }

            // magisk-alpha / magisk-delta：各自 APK 二进制，走官方 boot_patch 流程
            if (provider is "magisk-alpha" or "magisk-delta")
            {
                await RunMagiskBootPatchAsync(image, outDir, ct, provider);
                return;
            }

            StatusText.Text = $"方案 {_providers[provider].Name} 暂不可用";
            Logs.Log("err", $"[-] 未适配的 root 方案: {provider}");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消";
            Logs.Log("warn", "[!] 已取消");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"错误: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] {ex.Message}");
        }
        finally
        {
            GoButton.IsEnabled = true;
            CancelBtn.Visibility = Visibility.Collapsed;
            OnFieldChanged(sender, e);
        }
    }

    private void OnCancelPatch(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
        StatusText.Text = "正在取消…";
        Logs.Log("warn", "[!] 已请求取消，等待当前步骤结束…");
    }

    /// <summary>
    /// 用官方 ksud（tools\ksu\ksud.exe）修补 boot/init_boot：内嵌 magiskboot，
    /// 并显式指定对应分支的 LKM 与 ksuinit：
    ///   kernelsu → tools\ksu\、sukisu → tools\sukisu\、BakaSU → tools\resukisu\
    /// </summary>
    /// <summary>官方 ksud 修补核心。成功返回产物路径；失败返回 null（详情在日志）。供手动修补与一键 Root 共用。
    /// adbRoot/adbDebug 由调用方显式传入（各页面自己的开关），核心不读全局字段——否则一键 Root 会
    /// 静默继承手动修补页的开关状态。</summary>
    private async Task<string?> RunKsudBootPatchCoreAsync(string provider, string image, string kmi, string outDir,
        CancellationToken ct, bool adbRoot = false, bool adbDebug = false)
    {
        var ksud = ToolsUpdateService.ResolveFile("ksu\\ksud.exe");
        if (!File.Exists(ksud))
        {
            Logs.Log("err", "[-] 未找到 tools\\ksu\\ksud.exe（官方修补工具）");
            return null;
        }

        var subDir = provider switch
        {
            "sukisu" => "sukisu",
            "resukisu" => "resukisu",
            _ => "ksu"
        };

        // 输出目录：未指定则用镜像同目录的 patched\
        var imageDir = Path.GetDirectoryName(image);
        if (string.IsNullOrEmpty(imageDir)) imageDir = AppContext.BaseDirectory;
        var targetDir = string.IsNullOrWhiteSpace(outDir)
            ? Path.Combine(imageDir, "patched")
            : outDir;
        Directory.CreateDirectory(targetDir);

        var outputProvider = provider == "resukisu" ? "bakasu" : provider;
        var outName = $"{outputProvider}_patched_{DateTime.Now:yyyyMMdd_HHmmss}.img";
        var outPath = Path.Combine(targetDir, outName);

        var args = new List<string>
        {
            "boot-patch", "-b", image, "--kmi", kmi, "-o", targetDir, "--out-name", outName
        };

        // 显式使用对应分支的 LKM 与 ksuinit（保持与应用内文件一致）
        var koPath = ToolsUpdateService.ResolveFile($"{subDir}\\{kmi}_kernelsu.ko");
        var initPath = ToolsUpdateService.ResolveFile($"{subDir}\\ksuinit");

        // ---- vermagic 预检：GKI 内核加载 LKM 时按 vermagic 的 flags 段逐字比对，缺一项
        //（如 aarch64）即拒载；BakaSU 类自定义 ksuinit 加载失败会中止首启，刷入后无法
        // 开机。与其事后救砖，出图前直接拦下。
        if ((provider is "sukisu" or "resukisu")
            && (!File.Exists(koPath) || !File.Exists(initPath)))
        {
            // 分支方案没有专用 LKM 时不回退官方内置模块——产物挂着方案名但内核不是它
            var pname = _providers.TryGetValue(provider, out var pp) ? pp.Name : provider;
            Logs.Log("err", $"[-] {pname} 专用组件不完整，需要 tools\\{subDir}\\{kmi}_kernelsu.ko 和配套 ksuinit，已阻止修补；请补齐该版本的 ARM64 GKI 组件后重试");
            return null;
        }
        if (File.Exists(koPath))
        {
            var koVermagic = BootImageProbe.ReadKoVermagic(koPath);
            Logs.Log("info", $"[*] LKM vermagic: {koVermagic ?? "（未识别）"}");
            var koFlags = koVermagic is null ? null : BootImageProbe.VermagicFlags(koVermagic);

            // GKI KMI（androidXX-x.y）的 ko 必带 aarch64 架构标识，缺了内核必拒载
            if (kmi.StartsWith("android", StringComparison.OrdinalIgnoreCase)
                && koFlags is not null
                && !koFlags.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("aarch64"))
            {
                Logs.Log("err", $"[-] LKM 不是 GKI 构建：vermagic 缺 aarch64 架构标识（{koVermagic}），GKI 内核会直接拒绝加载（BakaSU 类自定义 ksuinit 加载失败会中止首启），已阻止出图");
                try { EncryptedLogger.Log("ERROR", "Root修补预检", $"ko vermagic 缺 aarch64, provider={provider}, kmi={kmi}, ko={koVermagic}"); } catch { }
                var dlg = new ContentDialog
                {
                    Title = "LKM 与内核不匹配，已阻止修补",
                    Content = $"该方案的 LKM 不是 GKI 构建（vermagic 缺少 aarch64 架构标识）：\n{koVermagic}\n\nGKI 内核会直接拒绝加载这种模块，刷入后很可能无法开机。请更换该方案的 LKM 文件（需要针对 GKI 内核构建的版本）后重试。",
                    CloseButtonText = "知道了",
                    XamlRoot = XamlRoot
                };
                await dlg.ShowAsync();
                return null;
            }

            // 镜像自带内核时（boot，而非 init_boot），顺带与内核 vermagic 逐项比对
            if (koFlags is not null && BootImageProbe.Probe(image)?.Kind is "boot")
            {
                var kv = await BootImageProbe.DetectKernelVermagicAsync(image, m => Logs.Log("info", m), ct);
                if (kv is not null)
                {
                    Logs.Log("info", $"[*] 镜像内核 vermagic: {kv}");
                    var kvFlags = BootImageProbe.VermagicFlags(kv);
                    if (!string.Equals(kvFlags, koFlags, StringComparison.Ordinal))
                    {
                        Logs.Log("err", $"[-] LKM 与镜像内核 vermagic 不一致，已阻止出图：内核[{kvFlags}] vs LKM[{koFlags}]");
                        try { EncryptedLogger.Log("ERROR", "Root修补预检", $"vermagic 不一致, provider={provider}, kmi={kmi}, kernel={kv}, ko={koVermagic}"); } catch { }
                        var dlg = new ContentDialog
                        {
                            Title = "LKM 与内核不匹配，已阻止修补",
                            Content = $"LKM 与镜像内核的 vermagic 不一致：\n内核: {kv}\nLKM: {koVermagic}\n\n刷入后模块无法加载，很可能无法开机。请更换匹配的 LKM 文件后重试。",
                            CloseButtonText = "知道了",
                            XamlRoot = XamlRoot
                        };
                        await dlg.ShowAsync();
                        return null;
                    }
                }
            }
        }

        if (File.Exists(koPath)) { args.Add("-m"); args.Add(koPath); }
        else Logs.Log("warn", $"[!] 未找到 {kmi}_kernelsu.ko，改用 ksud 内置模块");
        if (File.Exists(initPath)) { args.Add("-i"); args.Add(initPath); }

        if (adbRoot) args.Add("--allow-shell");
        if (adbDebug) args.Add("--enable-adbd");

        Logs.Log("info", $"[*] 使用官方 ksud 修补（{_providers[provider].Name}，KMI: {kmi}）…");
        Logs.Log("info", $"> ksud {string.Join(" ", args)}");
        try { EncryptedLogger.Log("INFO", "Root修补(ksud)", $"provider={provider}, kmi={kmi}, image={image}, ko={koPath}, init={initPath}"); } catch { }

        var psi = new ProcessStartInfo
        {
            FileName = ksud,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        proc.Start();

        var outTask = Task.Run(async () =>
        {
            string? l;
            while ((l = await proc.StandardOutput.ReadLineAsync()) is not null) Logs.Log("info", l);
        });
        var errTask = Task.Run(async () =>
        {
            string? l;
            while ((l = await proc.StandardError.ReadLineAsync()) is not null) Logs.Log("info", l);
        });

        try
        {
            await Task.WhenAll(outTask, errTask);
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        try { EncryptedLogger.Log("INFO", "Root修补(ksud)结果", $"exitCode={proc.ExitCode}"); } catch { }

        if (proc.ExitCode != 0 || !File.Exists(outPath))
        {
            Logs.Log("err", "[-] ksud 修补失败或产物不存在");
            return null;
        }

        Logs.Log("ok", $"[+] 修补完成: {outPath}");
        return outPath;
    }

    /// <summary>手动页 ksud 修补入口：核心 + 结果展示 + 询问刷入。</summary>
    private async Task RunKsudBootPatchAsync(string provider, string image, string kmi, string outDir, CancellationToken ct)
    {
        var outPath = await RunKsudBootPatchCoreAsync(provider, image, kmi, outDir, ct, _adbRoot, _adbDebug);
        if (outPath is null)
        {
            StatusText.Text = "修补失败（见日志）";
            return;
        }
        StatusText.Text = "修补完成";
        ResultBorder.Visibility = Visibility.Visible;
        ResultBox.Text = outPath;
        await PromptFlashAsync(outPath, image, provider);
    }

    /// <summary>用官方 magiskboot + Magisk APK 二进制修补 boot（移植 boot_patch.sh 流程）。
    /// 选了本地 APK（_customMagiskApk）时修补材料从该 APK 解出，否则用内置清单版本。</summary>
    private async Task RunMagiskBootPatchAsync(string image, string outDir, CancellationToken ct, string provider = "magisk")
    {
        var pname = _providers.TryGetValue(provider, out var m) ? m.Name : provider;
        StatusText.Text = $"{pname} 修补中…";
        Logs.Log("info", $"[*] 使用官方 magiskboot 修补（{pname} / boot_patch.sh 流程）…");
        try { EncryptedLogger.Log("INFO", "Root修补(magiskboot)", $"provider={provider}, image={image}, localApk={_customMagiskApk is not null}"); } catch { }

        string? customDir = null;
        try
        {
            if (_customMagiskApk is not null)
            {
                Logs.Log("info", $"[*] 使用本地 APK: {_customMagiskApk}");
                customDir = MagiskBootPatcher.ExtractApkAssets(_customMagiskApk, msg => Logs.Log("info", msg));
            }

            var result = await MagiskBootPatcher.PatchAsync(
                image,
                outDir,
                provider,
                keepVerity: false,
                keepForceEncrypt: false,
                forceAdbRoot: false,
                forceAdbDebug: false,
                log: msg => Logs.Log("info", msg),
                ct: ct,
                customSourceDir: customDir);

            try { EncryptedLogger.Log("INFO", "Root修补(magiskboot)结果", $"ok={result.Ok}, out={result.OutputPath}"); } catch { }

            if (!result.Ok || result.OutputPath is null)
            {
                StatusText.Text = "修补失败（见日志）";
                Logs.Log("err", $"[-] {result.Message}");
                return;
            }

            StatusText.Text = "修补完成";
            ResultBorder.Visibility = Visibility.Visible;
            ResultBox.Text = result.OutputPath;
            Logs.Log("ok", $"[+] 修补完成: {result.OutputPath}");
            await PromptFlashAsync(result.OutputPath, image, provider);
        }
        finally
        {
            // staging 是从 APK 临时解出的材料，修补结束（含失败/取消）即清
            if (customDir is not null) { try { Directory.Delete(customDir, true); } catch { } }
        }
    }

    /// <summary>APatch：官方 kptools + 内置 kpimg + superkey，直接修补内核并重打包 boot。</summary>
    /// <summary>官方 kptools 修补核心（APatch）。成功返回产物路径；失败返回 null（详情在日志）。供手动修补与一键 Root 共用。</summary>
    private async Task<string?> RunApatchPatchCoreAsync(string image, string skey, string outDir, CancellationToken ct)
    {
        var kptools = ToolsUpdateService.ResolveFile("apatch\\kptools.exe");
        var kpimg = ToolsUpdateService.ResolveFile("apatch\\kpimg");
        var dir = Path.GetDirectoryName(kptools);
        if (string.IsNullOrEmpty(dir)) dir = AppContext.BaseDirectory;
        if (!File.Exists(kptools)) { Logs.Log("err", "[-] 未找到 tools\\apatch\\kptools.exe"); return null; }
        if (!File.Exists(kpimg)) { Logs.Log("err", "[-] 未找到 tools\\apatch\\kpimg"); return null; }
        if (string.IsNullOrEmpty(skey)) { Logs.Log("err", "[-] 请填写 APatch superkey"); return null; }

        var imageDir = Path.GetDirectoryName(image);
        if (string.IsNullOrEmpty(imageDir)) imageDir = AppContext.BaseDirectory;
        var targetDir = string.IsNullOrWhiteSpace(outDir) ? Path.Combine(imageDir, "patched") : outDir;
        Directory.CreateDirectory(targetDir);
        var outPath = Path.Combine(targetDir, $"apatch_patched_{DateTime.Now:yyyyMMdd_HHmmss}.img");

        var args = new List<string> { "-p", "-i", image, "-k", kpimg, "-s", skey, "-o", outPath };

        Logs.Log("info", "[*] 使用官方 kptools 修补（APatch）…");
        Logs.Log("info", $"> kptools {string.Join(" ", args)}");
        try { EncryptedLogger.Log("INFO", "Root修补(apatch)", $"image={image}, skey={skey.Length > 0}"); } catch { }

        var psi = new ProcessStartInfo
        {
            FileName = kptools,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = dir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        var outTask = Task.Run(async () => { string? l; while ((l = await proc.StandardOutput.ReadLineAsync()) is not null) Logs.Log("info", l); });
        var errTask = Task.Run(async () => { string? l; while ((l = await proc.StandardError.ReadLineAsync()) is not null) Logs.Log("info", l); });
        try
        {
            await Task.WhenAll(outTask, errTask);
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        try { EncryptedLogger.Log("INFO", "Root修补(apatch)结果", $"exitCode={proc.ExitCode}"); } catch { }

        if (proc.ExitCode != 0 || !File.Exists(outPath))
        {
            Logs.Log("err", "[-] kptools 修补失败或产物不存在");
            return null;
        }

        Logs.Log("ok", $"[+] 修补完成: {outPath}");
        return outPath;
    }

    /// <summary>手动页 APatch 修补入口：核心 + 结果展示 + 询问刷入。</summary>
    private async Task RunApatchPatchAsync(string image, string skey, string outDir, CancellationToken ct)
    {
        var outPath = await RunApatchPatchCoreAsync(image, skey, outDir, ct);
        if (outPath is null)
        {
            StatusText.Text = "APatch 修补失败（见日志）";
            return;
        }
        StatusText.Text = "修补完成";
        ResultBorder.Visibility = Visibility.Visible;
        ResultBox.Text = outPath;
        await PromptFlashAsync(outPath, image, "apatch");
    }
}
