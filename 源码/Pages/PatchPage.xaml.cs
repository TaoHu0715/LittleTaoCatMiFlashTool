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
    /// <summary>模块是否已标记在下次重启时卸载。</summary>
    public bool? PendingRemoval { get; set; }
    /// <summary>KernelSU 新安装/更新尚未在重启阶段应用。</summary>
    public bool? PendingApply { get; set; }
    /// <summary>模块是否带 action.sh（可执行动作）。</summary>
    public bool HasAction { get; set; }

    /// <summary>仅当模块带 WebUI 时才显示 WebUI 按钮。</summary>
    public Visibility WebUiVisibility => HasWebUi ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>模块卸载标记读取失败时仍显示未知状态，避免误认为正常模块。</summary>
    public string RemovalStatusText => PendingRemoval switch
    {
        true => "待重启卸载",
        false => "",
        null => "卸载状态未知"
    };

    public Visibility RemovalStatusVisibility =>
        PendingRemoval == false ? Visibility.Collapsed : Visibility.Visible;

    public string ApplyStatusText => PendingApply switch
    {
        true => "待重启生效",
        false => "",
        null => "应用状态未知"
    };

    public Visibility ApplyStatusVisibility =>
        PendingApply == false ? Visibility.Collapsed : Visibility.Visible;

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
            ["sukisu"] = ("SukiSU Nova", "官方 ksud 修补，SukiSU Nova 专用 LKM + 配套 ksuinit", true, false),
            ["resukisu"] = ("BakaSU", "官方 ksud 修补，使用 BakaSU 专用 ARM64 LKM + 配套 ksuinit（组件位于 bakasu 目录）", true, false),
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
        if (!string.IsNullOrEmpty(App.PendingPatchFile))
            OpenRootPatchTab();
        // 页面为缓存模式（Loaded 只触发一次）：每次导航回来时，若停在模块管理 tab 则刷新
        if (MainPivot.SelectedIndex == ModulesTab)
        {
            _lastPivotIndex = ModulesTab;
            _ = RefreshModulesDelayedAsync();
        }
    }

    private int _lastPivotIndex;

    /// <summary>切到手动「Root 修补」标签，并接收外部页面发送过来的镜像 / AK3 文件。</summary>
    public void OpenRootPatchTab()
    {
        MainPivot.SelectedIndex = RootPatchTab;
        _lastPivotIndex = RootPatchTab;
        ApplyPendingPatchFile();
    }

    private void ApplyPendingPatchFile()
    {
        if (string.IsNullOrEmpty(App.PendingPatchFile)) return;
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
            ModeBox.SelectedIndex = 0;
            ImageBox.Text = file;
        }
        UpdatePanels();
        Logs.Log("info", $"[*] 已接收文件: {file}");
    }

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
            OpenRootPatchTab();
    }

    private void OnFieldChanged(object sender, RoutedEventArgs? e)
    {
        var isAk3 = (ModeBox.SelectedItem as ComboBoxItem)?.Tag as string == "ak3";
        GoButton.IsEnabled = isAk3
            ? !string.IsNullOrWhiteSpace(ImageBox.Text) && !string.IsNullOrWhiteSpace(Ak3Box.Text)
            : !string.IsNullOrWhiteSpace(ImageBox.Text);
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

    // ==================== 杂项：模块安装 ====================

    // ==================== 小米一键Root ====================

    /// <summary>「模块管理」tab 下标（一键Root 插入到第 0 位后顺移）。</summary>
    private const int ModulesTab = 2;
    private const int RootPatchTab = 1;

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

    private bool _moduleInstalling;

    // ==================== 模块管理 ====================

    private bool _refreshingModules; // 防重入：async void + 多处自动触发，并发跑会把列表和 su 探针执行两遍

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

    // ==================== 管理器安装包获取 ====================

    private bool _getApkBusy;
    private string? _lastManagerApkPath;

    /// <summary>provider → 管理器包名（用于"已安装则跳过下载"检测）。包名不确定的留空数组，
    /// 直接 install -r（重复安装无害，就地更新且保数据）。</summary>
    private static readonly Dictionary<string, string[]> ManagerPackages = new()
    {
        ["kernelsu"] = new[] { "me.weishu.kernelsu" },
        ["sukisu"] = new[] { "com.sukisu.nova" },
        ["resukisu"] = new[] { "com.resukisu.resukisu" },
        ["apatch"] = new[] { "com.bmax.apatch" },
        ["magisk"] = new[] { "com.topjohnwu.magisk" },
    };

    // ==================== WebUI 支持 ====================

    private readonly Dictionary<string, bool> _moduleHasWebUi = new();

    // ==================== 工具组件更新（Root 组件在线更新 + 内置兜底） ====================
    private bool _toolsBusy;
    private CancellationTokenSource? _toolsCts;
    private List<ToolsUpdateService.ComponentStatus>? _toolsStatus;
}
