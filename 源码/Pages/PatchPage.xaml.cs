using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using RomExtractor.Services;

namespace RomExtractor.Pages;

public class ModuleInfo
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Version { get; set; } = "";
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
    public bool HasWebUi { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>模块是否带 action.sh（可执行动作）。</summary>
    public bool HasAction { get; set; }

    /// <summary>仅当模块带 WebUI 时才显示 WebUI 按钮。</summary>
    public Visibility WebUiVisibility => HasWebUi ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>仅当模块带 action.sh 时才显示「执行」按钮。</summary>
    public Visibility ActionVisibility => HasAction ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>解析 ksud/apd/magisk 模块 JSON 元素为 ModuleInfo（字段值可能是字符串 "true"/"false"）。</summary>
internal static class ModuleJsonParser
{
    public static ModuleInfo Parse(System.Text.Json.JsonElement el, string fallbackId = "")
    {
        string GetStr(string key)
        {
            if (el.TryGetProperty(key, out var v))
            {
                if (v.ValueKind == System.Text.Json.JsonValueKind.String) return v.GetString() ?? "";
                if (v.ValueKind == System.Text.Json.JsonValueKind.True) return "true";
                if (v.ValueKind == System.Text.Json.JsonValueKind.False) return "false";
            }
            return "";
        }
        bool GetBool(string key, bool def)
        {
            if (!el.TryGetProperty(key, out var v)) return def;
            if (v.ValueKind == System.Text.Json.JsonValueKind.True) return true;
            if (v.ValueKind == System.Text.Json.JsonValueKind.False) return false;
            if (v.ValueKind == System.Text.Json.JsonValueKind.String)
                return v.GetString()?.Trim().ToLowerInvariant() is "true" or "1" or "yes";
            return def;
        }

        var id = GetStr("id");
        if (string.IsNullOrEmpty(id)) id = fallbackId;
        if (string.IsNullOrEmpty(id)) id = "?";
        var name = GetStr("name");
        if (string.IsNullOrEmpty(name)) name = id;
        var version = GetStr("version");
        if (!string.IsNullOrEmpty(version) && !version.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            version = "v" + version;

        return new ModuleInfo
        {
            Id = id,
            DisplayName = name,
            Version = version,
            Author = GetStr("author"),
            Description = GetStr("description"),
            Enabled = GetBool("enabled", true),
            HasAction = GetBool("action", false),
            HasWebUi = GetBool("web", false)
        };
    }
}

public sealed partial class PatchPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private readonly Dictionary<string, (string Name, string Desc, bool NeedsKmi, bool NeedsSkey)>
        _providers = new()
    {
        ["kernelsu"] = ("KernelSU", "官方 ksud 修补，内置 magiskboot + 官方 LKM/ksuinit", true, false),
        ["sukisu"] = ("SukiSU", "官方 ksud 修补，SukiSU LKM（susfs 等扩展）+ 官方 ksuinit", true, false),
        ["resukisu"] = ("ReSukiSU", "官方 ksud 修补，ReSukiSU LKM + ksuinit，支持非 GKI/旧内核", true, false),
        ["magisk"] = ("Magisk", "官方 magiskboot + magiskinit（boot_patch.sh 流程）", false, false),
        ["magisk-alpha"] = ("Magisk Alpha", "官方 boot_patch 流程，Alpha 分支二进制", false, false),
        ["magisk-delta"] = ("Magisk Delta", "KitsuneMagisk 分支，官方 boot_patch 流程 + Delta 二进制", false, false),
        ["apatch"] = ("APatch", "官方 kptools 直接修补内核，需自定 superkey", false, true)
    };

    private CancellationTokenSource? _cts;
    private bool _adbRoot;
    private bool _adbDebug;
    private readonly List<string> _moduleIds = new();
    private readonly List<ModuleInfo> _moduleInfoList = new();

    // 缓存：避免每次刷新重复检测
    private string? _cachedSuPrefix;
    private string? _cachedProvider;
    private string? _cachedSerial;

    public PatchPage()
    {
        InitializeComponent();
        foreach (var p in _providers)
        {
            ProviderBox.Items.Add(new ComboBoxItem { Content = p.Value.Name, Tag = p.Key });
        }
        ProviderBox.SelectedIndex = 0;
        KmiBox.SelectedIndex = 0;
        ModeBox.SelectedIndex = 0;
        ModuleProviderBox.SelectedIndex = 0;
        OutBox.Text = TaoCatPaths.PatchDir();
        UpdatePanels();
        Loaded += OnLoaded;
        MainWindow.SelectedSerialChanged += OnDeviceChanged;
    }

    private async void OnDeviceChanged(string? serial)
    {
        await Task.Delay(300);
        // 停留在「模块管理」tab 时，设备连接/切换自动读取模块
        if (MainPivot.SelectedIndex == 1)
            OnRefreshModules(null!, null!);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        // 页面为缓存模式（Loaded 只触发一次）：每次导航回来时，若停在模块管理 tab 则刷新
        if (MainPivot.SelectedIndex == 1)
        {
            _lastPivotIndex = 1;
            _ = RefreshModulesDelayedAsync();
        }
    }

    private int _lastPivotIndex;

    private async void OnPivotChanged(object sender, SelectionChangedEventArgs e)
    {
        // 切到「模块管理」tab（index=1）时自动刷新
        if (MainPivot.SelectedIndex == 1 && _lastPivotIndex != 1)
        {
            _lastPivotIndex = 1;
            await RefreshModulesDelayedAsync();
            return;
        }
        _lastPivotIndex = MainPivot.SelectedIndex;
    }

    private async Task RefreshModulesDelayedAsync()
    {
        await Task.Delay(300);
        OnRefreshModules(null!, null!);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Logs.Log("info", "[*] PatchPage.OnLoaded 已触发");
        if (!string.IsNullOrEmpty(App.PendingPatchFile))
        {
            var file = App.PendingPatchFile;
            App.PendingPatchFile = null;
            if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                for (var i = 0; i < ModeBox.Items.Count; i++)
                {
                    if ((ModeBox.Items[i] as ComboBoxItem)?.Tag as string == "ak3")
                    {
                        ModeBox.SelectedIndex = i;
                        break;
                    }
                }
                Ak3Box.Text = file;
            }
            else
            {
                ImageBox.Text = file;
            }
            Logs.Log("info", $"[*] 已接收文件: {file}");
        }
    }

    private void OnFieldChanged(object sender, RoutedEventArgs? e)
    {
        var isAk3 = (ModeBox.SelectedItem as ComboBoxItem)?.Tag as string == "ak3";
        GoButton.IsEnabled = isAk3
            ? !string.IsNullOrWhiteSpace(ImageBox.Text) && !string.IsNullOrWhiteSpace(Ak3Box.Text)
            : !string.IsNullOrWhiteSpace(ImageBox.Text);
    }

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

            if (info.Kind is "init_boot" or "vendor_boot" or "boot")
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

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 48) { Logs.Log("warn", "[!] 文件太小"); return; }
            if (System.Text.Encoding.ASCII.GetString(bytes, 0, 8) != "ANDROID!")
            {
                Logs.Log("warn", "[!] 不是 Android boot 镜像");
                return;
            }

            var vAt40 = BitConverter.ToUInt32(bytes, 40);
            var vAt44 = BitConverter.ToUInt32(bytes, 44);
            uint headerVersion;
            uint osVersion;
            if (vAt44 == 2)
            {
                headerVersion = vAt44;
                osVersion = BitConverter.ToUInt32(bytes, 28);
            }
            else if (vAt40 >= 3)
            {
                headerVersion = vAt40;
                osVersion = BitConverter.ToUInt32(bytes, 16);
            }
            else if (vAt40 == 1)
            {
                headerVersion = vAt40;
                osVersion = vAt44;
            }
            else
            {
                headerVersion = 0;
                osVersion = vAt44;
            }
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
        var mb = Path.Combine(AppContext.BaseDirectory, "tools", "magiskboot", "magiskboot.exe");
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

    private void UpdatePanels()
    {
        var isAk3 = (ModeBox.SelectedItem as ComboBoxItem)?.Tag as string == "ak3";
        var key = (ProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "kernelsu";
        var meta = _providers[key];
        Ak3Panel.Visibility = isAk3 ? Visibility.Visible : Visibility.Collapsed;
        ProviderBox.Visibility = isAk3 ? Visibility.Collapsed : Visibility.Visible;
        ProviderLabel.Visibility = isAk3 ? Visibility.Collapsed : Visibility.Visible;
        ProviderDesc.Visibility = isAk3 ? Visibility.Collapsed : Visibility.Visible;
        KmiPanel.Visibility = isAk3 || !meta.NeedsKmi ? Visibility.Collapsed : Visibility.Visible;
        SkeyPanel.Visibility = isAk3 || !meta.NeedsSkey ? Visibility.Collapsed : Visibility.Visible;
        OutPanel.Visibility = isAk3 || meta.NeedsSkey ? Visibility.Collapsed : Visibility.Visible;
        // 强开 su/adbd 仅 KernelSU 家族原生支持，其它方案隐藏这两个开关
        var supportsAdb = key is "kernelsu" or "sukisu" or "resukisu";
        AdbPanel.Visibility = !isAk3 && supportsAdb ? Visibility.Visible : Visibility.Collapsed;
        ImageLabel.Text = isAk3 ? "目标 boot 镜像（AK3 内核将替换进其中）" : "boot/init_boot 镜像";
        GoButton.Content = isAk3 ? "开始替换" : "开始修补";
        OnFieldChanged(this, null);
    }

    private void OnModeChanged(object sender, SelectionChangedEventArgs e) => UpdatePanels();

    private void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        var key = (ProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "kernelsu";
        ProviderDesc.Text = _providers[key].Desc;
        UpdatePanels();
    }

    private void OnAdbRootToggled(object sender, RoutedEventArgs e) => _adbRoot = AdbRootToggle.IsOn;

    private void OnAdbDebugToggled(object sender, RoutedEventArgs e) => _adbDebug = AdbDebugToggle.IsOn;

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

    private async Task PromptFlashAsync(string image)
    {
        if (string.IsNullOrWhiteSpace(image) || !image.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
            return;
        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (fb is null)
        {
            Logs.Log("warn", "[!] 未找到 fastboot.exe，无法刷入（产物已保存在: " + image + "）");
            return;
        }
        var detect = AndroidTools.DetectPartition(image);
        var hint = detect is null
            ? "未能自动识别分区类型，请按设备情况选择"
            : $"自动识别: {detect.Value.Reason}";
        var dlg = new ContentDialog
        {
            Title = "修补完成，是否刷入？",
            Content = $"产物: {image}\n\n{hint}\n\n选择要刷入的分区：\n• boot —— Android 11 及以下 / 无 init_boot 分区的设备\n• init_boot —— Android 12+ GKI 设备推荐\n\n刷入前请确保设备处于 fastboot 模式！",
            PrimaryButtonText = "刷入 boot",
            SecondaryButtonText = "刷入 init_boot",
            CloseButtonText = "稍后再说",
            DefaultButton = detect switch
            {
                ("init_boot", _) => ContentDialogButton.Secondary,
                ("boot", _) => ContentDialogButton.Primary,
                _ => ContentDialogButton.Close
            },
            XamlRoot = XamlRoot
        };
        var result = await dlg.ShowAsync();
        var partition = result switch
        {
            ContentDialogResult.Primary => "boot",
            ContentDialogResult.Secondary => "init_boot",
            _ => null
        };
        if (partition is null) return;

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
            StatusText.Text = $"刷入失败: {ex.Message}";
            Logs.Log("err", $"[-] fastboot flash {partition} 失败: {ex.Message}");
        }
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
        ResultBox.Text = "";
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
                    await PromptFlashAsync(result.OutputPath);
                }
                return;
            }

            var provider = (ProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "kernelsu";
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

            // KernelSU / SukiSU / ReSukiSU 均为 ramdisk 注入 LKM，统一用官方 ksud 修补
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
            StatusText.Text = $"错误: {ex.Message}";
            Logs.Log("err", $"[-] {ex.Message}");
        }
        finally
        {
            GoButton.IsEnabled = true;
            OnFieldChanged(sender, e);
        }
    }

    /// <summary>
    /// 用官方 ksud（tools\ksu\ksud.exe）修补 boot/init_boot：内嵌 magiskboot，
    /// 并显式指定对应分支的 LKM 与 ksuinit：
    ///   kernelsu → tools\ksu\、sukisu → tools\sukisu\、resukisu → tools\resukisu\
    /// </summary>
    private async Task RunKsudBootPatchAsync(string provider, string image, string kmi, string outDir, CancellationToken ct)
    {
        var ksud = Path.Combine(AppContext.BaseDirectory, "tools", "ksu", "ksud.exe");
        if (!File.Exists(ksud))
        {
            StatusText.Text = "未找到官方 ksud.exe";
            Logs.Log("err", "[-] 未找到 tools\\ksu\\ksud.exe（官方修补工具）");
            return;
        }

        var subDir = provider switch
        {
            "sukisu" => "sukisu",
            "resukisu" => "resukisu",
            _ => "ksu"
        };
        var toolsDir = Path.Combine(AppContext.BaseDirectory, "tools", subDir);

        // 输出目录：未指定则用镜像同目录的 patched\
        var imageDir = Path.GetDirectoryName(image);
        if (string.IsNullOrEmpty(imageDir)) imageDir = AppContext.BaseDirectory;
        var targetDir = string.IsNullOrWhiteSpace(outDir)
            ? Path.Combine(imageDir, "patched")
            : outDir;
        Directory.CreateDirectory(targetDir);

        var outName = $"{provider}_patched_{DateTime.Now:yyyyMMdd_HHmmss}.img";
        var outPath = Path.Combine(targetDir, outName);

        var args = new List<string>
        {
            "boot-patch", "-b", image, "--kmi", kmi, "-o", targetDir, "--out-name", outName
        };

        // 显式使用对应分支的 LKM 与 ksuinit（保持与应用内文件一致）
        var koPath = Path.Combine(toolsDir, $"{kmi}_kernelsu.ko");
        if (File.Exists(koPath)) { args.Add("-m"); args.Add(koPath); }
        else Logs.Log("warn", $"[!] 未找到 {kmi}_kernelsu.ko，改用 ksud 内置模块");

        var initPath = Path.Combine(toolsDir, "ksuinit");
        if (File.Exists(initPath)) { args.Add("-i"); args.Add(initPath); }

        if (_adbRoot) args.Add("--allow-shell");
        if (_adbDebug) args.Add("--enable-adbd");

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
            StatusText.Text = "修补失败（见日志）";
            Logs.Log("err", "[-] ksud 修补失败或产物不存在");
            return;
        }

        StatusText.Text = "修补完成";
        ResultBorder.Visibility = Visibility.Visible;
        ResultBox.Text = outPath;
        Logs.Log("ok", $"[+] 修补完成: {outPath}");
        await PromptFlashAsync(outPath);
    }

    /// <summary>用官方 magiskboot + Magisk APK 二进制修补 boot（移植 boot_patch.sh 流程）。</summary>
    private async Task RunMagiskBootPatchAsync(string image, string outDir, CancellationToken ct, string provider = "magisk")
    {
        var pname = _providers.TryGetValue(provider, out var m) ? m.Name : provider;
        StatusText.Text = $"{pname} 修补中…";
        Logs.Log("info", $"[*] 使用官方 magiskboot 修补（{pname} / boot_patch.sh 流程）…");
        try { EncryptedLogger.Log("INFO", "Root修补(magiskboot)", $"provider={provider}, image={image}"); } catch { }

        var result = await MagiskBootPatcher.PatchAsync(
            image,
            outDir,
            provider,
            keepVerity: false,
            keepForceEncrypt: false,
            forceAdbRoot: false,
            forceAdbDebug: false,
            log: msg => Logs.Log("info", msg),
            ct: ct);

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
        await PromptFlashAsync(result.OutputPath);
    }

    /// <summary>APatch：官方 kptools + 内置 kpimg + superkey，直接修补内核并重打包 boot。</summary>
    private async Task RunApatchPatchAsync(string image, string skey, string outDir, CancellationToken ct)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "tools", "apatch");
        var kptools = Path.Combine(dir, "kptools.exe");
        var kpimg = Path.Combine(dir, "kpimg");
        if (!File.Exists(kptools)) { StatusText.Text = "未找到 kptools.exe"; Logs.Log("err", "[-] 未找到 tools\\apatch\\kptools.exe"); return; }
        if (!File.Exists(kpimg)) { StatusText.Text = "未找到 kpimg"; Logs.Log("err", "[-] 未找到 tools\\apatch\\kpimg"); return; }
        if (string.IsNullOrEmpty(skey)) { StatusText.Text = "APatch 需要 superkey"; Logs.Log("err", "[-] 请填写 APatch superkey"); return; }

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
            StatusText.Text = "APatch 修补失败（见日志）";
            Logs.Log("err", "[-] kptools 修补失败或产物不存在");
            return;
        }

        StatusText.Text = "修补完成";
        ResultBorder.Visibility = Visibility.Visible;
        ResultBox.Text = outPath;
        Logs.Log("ok", $"[+] 修补完成: {outPath}");
        await PromptFlashAsync(outPath);
    }

    // ==================== 杂项：模块安装 ====================

    private async void OnPickModule(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择模块 zip 文件", ".zip").PickSingleFileAsync();
        if (file is not null)
        {
            ModuleBox.Text = file.Path;
            ModuleInstallBtn.IsEnabled = true;
            Logs.Log("info", $"[*] 已选择模块: {file.Name}");
        }
    }

    private async void OnInstallModule(object sender, RoutedEventArgs e)
    {
        var zipPath = ModuleBox.Text.Trim();
        if (string.IsNullOrEmpty(zipPath) || !File.Exists(zipPath))
        {
            ModuleStatusText.Text = "请先选择模块 zip 文件";
            return;
        }

        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null)
        {
            ModuleStatusText.Text = "未找到 adb.exe";
            Logs.Log("err", "[-] 未找到 adb.exe");
            return;
        }

        ModuleInstallBtn.IsEnabled = false;
        ModuleStatusText.Text = "检测设备…";
        Logs.Clear();

        try
        {
            // 检测在线设备
            var serial = MainWindow.SelectedSerial;
            if (string.IsNullOrEmpty(serial))
            {
                ModuleStatusText.Text = "未检测到设备";
                Logs.Log("err", "[-] 未检测到在线 ADB 设备");
                return;
            }
            var spfx = $"-s {serial} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);
            Logs.Log("info", $"[*] 设备: {serial}");

            // 检测 root
            var suLines = await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}id", timeout: TimeSpan.FromSeconds(8));
            var hasRoot = suLines.Any(l =>
                l.Contains("uid=0", StringComparison.OrdinalIgnoreCase) ||
                (l.Contains("uid=", StringComparison.OrdinalIgnoreCase) && l.Contains("root", StringComparison.OrdinalIgnoreCase)));
            if (!hasRoot)
            {
                ModuleStatusText.Text = "设备未 root，无法安装模块";
                Logs.Log("err", "[-] 设备未检测到 root（su），模块安装需要 root 权限");
                return;
            }
            Logs.Log("info", "[+] 设备已 root");

            // 检测 root 方案
            var provider = (ModuleProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
            if (provider == "auto")
            {
                provider = await DetectRootMethodAsync(adb, spfx);
                Logs.Log("info", $"[*] 自动检测 root 方案: {provider}");
            }

            // push zip 到设备
            var fileName = Path.GetFileName(zipPath);
            var remotePath = $"/data/local/tmp/{fileName}";
            ModuleStatusText.Text = "推送模块到设备…";
            Logs.Log("info", $"> adb {spfx}push \"{zipPath}\" {remotePath}");
            var pushLines = await AndroidTools.RunToolLines(adb, $"{spfx}push \"{zipPath}\" {remotePath}", timeout: TimeSpan.FromMinutes(3));
            LogLines("push", pushLines);
            var pushOk = pushLines.Any(l => l.Contains("pushed", StringComparison.OrdinalIgnoreCase) || l.Contains("1 file", StringComparison.OrdinalIgnoreCase));
            if (!pushOk)
            {
                ModuleStatusText.Text = "推送模块失败";
                Logs.Log("err", "[-] push 模块到设备失败");
                return;
            }
            Logs.Log("info", "[+] 模块已推送");

            // 安装模块
            ModuleStatusText.Text = "安装模块中…";
            var installCmdInner = provider switch
            {
                "magisk" => $"magisk --install-module {remotePath}",
                "kernelsu" => $"ksud module install {remotePath}",
                "apatch" => $"apd module install {remotePath}",
                _ => $"magisk --install-module {remotePath}"
            };
            var installCmd = AndroidTools.SuCommand(spfx, installCmdInner);
            Logs.Log("info", $"> adb {installCmd}");
            var installLines = new List<string>();
            // 流式执行：每行输出实时回显到下方日志
            await AndroidTools.RunToolStreaming(adb, installCmd, line =>
            {
                installLines.Add(line);
                Logs.Log("info", $"[install] {line}");
            }, timeout: TimeSpan.FromMinutes(5));

            var installOk = installLines.Any(l =>
                l.Contains("done", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("success", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("installed", StringComparison.OrdinalIgnoreCase));
            if (installOk)
            {
                ModuleStatusText.Text = "模块安装成功，重启后生效";
                Logs.Log("ok", "[+] 模块安装成功，建议重启设备");
            }
            else
            {
                ModuleStatusText.Text = "安装结果不确定（见日志）";
                Logs.Log("warn", "[?] 安装命令已执行，请查看上方日志确认结果");
            }

            // 清理临时文件
            await AndroidTools.RunToolLines(adb, $"{spfx}shell rm -f {remotePath}", timeout: TimeSpan.FromSeconds(10));
        }
        catch (Exception ex)
        {
            ModuleStatusText.Text = $"安装失败: {ex.Message}";
            Logs.Log("err", $"[-] 模块安装异常: {ex.Message}");
        }
        finally
        {
            ModuleInstallBtn.IsEnabled = true;
        }
    }

    private async Task<string> DetectRootMethodAsync(string adb, string spfx)
    {
        try
        {
            // 先测试 su 0 是否可用
            var suTest = await AndroidTools.RunToolLines(adb, $"{spfx}shell su 0 id", timeout: TimeSpan.FromSeconds(5));
            var suWorks = suTest.Any(l => l.Contains("uid=0", StringComparison.OrdinalIgnoreCase));
            var suPrefix = suWorks ? "su 0 " : "";
            Logs.Log("info", $"[*] DetectRootMethod: su可用={suWorks}");

            // 检查 KernelSU
            var ksudOut = await AndroidTools.RunToolRaw(adb, $"{spfx}shell {suPrefix}ksud --version", timeout: TimeSpan.FromSeconds(5));
            Logs.Log("info", $"[*] ksud --version → {ksudOut?.Trim()}");
            if (ksudOut != null && (ksudOut.Contains("ksud", StringComparison.OrdinalIgnoreCase) || ksudOut.Contains("KernelSU", StringComparison.OrdinalIgnoreCase) || ksudOut.Contains("kernel", StringComparison.OrdinalIgnoreCase)))
                return "kernelsu";

            // 检查 APatch
            var apdOut = await AndroidTools.RunToolRaw(adb, $"{spfx}shell {suPrefix}apd --version", timeout: TimeSpan.FromSeconds(5));
            Logs.Log("info", $"[*] apd --version → {apdOut?.Trim()}");
            if (apdOut != null && (apdOut.Contains("apatch", StringComparison.OrdinalIgnoreCase) || apdOut.Contains("apd", StringComparison.OrdinalIgnoreCase)))
                return "apatch";

            // 检查 Magisk
            var magiskOut = await AndroidTools.RunToolRaw(adb, $"{spfx}shell {suPrefix}magisk --version", timeout: TimeSpan.FromSeconds(5));
            Logs.Log("info", $"[*] magisk --version → {magiskOut?.Trim()}");
            if (magiskOut != null && (magiskOut.Contains("magisk", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(magiskOut, @"^\d+")))
                return "magisk";
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] DetectRootMethod 异常: {ex.Message}");
        }
        return "magisk"; // 默认 Magisk（兼容性最好）
    }

    // ==================== 模块管理 ====================

    private async void OnRefreshModules(object sender, RoutedEventArgs e)
    {
        Logs.Log("info", "[*] OnRefreshModules 开始执行");
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null)
        {
            ModuleMgrStatusText.Text = "未找到 adb.exe";
            Logs.Log("err", "[-] 未找到 adb.exe");
            return;
        }

        ModuleMgrStatusText.Text = "检测设备…";
        RefreshModulesBtn.IsEnabled = false;
        ModulesList.ItemsSource = null;
        _moduleIds.Clear();
        _moduleHasWebUi.Clear();
        _moduleInfoList.Clear();

        try
        {
            var serial = MainWindow.SelectedSerial;
            Logs.Log("info", $"[*] MainWindow.SelectedSerial = {serial ?? "NULL"}");
            if (string.IsNullOrEmpty(serial))
            {
                ModuleMgrStatusText.Text = "未检测到设备";
                ManagerInfoText.Text = "未检测到设备";
                _cachedSuPrefix = null;
                _cachedProvider = null;
                _cachedSerial = null;
                return;
            }
            var spfx = $"-s {serial} ";

            // 设备切换时清缓存
            if (serial != _cachedSerial)
            {
                _cachedSuPrefix = null;
                _cachedProvider = null;
                _cachedSerial = serial;
            }

            // 缓存命中：跳过 DetectSuPrefix / DetectInstalledManager / DetectRootMethodAsync
            string su;
            string provider;
            if (_cachedSuPrefix != null && _cachedProvider != null)
            {
                su = _cachedSuPrefix;
                provider = _cachedProvider;
                Logs.Log("info", $"[*] 缓存命中: su={su}, provider={provider}");
            }
            else
            {
                su = await AndroidTools.DetectSuPrefix(adb, spfx);
                Logs.Log("info", $"[*] 设备: {serial}");

                await DetectInstalledManager(adb, spfx);

                provider = (MgrProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
                if (provider == "auto")
                    provider = await DetectRootMethodAsync(adb, spfx);

                _cachedSuPrefix = su;
                _cachedProvider = provider;
                Logs.Log("info", $"[*] 已缓存: su={su}, provider={provider}");
            }

            Logs.Log("info", $"[*] 正在获取已安装模块列表（方案: {provider}）…");
            ModuleMgrStatusText.Text = "读取模块列表…";

            // 快速验证 su 可用（只做一次，5s 超时）
            var suLines = await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}id", timeout: TimeSpan.FromSeconds(5));
            var hasRoot = suLines.Any(l => l.Contains("uid=0", StringComparison.OrdinalIgnoreCase));

            List<string> rawLines = new();
            string rawOutput = string.Empty;

            if (hasRoot)
            {
                rawOutput = provider switch
                {
                    "kernelsu" => await AndroidTools.RunToolRaw(adb, $"{spfx}shell {su}ksud module list", timeout: TimeSpan.FromSeconds(10)),
                    "apatch" => await AndroidTools.RunToolRaw(adb, $"{spfx}shell {su}apd module list", timeout: TimeSpan.FromSeconds(10)),
                    _ => await AndroidTools.RunToolRaw(adb, $"{spfx}shell {su}magisk --list-modules", timeout: TimeSpan.FromSeconds(10)),
                };
                rawLines = rawOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
            }
            else
            {
                // su 不可用时才重试检测
                Logs.Log("info", "[*] su 不可用，重新检测…");
                _cachedSuPrefix = null;
                _cachedProvider = null;
                su = await AndroidTools.DetectSuPrefix(adb, spfx);
                _cachedSuPrefix = su;
                Logs.Log("info", $"[*] 重试 su={su}");

                var tryProviders = new[] { "kernelsu", "apatch", "magisk" };
                foreach (var tp in tryProviders)
                {
                    var cmd = tp switch
                    {
                        "kernelsu" => $"{spfx}shell ksud module list",
                        "apatch" => $"{spfx}shell apd module list",
                        _ => $"{spfx}shell magisk --list-modules",
                    };
                    Logs.Log("info", $"[*] 尝试 {tp}: {cmd}");
                    rawOutput = await AndroidTools.RunToolRaw(adb, cmd, timeout: TimeSpan.FromSeconds(8));
                    rawLines = rawOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
                    var validLines = rawLines.Where(l => !l.Contains("not found", StringComparison.OrdinalIgnoreCase)
                                                      && !l.Contains("inaccessible", StringComparison.OrdinalIgnoreCase)
                                                      && !l.Contains("No such file", StringComparison.OrdinalIgnoreCase)
                                                      && l.Length > 0).ToList();
                    if (validLines.Count > 0)
                    {
                        Logs.Log("ok", $"[+] {tp} 命令成功，找到 {validLines.Count} 行输出");
                        rawLines = validLines;
                        _cachedProvider = tp;
                        break;
                    }
                }
            }

            // 过滤错误信息行（用于非 JSON 输出）
            var errPat = new[] { "su ", "not found", "inaccessible", "permission denied", "Error", "error:", "/system/bin/sh", "cannot access" };
            var filteredLines = rawLines.Where(l =>
            {
                var t = l.Trim();
                if (t.Length == 0) return false;
                return !errPat.Any(p => t.Contains(p, StringComparison.OrdinalIgnoreCase));
            }).ToList();

            var displayList = new List<string>();

            // 直接用 rawOutput 判断是否为 JSON（保留完整多行 JSON 结构）
            var trimmedOutput = rawOutput.TrimStart();
            if (trimmedOutput.StartsWith("{") || trimmedOutput.StartsWith("["))
            {
                // JSON 格式输出（KernelSU / APatch）— 直接解析完整 JSON
                Logs.Log("info", $"[*] 检测到 JSON 输出，解析模块列表…（长度: {trimmedOutput.Length}）");
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(trimmedOutput);

                    // 尝试作为 JSON 数组解析
                    if (trimmedOutput.StartsWith("["))
                    {
                        foreach (var item in doc.RootElement.EnumerateArray())
                        {
                            var info = ModuleJsonParser.Parse(item);
                            info.HasWebUi = info.HasWebUi || await CheckModuleWebUi(adb, spfx, info.Id);
                            _moduleIds.Add(info.Id);
                            _moduleHasWebUi[info.Id] = info.HasWebUi;
                            _moduleInfoList.Add(info);
                        }
                    }
                    else
                    {
                        // 单个 JSON 对象 — 提取模块信息
                        var root = doc.RootElement;
                        if (root.TryGetProperty("id", out _))
                        {
                            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "?" : "?";
                            var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? id : id;
                            var version = root.TryGetProperty("version", out var verEl) ? verEl.GetString() ?? "" : "";
                            var author = root.TryGetProperty("author", out var authorEl) ? authorEl.GetString() ?? "" : "";
                            var desc = root.TryGetProperty("description", out var descEl) ? descEl.GetString() ?? "" : "";
                            var enabled = true;
                            if (root.TryGetProperty("enabled", out var enEl))
                            {
                                if (enEl.ValueKind == System.Text.Json.JsonValueKind.True) enabled = true;
                                else if (enEl.ValueKind == System.Text.Json.JsonValueKind.False) enabled = false;
                                else if (enEl.ValueKind == System.Text.Json.JsonValueKind.String)
                                    enabled = enEl.GetString()?.ToLowerInvariant() != "false";
                            }
                            _moduleIds.Add(id);
                            var hasWebUi = await CheckModuleWebUi(adb, spfx, id);
                            _moduleHasWebUi[id] = hasWebUi;
                            _moduleInfoList.Add(new ModuleInfo
                            {
                                Id = id,
                                DisplayName = name,
                                Version = !string.IsNullOrEmpty(version) ? $"v{version}" : "",
                                Author = author,
                                Description = desc,
                                HasWebUi = hasWebUi,
                                Enabled = enabled
                            });
                        }
                        // 如果不是单个模块对象，可能是嵌套结构，尝试遍历
                        else
                        {
                            foreach (var prop in root.EnumerateObject())
                            {
                                if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.Object)
                                {
                                    var obj = prop.Value;
                                    var id = obj.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? prop.Name : prop.Name;
                                    var name = obj.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? id : id;
                                    var version = obj.TryGetProperty("version", out var verEl) ? verEl.GetString() ?? "" : "";
                                    var author = obj.TryGetProperty("author", out var authorEl) ? authorEl.GetString() ?? "" : "";
                                    var desc = obj.TryGetProperty("description", out var descEl) ? descEl.GetString() ?? "" : "";
                                    var enabled = true;
                                    if (obj.TryGetProperty("enabled", out var enEl))
                                    {
                                        if (enEl.ValueKind == System.Text.Json.JsonValueKind.True) enabled = true;
                                        else if (enEl.ValueKind == System.Text.Json.JsonValueKind.False) enabled = false;
                                        else if (enEl.ValueKind == System.Text.Json.JsonValueKind.String)
                                            enabled = enEl.GetString()?.ToLowerInvariant() != "false";
                                    }
                                    _moduleIds.Add(id);
                                    var hasWebUi = await CheckModuleWebUi(adb, spfx, id);
                                    _moduleHasWebUi[id] = hasWebUi;
                                    _moduleInfoList.Add(new ModuleInfo
                                    {
                                        Id = id,
                                        DisplayName = name,
                                        Version = !string.IsNullOrEmpty(version) ? $"v{version}" : "",
                                        Author = author,
                                        Description = desc,
                                        HasWebUi = hasWebUi,
                                        Enabled = enabled
                                    });
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logs.Log("warn", $"[!] JSON 解析失败: {ex.Message}，降级目录列表");
                    await ListModulesViaLs(adb, spfx);
                    return;
                }
            }
            else
            {
                // 纯文本格式输出（Magisk）
                foreach (var line in filteredLines)
                {
                    var trimmed = line.Trim();
                    if (trimmed.Length == 0) continue;

                    if (trimmed.Contains(':'))
                    {
                        var parts = trimmed.Split(':');
                        var id = parts[0];
                        _moduleIds.Add(id);
                        var name = parts.Length >= 2 ? parts[1] : id;
                        var ver = parts.Length >= 3 ? $" v{parts[2]}" : "";
                        displayList.Add($"{id} — {name}{ver}");
                    }
                    else
                    {
                        _moduleIds.Add(trimmed);
                        var disableCheck = await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}ls /data/adb/modules/{trimmed}/disable 2>/dev/null", timeout: TimeSpan.FromSeconds(3));
                        var disabled = disableCheck.Any(l => l.Contains("disable", StringComparison.OrdinalIgnoreCase));
                        displayList.Add($"{trimmed}{(disabled ? " [已禁用]" : "")}");
                    }
                }
            }

            if (_moduleInfoList.Count == 0 && _moduleIds.Count == 0)
            {
                // 所有方案都失败，降级目录列表
                Logs.Log("warn", "[!] 常规方式未读取到模块，尝试目录列表…");
                await ListModulesViaLs(adb, spfx);
                return;
            }

            if (_moduleInfoList.Count == 0)
            {
                ModuleMgrStatusText.Text = "没有已安装的模块";
                Logs.Log("info", "[*] 设备上没有已安装的模块");
                try { EncryptedLogger.Log("INFO", "模块列表加载", "count=0"); } catch { }
            }
            else
            {
                ModuleMgrStatusText.Text = $"共 {_moduleInfoList.Count} 个模块";
                ModulesList.ItemsSource = _moduleInfoList;
                Logs.Log("ok", $"[+] 找到 {_moduleInfoList.Count} 个模块");
                try { EncryptedLogger.Log("INFO", "模块列表加载", $"count={_moduleInfoList.Count}, ids={string.Join(",", _moduleInfoList.Select(m => m.Id))}"); } catch { }
            }
        }
        catch (Exception ex)
        {
            ModuleMgrStatusText.Text = $"读取失败: {ex.Message}";
            Logs.Log("err", $"[-] 获取模块列表失败: {ex.Message}");
        }
        finally
        {
            RefreshModulesBtn.IsEnabled = true;
        }
    }

    private async Task ListModulesViaLs(string adb, string spfx)
    {
        try
        {
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);
            // 通过 ls 列出 /data/adb/modules/ 目录下的子目录（模块 ID）
            var lsOutput = await AndroidTools.RunToolRaw(adb, $"{spfx}shell ls /data/adb/modules/", timeout: TimeSpan.FromSeconds(8));
            var errorPatterns = new[] { "No such file", "not found", "permission denied", "cannot access" };
            var moduleDirs = lsOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Where(l => !errorPatterns.Any(p => l.Contains(p, StringComparison.OrdinalIgnoreCase)))
                .Select(l => l.Trim().TrimEnd('/'))
                .Where(l => l.Length > 0)
                .ToList();

            if (moduleDirs.Count == 0)
            {
                // 尝试用 su 的 ls
                var suLsOutput = await AndroidTools.RunToolRaw(adb, $"{spfx}shell {su}ls /data/adb/modules/ 2>/dev/null", timeout: TimeSpan.FromSeconds(8));
                moduleDirs = suLsOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Where(l => !errorPatterns.Any(p => l.Contains(p, StringComparison.OrdinalIgnoreCase)))
                    .Select(l => l.Trim().TrimEnd('/'))
                    .Where(l => l.Length > 0)
                    .ToList();
            }

            foreach (var id in moduleDirs)
            {
                _moduleIds.Add(id);
                // 用 su -c cat 读取 module.prop（保留中文）
                var propOutput = await AndroidTools.RunToolRaw(adb, $"{spfx}shell {su}cat /data/adb/modules/{id}/module.prop 2>/dev/null", timeout: TimeSpan.FromSeconds(3));
                var name = id;
                var version = "";
                var author = "";
                var desc = "";
                if (!string.IsNullOrWhiteSpace(propOutput))
                {
                    foreach (var pline in propOutput.Split('\n'))
                    {
                        if (pline.StartsWith("name=", StringComparison.OrdinalIgnoreCase))
                            name = pline.Substring(5).Trim();
                        else if (pline.StartsWith("version=", StringComparison.OrdinalIgnoreCase))
                            version = pline.Substring(8).Trim();
                        else if (pline.StartsWith("author=", StringComparison.OrdinalIgnoreCase))
                            author = pline.Substring(7).Trim();
                        else if (pline.StartsWith("description=", StringComparison.OrdinalIgnoreCase))
                            desc = pline.Substring(12).Trim();
                    }
                }
                // 检查 disable 文件是否存在
                var disableCheck = await AndroidTools.RunToolRaw(adb, $"{spfx}shell {su}ls /data/adb/modules/{id}/disable 2>/dev/null", timeout: TimeSpan.FromSeconds(3));
                var disabled = disableCheck.Contains("disable", StringComparison.OrdinalIgnoreCase);
                // 检查是否有 WebUI
                var hasWebUi = await CheckModuleWebUi(adb, spfx, id);
                _moduleHasWebUi[id] = hasWebUi;
                _moduleInfoList.Add(new ModuleInfo
                {
                    Id = id,
                    DisplayName = name,
                    Version = !string.IsNullOrEmpty(version) ? $"v{version}" : "",
                    Author = author,
                    Description = desc,
                    HasWebUi = hasWebUi,
                    Enabled = !disabled
                });
                Logs.Log("info", $"   模块 {id}: name={name}, webui={hasWebUi}");
            }

            if (_moduleInfoList.Count == 0)
            {
                ModuleMgrStatusText.Text = "没有已安装的模块";
                Logs.Log("info", "[*] 设备上没有已安装的模块");
            }
            else
            {
                ModuleMgrStatusText.Text = $"共 {_moduleInfoList.Count} 个模块";
                ModulesList.ItemsSource = _moduleInfoList;
                Logs.Log("ok", $"[+] 通过目录列表找到 {_moduleInfoList.Count} 个模块");
            }
        }
        catch (Exception ex)
        {
            ModuleMgrStatusText.Text = $"读取失败: {ex.Message}";
            Logs.Log("err", $"[-] 目录列表失败: {ex.Message}");
        }
        finally
        {
            RefreshModulesBtn.IsEnabled = true;
        }
    }

    // ==================== 管理器识别 ====================

    private readonly Dictionary<string, (string Name, string Package, string Activity)> _managers = new()
    {
        ["kernelsu-next"] = ("KernelSU Next", "me.weishu.kernelsu", "me.weishu.kernelsu/.ui.MainActivity"),
        ["kernelsu"] = ("KernelSU", "com.rifssu.kernelsu", "com.rifssu.kernelsu/.ui.MainActivity"),
        ["kernelsu-old"] = ("KernelSU", "me.weishu.kernelsu.next", "me.weishu.kernelsu.next/.ui.MainActivity"),
        ["apatch"] = ("APatch", "com.bmax.apatch", "com.bmax.apatch/.ui.MainActivity"),
        ["apatch-old"] = ("APatch", "me.bmax.apatch", "me.bmax.apatch/.ui.MainActivity"),
        ["magisk"] = ("Magisk", "com.topjohnwu.magisk", "com.topjohnwu.magisk/.ui.MainActivity"),
    };

    private string? _detectedManager;
    private string _detectedManagerVersion = "";

    private async Task DetectInstalledManager(string adb, string spfx)
    {
        ManagerInfoText.Text = "检测 Root 管理器…";
        _detectedManager = null;
        _detectedManagerVersion = "";
        Logs.Log("info", "[*] 检测 Root 管理器…");

        // 先检测 su 是否可用
        var suTest = await AndroidTools.RunToolLines(adb, $"{spfx}shell su 0 id", timeout: TimeSpan.FromSeconds(5));
        var suWorks = suTest.Any(l => l.Contains("uid=0", StringComparison.OrdinalIgnoreCase));
        Logs.Log("info", $"[*] su 0 id → {string.Join(" | ", suTest)} (可用={suWorks})");
        try { EncryptedLogger.Log("INFO", "Root管理器检测", $"su可用={suWorks}, output={string.Join(" | ", suTest)}"); } catch { }

        if (!suWorks)
        {
            // su 不可用，尝试直接运行命令（有些设备 su 是隐式的）
            Logs.Log("info", "[*] su 不可用，尝试直接检测…");
        }

        var suPrefix = suWorks ? "su 0 " : "";

        // 检查 KernelSU
        var ksudCheck = await AndroidTools.RunToolRaw(adb, $"{spfx}shell {suPrefix}ksud --version", timeout: TimeSpan.FromSeconds(5));
        Logs.Log("info", $"[*] ksud --version → {ksudCheck?.Trim()}");
        if (ksudCheck != null && (ksudCheck.Contains("ksud", StringComparison.OrdinalIgnoreCase) || ksudCheck.Contains("KernelSU", StringComparison.OrdinalIgnoreCase) || ksudCheck.Contains("kernel", StringComparison.OrdinalIgnoreCase)))
        {
            _detectedManager = "kernelsu";
            var verMatch = Regex.Match(ksudCheck, @"(\d+[\d.]+)");
            if (verMatch.Success) _detectedManagerVersion = verMatch.Groups[1].Value;
            ManagerInfoText.Text = $"✅ 已安装 KernelSU{(_detectedManagerVersion != "" ? $" {_detectedManagerVersion}" : "")}";
            Logs.Log("ok", $"[+] 检测到 KernelSU (ksud version: {_detectedManagerVersion})");
            try { EncryptedLogger.Log("INFO", "Root管理器检测", $"result=KernelSU, version={_detectedManagerVersion}"); } catch { }
            return;
        }

        // 检查 APatch
        var apdCheck = await AndroidTools.RunToolRaw(adb, $"{spfx}shell {suPrefix}apd --version", timeout: TimeSpan.FromSeconds(5));
        Logs.Log("info", $"[*] apd --version → {apdCheck?.Trim()}");
        if (apdCheck != null && (apdCheck.Contains("apatch", StringComparison.OrdinalIgnoreCase) || apdCheck.Contains("apd", StringComparison.OrdinalIgnoreCase)))
        {
            _detectedManager = "apatch";
            ManagerInfoText.Text = $"✅ 已安装 APatch";
            Logs.Log("ok", $"[+] 检测到 APatch");
            try { EncryptedLogger.Log("INFO", "Root管理器检测", "result=APatch"); } catch { }
            return;
        }

        // 检查 Magisk
        var magiskCheck = await AndroidTools.RunToolRaw(adb, $"{spfx}shell {suPrefix}magisk --version", timeout: TimeSpan.FromSeconds(5));
        Logs.Log("info", $"[*] magisk --version → {magiskCheck?.Trim()}");
        if (magiskCheck != null && (magiskCheck.Contains("magisk", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(magiskCheck, @"^\d+")))
        {
            _detectedManager = "magisk";
            var verMatch = Regex.Match(magiskCheck, @"(\d+[\d.]+)");
            if (verMatch.Success) _detectedManagerVersion = verMatch.Groups[1].Value;
            ManagerInfoText.Text = $"✅ 已安装 Magisk{(_detectedManagerVersion != "" ? $" {_detectedManagerVersion}" : "")}";
            Logs.Log("ok", $"[+] 检测到 Magisk");
            try { EncryptedLogger.Log("INFO", "Root管理器检测", $"result=Magisk, version={_detectedManagerVersion}"); } catch { }
            return;
        }

        ManagerInfoText.Text = "⚠️ 未检测到 Root 管理器";
        Logs.Log("warn", "[!] 未检测到已安装的 Root 管理器");
        try { EncryptedLogger.Log("INFO", "Root管理器检测", "result=未检测到"); } catch { }
    }

    private async void OnOpenManager(object sender, RoutedEventArgs e)
    {
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) return;

        var serial = MainWindow.SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;

        string act = _detectedManager switch
        {
            "kernelsu" => "me.weishu.kernelsu/.ui.MainActivity",
            "kernelsu-next" => "me.weishu.kernelsu/.ui.MainActivity",
            "apatch" => "me.bmax.apatch/.ui.MainActivity",
            "magisk" => "com.topjohnwu.magisk/.ui.MainActivity",
            _ => "com.topjohnwu.magisk/.ui.MainActivity"
        };
        var launchLines = await AndroidTools.RunToolLines(adb, $"-s {serial} shell am start -n {act}", timeout: TimeSpan.FromSeconds(5));
        foreach (var l in launchLines) Logs.Log("info", $"   {l.Trim()}");
        Logs.Log("info", $"[*] 启动管理器: {act}");
    }

    // ==================== WebUI 支持 ====================

    private readonly Dictionary<string, bool> _moduleHasWebUi = new();

    private async Task<bool> CheckModuleWebUi(string adb, string spfx, string moduleId)
    {
        try
        {
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);
            var output = await AndroidTools.RunToolRaw(adb, $"{spfx}shell {su}ls /data/adb/modules/{moduleId}/webroot/index.html 2>/dev/null", timeout: TimeSpan.FromSeconds(3));
            return output.Contains("index.html");
        }
        catch { return false; }
    }

    private void OnModuleSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var hasSelection = ModulesList.SelectedIndex >= 0;
        ModuleDisableBtn.IsEnabled = hasSelection;
        ModuleEnableBtn.IsEnabled = hasSelection;
        ModuleUninstallBtn.IsEnabled = hasSelection;

    }

    private async void OnModuleToggle(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch toggle && toggle.DataContext is ModuleInfo module)
        {
            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is null) return;

            var devLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(5));
            var serial = MainWindow.SelectedSerial;
            if (string.IsNullOrEmpty(serial)) return;

            var spfx = $"-s {serial} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);
            var provider = (MgrProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
            if (provider == "auto") provider = await DetectRootMethodAsync(adb, spfx);

            if (toggle.IsOn)
            {
                // 启用模块
                Logs.Log("info", $"> 启用模块: {module.Id}");
                List<string> result = provider switch
                {
                    "kernelsu" => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}ksud module enable {module.Id}", timeout: TimeSpan.FromSeconds(10)),
                    "apatch" => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}apd module enable {module.Id}", timeout: TimeSpan.FromSeconds(10)),
                    _ => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}rm -f /data/adb/modules/{module.Id}/disable", timeout: TimeSpan.FromSeconds(10)),
                };
                foreach (var l in result) Logs.Log("info", $"   {l.Trim()}");
                try { EncryptedLogger.Log("INFO", "模块启用", $"id={module.Id}, provider={provider}, result={string.Join(" | ", result)}"); } catch { }
                ModuleMgrStatusText.Text = $"已启用 {module.Id}，重启后生效";
            }
            else
            {
                // 禁用模块
                Logs.Log("info", $"> 禁用模块: {module.Id}");
                List<string> result = provider switch
                {
                    "kernelsu" => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}ksud module disable {module.Id}", timeout: TimeSpan.FromSeconds(10)),
                    "apatch" => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}apd module disable {module.Id}", timeout: TimeSpan.FromSeconds(10)),
                    _ => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}touch /data/adb/modules/{module.Id}/disable", timeout: TimeSpan.FromSeconds(10)),
                };
                foreach (var l in result) Logs.Log("info", $"   {l.Trim()}");
                try { EncryptedLogger.Log("INFO", "模块禁用", $"id={module.Id}, provider={provider}, result={string.Join(" | ", result)}"); } catch { }
                ModuleMgrStatusText.Text = $"已禁用 {module.Id}，重启后生效";
            }
        }
    }

    private async void OnModuleWebUiClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is ModuleInfo module)
        {
            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is null) return;

            var devLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(5));
            var serial = MainWindow.SelectedSerial;
            if (string.IsNullOrEmpty(serial)) return;

            var spfx = $"-s {serial} ";
            Logs.Log("info", $"[*] 打开模块 WebUI: {module.Id}");
            ModuleMgrStatusText.Text = "启动 WebUI…";

            var webRoot = $"/data/adb/modules/{module.Id}/webroot";
            var localPort = 19000 + (module.Id.GetHashCode() & 0xFFF) % 1000;
            Logs.Log("info", $"[*] 目标端口: {localPort}, webroot: {webRoot}");

            // 第一步：杀掉旧 httpd
            Logs.Log("info", "[*] 步骤1: pkill 旧 httpd...");
            var killResult = await AndroidTools.RunToolRaw(adb, $"{spfx}shell su 0 pkill -f busybox httpd", timeout: TimeSpan.FromSeconds(5));
            Logs.Log("info", $"[*] pkill 结果: '{killResult}'");
            await Task.Delay(500);

            // 第二步：检查是否还有 httpd
            var afterKill = await AndroidTools.RunToolRaw(adb, $"{spfx}shell su 0 netstat -tlnp", timeout: TimeSpan.FromSeconds(3));
            var stillRunning = afterKill.Contains("busybox");
            Logs.Log("info", $"[*] pkill 后还有 busybox: {stillRunning}");

            // 第三步：启动新 httpd
            Logs.Log("info", $"[*] 步骤2: 启动 httpd port={localPort}...");
            var httpdCmd = $"{spfx}shell su 0 /data/adb/ksu/bin/busybox httpd -p {localPort} -h {webRoot}";
            Logs.Log("info", $"[*] adb 命令: {httpdCmd}");
            var httpdResult = await AndroidTools.RunToolRaw(adb, httpdCmd, timeout: TimeSpan.FromSeconds(5));
            Logs.Log("info", $"[*] httpd 结果: '{httpdResult}'");
            await Task.Delay(1000);

            // 第四步：确认 httpd 是否在运行
            Logs.Log("info", "[*] 步骤3: 检查端口...");
            var checkPort = await AndroidTools.RunToolRaw(adb, $"{spfx}shell su 0 netstat -tlnp", timeout: TimeSpan.FromSeconds(3));
            var hasListen = checkPort.Contains($":{localPort}") && checkPort.Contains("LISTEN");
            Logs.Log("info", $"[*] 端口 {localPort} 监听: {hasListen}");
            if (!hasListen)
            {
                // 列出所有 busybox 进程
                var busyboxProcs = await AndroidTools.RunToolRaw(adb, $"{spfx}shell su 0 ps -ef | grep busybox", timeout: TimeSpan.FromSeconds(3));
                Logs.Log("info", $"[*] busybox 进程: {busyboxProcs}");
            }

            if (!hasListen)
            {
                Logs.Log("warn", "[!] httpd 未成功启动");
                ModuleMgrStatusText.Text = "WebUI 启动失败";
                return;
            }

            // 第五步：adb forward
            Logs.Log("info", "[*] 步骤4: 端口转发...");
            await AndroidTools.RunToolRaw(adb, $"forward --remove tcp:{localPort}", timeout: TimeSpan.FromSeconds(2));
            var forwardResult = await AndroidTools.RunToolRaw(adb, $"{spfx}forward tcp:{localPort} tcp:{localPort}", timeout: TimeSpan.FromSeconds(5));
            Logs.Log("info", $"[*] 转发结果: '{forwardResult}'");

            var url = $"http://localhost:{localPort}/";
            Logs.Log("info", $"[*] 步骤5: 内置 WebView2 打开: {url}");
            ModuleMgrStatusText.Text = $"WebUI: {url}（内置窗口）";
            try
            {
                var win = new WebUiWindow(adb, serial, url, localPort);
                win.Activate();
            }
            catch (Exception ex)
            {
                Logs.Log("warn", $"[!] 内置 WebView2 打开失败，改用浏览器: {ex.Message}");
                try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); } catch { }
            }
        }
    }

    private async void OnModuleUninstallClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is ModuleInfo module)
        {
            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is null) return;

            var confirm = await ShowModuleActionDialog("卸载", module.Id);
            if (!confirm) return;

            var devLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(5));
            var serial = MainWindow.SelectedSerial;
            if (string.IsNullOrEmpty(serial)) return;

            var spfx = $"-s {serial} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);
            var provider = (MgrProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
            if (provider == "auto") provider = await DetectRootMethodAsync(adb, spfx);

            Logs.Log("info", $"> 卸载模块: {module.Id}");
            List<string> result = provider switch
            {
                "kernelsu" => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}ksud module uninstall {module.Id}", timeout: TimeSpan.FromSeconds(10)),
                "apatch" => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}apd module uninstall {module.Id}", timeout: TimeSpan.FromSeconds(10)),
                _ => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}magisk --remove-module {module.Id}", timeout: TimeSpan.FromSeconds(10)),
            };
            foreach (var l in result) Logs.Log("info", $"   {l.Trim()}");
            try { EncryptedLogger.Log("INFO", "模块卸载", $"id={module.Id}, provider={provider}, result={string.Join(" | ", result)}"); } catch { }
            ModuleMgrStatusText.Text = $"已卸载 {module.Id}，重启后生效";
            Logs.Log("ok", $"[+] 模块 {module.Id} 已卸载");
            OnRefreshModules(sender, e);
        }
    }

    private async void OnModuleDisable(object sender, RoutedEventArgs e)
    {
        if (ModulesList.SelectedIndex < 0 || ModulesList.SelectedIndex >= _moduleIds.Count) return;
        var moduleId = _moduleIds[ModulesList.SelectedIndex];

        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) return;

        var provider = (MgrProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
        var confirm = await ShowModuleActionDialog("禁用", moduleId);
        if (!confirm) return;

        try
        {
            var devLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(5));
            var serial = MainWindow.SelectedSerial;
            if (string.IsNullOrEmpty(serial)) { ModuleMgrStatusText.Text = "未检测到设备"; return; }
            var spfx = $"-s {serial} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);

            if (provider == "auto") provider = await DetectRootMethodAsync(adb, spfx);

            Logs.Log("info", $"> 禁用模块: {moduleId}");
            List<string> result = provider switch
            {
                "kernelsu" => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}ksud module disable {moduleId}", timeout: TimeSpan.FromSeconds(10)),
                "apatch" => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}apd module disable {moduleId}", timeout: TimeSpan.FromSeconds(10)),
                _ => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}touch /data/adb/modules/{moduleId}/disable", timeout: TimeSpan.FromSeconds(10)),
            };
            foreach (var l in result) Logs.Log("info", $"   {l.Trim()}");
            ModuleMgrStatusText.Text = $"已禁用 {moduleId}，重启后生效";
            Logs.Log("ok", $"[+] 模块 {moduleId} 已禁用");
            OnRefreshModules(sender, e);
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 禁用失败: {ex.Message}");
        }
    }

    private async void OnModuleEnable(object sender, RoutedEventArgs e)
    {
        if (ModulesList.SelectedIndex < 0 || ModulesList.SelectedIndex >= _moduleIds.Count) return;
        var moduleId = _moduleIds[ModulesList.SelectedIndex];

        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) return;

        var provider = (MgrProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
        var confirm = await ShowModuleActionDialog("启用", moduleId);
        if (!confirm) return;

        try
        {
            var devLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(5));
            var serial = MainWindow.SelectedSerial;
            if (string.IsNullOrEmpty(serial)) { ModuleMgrStatusText.Text = "未检测到设备"; return; }
            var spfx = $"-s {serial} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);

            if (provider == "auto") provider = await DetectRootMethodAsync(adb, spfx);

            Logs.Log("info", $"> 启用模块: {moduleId}");
            List<string> result = provider switch
            {
                "kernelsu" => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}ksud module enable {moduleId}", timeout: TimeSpan.FromSeconds(10)),
                "apatch" => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}apd module enable {moduleId}", timeout: TimeSpan.FromSeconds(10)),
                _ => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}rm -f /data/adb/modules/{moduleId}/disable", timeout: TimeSpan.FromSeconds(10)),
            };
            foreach (var l in result) Logs.Log("info", $"   {l.Trim()}");
            ModuleMgrStatusText.Text = $"已启用 {moduleId}，重启后生效";
            Logs.Log("ok", $"[+] 模块 {moduleId} 已启用");
            OnRefreshModules(sender, e);
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 启用失败: {ex.Message}");
        }
    }

    private async void OnModuleUninstall(object sender, RoutedEventArgs e)
    {
        if (ModulesList.SelectedIndex < 0 || ModulesList.SelectedIndex >= _moduleIds.Count) return;
        var moduleId = _moduleIds[ModulesList.SelectedIndex];

        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) return;

        var provider = (MgrProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
        var confirm = await ShowModuleActionDialog("卸载", moduleId);
        if (!confirm) return;

        try
        {
            var devLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(5));
            var serial = MainWindow.SelectedSerial;
            if (string.IsNullOrEmpty(serial)) { ModuleMgrStatusText.Text = "未检测到设备"; return; }
            var spfx = $"-s {serial} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);

            if (provider == "auto") provider = await DetectRootMethodAsync(adb, spfx);

            Logs.Log("info", $"> 卸载模块: {moduleId}");
            List<string> result = provider switch
            {
                "kernelsu" => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}ksud module uninstall {moduleId}", timeout: TimeSpan.FromSeconds(10)),
                "apatch" => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}apd module uninstall {moduleId}", timeout: TimeSpan.FromSeconds(10)),
                _ => await AndroidTools.RunToolLines(adb, $"{spfx}shell {su}magisk --remove-module {moduleId}", timeout: TimeSpan.FromSeconds(10)),
            };
            foreach (var l in result) Logs.Log("info", $"   {l.Trim()}");
            try { EncryptedLogger.Log("INFO", "模块卸载", $"id={moduleId}, provider={provider}, result={string.Join(" | ", result)}"); } catch { }
            ModuleMgrStatusText.Text = $"已卸载 {moduleId}，重启后生效";
            Logs.Log("ok", $"[+] 模块 {moduleId} 已卸载");
            OnRefreshModules(sender, e);
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 卸载失败: {ex.Message}");
        }
    }

    private async Task<bool> ShowModuleActionDialog(string action, string moduleId)
    {
        var dlg = new ContentDialog
        {
            Title = $"{action}模块",
            Content = $"确定要{action}模块 \"{moduleId}\" 吗？\n\n操作将在重启后生效。",
            PrimaryButtonText = $"确认{action}",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    // ==================== 杂项：SH 脚本执行 ====================

    private async void OnPickSh(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择 Shell 脚本", ".sh").PickSingleFileAsync();
        if (file is not null)
        {
            ShBox.Text = file.Path;
            ShRunBtn.IsEnabled = true;
            Logs.Log("info", $"[*] 已选择脚本: {file.Name}");
        }
    }

    private async void OnRunSh(object sender, RoutedEventArgs e)
    {
        var shPath = ShBox.Text.Trim();
        if (string.IsNullOrEmpty(shPath) || !File.Exists(shPath))
        {
            ShStatusText.Text = "请先选择 .sh 脚本文件";
            return;
        }
        await RunShDevice(shPath, ShSuToggle.IsOn);
    }

    /// <summary>
    /// 设备执行：生成临时批处理（push 脚本到 /data/local/tmp/ 后 adb shell 执行），
    /// 弹出 CMD 窗口运行，方便查看输出/交互；可按需以 root(su) 执行。
    /// </summary>
    private async Task RunShDevice(string shPath, bool asRoot)
    {
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null)
        {
            ShStatusText.Text = "未找到 adb.exe";
            Logs.Log("err", "[-] 未找到 adb.exe");
            return;
        }

        var serial = MainWindow.SelectedSerial;
        if (string.IsNullOrEmpty(serial))
        {
            ShStatusText.Text = "未检测到设备";
            Logs.Log("err", "[-] 未检测到在线 ADB 设备");
            return;
        }
        var spfx = $"-s {serial} ";

        ShRunBtn.IsEnabled = false;
        ShStatusText.Text = "生成执行命令…";
        try
        {
            // 远端文件名做安全化（空格/非法字符 → _），避免 shell 引号问题
            var invalid = Path.GetInvalidFileNameChars();
            var fileName = Path.GetFileName(shPath);
            var safeName = new string(fileName.Select(c => char.IsWhiteSpace(c) || invalid.Contains(c) ? '_' : c).ToArray());
            var remotePath = $"/data/local/tmp/{safeName}";

            // 构建 adb shell 后的整条命令（作为单个引号参数传给 adb）
            string shellQuoted;
            if (asRoot)
            {
                var su = await AndroidTools.DetectSuPrefix(adb, spfx);
                if (su == "su -c ")
                    shellQuoted = $"\"su -c 'sh {remotePath}'\"";   // Magisk
                else
                    shellQuoted = $"\"su 0 sh {remotePath}\"";      // KernelSU / 默认
                Logs.Log("info", $"[*] 以 root 执行（{su}）");
            }
            else
            {
                shellQuoted = $"\"sh {remotePath}\"";
            }

            // 生成临时批处理：push + adb shell，一个 CMD 窗口完成
            var bat = Path.Combine(Path.GetTempPath(), $"taocat_sh_{Environment.TickCount64}.cmd");
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("chcp 65001 >nul");
            sb.AppendLine($"echo [设备] {serial}");
            sb.AppendLine($"echo [推送] \"{shPath}\" -^> {remotePath}");
            sb.AppendLine($"\"{adb}\" {spfx}push \"{shPath}\" {remotePath}");
            sb.AppendLine("if errorlevel 1 (");
            sb.AppendLine("  echo [错误] 推送脚本到设备失败");
            sb.AppendLine(") else (");
            sb.AppendLine($"  echo [执行] adb shell -t {shellQuoted.Replace("\"", "")}");
            sb.AppendLine($"  \"{adb}\" {spfx}shell -t {shellQuoted}");
            sb.AppendLine(")");
            sb.AppendLine("echo.");
            sb.AppendLine("echo [完成] 脚本已结束，窗口保持打开。");
            File.WriteAllText(bat, sb.ToString(), new UTF8Encoding(false));

            Logs.Log("info", $"> {Path.GetFileName(bat)}  (push + adb shell)");
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/k \"\"{bat}\"\"",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(shPath) ?? ""
            };
            Process.Start(psi);
            ShStatusText.Text = asRoot ? "已弹出 CMD 窗口（root 执行）" : "已弹出 CMD 窗口执行";
            Logs.Log("ok", $"[+] 已弹出 CMD 窗口执行{(asRoot ? "（root）" : "")}: {Path.GetFileName(shPath)}");
        }
        catch (Exception ex)
        {
            ShStatusText.Text = $"执行失败: {ex.Message}";
            Logs.Log("err", $"[-] 设备脚本执行异常: {ex.Message}");
        }
        finally
        {
            ShRunBtn.IsEnabled = true;
        }
    }

    private void LogLines(string command, List<string> lines)
    {
        if (lines.Count == 0)
        {
            Logs.Log("info", $"({command}) 无输出");
            return;
        }
        Logs.Log("info", $"({command})");
        foreach (var l in lines.Take(30))
        {
            var trimmed = l.Trim();
            if (trimmed.Length == 0) continue;
            Logs.Log("info", $"   {trimmed}");
        }
        if (lines.Count > 30) Logs.Log("info", $"   ... 共 {lines.Count} 行");
    }
}
