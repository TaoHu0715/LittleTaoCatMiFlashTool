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
        ["resukisu"] = ("ReSukiSU", "官方 ksud 修补，ReSukiSU LKM + 自定义 ksuinit（需自备 GKI 构建 LKM，不匹配会被预检拦截）", true, false),
        ["magisk"] = ("Magisk", "官方 magiskboot + magiskinit（boot_patch.sh 流程）", false, false),
        ["magisk-alpha"] = ("Magisk Alpha", "官方 boot_patch 流程，Alpha 分支二进制", false, false),
        ["magisk-delta"] = ("Magisk Delta", "KitsuneMagisk 分支，官方 boot_patch 流程 + Delta 二进制", false, false),
        ["apatch"] = ("APatch", "官方 kptools 直接修补内核，需自定 superkey", false, true)
    };

    private CancellationTokenSource? _cts;
    private bool _adbRoot;
    private bool _adbDebug;
    // 一键 Root 自己的强开 su/adbd 开关（与手动修补页的 _adbRoot/_adbDebug 相互独立）
    private bool _rootAdbRoot;
    private bool _rootAdbDebug;
    private readonly List<string> _moduleIds = new();
    private readonly List<ModuleInfo> _moduleInfoList = new();

    // 缓存：避免每次刷新重复检测
    private string? _cachedSuPrefix;
    private string? _cachedProvider;
    private string? _cachedSerial;

    private readonly DispatcherQueue _queue;
    // 已弹过窗的按键提示行（去重）：同一行不重复弹，多步选择的每条新提示都能再弹
    private readonly HashSet<string> _shownVolumePrompts = new();
    // 同时只开一个选择窗（中/英两行提示背靠背都会入队；WinUI 同时只允许一个 ContentDialog）
    private volatile bool _volumeDlgOpen;

    public PatchPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        foreach (var p in _providers)
        {
            ProviderBox.Items.Add(new ComboBoxItem { Content = p.Value.Name, Tag = p.Key });
        }
        ProviderBox.SelectedIndex = 0;
        KmiBox.SelectedIndex = 0;
        RootKmiBox.SelectedIndex = 0;
        RootProviderBox.SelectedIndex = 3; // 默认 KernelSU（官方）（0=Magisk稳定版 1=Alpha 2=Delta 3=KSU）
        ModeBox.SelectedIndex = 0;
        OutBox.Text = TaoCatPaths.PatchDir();
        // 全局登录通道：标题栏/内核编译页登录或退出都会广播过来，本卡片按钮跟着同步
        ToolsLoginBtn.Content = GitHubAuth.HasToken ? "退出登录" : "登录 GitHub";
        GitHubAuth.StateChanged += () => DispatcherQueue.TryEnqueue(() =>
            ToolsLoginBtn.Content = GitHubAuth.HasToken ? "退出登录" : "登录 GitHub");
        UpdatePanels();
        Loaded += OnLoaded;
        MainWindow.SelectedSerialChanged += OnDeviceChanged;
    }

    private async void OnDeviceChanged(string? serial)
    {
        await Task.Delay(300);
        // 停留在「模块管理」tab 时，设备连接/切换自动读取模块
        if (MainPivot.SelectedIndex == ModulesTab)
            OnRefreshModules(null!, null!);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        // 页面为缓存模式（Loaded 只触发一次）：每次导航回来时，若停在模块管理 tab 则刷新
        if (MainPivot.SelectedIndex == ModulesTab)
        {
            _lastPivotIndex = ModulesTab;
            _ = RefreshModulesDelayedAsync();
        }
    }

    private int _lastPivotIndex;

    private async void OnPivotChanged(object sender, SelectionChangedEventArgs e)
    {
        // 切到「模块管理」tab 时自动刷新
        if (MainPivot.SelectedIndex == ModulesTab && _lastPivotIndex != ModulesTab)
        {
            _lastPivotIndex = ModulesTab;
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
        // 本地 Magisk APK 选项仅 Magisk 家族显示（KSU 家族走 ksud、APatch 走 kptools，无 APK 之说）
        MagiskApkPanel.Visibility = !isAk3 && IsMagiskFamilyProvider(key) ? Visibility.Visible : Visibility.Collapsed;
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

    private void OnRootAdbRootToggled(object sender, RoutedEventArgs e) => _rootAdbRoot = RootAdbRootToggle.IsOn;

    private void OnRootAdbDebugToggled(object sender, RoutedEventArgs e) => _rootAdbDebug = RootAdbDebugToggle.IsOn;

    // ==================== Magisk 本地 APK（可选，覆盖内置清单版本） ====================

    private string? _customMagiskApk;      // 手动修补页选的 Magisk 系 APK（仅会话内有效，不持久化）
    private string? _rootCustomMagiskApk;  // 一键 Root 页同上

    private static bool IsMagiskFamilyProvider(string? tag)
        => tag is "magisk" or "magisk-alpha" or "magisk-delta";

    private async void OnPickMagiskApk(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择 Magisk APK", new[] { ".apk" }).PickSingleFileAsync();
        if (file is null) return;
        try
        {
            MagiskBootPatcher.ValidateApk(file.Path);
            _customMagiskApk = file.Path;
            MagiskApkText.Text = $"{Path.GetFileName(file.Path)}（{new FileInfo(file.Path).Length / 1024.0 / 1024.0:F1} MB）";
            MagiskApkClearBtn.Visibility = Visibility.Visible;
            Logs.Log("info", $"[*] Magisk 修补将使用本地 APK: {file.Path}");
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {ex.Message}");
            ClearMagiskApk();
        }
    }

    private void OnClearMagiskApk(object sender, RoutedEventArgs e) => ClearMagiskApk();

    private void ClearMagiskApk()
    {
        _customMagiskApk = null;
        MagiskApkText.Text = "默认：内置清单版本";
        MagiskApkClearBtn.Visibility = Visibility.Collapsed;
    }

    private async void OnPickRootMagiskApk(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择 Magisk APK", new[] { ".apk" }).PickSingleFileAsync();
        if (file is null) return;
        try
        {
            MagiskBootPatcher.ValidateApk(file.Path);
            _rootCustomMagiskApk = file.Path;
            RootMagiskApkText.Text = $"Magisk APK：{Path.GetFileName(file.Path)}（{new FileInfo(file.Path).Length / 1024.0 / 1024.0:F1} MB）";
            RootMagiskApkClearBtn.Visibility = Visibility.Visible;
            Logs.Log("info", $"[*] 一键 Root 将用本地 APK 修补: {file.Path}");
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {ex.Message}");
            ClearRootMagiskApk();
        }
    }

    private void OnClearRootMagiskApk(object sender, RoutedEventArgs e) => ClearRootMagiskApk();

    private void ClearRootMagiskApk()
    {
        _rootCustomMagiskApk = null;
        RootMagiskApkText.Text = "Magisk APK：默认内置清单版本";
        RootMagiskApkClearBtn.Visibility = Visibility.Collapsed;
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
        if (detect is not null)
        {
            // 识别成功 → 不再让用户二选一，直接按识别结果刷（仍保留确认，防误触）
            var part = detect.Value.Partition;
            var dlg = new ContentDialog
            {
                Title = "修补完成，是否刷入？",
                Content = $"产物: {image}\n\n已自动识别刷入分区: {part}（{detect.Value.Reason}）\n\n刷入前请确保设备处于 fastboot 模式！",
                PrimaryButtonText = $"刷入 {part}",
                CloseButtonText = "稍后再说",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
            await FlashPatchedAsync(fb, part, image);
            return;
        }

        // 识别失败：退回手动选择（无法判断设备是传统还是 GKI，交给用户）
        var hint = "未能自动识别分区类型（镜像头无 ANDROID! 标识），请按设备情况选择";
        var dlg2 = new ContentDialog
        {
            Title = "修补完成，是否刷入？",
            Content = $"产物: {image}\n\n{hint}\n\n选择要刷入的分区：\n• boot —— Android 11 及以下 / 无 init_boot 分区的设备\n• init_boot —— Android 12+ GKI 设备推荐\n\n刷入前请确保设备处于 fastboot 模式！",
            PrimaryButtonText = "刷入 boot",
            SecondaryButtonText = "刷入 init_boot",
            CloseButtonText = "稍后再说",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        var result = await dlg2.ShowAsync();
        var manual = result switch
        {
            ContentDialogResult.Primary => "boot",
            ContentDialogResult.Secondary => "init_boot",
            _ => null
        };
        if (manual is null) return;
        await FlashPatchedAsync(fb, manual, image);
    }

    /// <summary>把修补产物刷入指定分区（识别成功自动定区；识别失败走手动选择后也走这里）。</summary>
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
    ///   kernelsu → tools\ksu\、sukisu → tools\sukisu\、resukisu → tools\resukisu\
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

        var outName = $"{provider}_patched_{DateTime.Now:yyyyMMdd_HHmmss}.img";
        var outPath = Path.Combine(targetDir, outName);

        var args = new List<string>
        {
            "boot-patch", "-b", image, "--kmi", kmi, "-o", targetDir, "--out-name", outName
        };

        // 显式使用对应分支的 LKM 与 ksuinit（保持与应用内文件一致）
        var koPath = ToolsUpdateService.ResolveFile($"{subDir}\\{kmi}_kernelsu.ko");
        var initPath = ToolsUpdateService.ResolveFile($"{subDir}\\ksuinit");

        // ---- vermagic 预检：GKI 内核加载 LKM 时按 vermagic 的 flags 段逐字比对，缺一项
        //（如 aarch64）即拒载；ReSukiSU 的自定义 ksuinit 加载失败会中止首启，刷入后无法
        // 开机。与其事后救砖，出图前直接拦下。
        if (!File.Exists(koPath) && provider is "sukisu" or "resukisu")
        {
            // 分支方案没有专用 LKM 时不回退官方内置模块——产物挂着方案名但内核不是它
            var pname = _providers.TryGetValue(provider, out var pp) ? pp.Name : provider;
            Logs.Log("err", $"[-] 未找到 {pname} 专用 LKM（tools\\{subDir}\\{kmi}_kernelsu.ko），已阻止修补；请手动放置对应 LKM 后重试");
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
                Logs.Log("err", $"[-] LKM 不是 GKI 构建：vermagic 缺 aarch64 架构标识（{koVermagic}），GKI 内核会直接拒绝加载（ReSukiSU 类自定义 ksuinit 加载失败会中止首启），已阻止出图");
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
        await PromptFlashAsync(outPath);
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
            await PromptFlashAsync(result.OutputPath);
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
        await PromptFlashAsync(outPath);
    }

    // ==================== 杂项：模块安装 ====================

    // ==================== 小米一键Root ====================

    /// <summary>「模块管理」tab 下标（一键Root 插入到第 0 位后顺移）。</summary>
    private const int ModulesTab = 2;

    private CancellationTokenSource? _rootCts;
    private bool _rootBusy;

    private sealed record RootDeviceInfo(
        string Serial, string Device, string Model, string MarketName, string Version, string AndroidVer,
        int FirstApi, string Region, bool? BlUnlocked, string BlDetail, string Slot);

    private RootDeviceInfo? _rootDev;
    private List<RomVersion> _rootVersions = new();
    private string? _rootKmi;
    private bool _rootKmiExact;

    private readonly string[] _rootStepNames =
        { "读取设备信息", "匹配卡刷包版本", "提取 boot / init_boot", "修补 boot 镜像", "重启进入 Fastboot", "刷入修补镜像", "重启系统", "安装管理器" };
    private readonly string?[] _rootStepState = new string?[8]; // null / "run" / "ok" / "fail" / "skip"

    private void SetRootStep(int idx, string state)
    {
        _rootStepState[idx] = state;
        RenderRootSteps();
    }

    private void ResetRootSteps()
    {
        for (var i = 0; i < _rootStepState.Length; i++) _rootStepState[i] = null;
        RenderRootSteps();
    }

    private void MarkRunningStepsFailed()
    {
        for (var i = 0; i < _rootStepState.Length; i++)
            if (_rootStepState[i] == "run") _rootStepState[i] = "fail";
        RenderRootSteps();
    }

    private void RenderRootSteps()
    {
        _queue.TryEnqueue(() =>
        {
            RootStepsText.Inlines.Clear();
            for (var i = 0; i < _rootStepNames.Length; i++)
            {
                var st = _rootStepState[i];
                var (mark, suffix, resKey) = st switch
                {
                    "run" => ("◐", "…", "SystemFillColorCautionBrush"),
                    "ok" => ("✓", "", "SystemFillColorSuccessBrush"),
                    "fail" => ("✘", " ✗", "SystemFillColorCriticalBrush"),
                    "skip" => ("─", "（跳过）", "TextFillColorTertiaryBrush"),
                    _ => ("○", "", "TextFillColorTertiaryBrush"),
                };
                var run = new Microsoft.UI.Xaml.Documents.Run
                {
                    Text = $"{mark} {i + 1}. {_rootStepNames[i]}{suffix}\n",
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[resKey]
                };
                RootStepsText.Inlines.Add(run);
            }
        });
    }

    /// <summary>按需求从分区清单里挑要拉的那一张（最多一张）：APatch 恒为 boot；
    /// 其余方案看包里有没有 init_boot（有 = 13+ 底包，root 载荷在 init_boot）→ init_boot，否则 boot。</summary>
    private static List<string> PickRootParts(HashSet<string> available, string rootProvider)
    {
        if (rootProvider == "apatch")
            return available.Contains("boot") ? new List<string> { "boot" } : new List<string>();
        if (available.Contains("init_boot")) return new List<string> { "init_boot" };
        if (available.Contains("boot")) return new List<string> { "boot" };
        return new List<string>();
    }

    private static string G(Dictionary<string, string> props, string key)
        => props.TryGetValue(key, out var v) ? v.Trim() : "";

    private void RootLog(string msg)
    {
        if (msg.StartsWith("[prog]", StringComparison.Ordinal) && int.TryParse(msg[6..], out var p))
        {
            _queue.TryEnqueue(() =>
            {
                RootProgress.Visibility = Visibility.Visible;
                RootProgressText.Visibility = Visibility.Visible;
                RootProgress.Value = p;
                RootProgressText.Text = $"{p}%";
            });
            return;
        }
        if (msg.StartsWith("[spd]", StringComparison.Ordinal))
        {
            _queue.TryEnqueue(() => RootProgressText.Text = $"{msg[5..]} MB/s");
            return;
        }
        Logs.Log("info", msg);
    }

    /// <summary>回退下载整包时，把引擎任务的进度/速度/详情直接接到 Root 进度条。
    /// （RootLog 的 [prog]/[spd] 仍服务提取等其它步骤）</summary>
    private void RootDlTick(DownloadTask t)
    {
        _queue.TryEnqueue(() =>
        {
            RootProgress.Visibility = Visibility.Visible;
            RootProgressText.Visibility = Visibility.Visible;
            RootProgress.Value = t.Progress;
            RootProgressText.Text = t.Progress > 0
                ? $"{t.Progress:0}% · {t.Speed} · {t.Detail}"
                : t.Status;
        });
    }

    /// <summary>直连整包下载（勾选「跳过下载管理器」的回退路径）：单流下载，
    /// 进度经 RootLog 的 [prog]/[spd] 通道接到 Root 进度条；.part 落盘防半成品。</summary>
    private static async Task<bool> DownloadDirectAsync(string url, string dest, Action<string> log, CancellationToken ct)
    {
        try
        {
            using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(90) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            using var resp = await client.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? -1;

            var partPath = dest + ".part";
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None);
            var buf = new byte[81920];
            long done = 0;
            int n;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long lastReport = -1000;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (sw.ElapsedMilliseconds - lastReport >= 600)
                {
                    lastReport = sw.ElapsedMilliseconds;
                    var speed = done / 1048576.0 / Math.Max(sw.Elapsed.TotalSeconds, 0.1);
                    log($"[spd]{speed:0.0} MB/s");
                    if (total > 0) log($"[prog]{(int)(done * 100.0 / total)}");
                }
            }
            await dst.FlushAsync(ct);
            File.Move(partPath, dest, overwrite: true);
            log($"[prog]100");
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log($"[!] 直连下载失败: {ex.Message}");
            try { File.Delete(dest + ".part"); } catch { }
            return false;
        }
    }

    private static string MapRegion(string hwc, string osRegion)
    {
        var h = (hwc ?? "").Trim().ToUpperInvariant();
        var r = h switch
        {
            "CN" => "china", "GLOBAL" => "global", "INDIA" => "india", "EEA" => "europe",
            "RU" => "russia", "TU" => "turkey", "ID" => "indonesia", "JP" => "japan",
            "KR" => "korea", "TW" => "taiwan", _ => ""
        };
        if (r.Length > 0) return r;
        var o = (osRegion ?? "").Trim().ToLowerInvariant();
        return o switch
        {
            "china" => "china", "global" => "global", "europe" or "eea" => "europe",
            "india" => "india", "indonesia" => "indonesia", "russia" => "russia",
            "turkey" => "turkey", "japan" => "japan", "korea" => "korea",
            "taiwan" => "taiwan", _ => "china"
        };
    }

    private static string SanitizeName(string s) => Regex.Replace(s, @"[\\/:*?""<>|\s]+", "_");

    private static string GetUrlFileName(string u)
    {
        try
        {
            var n = Path.GetFileName(new Uri(u).AbsolutePath);
            return string.IsNullOrEmpty(n) ? "rom.zip" : n;
        }
        catch { return "rom.zip"; }
    }

    /// <summary>版本匹配：完全相等，或互为包含且「变体尾段」（如 VOQCNXM）一致——
    /// 防止 OS1.0.3.0.UNCCNXM 误配到 OS1.0.3.0.UNBCNXM（不同机型/地区，刷入会变砖）。</summary>
    private static bool VersionMatch(string romVer, string devVer)
    {
        var a = (romVer ?? "").Trim().ToUpperInvariant().Replace(" ", "");
        var b = (devVer ?? "").Trim().ToUpperInvariant().Replace(" ", "");
        if (a.Length == 0 || b.Length == 0) return false;
        var ta = a.Split('.')[^1];
        var tb = b.Split('.')[^1];
        if (ta.Length >= 5 && tb.Length >= 5 && !ta.Equals(tb, StringComparison.Ordinal)) return false;
        return a == b || a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal);
    }

    /// <summary>版本号数字段的绝对差之和（同变体之间挑「最接近」用）。</summary>
    private static long VersionDistance(string a, string b)
    {
        var na = Regex.Matches(a ?? "", @"\d+").Select(m => long.TryParse(m.Value, out var v) ? v : 0).ToList();
        var nb = Regex.Matches(b ?? "", @"\d+").Select(m => long.TryParse(m.Value, out var v) ? v : 0).ToList();
        long d = 0;
        for (var i = 0; i < Math.Max(na.Count, nb.Count); i++)
        {
            var x = i < na.Count ? na[i] : 0;
            var y = i < nb.Count ? nb[i] : 0;
            d += Math.Abs(x - y);
        }
        return d;
    }

    /// <summary>自动兜底选到不一致版本时的风险确认弹窗。</summary>
    private async Task<bool> ConfirmVersionMismatchAsync(string deviceVer, string pkgVer)
    {
        var dlg = new ContentDialog
        {
            Title = "未找到完全一致的卡刷包版本",
            Content = $"设备系统版本：{deviceVer}\n自动选择的卡刷包：{pkgVer}\n\n" +
                "两者版本号不完全一致。刷入不一致版本的 boot/init_boot 可能导致无法开机（需要线刷救回）。\n\n" +
                "如果当前是内测版本或刚推送的新版本，建议等站点收录后再刷。",
            PrimaryButtonText = "仍要使用该版本继续",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        var r = await dlg.ShowAsync();
        return r == ContentDialogResult.Primary;
    }

    /// <summary>自动匹配失败弹窗：让用户直接粘贴卡刷包链接继续。取消返回 null；
    /// 格式不对（非 http(s) 开头）带提示重开，不吞掉已输入的内容。</summary>
    private async Task<string?> PromptForPackageUrlAsync(string reason)
    {
        var hint = "";
        while (true)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = reason + hint, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock
            {
                Text = "可直接粘贴该版本的卡刷包链接继续（.zip 直链或下载页地址均可）：",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.75,
                Margin = new Thickness(0, 8, 0, 0)
            });
            var input = new TextBox { PlaceholderText = "https://…", Margin = new Thickness(0, 6, 0, 0) };
            panel.Children.Add(input);
            var dlg = new ContentDialog
            {
                Title = "未匹配到卡刷包版本",
                Content = panel,
                PrimaryButtonText = "用这个链接继续",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return null;
            var url = input.Text?.Trim() ?? "";
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return url;
            Logs.Log("warn", "[!] 弹窗里的链接需以 http:// 或 https:// 开头");
            hint = "\n\n[!] 上次填的链接需以 http:// 或 https:// 开头，请修改后再点「用这个链接继续」，或点「取消」中止。";
        }
    }

    /// <summary>解析本地文件/链接框（自动识别类型）：空 = 全自动；(文件, null) = 本地直通；
    /// (null, url) = 自定义链接；Valid=false = 内容无效（调用方应中止）。
    /// 判定无歧义：http(s):// 开头必是链接，其余必是本地路径——此前让用户手选类型纯属多余步骤。</summary>
    private (string? Local, string? Url, bool Valid) ResolveRootSource()
    {
        var p = RootLocalBox.Text.Trim();
        if (p.Length == 0) return (null, null, true);
        if (p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            p.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return (null, p, true);
        if (File.Exists(p)) return (p, null, true);
        // 不存在：按最可能的意图分别引导（像链接却没写协议头 / 像路径但文件没了）。
        // 缺协议头的链接形如 host/path（有 . 有 /），本地路径几乎必有 \ 或没有目录层级
        var looksLikeUrl = !p.Contains('\\', StringComparison.Ordinal)
                           && p.Contains('.', StringComparison.Ordinal) && p.Contains('/', StringComparison.Ordinal);
        RootStatusText.Text = looksLikeUrl
            ? "未识别为链接（需以 http:// 或 https:// 开头）；若是本地文件请确认路径存在"
            : "本地文件不存在；若是链接请以 http:// 或 https:// 开头";
        Logs.Log("warn", $"[!] 直通内容无效（既不是存在的本地文件也不是 http 链接）: {(p.Length > 80 ? p[..80] + "…" : p)}");
        return (null, null, false);
    }

    private async void OnOneKeyRoot(object sender, RoutedEventArgs e)
        => await StartFromSourceBoxAsync();

    private async Task StartFromSourceBoxAsync()
    {
        if (_rootBusy) return;
        var (local, url, valid) = ResolveRootSource();
        if (!valid) return;
        if (local is not null || url is not null)
        {
            // 直通框里有手动来源：开跑前弹窗确认。框里可能还留着上次的文件/链接，
            // 直接开跑会跳过在线匹配刷进去，措手不及；这里给一次反悔/忽略的机会
            var what = url is not null
                ? $"卡刷包链接：\n{(url.Length > 100 ? url[..100] + "…" : url)}"
                : $"本地文件：\n{local}";
            var dlg = new ContentDialog
            {
                Title = "使用你指定的来源？",
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = $"检测到你自行选择的来源，将跳过在线版本匹配直接使用：\n\n{what}\n\n" +
                           "用它提取 / 修补 / 刷入时，镜像与设备当前系统不一致有不开机风险。"
                },
                PrimaryButtonText = "用它继续",
                SecondaryButtonText = "忽略，走在线匹配",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot
            };
            var r = await dlg.ShowAsync();
            if (r == ContentDialogResult.None) return; // 取消：什么都不做
            if (r == ContentDialogResult.Secondary)
            {
                RootLocalBox.Text = "";
                Logs.Log("info", "[*] 已忽略直通框里的手动来源，走在线匹配");
                local = null;
                url = null;
            }
            else
            {
                Logs.Log("info", url is not null ? "[*] 确认使用自定义链接直通" : $"[*] 确认使用本地文件直通: {local}");
            }
        }
        await RunOneKeyRootAsync(local, url);
    }

    private void OnCancelRoot(object sender, RoutedEventArgs e) => _rootCts?.Cancel();

    private async void OnPickRootLocal(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择卡刷包 zip 或未修补 img", new[] { ".zip", ".img" }).PickSingleFileAsync();
        if (file is null) return;
        RootLocalBox.Text = file.Path;
        // 只填框不代跑：开始必须由用户点——选完文件直接开跑让人措手不及
        Logs.Log("info", $"[*] 本地文件已选择: {file.Path}，等「开始一键 Root」");
        RootStatusText.Text = $"已选择 {Path.GetFileName(file.Path)}，点「开始一键 Root」开始";
    }

    private void OnRootProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        var tag = (RootProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "magisk";
        var isKsu = tag is "kernelsu" or "sukisu" or "resukisu";
        RootKmiPanel.Visibility = isKsu ? Visibility.Visible : Visibility.Collapsed;
        // KMI 隐藏时 root 方案框占满整行，不留半边空位
        Grid.SetColumnSpan(RootProviderPanel, isKsu ? 1 : 2);
        RootAdbRootToggle.Visibility = isKsu ? Visibility.Visible : Visibility.Collapsed;
        RootAdbDebugToggle.Visibility = isKsu ? Visibility.Visible : Visibility.Collapsed;
        RootSkeyPanel.Visibility = tag == "apatch" ? Visibility.Visible : Visibility.Collapsed;
        // 本地 Magisk APK 选项仅 Magisk 家族显示；切走再切回，已选的 APK 保留
        RootMagiskApkPanel.Visibility = IsMagiskFamilyProvider(tag) ? Visibility.Visible : Visibility.Collapsed;
        RootProviderDesc.Text = tag switch
        {
            "kernelsu" or "sukisu" or "resukisu" =>
                "LKM 系方案：官方 ksud 修补 init_boot/boot 注入内核模块。KMI 在第 1 步读设备信息时直接从设备内核读取（adb uname -r，最准）并显示在上方设备信息里；只有自定义内核解析不出时才需手动选择。keepVerity/keepForceEncrypt 对本方案不生效。",
            "apatch" =>
                "内核级方案：kptools 把 kpimg 注入 boot 分区的内核——APatch 一律修补 boot（不是 init_boot）。superkey 刷入后无法更改，请牢记。",
            _ => "官方 boot_patch.sh 脚本修补。修补选项（保留 dm-verity / 强加密）与 Magisk 应用默认一致。"
        };
    }

    /// <summary>一键 Root 主流程。localFile=本地 zip/img 直通；customUrl=自定义卡刷包链接（跳过在线匹配）；
    /// 两者都空走在线匹配 + 免下载提取。</summary>
    private async Task RunOneKeyRootAsync(string? localFile, string? customUrl)
    {
        if (_rootBusy) return;
        var adb = AndroidTools.ToolPath("adb.exe");
        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (adb is null) { Logs.Log("err", "[-] 未找到 adb.exe"); return; }
        if (fb is null) { Logs.Log("err", "[-] 未找到 fastboot.exe"); return; }
        var serial = MainWindow.SelectedSerial;
        if (string.IsNullOrEmpty(serial))
        {
            RootStatusText.Text = "请先连接设备并在顶部选择（需要 adb 在线）";
            Logs.Log("warn", "[!] 一键 Root 需要 adb 设备在线（读取设备信息 / 重启进 fastboot）");
            return;
        }

        _rootCts?.Cancel();
        _rootCts?.Dispose();
        _rootCts = new CancellationTokenSource();
        var ct = _rootCts.Token;

        _rootBusy = true;
        RootStartBtn.IsEnabled = false;
        RootCancelBtn.Visibility = Visibility.Visible;
        RootProgress.Value = 0;
        RootProgress.Visibility = Visibility.Collapsed;
        RootProgressText.Visibility = Visibility.Collapsed;
        RootStatusText.Text = "进行中…";
        Logs.Clear();
        ResetRootSteps();
        _rootKmi = null;
        _rootKmiExact = false;

        try
        {
            // ---------- 1) 读取设备信息 ----------
            SetRootStep(0, "run");
            Logs.Log("info", $"[*] 一键 Root：读取设备信息（{serial}）…");
            try { EncryptedLogger.Log("INFO", "Root-一键", $"serial={serial}, local={localFile}, customUrl={customUrl}"); } catch { }
            var props = await ReadPropsAsync(adb, serial, ct);
            var device = G(props, "ro.product.device");
            var model = G(props, "ro.product.model");
            var marketName = G(props, "ro.product.marketname");
            var osIncr = G(props, "ro.mi.os.version.incremental");
            var buildIncr = G(props, "ro.build.version.incremental");
            var androidVer = G(props, "ro.build.version.release");
            var firstApiStr = G(props, "ro.product.first_api_level");
            var hwc = G(props, "ro.boot.hwc");
            var osRegion = G(props, "ro.mi.os.region");
            var flashLocked = G(props, "ro.boot.flash.locked");
            var vbState = G(props, "ro.boot.vbmeta.device_state");
            var slotSuffix = G(props, "ro.boot.slot_suffix");
            _ = int.TryParse(firstApiStr, out var firstApi);

            var version = osIncr.Length > 0 ? osIncr : buildIncr;
            var region = MapRegion(hwc, osRegion);
            var blUnlocked = flashLocked == "0" || vbState == "unlocked"
                ? true
                : flashLocked == "1" || vbState == "locked" ? false : (bool?)null;
            var blDetail = $"flash.locked={flashLocked}, vbmeta={vbState}";

            // 属性可能被隐藏环境伪造成「已锁」（resetprop 改 ro.boot.* 是环境隐藏的常规操作），说已锁就用
            // 内核启动参数复核——cmdline/bootconfig 运行中的系统改不了；复核不出（null）也不提前拦，
            // 放行走完流程，刷入前的 fastboot getvar unlocked 终审（步骤 6）才是最后裁判
            if (blUnlocked == false)
            {
                var kernelBl = await AndroidTools.CrossCheckBlFromBootParamsAsync(adb, serial, ct);
                if (kernelBl == true)
                {
                    blUnlocked = true;
                    blDetail += ", kernel=unlocked";
                    Logs.Log("warn", "[!] 属性显示 BL 已锁，但内核启动参数是解锁状态——疑似隐藏环境伪造属性，放行（刷入前 fastboot 仍会终审）");
                    try { EncryptedLogger.Log("WARN", "Root-一键", "ro.boot.* says locked but kernel params say unlocked"); } catch { }
                }
                else if (kernelBl is null)
                {
                    blUnlocked = null;
                    blDetail += ", kernel=?";
                    Logs.Log("warn", "[!] 属性显示 BL 已锁，内核参数里没有 BL 键、无法交叉复核——不提前拦截，刷入前 fastboot getvar 终审");
                }
                else
                {
                    blDetail += ", kernel=locked";
                }
            }
            _rootDev = new RootDeviceInfo(serial, device, model, marketName, version, androidVer, firstApi,
                region, blUnlocked, blDetail, slotSuffix);

            if (device.Length == 0)
            {
                SetRootStep(0, "fail");
                RootStatusText.Text = "读取设备信息失败（设备未授权或未连好）";
                Logs.Log("err", "[-] getprop 没读到 ro.product.device——检查设备授权弹窗");
                return;
            }
            if (blUnlocked == false)
            {
                SetRootStep(0, "fail");
                RootStatusText.Text = "Bootloader 未解锁——无法刷入";
                Logs.Log("err", "[-] BL 未解锁。请先：开发者选项 → 设备解锁状态 → 绑定账号和权限，再在电脑上用小米官方 Mi Unlock 工具解锁（有等待期）");
                try { EncryptedLogger.Log("WARN", "Root-一键", "BL locked, abort"); } catch { }
                await ShowRootBlockDialogAsync("Bootloader 未解锁",
                    "设备检测到 BL 处于锁定状态，无法刷入任何 boot 镜像。\n\n" +
                    "解锁步骤：\n" +
                    "① 手机：设置 → 更多设置 → 开发者选项 → 设备解锁状态 → 绑定账号和权限（需登录小米账号）\n" +
                    "② 电脑：安装小米官方 Mi Unlock 解锁工具，登录同一账号申请解锁（有等待期）\n" +
                    "③ 解锁成功后回到本页重新点「开始一键 Root」\n\n" +
                    "注：解锁会清除手机全部数据，请提前备份。");
                return;
            }

            // 目标分区：出厂 Android 13+（first_api_level ≥ 33）→ init_boot；老设备 → boot；读不到 → 提取后按镜像头判定
            // APatch 例外：它修补的是内核（恒为 boot 分区），KSU 系/Magisk 出厂 13+ 用 init_boot
            var rootProvider = (RootProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "magisk";
            var targetPart = rootProvider == "apatch" ? "boot"
                : firstApi >= 33 ? "init_boot"
                : firstApi is > 0 and < 33 ? "boot"
                : "";

            // KSU 系方案：第 1 步就把 KMI 从设备内核直读出来（此刻一定在 adb，最准），显示在设备信息里
            string? kmiLive = null;
            var kmiLiveExact = false;
            if (rootProvider is "kernelsu" or "sukisu" or "resukisu")
            {
                var unameLines = await AndroidTools.RunToolLines(adb, $"-s {serial} shell uname -r", ct, TimeSpan.FromSeconds(8));
                var uname = unameLines.FirstOrDefault()?.Trim() ?? "";
                kmiLive = AndroidTools.KmiFromUname(uname, out kmiLiveExact);
                _rootKmi = kmiLive;
                _rootKmiExact = kmiLiveExact;
                if (kmiLive is not null)
                {
                    Logs.Log(kmiLiveExact ? "info" : "warn", kmiLiveExact
                        ? $"[*] 设备内核直读 (uname -r = {uname}) → KMI {kmiLive}"
                        : $"[!] 内核 {uname} 不带 -androidNN- 标识（自定义内核？），推断 KMI {kmiLive}——请在 KMI 框确认");
                }
            }

            var dev = _rootDev;
            var isKsu = rootProvider is "kernelsu" or "sukisu" or "resukisu";
            _queue.TryEnqueue(() =>
            {
                RootInfoText.Text =
                    $"设备   : {(dev!.MarketName.Length > 0 ? dev.MarketName : dev.Model)}（{dev.Device}）\n" +
                    $"系统   : {(dev.Version.Length > 0 ? dev.Version : "未知")}（Android {dev.AndroidVer}）\n" +
                    $"地区   : {dev.Region}    first_api_level: {dev.FirstApi}\n" +
                    $"BL 锁  : {(dev.BlUnlocked == true ? "已解锁" : "未知（刷入前以 fastboot 校验为准）")}（{dev.BlDetail}）\n" +
                    $"槽位   : {(dev.Slot.Length > 0 ? dev.Slot : "-")}    目标分区: {(targetPart.Length > 0 ? targetPart : "提取后按镜像头判定")}" +
                    (isKsu
                        ? $"\nKMI    : {(kmiLive is null ? "未检测到（可手动选择）" : kmiLive + (kmiLiveExact ? "" : "（推断值，请确认）"))}"
                        : "");
            });

            // 直读成功时把 KMI 框预选成具体值（用户仍可改）
            if (kmiLive is not null && kmiLiveExact)
            {
                _queue.TryEnqueue(() =>
                {
                    for (var i = 1; i < RootKmiBox.Items.Count; i++)
                        if ((RootKmiBox.Items[i] as ComboBoxItem)?.Tag as string == kmiLive)
                        {
                            RootKmiBox.SelectedIndex = i;
                            break;
                        }
                });
            }
            SetRootStep(0, "ok");

            string imageFile;
            var usedVersion = version;
            var outDir = Path.Combine(TaoCatPaths.PatchDir(), "一键Root",
                SanitizeName(device + "_" + (localFile is null ? version : "local")));
            var selectedParts = new List<string>();

            if (localFile is not null && localFile.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
            {
                // 本地 img：跳过版本匹配与提取
                imageFile = localFile;
                SetRootStep(1, "skip");
                SetRootStep(2, "skip");
                Logs.Log("info", $"[*] 使用本地镜像: {imageFile}");
                if (targetPart.Length == 0)
                {
                    var det = AndroidTools.DetectPartition(imageFile);
                    targetPart = det?.Partition ?? "init_boot";
                    Logs.Log("info", $"[*] 按镜像头判定分区: {targetPart}（{det?.Reason}）");
                }
            }
            else
            {
                // ---------- 2) 版本匹配 / 3) 提取 ----------
                List<string>? availableParts;
                if (localFile is not null)
                {
                    // 本地卡刷包 zip
                    SetRootStep(1, "skip");
                    SetRootStep(2, "run");
                    RootStatusText.Text = "从本地卡刷包列出分区…";
                    availableParts = (await FirmwareExtractor.ListPayloadAsync(localFile, RootLog, ct))
                        .Select(p => p.Name).ToList();
                }
                else
                {
                    string? sourceUrl;
                    RomVersion? rv;
                    if (customUrl is not null)
                    {
                        // 自定义卡刷包链接：跳过在线版本匹配（链接即版本）
                        SetRootStep(1, "skip");
                        Logs.Log("info", $"[*] 使用自定义卡刷包链接: {customUrl}");
                        try { EncryptedLogger.Log("INFO", "Root-一键", $"customUrl={customUrl}"); } catch { }
                        sourceUrl = customUrl;
                        rv = null;
                    }
                    else
                    {
                        SetRootStep(1, "run");
                        rv = null; // 版本下拉已移除：总是自动匹配，匹配不上弹窗填链接
                        string? manualUrl = null;
                        if (rv is null)
                        {
                            var (candidates, selected) = await XiaomiSearch.QuickSearchAsync(device, region, "recovery",
                                m => Logs.Log("info", m), ct);
                            if (candidates.Count == 0 && marketName.Length > 0)
                                (candidates, selected) = await XiaomiSearch.QuickSearchAsync(marketName, region, "recovery",
                                    m => Logs.Log("info", m), ct);
                            if (selected.Length == 0)
                            {
                                // 机型未收录 → 弹窗让用户直接粘贴卡刷包链接，不再干等失败
                                manualUrl = await PromptForPackageUrlAsync(
                                    $"在版本索引里找不到机型 {device}（{region}），可能未收录。");
                                if (manualUrl is null)
                                {
                                    SetRootStep(1, "fail");
                                    RootStatusText.Text = "未匹配到机型——确认设备代号后重试，或用下方本地文件直通";
                                    Logs.Log("err", $"[-] 在 xiaomirom.com 索引里找不到 {device}（{region}）");
                                    return;
                                }
                                Logs.Log("warn", $"[!] 机型未收录，改用提供的链接: {manualUrl}");
                            }
                            else
                            {
                                Logs.Log("info", $"[*] 机型: {selected}（候选 {candidates.Count} 个）");
                                _rootVersions = await XiaomiSearch.GetVersionsAsync(selected, region, "recovery", m => Logs.Log("info", m), ct);
                                rv = _rootVersions.FirstOrDefault(v => VersionMatch(v.Version, version));
                                if (rv is null)
                                {
                                    // 自动兜底：没有完全一致的版本时，自动选同变体（同设备/地区/Android 代，尾部如 VOQCNXM
                                    // 一致）里版本号最接近的一个。版本不一致刷入有无法开机的风险，弹窗确认后才继续——不要求手选。
                                    var devTail = version.Contains('.') ? version.Split('.')[^1].ToUpperInvariant() : "";
                                    var best = devTail.Length >= 5
                                        ? _rootVersions
                                            .Where(v => v.Version.ToUpperInvariant().Contains(devTail, StringComparison.Ordinal))
                                            .OrderBy(v => VersionDistance(v.Version, version))
                                            .FirstOrDefault()
                                        : null;
                                    if (best is null)
                                    {
                                        // 同变体里也没有 → 弹窗让用户直接粘贴链接
                                        manualUrl = await PromptForPackageUrlAsync(
                                            $"版本列表（{_rootVersions.Count} 个）里没有与设备 {version} 同变体的卡刷包。");
                                        if (manualUrl is null)
                                        {
                                            SetRootStep(1, "fail");
                                            RootStatusText.Text = "没有找到匹配当前系统版本的卡刷包（内测/新版本可能尚未收录）";
                                            Logs.Log("err", $"[-] 版本列表（{_rootVersions.Count} 个）中没有与 {version} 同变体（{devTail}）的卡刷包，拒绝盲选");
                                            return;
                                        }
                                        Logs.Log("warn", $"[!] 无同变体版本，改用提供的链接: {manualUrl}");
                                    }
                                    else
                                    {
                                        if (!await ConfirmVersionMismatchAsync(version, best.Version))
                                        {
                                            SetRootStep(1, "fail");
                                            RootStatusText.Text = "已取消（版本不一致）";
                                            Logs.Log("warn", "[!] 用户取消了不一致版本的刷入");
                                            return;
                                        }
                                        rv = best;
                                        Logs.Log("warn", $"[!] 用户已确认：设备 {version} → 使用 {best.Version} 的卡刷包");
                                    }
                                }
                                else
                                {
                                    Logs.Log("ok", $"[+] 版本自动匹配: {rv.Version}");
                                }
                            }
                        }
                        if (manualUrl is not null)
                        {
                            // 用户提供的链接即版本：与自定义链接直通同语义，跳过匹配步骤
                            SetRootStep(1, "skip");
                            RootStatusText.Text = "使用提供的卡刷包链接继续…";
                            sourceUrl = manualUrl;
                            rv = null;
                        }
                        else if (rv is not null)
                        {
                            usedVersion = rv.Version;
                            sourceUrl = rv.DlUrl;
                        }
                        else
                        {
                            // 理论不可达（匹配块内失败路径均已 return）；保底保证 sourceUrl 确定赋值
                            SetRootStep(1, "fail");
                            RootStatusText.Text = "未匹配到机型——确认设备代号后重试，或用下方本地文件直通";
                            Logs.Log("err", $"[-] 版本匹配未产出结果（{device}/{region}）");
                            return;
                        }
                    }

                    SetRootStep(2, "run");
                    RootStatusText.Text = "解析镜像直链…";
                    var mirrors = await RomUrlTools.ResolveMirrorsAsync(sourceUrl, RootLog, ct, wantRecovery: true);
                    if (mirrors.Count == 0)
                    {
                        SetRootStep(2, "fail");
                        RootStatusText.Text = customUrl is not null
                            ? "自定义链接未解析到直链——请确认 .zip 直链可访问，或改填下载页地址"
                            : "未解析到卡刷包直链（见日志）";
                        return;
                    }
                    var ranked = await RemotePayloadFetcher.RankMirrorsAsync(mirrors, RootLog, ct);

                    // 只按需求拉一张（此前 boot+init_boot 都拉，白下几百 MB）：
                    // APatch 恒为 boot；KSU/Magisk 由包内容说话——包里有 init_boot 就是 13+ 底包 → init_boot，没有 → boot。
                    // 清单一律读不到时才按 first_api_level 猜首选，猜错走后面的单张重试（范围已缓存的不会重下）
                    var parts = await RemotePayloadFetcher.TryListAsync(ranked[0], RootLog, ct);
                    if (parts is null)
                    {
                        var guess = rootProvider == "apatch" ? "boot"
                            : firstApi >= 33 ? "init_boot"
                            : firstApi is > 0 and < 33 ? "boot"
                            : "init_boot"; // 13+ 是当下主流；猜错由单张重试兜底
                        if (firstApi <= 0)
                            Logs.Log("warn", "[!] 无法在线列出分区且 first_api_level 未知：先按 init_boot 提取，包里没有会自动换 boot");
                        else
                            Logs.Log("warn", $"[!] 无法在线列出分区：按 first_api_level={firstApi} 只提取 {guess}，失败会自动换另一张");
                        selectedParts = new List<string> { guess };
                    }
                    else
                    {
                        selectedParts = PickRootParts(
                            parts.Select(p => p.Name).ToHashSet(StringComparer.Ordinal), rootProvider);
                    }
                    if (selectedParts.Count == 0)
                    {
                        SetRootStep(2, "fail");
                        RootStatusText.Text = "该包里没有 boot / init_boot 分区";
                        Logs.Log("err", "[-] payload 里既没有 boot 也没有 init_boot");
                        return;
                    }

                    Directory.CreateDirectory(outDir);
                    RootStatusText.Text = "免下载提取分区数据…";
                    var cacheDir = Path.Combine(Path.GetTempPath(), "romdl");
                    Directory.CreateDirectory(cacheDir);
                    var payloadFile = await RemotePayloadFetcher.TryMaterializeAsync(
                        ranked[0], cacheDir, selectedParts, RootLog, p => RootLog($"[prog]{p}"), ct);
                    if (payloadFile is null && rootProvider != "apatch" && selectedParts.Count == 1)
                    {
                        // 只点名了一张但包里没有（清单一律读不到时的猜测落空）：换另一张再试一次。
                        // EnsureAsync 对已拉取的范围有缓存，重试只补缺的部分；仍失败才走整包回退
                        var other = selectedParts[0] == "init_boot" ? "boot" : "init_boot";
                        Logs.Log("warn", $"[!] 包里没有 {selectedParts[0]}，改试 {other}…");
                        selectedParts = new List<string> { other };
                        payloadFile = await RemotePayloadFetcher.TryMaterializeAsync(
                            ranked[0], cacheDir, selectedParts, RootLog, p => RootLog($"[prog]{p}"), ct);
                    }
                    if (payloadFile is null)
                    {
                        Logs.Log("warn", "[!] 免下载提取失败，回退：下载整包（4-6GB，请耐心等待）…");
                        var dest = Path.Combine(outDir, GetUrlFileName(ranked[0]));
                        // 引擎完成才落正式名：已存在的成品即完整，直接复用不重下
                        if (File.Exists(dest))
                        {
                            Logs.Log("info", $"[*] 已存在完整文件，直接复用: {dest}");
                            payloadFile = dest;
                        }
                        else if (SkipDlManagerCheck.IsChecked == true)
                        {
                            // 跳过下载管理器：直连下载整包（不进任务列表，进度走 Root 进度条）
                            Logs.Log("info", "[*] 已勾选跳过下载管理器：直连下载…");
                            foreach (var m in ranked)
                            {
                                if (await DownloadDirectAsync(m, dest, RootLog, ct)) { payloadFile = dest; break; }
                                Logs.Log("warn", $"[!] 该镜像失败，换下一个：{m}");
                            }
                        }
                        else
                        {
                            foreach (var m in ranked)
                            {
                                var (tk, okDl) = await DownloadManager.AddAndWatchAsync(
                                    m, _queue, outDir, GetUrlFileName(ranked[0]), RootDlTick, ct);
                                if (okDl && tk is not null) { payloadFile = tk.DestPath; break; }
                                Logs.Log("warn", $"[!] 该镜像失败，换下一个：{m}");
                            }
                        }
                        if (payloadFile is null) { SetRootStep(2, "fail"); RootStatusText.Text = "下载失败（见日志）"; return; }
                    }

                    localFile = payloadFile;
                    availableParts = null; // 用 selectedParts（已按远端清单求交）
                }

                if (availableParts is not null)
                {
                    // 本地包的清单是全量可信的，同样按需求只提一张
                    selectedParts = PickRootParts(availableParts.ToHashSet(StringComparer.Ordinal), rootProvider);
                    if (selectedParts.Count == 0)
                    {
                        SetRootStep(2, "fail");
                        RootStatusText.Text = "该包里没有 boot / init_boot 分区";
                        return;
                    }
                }

                var okEx = await FirmwareExtractor.ExtractPayloadAsync(localFile!, selectedParts, outDir, RootLog, ct);
                if (!okEx)
                {
                    SetRootStep(2, "fail");
                    RootStatusText.Text = "提取失败（见日志）";
                    return;
                }

                string img;
                if (targetPart.Length > 0 && File.Exists(Path.Combine(outDir, targetPart + ".img")))
                {
                    img = Path.Combine(outDir, targetPart + ".img");
                }
                else
                {
                    var ib = Path.Combine(outDir, "init_boot.img");
                    var bb = Path.Combine(outDir, "boot.img");
                    img = File.Exists(ib) ? ib : File.Exists(bb) ? bb : "";
                    if (img.Length == 0)
                    {
                        SetRootStep(2, "fail");
                        RootStatusText.Text = $"提取完成但没找到 {targetPart}/boot/init_boot 镜像";
                        Logs.Log("err", $"[-] 输出目录: {outDir}");
                        return;
                    }
                    if (targetPart.Length == 0)
                    {
                        var det = AndroidTools.DetectPartition(img);
                        targetPart = det?.Partition ?? (File.Exists(ib) ? "init_boot" : "boot");
                        Logs.Log("info", $"[*] 按镜像头判定分区: {targetPart}（{det?.Reason}）");
                    }
                }
                imageFile = img;
                // 按需求只留用上的那张：提取中落选的镜像不留在输出目录占磁盘
                foreach (var p in selectedParts)
                {
                    if (p == targetPart) continue;
                    var unused = Path.Combine(outDir, p + ".img");
                    try { if (File.Exists(unused)) File.Delete(unused); } catch { }
                }
                SetRootStep(2, "ok");
                Logs.Log("ok", $"[+] 提取完成: {imageFile}");
                _queue.TryEnqueue(() =>
                {
                    RootInfoText.Text = RootInfoText.Text.Replace("提取后按镜像头判定", targetPart);
                });
            }

            // ---------- 4) 修补 boot 镜像 ----------
            SetRootStep(3, "run");
            RootStatusText.Text = "修补中…";
            Logs.Log("info", $"[*] 修补目标分区: {targetPart}，方案: {rootProvider}");
            string? patched;
            if (rootProvider is "kernelsu" or "sukisu" or "resukisu")
            {
                // LKM 系：KMI 必须正确（错了 LKM 加载不上）。
                // 优先级：用户手选 > 第 1 步直读的内核版本 > 此刻现读 uname -r。
                var kmi = (RootKmiBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
                if (kmi.Length == 0)
                {
                    if (_rootKmi is not null && _rootKmiExact)
                    {
                        kmi = _rootKmi;
                        Logs.Log("info", $"[*] 使用第 1 步直读的设备内核 KMI: {kmi}");
                    }
                    else
                    {
                        var unameLines = await AndroidTools.RunToolLines(adb, $"-s {serial} shell uname -r", ct, TimeSpan.FromSeconds(8));
                        var uname = unameLines.FirstOrDefault()?.Trim() ?? "";
                        var kmiAuto = AndroidTools.KmiFromUname(uname, out var exact);
                        if (kmiAuto is null || !exact)
                        {
                            SetRootStep(3, "fail");
                            RootStatusText.Text = $"无法精确确定 KMI（uname -r = {uname}）——请在 KMI 框手动选择后重试，或改用 Magisk";
                            Logs.Log("err", $"[-] 内核版本 {uname} 解析不出精确 KMI（自定义内核？），KMI 选错的 LKM 会加载失败");
                            return;
                        }
                        kmi = kmiAuto;
                        Logs.Log("info", $"[*] 从设备内核直读 (uname -r = {uname}) → KMI {kmi}");
                    }
                }
                else
                {
                    Logs.Log("info", $"[*] 使用手动选择的 KMI: {kmi}");
                }
                // 手选与设备直读矛盾时必须弹窗确认：KMI 错了修补照样 exit 0、刷入也"成功"，
                // 重启后只是静默没有 root——只有这里能拦住「刷完才发现不生效」
                // （2026-10-13 实证：下拉框停在 android14-5.15，6.1 内核设备刷入后 su 丢失）
                if (kmi.Length > 0 && _rootKmiExact && _rootKmi is not null &&
                    !string.Equals(kmi, _rootKmi, StringComparison.Ordinal))
                {
                    var manualKmi = kmi;
                    var kmiDlg = new ContentDialog
                    {
                        Title = "KMI 与当前设备不符",
                        Content = new TextBlock
                        {
                            TextWrapping = TextWrapping.Wrap,
                            Text = $"设备内核直读 KMI = {_rootKmi}（uname -r 精确匹配），你手选的是 {manualKmi}。\n\n" +
                                   "KMI 不匹配的 LKM 刷入后加载不了：修补、刷入都会显示成功，但重启后完全没有 root。\n\n" +
                                   "只有镜像不属于这台设备、或你确知需要别的 KMI 时，才应该坚持手选值。"
                        },
                        PrimaryButtonText = $"改用 {_rootKmi}",
                        SecondaryButtonText = $"坚持 {manualKmi}",
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = Content.XamlRoot
                    };
                    var kmiR = await kmiDlg.ShowAsync();
                    if (kmiR != ContentDialogResult.Secondary)
                    {
                        kmi = _rootKmi;
                        Logs.Log("warn", $"[!] 手选 KMI {manualKmi} 与设备直读 {_rootKmi} 不符，已改用直读值");
                        try { EncryptedLogger.Log("WARN", "Root-KMI", $"manual={manualKmi} detected={_rootKmi} exact=true, using detected"); } catch { }
                        // 下拉框同步成选定值，避免下次运行又被旧手选值带偏
                        _queue.TryEnqueue(() =>
                        {
                            for (var i = 1; i < RootKmiBox.Items.Count; i++)
                                if ((RootKmiBox.Items[i] as ComboBoxItem)?.Tag as string == _rootKmi)
                                {
                                    RootKmiBox.SelectedIndex = i;
                                    break;
                                }
                        });
                    }
                    else
                    {
                        try { EncryptedLogger.Log("WARN", "Root-KMI", $"manual={manualKmi} detected={_rootKmi} exact=true, user insisted manual"); } catch { }
                    }
                }
                patched = await RunKsudBootPatchCoreAsync(rootProvider, imageFile, kmi, outDir, ct, _rootAdbRoot, _rootAdbDebug);
                try { EncryptedLogger.Log("INFO", "Root-一键修补", $"provider={rootProvider}, kmi={kmi}, adbRoot={_rootAdbRoot}, adbDebug={_rootAdbDebug}, out={patched}"); } catch { }
            }
            else if (rootProvider == "apatch")
            {
                if (targetPart != "boot")
                {
                    SetRootStep(3, "fail");
                    RootStatusText.Text = "APatch 需要修补 boot.img（内核所在分区）——当前拿到的是 " + targetPart;
                    Logs.Log("err", "[-] APatch 走 kptools 修补内核，请提供/提取 boot 分区镜像");
                    return;
                }
                var skey = RootSkeyBox.Password ?? "";
                if (skey.Length < 8)
                {
                    SetRootStep(3, "fail");
                    RootStatusText.Text = "APatch 需要 ≥8 位 superkey（并请牢记）";
                    return;
                }
                patched = await RunApatchPatchCoreAsync(imageFile, skey, outDir, ct);
                try { EncryptedLogger.Log("INFO", "Root-一键修补", $"provider=apatch, out={patched}"); } catch { }
            }
            else
            {
                string? customDir = null;
                try
                {
                    if (_rootCustomMagiskApk is not null)
                    {
                        RootLog($"[*] 使用本地 APK: {_rootCustomMagiskApk}");
                        customDir = MagiskBootPatcher.ExtractApkAssets(_rootCustomMagiskApk, RootLog);
                    }
                    var result = await MagiskBootPatcher.PatchAsync(imageFile, outDir, rootProvider,
                        keepVerity: RootKeepVerity.IsOn,
                        keepForceEncrypt: RootKeepForceEncrypt.IsOn,
                        forceAdbRoot: false, forceAdbDebug: false,
                        log: RootLog, ct,
                        customSourceDir: customDir);
                    try { EncryptedLogger.Log("INFO", "Root-一键修补", $"ok={result.Ok}, out={result.OutputPath}"); } catch { }
                    if (!result.Ok || result.OutputPath is null)
                    {
                        SetRootStep(3, "fail");
                        RootStatusText.Text = "修补失败（见日志）";
                        Logs.Log("err", $"[-] {result.Message}");
                        return;
                    }
                    patched = result.OutputPath;
                }
                finally
                {
                    if (customDir is not null) { try { Directory.Delete(customDir, true); } catch { } }
                }
            }
            if (patched is null)
            {
                SetRootStep(3, "fail");
                RootStatusText.Text = "修补失败（见日志）";
                return;
            }
            Logs.Log("ok", $"[+] 修补完成: {patched}");
            SetRootStep(3, "ok");

            // ---------- 4) 重启进 Fastboot ----------
            SetRootStep(4, "run");
            RootStatusText.Text = "重启进入 Fastboot…";
            Logs.Log("info", "[*] adb reboot bootloader …");
            await AndroidTools.RunToolLines(adb, $"-s {serial} reboot bootloader", ct, TimeSpan.FromSeconds(20));
            string? fbSerial = null;
            for (var i = 0; i < 60; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(1000, ct);
                var devs = await AndroidTools.RunToolLines(fb, "devices", ct, TimeSpan.FromSeconds(10), logCmd: false);
                var l = devs.FirstOrDefault(x => x.Contains('\t'));
                if (l is not null) { fbSerial = l.Split('\t')[0].Trim(); break; }
            }
            if (fbSerial is null)
            {
                SetRootStep(4, "fail");
                RootStatusText.Text = "60 秒内未检测到 fastboot 设备——检查手机屏幕后可重试，或手动刷入";
                Logs.Log("err", "[-] 未等到 fastboot 设备（若手机停在授权界面请确认）");
                return;
            }
            Logs.Log("ok", $"[+] fastboot 设备: {fbSerial}");
            SetRootStep(4, "ok");

            // ---------- 5) 校验 BL + 刷入 ----------
            SetRootStep(5, "run");
            var unl = await AndroidTools.RunToolLines(fb, $"-s {fbSerial} getvar unlocked", ct, TimeSpan.FromSeconds(15));
            foreach (var l in unl) Logs.Log("info", $"[getvar] {l}");
            if (!unl.Any(l => l.Contains("unlocked: yes", StringComparison.OrdinalIgnoreCase)))
            {
                SetRootStep(5, "fail");
                var unlLine = unl.FirstOrDefault(l => l.Contains("unlocked", StringComparison.OrdinalIgnoreCase)) ?? "unlocked: ?（未读到）";
                RootStatusText.Text = "刷入被拦下：Bootloader 未解锁（fastboot 校验）";
                Logs.Log("err", $"[-] fastboot 校验未通过（{unlLine}），拒绝刷入");
                try { EncryptedLogger.Log("WARN", "Root-一键", $"flash blocked, {unlLine}"); } catch { }
                await ShowRootBlockDialogAsync("无法刷入：Bootloader 未解锁",
                    $"fastboot 校验结果：{unlLine}\n\n" +
                    "Bootloader 未解锁时刷入会被拒绝（对设备无损害）。\n\n" +
                    "解锁步骤：\n" +
                    "① 手机：设置 → 更多设置 → 开发者选项 → 设备解锁状态 → 绑定账号和权限（需登录小米账号）\n" +
                    "② 电脑：安装小米官方 Mi Unlock 解锁工具，登录同一账号申请解锁（有等待期）\n" +
                    "③ 解锁成功后重新执行一键 Root（修补好的镜像还在，重跑会直接复用）\n\n" +
                    "注：解锁会清除手机全部数据，请提前备份。",
                    fbSerial, offerReboot: true);
                return;
            }
            RootStatusText.Text = $"刷入 {targetPart}…";
            Logs.Log("warn", $"[!] fastboot flash {targetPart} \"{patched}\"");
            try { EncryptedLogger.Log("INFO", "Root-一键刷入", $"part={targetPart}, img={patched}"); } catch { }
            List<string> flashLines;
            try
            {
                flashLines = await AndroidTools.RunToolLines(fb,
                    $"-s {fbSerial} flash {targetPart} \"{patched}\"", ct, TimeSpan.FromSeconds(300));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SetRootStep(5, "fail");
                var desc = ErrorText.Describe(ex);
                RootStatusText.Text = $"刷入异常: {desc}";
                Logs.Log("err", $"[-] fastboot 执行异常: {desc}");
                try { EncryptedLogger.Log("ERROR", "Root-一键刷入", ex.ToString()); } catch { }
                await ShowRootBlockDialogAsync("刷入异常",
                    $"分区: {targetPart}\n错误: {desc}\n\n" +
                    "常见原因：\n" +
                    "• 数据线/USB 口不稳或驱动异常——换线换口重试\n" +
                    "• 设备中途掉出 fastboot（看手机屏幕是否还停留在 fastboot 界面）\n" +
                    "• fastboot.exe 被安全软件拦截\n\n" +
                    "完整输出见下方日志。修补好的镜像已保留，处理后重新点「开始一键 Root」即可。",
                    fbSerial, offerReboot: true);
                return;
            }
            foreach (var l in flashLines) Logs.Log("info", l);
            var bad = flashLines.Any(l => l.Contains("FAILED", StringComparison.OrdinalIgnoreCase) || l.Contains("error", StringComparison.OrdinalIgnoreCase));
            var okay = flashLines.Any(l => l.Contains("OKAY", StringComparison.OrdinalIgnoreCase));
            if (bad || !okay)
            {
                SetRootStep(5, "fail");
                var errLine = flashLines.FirstOrDefault(l =>
                    l.Contains("FAILED", StringComparison.OrdinalIgnoreCase) || l.Contains("error", StringComparison.OrdinalIgnoreCase))
                    ?? "未检测到 OKAY（fastboot 无响应？）";
                RootStatusText.Text = $"刷入 {targetPart} 失败（见弹窗/日志）";
                Logs.Log("err", $"[-] 刷入失败: {errLine}");
                try { EncryptedLogger.Log("ERROR", "Root-一键刷入", errLine); } catch { }
                await ShowRootBlockDialogAsync("刷入失败",
                    $"分区: {targetPart}\n错误: {errLine}\n\n" +
                    "常见原因：\n" +
                    "• 数据线/USB 口不稳——换线换口后重新点「开始一键 Root」\n" +
                    "• 设备中途掉出 fastboot（看手机屏幕是否还停留在 fastboot 界面）\n" +
                    "• 镜像与当前系统版本不匹配（确认设备信息里的版本号一致）\n" +
                    "• 厂商反降级保护（anti-rollback）：镜像版本低于设备允许的最低版本\n\n" +
                    "完整输出见下方日志。修补好的镜像已保留。",
                    fbSerial, offerReboot: true);
                return;
            }
            Logs.Log("ok", $"[+] {targetPart} 刷入完成");
            SetRootStep(5, "ok");

            // ---------- 6) 重启 ----------
            SetRootStep(6, "run");
            await AndroidTools.RunToolLines(fb, $"-s {fbSerial} reboot", ct, TimeSpan.FromSeconds(20));
            SetRootStep(6, "ok");

            // ---------- 7) 安装管理器（挪到最后）----------
            // 刷入已落定，安装失败/超时不再影响结果。设备重启进系统要几分钟（首开机优化属正常），
            // 轮询 sys.boot_completed 等系统就绪后再 adb install；「跳过下载管理器」勾选时此步直接跳过
            SetRootStep(7, "run");
            RootStatusText.Text = "等待设备开机进系统（首开机优化可能要几分钟，请保持 USB 连接）…";
            Logs.Log("info", "[*] 等待设备完成开机（轮询 sys.boot_completed，最长 10 分钟）…");
            var bootReady = false;
            for (var i = 0; i < 120; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(5000, ct);
                try
                {
                    var boot = await AndroidTools.RunToolLines(adb, $"-s {serial} getprop sys.boot_completed",
                        ct, TimeSpan.FromSeconds(10), logCmd: false);
                    if (boot.Any(l => l.Trim() == "1")) { bootReady = true; break; }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* 重启途中 device not found / offline 属正常，继续轮询 */ }
            }
            var mgrOk = false;
            if (bootReady)
            {
                Logs.Log("ok", "[+] 设备已进系统，安装管理器…");
                mgrOk = await InstallManagerForOneClickAsync(rootProvider, adb, serial, ct);
            }
            else
            {
                Logs.Log("warn", "[!] 10 分钟内未等到设备进系统（或 adb 未授权）——跳过自动安装管理器，不影响已完成的刷入");
            }
            SetRootStep(7, mgrOk ? "ok" : "skip");
            RootStatusText.Text = mgrOk
                ? "完成！root 管理器已装好，打开管理器应用按提示完成安装即可 Root"
                : "完成！进桌面后可用「获取管理器」手动安装，打开管理器按提示完成即可 Root";
            Logs.Log("ok", "[+] 一键 Root 流程完成。首次开机会有几分钟系统优化，属正常现象");
            try { EncryptedLogger.Log("INFO", "Root-一键结果", $"ok=true, part={targetPart}, ver={usedVersion}, mgrOk={mgrOk}"); } catch { }
        }
        catch (OperationCanceledException)
        {
            RootStatusText.Text = "已取消";
            Logs.Log("warn", "[!] 已取消（已下载/提取/修补的文件会保留）");
            try { EncryptedLogger.Log("WARN", "Root-一键", "用户取消"); } catch { }
            MarkRunningStepsFailed();
        }
        catch (Exception ex)
        {
            RootStatusText.Text = $"错误: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] {ErrorText.Describe(ex)}");
            try { EncryptedLogger.Log("ERROR", "Root-一键", ex.ToString()); } catch { }
            MarkRunningStepsFailed();
        }
        finally
        {
            _rootBusy = false;
            RootStartBtn.IsEnabled = true;
            RootCancelBtn.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>一键 Root 流程中途的阻断弹窗（全自动流程卡住时必须弹窗告知，不能只写日志）。
    /// offerReboot=true 时提供「重启回系统」按钮（刷入被拒/失败时设备还停在 fastboot，可直接回系统）。</summary>
    private async Task ShowRootBlockDialogAsync(string title, string message, string? fbSerial = null, bool offerReboot = false)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "我知道了",
            XamlRoot = XamlRoot
        };
        if (offerReboot && !string.IsNullOrEmpty(fbSerial))
        {
            dlg.PrimaryButtonText = "重启回系统";
            dlg.PrimaryButtonClick += async (_, _) =>
            {
                try
                {
                    var fb = AndroidTools.ToolPath("fastboot.exe");
                    if (fb is not null)
                        await AndroidTools.RunToolLines(fb, $"-s {fbSerial} reboot", default, TimeSpan.FromSeconds(15));
                }
                catch { }
            };
        }
        try { await dlg.ShowAsync(); } catch { }
    }

    /// <summary>一次性读全 getprop 并解析为字典（[key]: [value] 格式）。</summary>
    private async Task<Dictionary<string, string>> ReadPropsAsync(string adb, string serial, CancellationToken ct)
    {
        var lines = await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop", ct, TimeSpan.FromSeconds(20));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var l in lines)
        {
            var m = Regex.Match(l, @"^\[([^\]]+)\]:\s*\[(.*)\]$");
            if (m.Success) map[m.Groups[1].Value] = m.Groups[2].Value;
        }
        return map;
    }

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

    private bool _moduleInstalling;

    /// <summary>手动粘贴 zip 路径也要能点安装——之前只有「浏览…」选完才启用按钮。</summary>
    private void OnModuleBoxChanged(object sender, TextChangedEventArgs e)
    {
        if (ModuleInstallBtn is null) return; // InitializeComponent 期间 TextChanged 可能先于按钮存在
        ModuleInstallBtn.IsEnabled = !_moduleInstalling && !string.IsNullOrWhiteSpace(ModuleBox.Text);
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

        _moduleInstalling = true;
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
            try { EncryptedLogger.Log("INFO", "模块安装", $"开始, zip={zipPath}, serial={serial}"); } catch { }

            // 检测 root
            var suLines = await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"id"), timeout: TimeSpan.FromSeconds(8));
            var hasRoot = suLines.Any(l =>
                l.Contains("uid=0", StringComparison.OrdinalIgnoreCase) ||
                (l.Contains("uid=", StringComparison.OrdinalIgnoreCase) && l.Contains("root", StringComparison.OrdinalIgnoreCase)));
            if (!hasRoot)
            {
                ModuleStatusText.Text = "设备未 root，无法安装模块";
                Logs.Log("err", "[-] 设备未检测到 root（su），模块安装需要 root 权限");
                try { EncryptedLogger.Log("ERROR", "模块安装", $"设备未root, su检测={string.Join(" | ", suLines)}"); } catch { }
                return;
            }
            Logs.Log("info", "[+] 设备已 root");

            // 检测 root 方案
            var provider = await DetectRootMethodAsync(adb, spfx);
            Logs.Log("info", $"[*] 自动检测 root 方案: {provider}");
            try { EncryptedLogger.Log("INFO", "模块安装", $"root方案={provider}, su前缀={su.Trim()}"); } catch { }

            // push zip 到设备
            // 远端用安全文件名（原文件名可能含空格/括号，会破坏 shell 引号嵌套）
            var safeName = "module_" + Guid.NewGuid().ToString("N")[..8] + ".zip";
            var remotePath = $"/data/local/tmp/{safeName}";
            Logs.Log("info", $"[push] {Path.GetFileName(zipPath)} → {remotePath}");
            Logs.Log("info", $"> adb {spfx}push \"{zipPath}\" \"{remotePath}\"");
            var pushCmd = $"{spfx}push \"{zipPath}\" \"{remotePath}\"";
            var pushLines = await AndroidTools.RunToolLines(adb, pushCmd, timeout: TimeSpan.FromMinutes(3));
            LogLines("push", pushLines);
            var pushOk = pushLines.Any(l => l.Contains("pushed", StringComparison.OrdinalIgnoreCase) || l.Contains("1 file", StringComparison.OrdinalIgnoreCase));
            if (!pushOk)
            {
                ModuleStatusText.Text = "推送模块失败";
                Logs.Log("err", "[-] push 模块到设备失败");
                try { EncryptedLogger.Log("ERROR", "模块安装", $"push失败, out={string.Join(" | ", pushLines)}"); } catch { }
                return;
            }
            Logs.Log("info", "[+] 模块已推送");

            // 安装模块
            ModuleStatusText.Text = "安装模块中…";
            var installCmdInner = provider switch
            {
                "magisk" => $"magisk --install-module \"{remotePath}\"",
                "kernelsu" => $"ksud module install \"{remotePath}\"",
                "apatch" => $"apd module install \"{remotePath}\"",
                _ => $"magisk --install-module \"{remotePath}\""
            };
            var installCmd = AndroidTools.SuCommand(spfx, installCmdInner, pty: true);
            Logs.Log("info", $"> adb {installCmd}");
            var installLines = new List<string>();
            lock (_shownVolumePrompts) _shownVolumePrompts.Clear();
            var termNoteShown = false; // 本提示段的 Terminated 人话只翻一条
            // 流式执行：每行输出实时回显到下方日志。
            // 必须 pty（shell -t）：管道模式下设备端 ksud 块缓冲，「按音量上键确认」
            // 提示憋到进程退出才流出，用户错过 8 秒按键窗口 → 走默认（取消）分支
            await AndroidTools.RunToolStreaming(adb, installCmd, line =>
            {
                // 按键等待子进程被 SIGTERM 时 shell 打的裸 Terminated——正常现象
                // （超时被杀 / 按键后等待循环被收，都会打）。翻成人话，重复静默，别冒充报错
                if (line.Trim().Equals("Terminated", StringComparison.OrdinalIgnoreCase))
                {
                    bool show;
                    lock (installLines)
                    {
                        show = !termNoteShown;
                        if (show) termNoteShown = true;
                    }
                    if (show)
                    {
                        var note = "[~] 按键等待已结束（未及时按键则脚本已走默认分支）";
                        lock (installLines) installLines.Add(note);
                        Logs.Log("info", $"[install] {note}");
                    }
                    return;
                }
                lock (installLines) installLines.Add(line);
                Logs.Log("info", $"[install] {line}");
                // 出现按键确认提示 → 弹窗让用户在电脑上选择，app 用 sendevent 代替手机按键
                // （input keyevent 是合成事件不进 evdev，设备端 getevent 抓不到，必须 sendevent）
                // 去重按行：同一行不重复弹；脚本多步选择时每条新提示都再弹一次
                if (line.Contains("音量", StringComparison.Ordinal) ||
                    line.Contains("volume", StringComparison.OrdinalIgnoreCase))
                {
                    bool isNew;
                    lock (_shownVolumePrompts) isNew = _shownVolumePrompts.Add(line);
                    if (isNew)
                    {
                        lock (installLines) termNoteShown = false; // 新提示段：重新允许翻一条
                        var trigger = line;
                        _queue.TryEnqueue(() => _ = ShowVolumeChoiceAsync(trigger, installLines, adb, spfx, su));
                    }
                }
            }, timeout: TimeSpan.FromMinutes(5));

            var installOk = installLines.Any(l =>
                l.Contains("done", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("success", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("installed", StringComparison.OrdinalIgnoreCase));
            if (installOk)
            {
                ModuleStatusText.Text = "模块安装成功，重启后生效";
                Logs.Log("ok", "[+] 模块安装成功，建议重启设备");
                try { EncryptedLogger.Log("INFO", "模块安装结果", $"ok=true, provider={provider}"); } catch { }
            }
            else
            {
                ModuleStatusText.Text = "安装结果不确定（见日志）";
                Logs.Log("warn", "[?] 安装命令已执行，请查看上方日志确认结果");
                try { EncryptedLogger.Log("WARN", "模块安装结果", $"ok=false/unknown, provider={provider}, out={string.Join(" | ", installLines.Take(10))}"); } catch { }
            }

            // 清理临时文件
            await AndroidTools.RunToolLines(adb, $"{spfx}shell rm -f {remotePath}", timeout: TimeSpan.FromSeconds(10));
        }
        catch (Exception ex)
        {
            ModuleStatusText.Text = $"安装失败: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 模块安装异常: {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "模块安装", ex.ToString()); } catch { }
        }
        finally
        {
            _moduleInstalling = false;
            ModuleInstallBtn.IsEnabled = !string.IsNullOrWhiteSpace(ModuleBox.Text);
        }
    }

    /// <summary>按键确认弹窗：用户在电脑上选，app 代替按手机音量键。
    /// 只把「原文解析出的动作」贴到按钮上——机器不假设语义（可能是确认/取消，也可能是翻页/多选/多步问答），原文才是权威。</summary>
    private async Task ShowVolumeChoiceAsync(string trigger, List<string> installLines, string adb, string spfx, string su)
    {
        if (_volumeDlgOpen) return; // 已有弹窗在开：后到的提示行会在快照里并进当前弹窗
        _volumeDlgOpen = true;
        // 按键窗口起点 ≈ 提示行刷出时刻（进方法即 enqueue 后立即执行，误差毫秒级）。
        // 8 秒是设备端 ksud/脚本定的，app 改不了——只能让用户看见剩余时间、超时后说实话
        var t0 = Environment.TickCount64;
        const int windowMs = 8000;
        DispatcherQueueTimer? cdTimer = null;
        try
        {
            // 等提示的对照行（如英文对照行）紧跟刷出
            await Task.Delay(400);
            string text;
            lock (installLines) text = string.Join("\n", installLines);
            // 只取本次提示段：trigger 起连续含音量/volume 的行（多步选择时每步只解析自己的文案）
            var all = text.Split('\n');
            var idx = Array.IndexOf(all, trigger);
            var promptLines = all.Skip(idx < 0 ? 0 : idx)
                .TakeWhile(l => l.Contains("音量", StringComparison.Ordinal) ||
                                l.Contains("volume", StringComparison.OrdinalIgnoreCase))
                .Take(3).ToList();
            if (promptLines.Count == 0) promptLines.Add(trigger);
            var (upLabel, downLabel) = ParseVolumeKeyLabels(string.Join("\n", promptLines));

            ModuleStatusText.Text = "检测到按键确认提示——请在下方弹窗选择…";
            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = string.Join("\n", promptLines.Take(3)),
                TextWrapping = TextWrapping.Wrap
            });
            if (upLabel is not null || downLabel is not null)
            {
                content.Children.Add(new TextBlock
                {
                    Text = $"按脚本定义：音量＋ = {upLabel ?? "（原文未说明）"}　　音量－ = {downLabel ?? "（原文未说明）"}",
                    TextWrapping = TextWrapping.Wrap,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
            }
            else
            {
                content.Children.Add(new TextBlock
                {
                    Text = "⚠ 未能从提示中解析出按键含义，请对照上方原文选择。",
                    TextWrapping = TextWrapping.Wrap,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });
            }
            int RemainSec() => (int)Math.Max(0, (windowMs - (Environment.TickCount64 - t0) + 999) / 1000);
            var cdText = new TextBlock
            {
                Text = $"⏳ 脚本按键窗口剩余约 {RemainSec()} 秒",
                TextWrapping = TextWrapping.Wrap,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            content.Children.Add(cdText);
            content.Children.Add(new TextBlock
            {
                Text = "点击按钮即可代替按手机音量键（回车 = 快速确认音量＋）。脚本窗口超时无输入将走默认分支。",
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.7
            });
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "模块安装需要按键确认",
                Content = content,
                // 按钮只放中性短文案：拼上解析标签后超宽，ContentDialog 三按钮横排会直接裁字
                // （标签含义已在上方「按脚本定义」行给出，不丢信息）
                PrimaryButtonText = "模拟 音量＋",
                SecondaryButtonText = "模拟 音量－",
                CloseButtonText = "忽略",
                DefaultButton = ContentDialogButton.Primary
            };
            cdTimer = _queue.CreateTimer();
            cdTimer.Interval = TimeSpan.FromSeconds(1);
            cdTimer.Tick += (_, _) =>
            {
                var left = windowMs - (Environment.TickCount64 - t0);
                if (left > 0)
                {
                    cdText.Text = $"⏳ 脚本按键窗口剩余约 {(left + 999) / 1000} 秒";
                }
                else
                {
                    cdText.Text = "⚠ 已超约 8 秒按键窗口——点击大概率不被脚本识别，脚本已走默认分支";
                    cdText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
                    cdTimer.Stop();
                }
            };
            cdTimer.Start();
            var r = await dlg.ShowAsync();
            if (r == ContentDialogResult.None)
            {
                ModuleStatusText.Text = "已忽略——仍可手动按手机音量键（8 秒内）";
                return;
            }
            var late = Environment.TickCount64 - t0 > windowMs;
            await InjectVolumeKeyAsync(adb, spfx, su, r == ContentDialogResult.Primary);
            if (late)
            {
                // 超窗注入：键发出去了但没有等待者接收——如实告知，别让用户以为点成功了
                ModuleStatusText.Text = "已尝试模拟按键（⚠ 已超约 8 秒窗口，脚本可能未识别）";
                Logs.Log("warn", "[!] 按键注入发生在脚本窗口期之后，可能不生效——如需该选项请重新安装");
            }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 按键确认弹窗异常: {ex.Message}");
        }
        finally
        {
            cdTimer?.Stop();
            _volumeDlgOpen = false;
        }
    }

    /// <summary>从提示文案解析音量上/下各自的动作。
    /// 例：「按音量上键确认更新或安装」→ 上=确认更新或安装；中英文、上下颠倒的脚本都能解析。
    /// 解析不出返回 null——调用方绝不能猜方向（不同模块语义可能相反），按钮改中性文案交给用户对照原文。</summary>
    private static (string? Up, string? Down) ParseVolumeKeyLabels(string text)
    {
        string? Clause(string[] keys)
        {
            foreach (var k in keys)
            {
                var i = text.IndexOf(k, StringComparison.OrdinalIgnoreCase);
                if (i < 0) continue;
                var start = i + k.Length;
                // 跳过紧跟的「键」/空格/英文 " key"
                while (start < text.Length && (text[start] == '键' || char.IsWhiteSpace(text[start]))) start++;
                if (start + 4 <= text.Length && text.Substring(start, 4).Equals(" key", StringComparison.OrdinalIgnoreCase))
                    start += 4;
                while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
                // 截到分隔符（中英文标点、换行、括号）或 30 字上限
                var end = start;
                while (end < text.Length && end - start < 30 && "，,。；;：:（()\n".IndexOf(text[end]) < 0) end++;
                var s = text[start..end].Trim();
                if (s.StartsWith("to ", StringComparison.OrdinalIgnoreCase)) s = s[3..].Trim();
                if (s.Length > 30) { var sp = s.LastIndexOf(' ', 30); s = sp > 8 ? s[..sp] : s[..30]; }
                if (s.Length > 0) return s;
            }
            return null;
        }
        return (Clause(new[] { "音量上", "音量加", "音量＋", "上键", "volume up", "vol up" }),
                Clause(new[] { "音量下", "音量减", "音量－", "下键", "volume down", "vol down" }));
    }

    /// <summary>root + sendevent 直写 /dev/input 模拟音量键。
    /// input keyevent 是 InputManager 合成事件、不经过 evdev，设备端 getevent 抓不到，必须 sendevent。</summary>
    private async Task InjectVolumeKeyAsync(string adb, string spfx, string su, bool up)
    {
        var code = up ? 115 : 114; // Linux input 标准键码，全机型一致：KEY_VOLUMEUP=115 / KEY_VOLUMEDOWN=114
        var name = up ? "音量＋" : "音量－";
        ModuleStatusText.Text = $"已选择 {name}，正在模拟按键…";
        try
        {
            var devs = await FindVolumeEventDevicesAsync(adb, spfx, su, up);
            if (devs.Count == 0)
            {
                Logs.Log("warn", "[?] 未找到音量键输入设备，请手动按手机音量键（8 秒内）");
                ModuleStatusText.Text = "自动按键失败——请手动按手机音量键";
                return;
            }
            var bad = false;
            foreach (var dev in devs)
            {
                // key down + SYN + key up + SYN；设备端 getevent 循环抓到 down 即可
                var seq = $"sendevent {dev} 1 {code} 1 && sendevent {dev} 0 0 0 && sendevent {dev} 1 {code} 0 && sendevent {dev} 0 0 0";
                var cmd = AndroidTools.Sh(spfx, su, seq);
                var lines = await AndroidTools.RunToolLines(adb, cmd, timeout: TimeSpan.FromSeconds(8));
                var denied = lines.Any(l => l.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
                                            l.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
                                            l.Contains("not found", StringComparison.OrdinalIgnoreCase));
                if (denied)
                {
                    bad = true;
                    Logs.Log("err", $"[-] 模拟按键 {name} → {dev} 失败: {string.Join(" | ", lines)}");
                }
                else
                {
                    Logs.Log("ok", $"[+] 已模拟按键 {name} → {dev}");
                }
            }
            ModuleStatusText.Text = bad ? "自动按键部分失败——请手动按手机音量键" : $"已模拟按键：{name}";
            try { EncryptedLogger.Log("INFO", "模块安装", $"模拟按键={name}, devs={string.Join(",", devs)}, bad={bad}"); } catch { }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] 模拟按键异常: {ex.Message}，请手动按手机音量键");
            ModuleStatusText.Text = "自动按键失败——请手动按手机音量键";
        }
    }

    /// <summary>getevent -pl 解析哪些 /dev/input/eventX 支持目标键（按注入方向搜：
    /// up=KEY_VOLUMEUP/0073，down=KEY_VOLUMEDOWN/0072——只有 UP 键的设备写 114 会被丢弃）。</summary>
    private async Task<List<string>> FindVolumeEventDevicesAsync(string adb, string spfx, string su, bool up)
    {
        var devs = new List<string>();
        foreach (var args in new[]
        {
            AndroidTools.Sh(spfx, su, "getevent -pl"), // root 优先（部分机型 shell 读不到）
            $"{spfx}shell getevent -pl"               // 兜底：多数机型 shell 用户也能读
        })
        {
            try
            {
                var lines = await AndroidTools.RunToolLines(adb, args, timeout: TimeSpan.FromSeconds(10));
                string? cur = null;
                foreach (var raw in lines)
                {
                    var line = raw.Trim();
                    if (line.StartsWith("add device", StringComparison.OrdinalIgnoreCase))
                    {
                        var m = Regex.Match(line, @"/dev/input/event\d+");
                        cur = m.Success ? m.Value : null;
                        continue;
                    }
                    if (cur is null) continue;
                    // up: KEY_VOLUMEUP / 0073(=115)；down: KEY_VOLUMEDOWN / 0072(=114)
                    if (line.Contains(up ? "KEY_VOLUMEUP" : "KEY_VOLUMEDOWN", StringComparison.Ordinal) ||
                        (line.Contains("KEY (", StringComparison.Ordinal) &&
                         Regex.IsMatch(line, up ? @"\b0*73(?!\w)" : @"\b0*72(?!\w)")))
                        if (!devs.Contains(cur)) devs.Add(cur);
                }
                if (devs.Count > 0) return devs;
            }
            catch { }
        }
        return devs;
    }

    private async Task<string> DetectRootMethodAsync(string adb, string spfx)
    {
        try
        {
            // su 风格按设备检测（su 0 / su -c 自适应，按 spfx 缓存）——硬编码 su 0 在 su -c 设备上必失败
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);
            var suTest = await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, "id"), timeout: TimeSpan.FromSeconds(5));
            var suWorks = suTest.Any(l => l.Contains("uid=0", StringComparison.OrdinalIgnoreCase));
            var suPrefix = suWorks ? su : "";
            Logs.Log("info", $"[*] DetectRootMethod: su风格={su.Trim()} 可用={suWorks}");

            // ksud 标准位置坏了先修（幂等）——修复后 provider 才能如实判成 kernelsu，
            // 且不依赖 /data/local/tmp 的兜底（tmp 可能被系统清理）
            await EnsureKsudAsync(adb, spfx, suPrefix);

            // 检查 KernelSU
            var ksudOut = await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, suPrefix, "ksud --version"), timeout: TimeSpan.FromSeconds(5));
            Logs.Log("info", $"[*] ksud --version → {ksudOut?.Trim()}");
            if (ksudOut != null && (ksudOut.Contains("ksud", StringComparison.OrdinalIgnoreCase) || ksudOut.Contains("KernelSU", StringComparison.OrdinalIgnoreCase) || ksudOut.Contains("kernel", StringComparison.OrdinalIgnoreCase)))
                return "kernelsu";

            // 检查 APatch
            var apdOut = await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, suPrefix, "apd --version"), timeout: TimeSpan.FromSeconds(5));
            Logs.Log("info", $"[*] apd --version → {apdOut?.Trim()}");
            if (apdOut != null && (apdOut.Contains("apatch", StringComparison.OrdinalIgnoreCase) || apdOut.Contains("apd", StringComparison.OrdinalIgnoreCase)))
                return "apatch";

            // 检查 Magisk
            var magiskOut = await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, suPrefix, "magisk --version"), timeout: TimeSpan.FromSeconds(5));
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

    private bool _refreshingModules; // 防重入：async void + 多处自动触发，并发跑会把列表和 su 探针执行两遍

    private async void OnRefreshModules(object sender, RoutedEventArgs e)
    {
        if (_refreshingModules) return;
        _refreshingModules = true;
        Logs.Log("info", "[*] OnRefreshModules 开始执行");
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null)
        {
            ModuleMgrStatusText.Text = "未找到 adb.exe";
            Logs.Log("err", "[-] 未找到 adb.exe");
            _refreshingModules = false; // 提前 return 在 try 之前走不到 finally，必须手动复位，否则标志永久卡死、刷新整个会话失效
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

                provider = await DetectRootMethodAsync(adb, spfx);

                _cachedSuPrefix = su;
                _cachedProvider = provider;
                Logs.Log("info", $"[*] 已缓存: su={su}, provider={provider}");
            }

            Logs.Log("info", $"[*] 正在获取已安装模块列表（方案: {provider}）…");
            ModuleMgrStatusText.Text = "读取模块列表…";

            // 快速验证 su 可用（只做一次，5s 超时）
            var suLines = await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"id"), timeout: TimeSpan.FromSeconds(5));
            var hasRoot = suLines.Any(l => l.Contains("uid=0", StringComparison.OrdinalIgnoreCase));

            List<string> rawLines = new();
            string rawOutput = string.Empty;

            if (hasRoot)
            {
                rawOutput = provider switch
                {
                    "kernelsu" => await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, su, $"ksud module list"), timeout: TimeSpan.FromSeconds(10)),
                    "apatch" => await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, su, $"apd module list"), timeout: TimeSpan.FromSeconds(10)),
                    _ => await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, su, $"magisk --list-modules"), timeout: TimeSpan.FromSeconds(10)),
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
                        var disableCheck = await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"ls /data/adb/modules/{trimmed}/disable 2>/dev/null"), timeout: TimeSpan.FromSeconds(3));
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
                Logs.Log("info", $"[*] 模块: {DescribeModules(_moduleInfoList)}");
                try { EncryptedLogger.Log("INFO", "模块列表加载", $"count={_moduleInfoList.Count}, modules={DescribeModules(_moduleInfoList)}"); } catch { }
            }
        }
        catch (Exception ex)
        {
            ModuleMgrStatusText.Text = $"读取失败: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 获取模块列表失败: {ex.Message}");
        }
        finally
        {
            RefreshModulesBtn.IsEnabled = true;
            _refreshingModules = false;
        }
    }

    /// <summary>模块清单日志摘要：id (DisplayName) 逗号拼接，禁用的追加 [已禁用]——日志里要能看到读到了哪些模块。</summary>
    private static string DescribeModules(IEnumerable<ModuleInfo> mods)
        => string.Join(", ", mods.Select(m =>
            (m.DisplayName.Length > 0 ? $"{m.Id} ({m.DisplayName})" : m.Id) + (m.Enabled ? "" : " [已禁用]")));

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
                var suLsOutput = await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, su, $"ls /data/adb/modules/ 2>/dev/null"), timeout: TimeSpan.FromSeconds(8));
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
                var propOutput = await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, su, $"cat /data/adb/modules/{id}/module.prop 2>/dev/null"), timeout: TimeSpan.FromSeconds(3));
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
                var disableCheck = await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, su, $"ls /data/adb/modules/{id}/disable 2>/dev/null"), timeout: TimeSpan.FromSeconds(3));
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
                Logs.Log("info", $"[*] 模块: {DescribeModules(_moduleInfoList)}");
                try { EncryptedLogger.Log("INFO", "模块列表加载(目录fallback)", $"count={_moduleInfoList.Count}, modules={DescribeModules(_moduleInfoList)}"); } catch { }
            }
        }
        catch (Exception ex)
        {
            ModuleMgrStatusText.Text = $"读取失败: {ErrorText.Describe(ex)}";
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

    /// <summary>ksud 标准位置修复：KSU 的 bin/ksud 与 bin/resetprop 都是 → /data/adb/ksud 的符号链接，
    /// 目标缺失 = 管理器与所有 ksud CLI 全挂（dada 2026-09-27 KSU 更新后即此状态，
    /// 真身被手动放在 /data/local/tmp/ksud）。存在 tmp 真身就复制过去并验证可执行——
    /// 失败回滚删掉，不留比悬空更坏的现场（悬空=ENOENT，PATH 搜索会跳过）。</summary>
    private async Task EnsureKsudAsync(string adb, string spfx, string su)
    {
        try
        {
            var chk = await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su,
                "[ -e /data/adb/ksud ] || echo STD_MISSING; [ -x /data/local/tmp/ksud ] && echo TMP_OK"),
                timeout: TimeSpan.FromSeconds(5));
            if (!chk.Any(l => l.Contains("STD_MISSING")) || !chk.Any(l => l.Contains("TMP_OK"))) return;

            Logs.Log("warn", "[!] /data/adb/ksud 缺失（ksud/resetprop 符号链接全断），尝试用 /data/local/tmp/ksud 修复…");
            var fix = await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su,
                "cp -f /data/local/tmp/ksud /data/adb/ksud && chmod 0755 /data/adb/ksud && /data/adb/ksud --version"),
                timeout: TimeSpan.FromSeconds(15));
            var ok = fix.Any(l => l.Contains("ksud", StringComparison.OrdinalIgnoreCase) &&
                                  Regex.IsMatch(l, @"\d+\.\d+"));
            if (ok)
            {
                Logs.Log("ok", $"[+] ksud 修复成功: {string.Join(" | ", fix.Where(l => l.Trim().Length > 0).Take(2))}");
                try { EncryptedLogger.Log("INFO", "ksud修复", $"ok, out={string.Join(" | ", fix)}"); } catch { }
            }
            else
            {
                await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, "rm -f /data/adb/ksud"), timeout: TimeSpan.FromSeconds(5));
                Logs.Log("err", $"[-] ksud 修复失败，已回滚: {string.Join(" | ", fix)}");
                try { EncryptedLogger.Log("WARN", "ksud修复", $"failed, rollback, out={string.Join(" | ", fix)}"); } catch { }
            }
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] ksud 修复异常: {ex.Message}");
            try { Services.CrashLog.WriteException("EnsureKsud", ex); } catch { }
        }
    }

    private async Task DetectInstalledManager(string adb, string spfx)
    {
        ManagerInfoText.Text = "检测 Root 管理器…";
        _detectedManager = null;
        _detectedManagerVersion = "";
        Logs.Log("info", "[*] 检测 Root 管理器…");

        // 先检测 su 是否可用（按设备风格，不硬编码 su 0）。10 秒：授权弹窗/多管理器抢 su 会先挂几秒
        var su = await AndroidTools.DetectSuPrefix(adb, spfx);
        var suTest = await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, "id"), timeout: TimeSpan.FromSeconds(10));
        var suWorks = suTest.Any(l => l.Contains("uid=0", StringComparison.OrdinalIgnoreCase));
        Logs.Log("info", $"[*] su id (风格={su.Trim()}) → {string.Join(" | ", suTest)} (可用={suWorks})");
        try { EncryptedLogger.Log("INFO", "Root管理器检测", $"su可用={suWorks}, output={string.Join(" | ", suTest)}"); } catch { }

        if (!suWorks)
        {
            // su 不可用，尝试直接运行命令（有些设备 su 是隐式的）
            Logs.Log("info", "[*] su 不可用，尝试直接检测…");
        }

        var suPrefix = suWorks ? su : "";
        var suOut = string.Join(" | ", suTest);

        // ksud 标准位置坏了先修（幂等；标准位置在/没有 tmp ksud 都直接跳过）
        await EnsureKsudAsync(adb, spfx, suPrefix);

        // RunToolLines 合并了 stderr——「命令不存在」的报错（… inaccessible or not found /
        // No such file）里同样含 ksud/apd/magisk 字样，不能当身份信号，先剔除
        static bool Alive(string l) =>
            !l.Contains("inaccessible or not found", StringComparison.OrdinalIgnoreCase) &&
            !l.Contains("No such file", StringComparison.OrdinalIgnoreCase) &&
            !l.Contains("Permission denied", StringComparison.OrdinalIgnoreCase);

        async Task<string> Probe(string cmd)
        {
            var raw = await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, suPrefix, cmd), timeout: TimeSpan.FromSeconds(10));
            return string.Join("\n", raw.Where(Alive));
        }

        string? mgr = null;
        var verOut = "";

        // ===== ① SELinux context：id 输出自带的最强身份信号（零额外命令）=====
        //     ksud 符号链接断裂这类「CLI 全挂」的设备也照样能认出管理器
        if (suOut.Contains("u:r:ksu", StringComparison.OrdinalIgnoreCase)) mgr = "kernelsu";
        else if (suOut.Contains(":magisk", StringComparison.OrdinalIgnoreCase)) mgr = "magisk";

        // ===== ② CLI 版本探测（context 没认出时当身份信号；认出了就顺带拿版本）=====
        if (mgr is null or "kernelsu")
        {
            var o = await Probe("ksud --version");
            if (o.Contains("ksud", StringComparison.OrdinalIgnoreCase) ||
                o.Contains("KernelSU", StringComparison.OrdinalIgnoreCase))
            {
                mgr = "kernelsu";
                if (verOut == "") verOut = o;
            }
        }
        if (mgr is null)
        {
            var o = await Probe("apd --version");
            if (o.Contains("apd", StringComparison.OrdinalIgnoreCase) ||
                o.Contains("apatch", StringComparison.OrdinalIgnoreCase))
            {
                mgr = "apatch";
                verOut = o;
            }
        }
        if (mgr is null or "magisk")
        {
            // -c 打印二进制版本（standalone 可用）；--version 这家二进制不认、usage 还走 stderr
            var o = await Probe("magisk -c");
            if (o.Contains("magisk", StringComparison.OrdinalIgnoreCase))
            {
                if (mgr is null) mgr = "magisk";
                if (verOut == "") verOut = o;
            }
        }

        // ===== ③ 安装目录兜底（CLI 全挂但目录在；ksu > ap > magisk，
        //     KSU 设备上残留的 /data/adb/magisk 不会喧宾夺主）=====
        if (mgr is null)
        {
            var ls = await Probe("ls -d /data/adb/ksu /data/adb/ap /data/adb/magisk 2>/dev/null");
            var paths = new HashSet<string>(ls.Split('\n').Select(l => l.Trim()), StringComparer.OrdinalIgnoreCase);
            if (paths.Contains("/data/adb/ksu")) mgr = "kernelsu";
            else if (paths.Contains("/data/adb/ap")) mgr = "apatch";
            else if (paths.Contains("/data/adb/magisk")) mgr = "magisk";
            Logs.Log("info", $"[*] 目录兜底 → {mgr ?? "无"} (ls: {ls.Replace("\n", " | ").Trim()})");
        }

        var verMatch = Regex.Match(verOut, @"(\d+[\d.]+)");
        if (verMatch.Success) _detectedManagerVersion = verMatch.Groups[1].Value;

        if (mgr == "kernelsu")
        {
            _detectedManager = "kernelsu";
            ManagerInfoText.Text = $"✅ 已安装 KernelSU{(_detectedManagerVersion != "" ? $" {_detectedManagerVersion}" : "（ksud 不可用）")}";
            Logs.Log("ok", $"[+] 检测到 KernelSU (version: {_detectedManagerVersion})");
            try { EncryptedLogger.Log("INFO", "Root管理器检测", $"result=KernelSU, version={_detectedManagerVersion}"); } catch { }
            return;
        }
        if (mgr == "apatch")
        {
            _detectedManager = "apatch";
            ManagerInfoText.Text = $"✅ 已安装 APatch{(_detectedManagerVersion != "" ? $" {_detectedManagerVersion}" : "")}";
            Logs.Log("ok", "[+] 检测到 APatch");
            try { EncryptedLogger.Log("INFO", "Root管理器检测", $"result=APatch, version={_detectedManagerVersion}"); } catch { }
            return;
        }
        if (mgr == "magisk")
        {
            _detectedManager = "magisk";
            ManagerInfoText.Text = $"✅ 已安装 Magisk{(_detectedManagerVersion != "" ? $" {_detectedManagerVersion}" : "")}";
            Logs.Log("ok", $"[+] 检测到 Magisk (version: {_detectedManagerVersion})");
            try { EncryptedLogger.Log("INFO", "Root管理器检测", $"result=Magisk, version={_detectedManagerVersion}"); } catch { }
            return;
        }

        ManagerInfoText.Text = "⚠️ 未检测到 Root 管理器";
        Logs.Log("warn", "[!] 未检测到已安装的 Root 管理器");
        try { EncryptedLogger.Log("INFO", "Root管理器检测", "result=未检测到"); } catch { }
    }

    // ==================== 管理器安装包获取 ====================

    private bool _getApkBusy;

    /// <summary>provider → 管理器 APK 的 (仓库, 资产名正则)。
    /// Magisk 系以 tools\versions.json 为准——清单里 magiskApk 字段就是权威来源
    /// （magisk → topjohnwu/Magisk，alpha → vvb2060/Magisk，delta → KitsuneMagisk）；
    /// KSU 家族 / APatch 的管理器不在清单里（清单只管修补器组件），按官方仓库写死。</summary>
    private static (string Repo, string ApkPattern) ManagerApkSource(string provider)
    {
        var comp = ToolsUpdateService.FindComponent(provider);
        if (comp is not null && comp.MagiskApk is { } m)
            return (comp.Repo, m.Asset);

        return provider switch
        {
            "kernelsu" => ("tiann/KernelSU", @"^KernelSU_v.*-release\.apk$"),
            "sukisu" => ("SukiSU-Ultra/SukiSU-Ultra", @"^SukiSU.*\.apk$"),
            "resukisu" => ("ReSukiSU/ReSukiSU", @"^.*\.apk$"),
            "apatch" => ("bmax121/APatch", @"^APatch_.*\.apk$"),
            _ => ("topjohnwu/Magisk", @"^Magisk-v.*\.apk$")
        };
    }

    /// <summary>provider → 管理器包名（用于"已安装则跳过下载"检测）。包名不确定的留空数组，
    /// 直接 install -r（重复安装无害，就地更新且保数据）。</summary>
    private static readonly Dictionary<string, string[]> ManagerPackages = new()
    {
        ["kernelsu"] = new[] { "me.weishu.kernelsu" },
        ["sukisu"] = new[] { "com.sukisu.ultra" },
        ["resukisu"] = Array.Empty<string>(),
        ["apatch"] = new[] { "com.bmax.apatch" },
        ["magisk"] = new[] { "com.topjohnwu.magisk" },
    };

    /// <summary>一键 Root 最后一步（刷入并重启进系统后）：自动下载并安装对应 root 管理器。
    /// 调用前需确认设备已开机进系统、adb 就绪（由第 7 步轮询 sys.boot_completed 保证）。
    /// 已安装则跳过下载；下载源统一走官方 GitHub Release（与工具组件更新同一条容错线路）；
    /// 任何失败都不影响已完成的刷入（返回 false，日志写明可手动装）。</summary>
    private async Task<bool> InstallManagerForOneClickAsync(string provider, string adb, string serial, CancellationToken ct)
    {
        // 「跳过下载管理器」勾选时一并跳过管理器 APK 的自动下载/安装：
        // 该步骤是 GitHub 直连，网络不通时纯属白等——跳过不拦刷入，可事后「获取管理器」手动装
        if (SkipDlManagerCheck.IsChecked == true)
        {
            Logs.Log("info", "[*] 已勾选「跳过下载管理器」：跳过管理器 APK 自动下载/安装（可稍后用「获取管理器」手动装）");
            try { EncryptedLogger.Log("INFO", "Root-一键", "manager install skipped by SkipDlManagerCheck"); } catch { }
            return false;
        }
        try
        {
            foreach (var p in ManagerPackages.TryGetValue(provider, out var pl) ? pl : Array.Empty<string>())
            {
                var lines = await AndroidTools.RunToolLines(adb, $"-s {serial} shell pm list packages {p}",
                    ct, TimeSpan.FromSeconds(15), logCmd: false);
                if (lines.Any(l => l.Trim() == $"package:{p}"))
                {
                    Logs.Log("ok", $"[+] 管理器已安装（{p}），跳过下载");
                    try { EncryptedLogger.Log("INFO", "Root-一键", $"manager skipped, installed={p}"); } catch { }
                    return true;
                }
            }

            var (repo, pattern) = ManagerApkSource(provider);
            RootStatusText.Text = $"获取管理器 APK（{repo}）…";
            var rel = await ToolsUpdateService.GetReleaseCachedAsync(repo, ct)
                ?? throw new Exception("上游没有可用 Release");
            var asset = rel.Assets.FirstOrDefault(a => Regex.IsMatch(a.Name, pattern))
                ?? rel.Assets.LastOrDefault(a => a.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                ?? throw new Exception("Release 里没有 APK 资产");
            Logs.Log("info", $"[*] 管理器 APK 直连下载（不经下载管理器）: {repo} tag={rel.TagName} asset={asset.Name}");

            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, Path.GetFileName(asset.Name));
            try { if (File.Exists(dest)) File.Delete(dest); } catch { } // 覆盖旧包，避免 .part 改名撞车

            var lastPct = -1;
            var progress = new Progress<(long Got, long Total)>(p =>
            {
                var pct = p.Total > 0 ? (int)(p.Got * 100 / p.Total) : 0;
                if (pct == lastPct) return;
                lastPct = pct;
                RootLog($"[prog]{pct}");
            });
            await GitHubService.DownloadReleaseAssetAsync(asset.BrowserDownloadUrl, dest, progress, ct,
                sha256: asset.Digest, log: m => Logs.Log(m.StartsWith("[!]") ? "warn" : "info", m));
            Logs.Log("ok", $"[+] 管理器已下载: {dest}");

            RootStatusText.Text = "安装管理器…";
            var outLines = await AndroidTools.RunToolLines(adb, $"-s {serial} install -r \"{dest}\"",
                ct, TimeSpan.FromMinutes(5));
            if (!outLines.Any(l => l.Contains("Success", StringComparison.OrdinalIgnoreCase)))
                throw new Exception("adb install 未返回 Success: " + string.Join(" ", outLines.Take(3)));
            Logs.Log("ok", $"[+] 管理器已安装: {asset.Name}");
            try { EncryptedLogger.Log("INFO", "Root-一键", $"manager installed, provider={provider}, apk={asset.Name}"); } catch { }
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logs.Log("warn", $"[!] 管理器安装失败（不影响刷入，重启后可手动装）: {ErrorText.Describe(ex)}");
            try { EncryptedLogger.Log("WARN", "Root-一键", $"manager install failed, provider={provider}: {ex.Message}"); } catch { }
            return false;
        }
    }

    private void OnGetManagerApk(object sender, RoutedEventArgs e)
    {
        if (_getApkBusy) { ManagerInfoText.Text = "正在获取管理器安装包…"; return; }

        // 总是弹选择，不再检测到什么就直接下什么：排序按「当前 root 方案族 → 已检测到的
        // 管理器 → 其余」，首项即默认（root 方案默认 KernelSU 时首项就是 KSU）。
        // 检测结果只做标注，要不要换别的管理器由用户自己点。
        var labels = new Dictionary<string, string>
        {
            ["kernelsu"] = "KernelSU", ["magisk"] = "Magisk", ["apatch"] = "APatch",
        };
        var scheme = (RootProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "kernelsu";
        var family = scheme is "kernelsu" or "sukisu" or "resukisu" ? "kernelsu"
                   : scheme == "apatch" ? "apatch" : "magisk";
        var order = new List<string> { family };
        if (_detectedManager is { } detected && labels.ContainsKey(detected) && detected != family)
            order.Add(detected);
        foreach (var tag in labels.Keys)
            if (!order.Contains(tag)) order.Add(tag);

        var flyout = new MenuFlyout();
        for (var i = 0; i < order.Count; i++)
        {
            var tag = order[i];
            var marks = new List<string>();
            if (i == 0) marks.Add("默认");
            if (tag == _detectedManager) marks.Add("已检测到本机");
            var mark = marks.Count > 0 ? $"（{string.Join(" · ", marks)}）" : "";
            var item = new MenuFlyoutItem { Text = $"获取 {labels[tag]} 安装包{mark}", Tag = tag };
            item.Click += OnGetManagerApkPick;
            flyout.Items.Add(item);
        }
        flyout.ShowAt((FrameworkElement)sender);
    }

    private async void OnGetManagerApkPick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string provider }) return;
        await GetManagerApkAsync(provider);
    }

    /// <summary>查上游最新 Release → 下载管理器 APK 到 Downloads；连着设备就顺手 adb install -r 再重检测。</summary>
    private async Task GetManagerApkAsync(string provider)
    {
        if (_getApkBusy) return;
        _getApkBusy = true;
        GetManagerApkBtn.IsEnabled = false;
        var (repo, pattern) = ManagerApkSource(provider);
        var adb = AndroidTools.ToolPath("adb.exe");
        var serial = MainWindow.SelectedSerial;
        var hasDevice = adb is not null && !string.IsNullOrEmpty(serial);
        static string Trim(string s, int max)
        {
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > max ? s[..max] + "…" : s;
        }
        try
        {
            ManagerInfoText.Text = $"查询 {repo} 最新 Release…";
            var rel = await ToolsUpdateService.GetReleaseCachedAsync(repo, CancellationToken.None)
                ?? throw new Exception("上游没有可用 Release");
            var asset = rel.Assets.FirstOrDefault(a => Regex.IsMatch(a.Name, pattern))
                ?? rel.Assets.LastOrDefault(a => a.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                ?? throw new Exception("Release 里没有 APK 资产");
            Logs.Log("info", $"[*] 获取管理器安装包: {repo} tag={rel.TagName} asset={asset.Name}");

            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, Path.GetFileName(asset.Name));
            try { if (File.Exists(dest)) File.Delete(dest); } catch { } // 覆盖旧包，避免 .part 改名撞车

            var lastPct = -1;
            var progress = new Progress<(long Got, long Total)>(p =>
            {
                if (p.Total <= 0) return;
                var pct = (int)(p.Got * 100 / p.Total);
                if (pct == lastPct) return;
                lastPct = pct;
                DispatcherQueue.TryEnqueue(() => ManagerInfoText.Text = $"下载 {asset.Name}… {pct}%");
            });
            await GitHubService.DownloadReleaseAssetAsync(asset.BrowserDownloadUrl, dest, progress, CancellationToken.None,
                sha256: asset.Digest, log: m => Logs.Log(m.StartsWith("[!]") ? "warn" : "info", m));
            Logs.Log("ok", $"[+] 已保存 {dest}");

            if (!hasDevice)
            {
                ManagerInfoText.Text = $"已保存 Downloads：{asset.Name}（未连接设备，未装机）";
                try { EncryptedLogger.Log("INFO", "管理器安装包", $"provider={provider} tag={rel.TagName} 仅下载"); } catch { }
                return;
            }

            ManagerInfoText.Text = "安装到设备…";
            var spfx = $"-s {serial} ";
            // -d 允许降级：管理器 App 都是 debuggable 包，换渠道（Alpha → 官方）版本号回退是常态
            var lines = await AndroidTools.RunToolLines(adb!, $"{spfx}install -r -d \"{dest}\"", CancellationToken.None, TimeSpan.FromSeconds(120));
            var result = string.Join("\n", lines);
            Logs.Log("info", $"[*] adb install → {Trim(result, 200)}");
            try { EncryptedLogger.Log("INFO", "管理器安装包", $"provider={provider} tag={rel.TagName} install={result.Contains("Success")}"); } catch { }

            if (result.Contains("Success"))
            {
                ManagerInfoText.Text = "✅ 安装成功，重新检测中…";
                try { await DetectInstalledManager(adb!, spfx); }
                catch (Exception dex)
                {
                    // 装机已经成功，只是重检测的 su 探针超时——别把整次操作报成「获取失败」
                    Logs.Log("warn", $"[!] 安装成功但重检测异常: {dex.Message}");
                    ManagerInfoText.Text = "✅ 安装成功（重检测超时，可点「刷新」再查）";
                }
            }
            else
            {
                ManagerInfoText.Text = $"APK 已存到 Downloads，装机失败：{Trim(result, 60)}";
            }
        }
        catch (Exception ex)
        {
            var msg = ex.InnerException is { } im && !string.Equals(im.Message, ex.Message, StringComparison.Ordinal)
                ? $"{ex.Message}（{im.Message}）"
                : ex.Message;
            ManagerInfoText.Text = $"获取失败：{Trim(msg, 80)}";
            Logs.Log("err", $"[-] 获取管理器安装包失败: {msg}");
        }
        finally
        {
            _getApkBusy = false;
            GetManagerApkBtn.IsEnabled = true;
        }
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
            var output = await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, su, $"ls /data/adb/modules/{moduleId}/webroot/index.html 2>/dev/null"), timeout: TimeSpan.FromSeconds(3));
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
            // 程序化触发（ItemsSource 重建时 x:Bind 把 IsOn 从 false 翻回 true、容器复用）与当前状态一致时直接吞掉，
            // 否则每次刷新列表都会对每个已启用模块重跑一遍设备命令（命令风暴、覆盖状态文本、刷屏日志）
            if (toggle.IsOn == module.Enabled) return;

            var adb = AndroidTools.ToolPath("adb.exe");
            if (adb is null) return;

            var devLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(5));
            var serial = MainWindow.SelectedSerial;
            if (string.IsNullOrEmpty(serial)) return;

            var spfx = $"-s {serial} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);
            var provider = await DetectRootMethodAsync(adb, spfx);

            if (toggle.IsOn)
            {
                // 启用模块
                Logs.Log("info", $"> 启用模块: {module.Id}");
                List<string> result = provider switch
                {
                    "kernelsu" => await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"ksud module enable {module.Id}"), timeout: TimeSpan.FromSeconds(10)),
                    "apatch" => await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"apd module enable {module.Id}"), timeout: TimeSpan.FromSeconds(10)),
                    _ => await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"rm -f /data/adb/modules/{module.Id}/disable"), timeout: TimeSpan.FromSeconds(10)),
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
                    "kernelsu" => await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"ksud module disable {module.Id}"), timeout: TimeSpan.FromSeconds(10)),
                    "apatch" => await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"apd module disable {module.Id}"), timeout: TimeSpan.FromSeconds(10)),
                    _ => await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"touch /data/adb/modules/{module.Id}/disable"), timeout: TimeSpan.FromSeconds(10)),
                };
                foreach (var l in result) Logs.Log("info", $"   {l.Trim()}");
                try { EncryptedLogger.Log("INFO", "模块禁用", $"id={module.Id}, provider={provider}, result={string.Join(" | ", result)}"); } catch { }
                ModuleMgrStatusText.Text = $"已禁用 {module.Id}，重启后生效";
            }
            // 命令已发出：回写真实状态，否则下次 ItemsSource 重建时 x:Bind 会把开关拨回去又触发一轮 Toggled
            module.Enabled = toggle.IsOn;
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
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);
            Logs.Log("info", $"[*] 打开模块 WebUI: {module.Id}");
            ModuleMgrStatusText.Text = "启动 WebUI…";

            var webRoot = $"/data/adb/modules/{module.Id}/webroot";
            var localPort = 19000 + (module.Id.GetHashCode() & 0xFFF) % 1000;
            Logs.Log("info", $"[*] 目标端口: {localPort}, webroot: {webRoot}");

            // 第一步：杀掉旧 httpd
            Logs.Log("info", "[*] 步骤1: pkill 旧 httpd...");
            var killResult = await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, su, "pkill -f busybox httpd"), timeout: TimeSpan.FromSeconds(5));
            Logs.Log("info", $"[*] pkill 结果: '{killResult}'");
            await Task.Delay(500);

            // 第二步：检查是否还有 httpd
            var afterKill = await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, su, "netstat -tlnp"), timeout: TimeSpan.FromSeconds(3));
            var stillRunning = afterKill.Contains("busybox");
            Logs.Log("info", $"[*] pkill 后还有 busybox: {stillRunning}");

            // 第三步：启动新 httpd
            Logs.Log("info", $"[*] 步骤2: 启动 httpd port={localPort}...");
            var httpdCmd = AndroidTools.Sh(spfx, su, $"/data/adb/ksu/bin/busybox httpd -p {localPort} -h {webRoot}");
            Logs.Log("info", $"[*] adb 命令: {httpdCmd}");
            var httpdResult = await AndroidTools.RunToolRaw(adb, httpdCmd, timeout: TimeSpan.FromSeconds(5));
            Logs.Log("info", $"[*] httpd 结果: '{httpdResult}'");
            await Task.Delay(1000);

            // 第四步：确认 httpd 是否在运行
            Logs.Log("info", "[*] 步骤3: 检查端口...");
            var checkPort = await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, su, "netstat -tlnp"), timeout: TimeSpan.FromSeconds(3));
            var hasListen = checkPort.Contains($":{localPort}") && checkPort.Contains("LISTEN");
            Logs.Log("info", $"[*] 端口 {localPort} 监听: {hasListen}");
            if (!hasListen)
            {
                // 列出所有 busybox 进程
                var busyboxProcs = await AndroidTools.RunToolRaw(adb, AndroidTools.Sh(spfx, su, "ps -ef | grep busybox"), timeout: TimeSpan.FromSeconds(3));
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
            var provider = await DetectRootMethodAsync(adb, spfx);

            Logs.Log("info", $"> 卸载模块: {module.Id}");
            // remove 标记是 Magisk/KSU/APatch 通用卸载语义（重启时各自管理器执行删除），
            // 不依赖各家 CLI——ksud 符号链接断裂 / magisk flag 不认的设备也能用
            List<string> result = await AndroidTools.RunToolLines(adb,
                AndroidTools.Sh(spfx, su, $"touch /data/adb/modules/{module.Id}/remove"), timeout: TimeSpan.FromSeconds(10));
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

        var confirm = await ShowModuleActionDialog("禁用", moduleId);
        if (!confirm) return;

        try
        {
            var devLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(5));
            var serial = MainWindow.SelectedSerial;
            if (string.IsNullOrEmpty(serial)) { ModuleMgrStatusText.Text = "未检测到设备"; return; }
            var spfx = $"-s {serial} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);

            var provider = await DetectRootMethodAsync(adb, spfx);

            Logs.Log("info", $"> 禁用模块: {moduleId}");
            List<string> result = provider switch
            {
                "kernelsu" => await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"ksud module disable {moduleId}"), timeout: TimeSpan.FromSeconds(10)),
                "apatch" => await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"apd module disable {moduleId}"), timeout: TimeSpan.FromSeconds(10)),
                _ => await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"touch /data/adb/modules/{moduleId}/disable"), timeout: TimeSpan.FromSeconds(10)),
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

        var confirm = await ShowModuleActionDialog("启用", moduleId);
        if (!confirm) return;

        try
        {
            var devLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(5));
            var serial = MainWindow.SelectedSerial;
            if (string.IsNullOrEmpty(serial)) { ModuleMgrStatusText.Text = "未检测到设备"; return; }
            var spfx = $"-s {serial} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);

            var provider = await DetectRootMethodAsync(adb, spfx);

            Logs.Log("info", $"> 启用模块: {moduleId}");
            List<string> result = provider switch
            {
                "kernelsu" => await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"ksud module enable {moduleId}"), timeout: TimeSpan.FromSeconds(10)),
                "apatch" => await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"apd module enable {moduleId}"), timeout: TimeSpan.FromSeconds(10)),
                _ => await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, su, $"rm -f /data/adb/modules/{moduleId}/disable"), timeout: TimeSpan.FromSeconds(10)),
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

        var confirm = await ShowModuleActionDialog("卸载", moduleId);
        if (!confirm) return;

        try
        {
            var devLines = await AndroidTools.RunToolLines(adb, "devices", timeout: TimeSpan.FromSeconds(5));
            var serial = MainWindow.SelectedSerial;
            if (string.IsNullOrEmpty(serial)) { ModuleMgrStatusText.Text = "未检测到设备"; return; }
            var spfx = $"-s {serial} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);

            var provider = await DetectRootMethodAsync(adb, spfx);

            Logs.Log("info", $"> 卸载模块: {moduleId}");
            // 通用 remove 标记（同上：不依赖 ksud/apd/magisk CLI）
            List<string> result = await AndroidTools.RunToolLines(adb,
                AndroidTools.Sh(spfx, su, $"touch /data/adb/modules/{moduleId}/remove"), timeout: TimeSpan.FromSeconds(10));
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
            try { EncryptedLogger.Log("INFO", "SH执行", $"开始, sh={shPath}, serial={serial}, asRoot={asRoot}, remote={remotePath}"); } catch { }

            // 构建 adb shell 后的整条命令（作为单个引号参数传给 adb）
            string shellQuoted;
            if (asRoot)
            {
                var su = await AndroidTools.DetectSuPrefix(adb, spfx);
                // 前缀可能带自定义 su 二进制（设置页可配）——按尾部风格拼接，不假设二进制名是 "su"
                shellQuoted = su.EndsWith(" -c ", StringComparison.Ordinal)
                    ? $"\"{su.TrimEnd()} 'sh {remotePath}'\""
                    : $"\"{su.TrimEnd()} sh {remotePath}\"";
                Logs.Log("info", $"[*] 以 root 执行（{su}）");
                try { EncryptedLogger.Log("INFO", "SH执行", $"su前缀={su.Trim()}"); } catch { }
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
            try { EncryptedLogger.Log("INFO", "SH执行", $"bat={bat}, push={shPath}→{remotePath}, shell=adb {spfx}shell -t {shellQuoted}"); } catch { }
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
            try { EncryptedLogger.Log("INFO", "SH执行结果", $"已弹出CMD, asRoot={asRoot}, script={fileName}"); } catch { }
        }
        catch (Exception ex)
        {
            ShStatusText.Text = $"执行失败: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 设备脚本执行异常: {ex.Message}");
            try { EncryptedLogger.Log("ERROR", "SH执行", ex.ToString()); } catch { }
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

    // ==================== 工具组件更新（Root 组件在线更新 + 内置兜底） ====================
    private bool _toolsBusy;
    private CancellationTokenSource? _toolsCts;
    private List<ToolsUpdateService.ComponentStatus>? _toolsStatus;

    private async void OnToolsCheck(object sender, RoutedEventArgs e)
    {
        if (_toolsBusy) return;
        if (_rootBusy)
        {
            ToolsUpdStatus.Text = "正在修补，等流程结束再检查更新";
            return;
        }
        _toolsBusy = true;
        ToolsCheckBtn.IsEnabled = false;
        ToolsCancelBtn.Visibility = Visibility.Visible;
        _toolsCts = new CancellationTokenSource();
        ToolsUpdList.Children.Clear();
        ToolsProgress.Visibility = Visibility.Visible;
        ToolsProgress.IsIndeterminate = true;
        try
        {
            _toolsStatus = await ToolsUpdateService.CheckAllAsync(
                msg => DispatcherQueue.TryEnqueue(() => ToolsUpdStatus.Text = msg), _toolsCts.Token);
            ToolsUpdStatus.Text = _toolsStatus.Count == 0
                ? "清单 versions.json 缺失或为空（随包文件 tools\\versions.json）"
                : "检查完成";
            RenderToolsRows();
        }
        catch (OperationCanceledException) { ToolsUpdStatus.Text = "已取消"; }
        catch (Exception ex)
        {
            ToolsUpdStatus.Text = "检查失败：" + ex.Message;
            Logs.Log("warn", "[!] 组件更新检查失败: " + ex.Message);
        }
        finally
        {
            _toolsBusy = false;
            ToolsCheckBtn.IsEnabled = true;
            ToolsCancelBtn.Visibility = Visibility.Collapsed;
            ToolsProgress.Visibility = Visibility.Collapsed;
            ToolsProgress.IsIndeterminate = false;
            ToolsProgress.Value = 0;
            _toolsCts?.Dispose();
            _toolsCts = null;
        }
    }

    private void RenderToolsRows()
    {
        ToolsUpdList.Children.Clear();
        if (_toolsStatus is null) return;
        foreach (var s in _toolsStatus)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var cur = s.AppliedVersion is not null ? $"已更新 {s.AppliedVersion}"
                : s.BuiltinVersion is not null ? $"内置 {s.BuiltinVersion}" : "内置（版本未知）";
            string latest;
            if (s.Error is not null) latest = "检查失败";
            else if (s.LatestVersion is null) latest = "无 Release";
            else latest = ToolsUpdateService.LooksNewer(s.CurrentVersion, s.LatestVersion)
                ? $"最新 {s.LatestVersion}（可更新）" : $"最新 {s.LatestVersion}（已是最新）";
            var tb = new TextBlock
            {
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Text = $"{s.Name}　{cur} → {latest}{(s.Error is not null ? "：" + s.Error : "")}" +
                       (s.CheckOnly && s.CheckNote is not null ? $"（{s.CheckNote}）" : "")
            };
            Grid.SetColumn(tb, 0);
            row.Children.Add(tb);

            var canApply = s.Error is null && s.LatestVersion is not null && !s.CheckOnly &&
                           ToolsUpdateService.LooksNewer(s.CurrentVersion, s.LatestVersion);
            if (canApply)
            {
                var applyBtn = new Button
                {
                    Content = "更新",
                    MinWidth = 64,
                    Margin = new Thickness(8, 0, 0, 0),
                    Tag = s
                };
                applyBtn.Click += OnToolsApply;
                Grid.SetColumn(applyBtn, 1);
                row.Children.Add(applyBtn);
            }
            if (s.HasOverride)
            {
                var restoreBtn = new Button
                {
                    Content = "恢复内置",
                    MinWidth = 84,
                    Margin = new Thickness(8, 0, 0, 0),
                    Tag = s.Id
                };
                restoreBtn.Click += OnToolsRestore;
                Grid.SetColumn(restoreBtn, 2);
                row.Children.Add(restoreBtn);
            }
            ToolsUpdList.Children.Add(row);
        }
    }

    private async void OnToolsApply(object sender, RoutedEventArgs e)
    {
        if (_toolsBusy || _rootBusy) return;
        if ((sender as Button)?.Tag is not ToolsUpdateService.ComponentStatus s) return;
        _toolsBusy = true;
        ToolsCheckBtn.IsEnabled = false;
        ToolsCancelBtn.Visibility = Visibility.Visible;
        _toolsCts = new CancellationTokenSource();
        var stage = "准备";
        ToolsProgress.Visibility = Visibility.Visible;
        ToolsProgress.IsIndeterminate = true;
        ToolsProgress.Value = 0;
        // 小资产（ko/kpimg 不足 1MB）用 KB，别显示成 0/0 MB
        static string FmtSize(long got, long total) => total switch
        {
            0 => got >= 1048576 ? $"{got / 1048576.0:F1} MB" : $"{got / 1024} KB",
            >= 1048576 => $"{got / 1048576.0:F1}/{total / 1048576.0:F1} MB",
            _ => $"{got / 1024}/{total / 1024} KB"
        };
        try
        {
            var prog = new Progress<(long Got, long Total, int Index, int Count, string Name)>(t =>
            {
                var file = $"下载 {t.Index}/{t.Count} {t.Name}";
                ToolsUpdStatus.Text = t.Total > 0
                    ? $"{s.Name}：{file} · {t.Got * 100 / t.Total}%（{FmtSize(t.Got, t.Total)}）"
                    : $"{s.Name}：{file} · 已下载 {FmtSize(t.Got, 0)}";
                if (t.Total > 0)
                {
                    ToolsProgress.IsIndeterminate = false;
                    ToolsProgress.Value = Math.Clamp(t.Got * 100.0 / t.Total, 0, 100);
                }
                else
                {
                    ToolsProgress.IsIndeterminate = true;
                }
            });
            var tag = await ToolsUpdateService.ApplyAsync(s.Id,
                msg =>
                {
                    stage = msg;
                    DispatcherQueue.TryEnqueue(() => ToolsUpdStatus.Text = msg);
                },
                prog, _toolsCts.Token);
            var idx = _toolsStatus?.FindIndex(x => x.Id == s.Id) ?? -1;
            if (_toolsStatus is not null && idx >= 0)
                _toolsStatus[idx] = _toolsStatus[idx] with
                {
                    AppliedVersion = tag,
                    CurrentVersion = tag,
                    HasOverride = true
                };
            RenderToolsRows();
            ToolsUpdStatus.Text = $"{s.Name} 已更新到 {tag}";
            Logs.Log("ok", $"[+] 工具组件 {s.Id} 更新到 {tag}");
        }
        catch (OperationCanceledException) { ToolsUpdStatus.Text = "已取消"; }
        catch (Exception ex)
        {
            var detail = ex.InnerException is { } inner && !string.Equals(inner.Message, ex.Message, StringComparison.Ordinal)
                ? $"{ex.Message}（{inner.Message}）"
                : ex.Message;
            ToolsUpdStatus.Text = $"{s.Name} 在「{stage}」失败（现有文件未受影响）：{detail}";
            Logs.Log("err", $"[-] 组件 {s.Id} 更新失败（{stage}）: {ex}");
            try { EncryptedLogger.Log("ERROR", "工具组件更新", $"id={s.Id}, stage={stage}\n{ex}"); } catch { }
        }
        finally
        {
            _toolsBusy = false;
            ToolsCheckBtn.IsEnabled = true;
            ToolsCancelBtn.Visibility = Visibility.Collapsed;
            ToolsProgress.Visibility = Visibility.Collapsed;
            ToolsProgress.IsIndeterminate = false;
            ToolsProgress.Value = 0;
            _toolsCts?.Dispose();
            _toolsCts = null;
        }
    }

    private void OnToolsRestore(object sender, RoutedEventArgs e)
    {
        if (_toolsBusy) return;
        if ((sender as Button)?.Tag is not string id) return;
        try
        {
            ToolsUpdateService.RestoreBuiltin(id);
            var idx = _toolsStatus?.FindIndex(x => x.Id == id) ?? -1;
            if (_toolsStatus is not null && idx >= 0)
                _toolsStatus[idx] = _toolsStatus[idx] with
                {
                    AppliedVersion = null,
                    CurrentVersion = _toolsStatus[idx].BuiltinVersion,
                    HasOverride = false
                };
            RenderToolsRows();
            ToolsUpdStatus.Text = "已恢复内置版本（覆盖文件已删除）";
            Logs.Log("ok", $"[+] 工具组件 {id} 已恢复内置");
        }
        catch (Exception ex)
        {
            ToolsUpdStatus.Text = "恢复失败：" + ex.Message;
            Logs.Log("err", $"[-] 恢复内置失败: {ex.Message}");
        }
    }

    private void OnToolsCancel(object sender, RoutedEventArgs e)
    {
        try { _toolsCts?.Cancel(); } catch { }
    }

    /// <summary>
    /// 登录入口走全局通道 GitHubAuth（与标题栏 / 内核编译页共用一套设备码流程和一份令牌）：
    /// 没令牌时点 = 登录，有令牌时点 = 退出。不占用「检查更新」的配额，
    /// 登录成功的意义就是把 GitHub 查询配额从 60 提到 5000 次/小时。
    /// </summary>
    private async void OnToolsLogin(object sender, RoutedEventArgs e)
    {
        if (_toolsBusy)
        {
            ToolsUpdStatus.Text = "正在检查/更新/登录中，等当前操作结束再操作";
            return;
        }
        if (GitHubAuth.HasToken)
        {
            GitHubAuth.Logout();
            ToolsUpdStatus.Text = "已退出登录（GitHub 查询配额回到 60 次/小时）";
            Logs.Log("info", "[*] 已退出 GitHub 登录");
            return;
        }
        _toolsBusy = true;
        ToolsLoginBtn.IsEnabled = false;
        ToolsCheckBtn.IsEnabled = false;
        ToolsCancelBtn.Visibility = Visibility.Visible;
        _toolsCts = new CancellationTokenSource();
        try
        {
            var ok = await GitHubAuth.LoginWithDeviceFlowAsync(
                msg => DispatcherQueue.TryEnqueue(() => ToolsUpdStatus.Text = msg), _toolsCts.Token);
            if (ok)
            {
                Logs.Log("ok", "[+] GitHub 登录成功（工具组件更新卡片触发）");
                try { EncryptedLogger.Log("INFO", "工具组件更新", "GitHub 设备码登录成功"); } catch { }
                ToolsUpdStatus.Text = "已登录 GitHub（API 配额 5000 次/小时），点「检查更新」重试";
            }
        }
        finally
        {
            _toolsBusy = false;
            ToolsLoginBtn.IsEnabled = true;
            ToolsCheckBtn.IsEnabled = true;
            ToolsCancelBtn.Visibility = Visibility.Collapsed;
            _toolsCts?.Dispose();
            _toolsCts = null;
        }
    }
}
