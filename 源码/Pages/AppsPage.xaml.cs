using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RomExtractor.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace RomExtractor.Pages;



public class AppInfo
{
    public string PackageName { get; set; } = "";
    public string AppName { get; set; } = "";
    public string Version { get; set; } = "";
    public string SdkLevel { get; set; } = "";
    public string Display => string.IsNullOrEmpty(AppName) ? PackageName : AppName;
}

/// <summary>待安装 APK 项，带勾选状态（默认勾选）。</summary>
public class ApkEntry
{
    public required string Path { get; set; }
    public bool IsChecked { get; set; } = true;
}

public sealed partial class AppsPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private readonly List<AppInfo> _allApps = new();
    private readonly ObservableCollection<AppInfo> _displayApps = new();
    private CancellationTokenSource? _cts;
    private string _currentPkg = "";
    private readonly ObservableCollection<ApkEntry> _apkFiles = new();

    public AppsPage()
    {
        this.InitializeComponent();
        AppListView.ItemsSource = _displayApps;
        MainWindow.SelectedSerialChanged += OnGlobalSerialChanged;
    }

    /// <summary>拔线/换设备时清掉旧列表，避免断开后残留上一台设备的数据。</summary>
    private void OnGlobalSerialChanged(string? serial)
    {
        _currentPkg = "";
        if (serial is null)
        {
            if (_allApps.Count > 0)
            {
                _allApps.Clear();
                _displayApps.Clear();
                AppCountText.Text = "设备已断开，列表已清空";
                StatusText.Text = "设备断开";
                Logs.Log("warn", "[!] 设备断开，应用列表已清空");
            }
            return;
        }
        if (_allApps.Count > 0)
        {
            _allApps.Clear();
            _displayApps.Clear();
            AppCountText.Text = "设备已切换，请重新获取列表";
            StatusText.Text = " ";
            Logs.Log("info", "[*] 设备已切换，旧应用列表已清空");
        }
    }

    private string? Adb => AndroidTools.ToolPath("adb.exe");

    private async Task<List<string>> RunAdb(string args, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        if (Adb is null) { Logs.Log("err", "[-] 未找到 adb.exe"); return new(); }
        return await AndroidTools.RunToolLines(Adb, args, ct, timeout ?? TimeSpan.FromSeconds(10));
    }

    private async Task<string> GetSerial()
    {
        // 优先全局设备选择器：绝不能无视用户选择静默取 adb 第一台（否则多设备时会投到别的机器）
        var sel = MainWindow.SelectedSerial;
        if (!string.IsNullOrEmpty(sel)) return sel;
        // 未选择时才回退 adb devices 第一台
        var lines = await RunAdb("devices");
        var hit = lines.FirstOrDefault(l => l.Contains('\t') && !l.Contains("List") && !l.Contains("offline") && !l.Contains("unauthorized"));
        return hit?.Split('\t')[0] ?? "";
    }

    private async Task<string> RunAdbCommand(string description, string args, string? serialHint = null)
    {
        var serial = serialHint ?? await GetSerial();
        if (string.IsNullOrEmpty(serial))
        {
            Logs.Log("warn", $"[!] {description}: 未检测到设备");
            StatusText.Text = "未检测到设备";
            return "未检测到设备";
        }
        Logs.Log("info", $"[*] {description}: adb -s {serial} {args}");
        StatusText.Text = $"正在执行: {description}...";
        try
        {
            var lines = await RunAdb($"-s {serial} {args}");
            var result = string.Join("\n", lines);
            Logs.Log("ok", $"[+] {description} 完成");
            try { EncryptedLogger.LogCommand($"adb -s {serial} {args}", result, 0, TimeSpan.Zero); } catch { }
            StatusText.Text = $"{description} 完成";
            return result;
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {description} 失败: {ex.Message}");
            StatusText.Text = $"失败: {ErrorText.Describe(ex)}";
            return ex.Message;
        }
    }

    private bool _loadingApps;

    private async void OnLoadApps(object sender, RoutedEventArgs e)
    {
        if (_loadingApps) return; // 全程 10-40 秒，防连点并发跑两遍
        _loadingApps = true;
        LoadAppsBtn.IsEnabled = false;
        CancelLoadBtn.Visibility = Visibility.Visible;
        try
        {
            await LoadAppsCoreAsync();
        }
        finally
        {
            _loadingApps = false;
            LoadAppsBtn.IsEnabled = true;
            CancelLoadBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCancelLoadApps(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
        StatusText.Text = "正在取消…";
        Logs.Log("warn", "[!] 已请求取消获取应用列表");
    }

    private async Task LoadAppsCoreAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        StatusText.Text = "正在获取应用列表...";
        Logs.Log("info", "[*] 获取应用列表...");
        try
        {
            var serial = await GetSerial();
            if (string.IsNullOrEmpty(serial)) { StatusText.Text = "未检测到设备"; Logs.Log("warn", "[!] 未检测到设备"); return; }

            // 1. 推送 list_apps 到设备
            var listAppsPath = Path.Combine(AppContext.BaseDirectory, "tools", "list_apps");
            if (!File.Exists(listAppsPath))
            {
                Logs.Log("warn", "[!] 未找到 list_apps，回退到 aapt2 模式");
                await LoadAppsFallback(serial, ct);
                return;
            }

            StatusText.Text = "正在推送 list_apps...";
            await RunAdb($"-s {serial} push \"{listAppsPath}\" /data/local/tmp/", ct);
            await RunAdb($"-s {serial} shell chmod 755 /data/local/tmp/list_apps", ct);

            // 2. 运行 list_apps 获取所有应用的 包名+显示名称
            StatusText.Text = "正在获取应用名称...";
            var listAppsOutput = await RunAdb($"-s {serial} shell /data/local/tmp/list_apps", ct);

            // 解析 list_apps 输出: "uid packageName displayName"
            // 注意：displayName 可能含空格，所以 split 限 3 段
            var nameMap = new Dictionary<string, string>();
            foreach (var line in listAppsOutput)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split(new[] { ' ' }, 3, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3)
                {
                    // parts[0]=uid, parts[1]=packageName, parts[2]=displayName
                    nameMap[parts[1]] = parts[2];
                }
                else if (parts.Length == 2)
                {
                    // 有些 list_apps 版本只输出 packageName displayName（无 uid）
                    nameMap[parts[0]] = parts[1];
                }
            }
            Logs.Log("ok", $"[+] 获取到 {nameMap.Count} 个应用名称");

            // 3. 获取包列表：始终拉全量（含系统应用），显示与否交给本地过滤。
            // 之前按开关决定是否带 -3：关着加载后「显示系统应用」开关就成了陷阱——
            // 本地缓存里根本没有系统应用，再怎么开开关也刷不出来
            var pkgLines = await RunAdb($"-s {serial} shell pm list packages", ct);

            // 4. 一次性 dumpsys package 全量拿版本信息（替代逐包查询，快几十倍）
            StatusText.Text = "正在解析版本信息...";
            var verMap = new Dictionary<string, (string Ver, string Sdk)>();
            try
            {
                var dumpAll = await RunAdb($"-s {serial} shell dumpsys package", ct, TimeSpan.FromSeconds(40));
                string? curPkg = null;
                foreach (var line in dumpAll)
                {
                    var pm = Regex.Match(line, @"^\s*Package\s+\[([\w.\-]+)\]");
                    if (pm.Success)
                    {
                        curPkg = pm.Groups[1].Value;
                        verMap[curPkg] = ("", "");
                        continue;
                    }
                    if (curPkg is null) continue;
                    var vm = Regex.Match(line, @"versionName=([^\s]+)");
                    if (vm.Success) verMap[curPkg] = (vm.Groups[1].Value, verMap[curPkg].Sdk);
                    var sm = Regex.Match(line, @"targetSdk=(\d+)");
                    if (sm.Success) verMap[curPkg] = (verMap[curPkg].Ver, $"SDK{sm.Groups[1].Value}");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Logs.Log("warn", $"[!] dumpsys 批量读取失败（{ex.Message}），将跳过版本信息");
            }

            _allApps.Clear();
            _displayApps.Clear();

            var processed = 0;
            var total = pkgLines.Count;

            foreach (var line in pkgLines)
            {
                if (ct.IsCancellationRequested) break;
                var pkg = line.Replace("package:", "").Trim();
                if (string.IsNullOrEmpty(pkg)) continue;

                var info = new AppInfo
                {
                    PackageName = pkg,
                    AppName = nameMap.TryGetValue(pkg, out var displayName) ? displayName : pkg.Split('.').LastOrDefault() ?? pkg
                };
                if (verMap.TryGetValue(pkg, out var v))
                {
                    info.Version = v.Ver;
                    info.SdkLevel = v.Sdk;
                }

                _allApps.Add(info);
                processed++;
                if (processed % 100 == 0)
                    StatusText.Text = $"正在解析 {processed}/{total}...";
            }

            // 5. 清理
            await RunAdb($"-s {serial} shell rm /data/local/tmp/list_apps", ct);

            ApplyFilter();
            Logs.Log("ok", $"[+] 获取到 {_allApps.Count} 个应用");
            if (_allApps.Count > 0)
                Logs.Log("info", $"[*] 清单(前10): {string.Join(", ", _allApps.Take(10).Select(a => a.AppName))} … 共 {_allApps.Count} 个（全量见 session 日志）");
            try { EncryptedLogger.Log("INFO", "应用列表加载", $"count={_allApps.Count}, apps=[{DescribeApps(_allApps)}]"); } catch { }
            StatusText.Text = $"获取到 {_allApps.Count} 个应用";
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); StatusText.Text = $"失败: {ErrorText.Describe(ex)}"; }
    }

    private async Task LoadAppsFallback(string serial, CancellationToken ct)
    {
        // 同主路径：始终拉全量包名，显示交给本地过滤
        var pkgLines = await RunAdb($"-s {serial} shell pm list packages", ct);

        _allApps.Clear();

        foreach (var line in pkgLines)
        {
            if (ct.IsCancellationRequested) break;
            var pkg = line.Replace("package:", "").Trim();
            if (string.IsNullOrEmpty(pkg)) continue;
            _allApps.Add(new AppInfo { PackageName = pkg, AppName = pkg.Split('.').LastOrDefault() ?? pkg });
        }

        ApplyFilter();
        Logs.Log("ok", $"[+] 获取到 {_allApps.Count} 个应用（无显示名称）");
        try { EncryptedLogger.Log("INFO", "应用列表加载(无名称fallback)", $"count={_allApps.Count}, apps=[{DescribeApps(_allApps)}]"); } catch { }
        StatusText.Text = $"获取到 {_allApps.Count} 个应用";
    }

    /// <summary>多选开关：切 ListView.SelectionMode；关闭时清选择。</summary>
    private void OnMultiSelectToggled(object sender, RoutedEventArgs e)
    {
        if (AppListView is null) return;
        AppListView.SelectionMode = MultiSelectToggle.IsOn ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single;
        if (MultiSelectToggle.IsOn)
        {
            StatusText.Text = "多选已开启：点选多个应用后可批量操作";
        }
        else
        {
            AppListView.SelectedItem = null;
            _currentPkg = "";
            StatusText.Text = "多选已关闭";
        }
    }

    /// <summary>当前操作目标：多选取全部选中项，单选取当前项。</summary>
    private List<string> GetTargetPkgs()
    {
        if (MultiSelectToggle is { IsOn: true } && AppListView.SelectedItems.Count > 0)
            return AppListView.SelectedItems.OfType<AppInfo>().Select(a => a.PackageName).Distinct().ToList();
        return IsValidPackageName(_currentPkg) ? new List<string> { _currentPkg } : new List<string>();
    }

    /// <summary>应用清单日志摘要：AppName (PackageName) 逗号拼接。</summary>
    private static string DescribeApps(IEnumerable<AppInfo> apps)
        => string.Join(", ", apps.Select(a => $"{a.AppName} ({a.PackageName})"));

    private void OnSearchChanged(object sender, TextChangedEventArgs e) { ApplyFilter(); }
    private void OnShowSystemToggled(object sender, RoutedEventArgs e)
    {
        // 只过滤本地数据，不重新加载
        if (_allApps.Count > 0) ApplyFilter();
    }

    private void ApplyFilter()
    {
        var query = SearchBox.Text?.Trim().ToLowerInvariant() ?? "";
        var showSystem = ShowSystemToggle.IsOn;
        _displayApps.Clear();
        foreach (var app in _allApps)
        {
            // 过滤系统应用（按常见系统包名前缀启发式判断；原代码里的
            // "!StartsWith(\"-3\")" 是把 pm list packages 的 -3 参数误当输出格式，恒为 true，已移除）
            if (!showSystem && !IsThirdPartyApp(app.PackageName))
                continue;

            if (string.IsNullOrEmpty(query) ||
                app.PackageName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                app.AppName.Contains(query, StringComparison.OrdinalIgnoreCase))
                _displayApps.Add(app);
        }
        AppCountText.Text = $"共 {_displayApps.Count} 个应用";
    }

    private static bool IsThirdPartyApp(string packageName)
    {
        // 简单判断：非 a. / android. / com.android. / com.google. / org.chromium. 开头的通常是第三方应用
        var sysPrefixes = new[] { "a.", "android.", "com.android.", "com.google.", "org.chromium.", "com.qualcomm.", "com.mediatek." };
        return !sysPrefixes.Any(p => packageName.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsValidPackageName(string pkg) =>
        !string.IsNullOrEmpty(pkg) && Regex.IsMatch(pkg, @"^[a-zA-Z0-9._]+$");

    private void OnAppSelected(object sender, SelectionChangedEventArgs e)
    {
        if (MultiSelectToggle is { IsOn: true })
        {
            if (AppListView.SelectedItem is AppInfo last) _currentPkg = last.PackageName;
            var n = AppListView.SelectedItems.Count;
            StatusText.Text = n > 0 ? $"已选 {n} 个应用" : " ";
            return;
        }
        if (AppListView.SelectedItem is AppInfo app)
        {
            _currentPkg = app.PackageName;
            StatusText.Text = $"已选择: {app.AppName} ({app.PackageName})";
        }
    }

    private async void OnLaunch(object sender, RoutedEventArgs e)
    {
        var pkgs = GetTargetPkgs();
        if (pkgs.Count == 0) { StatusText.Text = "请先选择一个应用"; return; }
        var serial = await GetSerial();
        if (string.IsNullOrEmpty(serial)) { StatusText.Text = "未检测到设备"; return; }
        foreach (var pkg in pkgs)
            await RunAdb($"-s {serial} shell monkey -p {pkg} -c android.intent.category.LAUNCHER 1");
        StatusText.Text = pkgs.Count == 1 ? $"已启动 {pkgs[0]}" : $"已启动 {pkgs.Count} 个应用";
    }

    private async void OnForceStop(object sender, RoutedEventArgs e)
    {
        var pkgs = GetTargetPkgs();
        if (pkgs.Count == 0) { StatusText.Text = "请先选择一个应用"; return; }
        var serial = await GetSerial();
        if (string.IsNullOrEmpty(serial)) { StatusText.Text = "未检测到设备"; return; }
        foreach (var pkg in pkgs) await RunAdbCommand($"强制停止 {pkg}", $"shell am force-stop {pkg}", serial);
    }

    // 「激活应用」按钮已移除：它与「启用」执行完全相同的 pm enable，两个按钮一个含义只会让用户困惑

    private async void OnDisable(object sender, RoutedEventArgs e)
    {
        var pkgs = GetTargetPkgs();
        if (pkgs.Count == 0) { StatusText.Text = "请先选择一个应用"; return; }
        var what = pkgs.Count == 1 ? $"禁用 {pkgs[0]}？" : $"禁用选中的 {pkgs.Count} 个应用？";
        var dlg = new ContentDialog { Title = "确认禁用", Content = what + "禁用后应用将从界面消失。", PrimaryButtonText = "禁用", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var serial = await GetSerial();
        if (string.IsNullOrEmpty(serial)) { StatusText.Text = "未检测到设备"; return; }
        foreach (var pkg in pkgs) await RunAdbCommand($"禁用 {pkg}", $"shell pm disable-user --user 0 {pkg}", serial);
    }

    private async void OnEnable(object sender, RoutedEventArgs e)
    {
        var pkgs = GetTargetPkgs();
        if (pkgs.Count == 0) { StatusText.Text = "请先选择一个应用"; return; }
        var serial = await GetSerial();
        if (string.IsNullOrEmpty(serial)) { StatusText.Text = "未检测到设备"; return; }
        foreach (var pkg in pkgs) await RunAdbCommand($"启用 {pkg}", $"shell pm enable {pkg}", serial);
    }

    private async void OnExtractApk(object sender, RoutedEventArgs e)
    {
        var pkgs = GetTargetPkgs();
        if (pkgs.Count == 0) { StatusText.Text = "请先选择一个应用"; return; }
        var serial = await GetSerial();
        if (string.IsNullOrEmpty(serial)) { StatusText.Text = "未检测到设备"; return; }

        // 批量：不逐个弹保存框，自动存到 下载\TaoCat\APK\
        if (pkgs.Count > 1)
        {
            try
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "TaoCat", "APK");
                Directory.CreateDirectory(folder);
                var ok = 0;
                for (var i = 0; i < pkgs.Count; i++)
                {
                    var pkg = pkgs[i];
                    StatusText.Text = $"正在提取 {i + 1}/{pkgs.Count}: {pkg}";
                    var lines = await RunAdb($"-s {serial} shell pm path {pkg}");
                    var apkPath = lines.FirstOrDefault(l => l.StartsWith("package:"))?.Replace("package:", "").Trim();
                    if (string.IsNullOrEmpty(apkPath)) { Logs.Log("warn", $"[!] {pkg}: 无法获取 APK 路径"); continue; }
                    var dest = Path.Combine(folder, $"{pkg}.apk");
                    await RunAdb($"-s {serial} pull \"{apkPath}\" \"{dest}\"");
                    Logs.Log("ok", $"[+] 已保存: {dest}");
                    ok++;
                }
                Logs.Log("ok", $"[+] 批量提取完成: {ok}/{pkgs.Count} 个 → {folder}");
                StatusText.Text = $"批量提取完成 {ok}/{pkgs.Count} → {folder}";
            }
            catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); StatusText.Text = $"失败: {ErrorText.Describe(ex)}"; }
            return;
        }

        var pkg1 = pkgs[0];
        try
        {
            StatusText.Text = $"正在提取 {pkg1} 的 APK...";
            var lines1 = await RunAdb($"-s {serial} shell pm path {pkg1}");
            var apkPath1 = lines1.FirstOrDefault(l => l.StartsWith("package:"))?.Replace("package:", "").Trim();
            if (string.IsNullOrEmpty(apkPath1)) { StatusText.Text = "无法获取 APK 路径"; return; }
            var savePicker = new FileSavePicker();
            savePicker.SuggestedStartLocation = PickerLocationId.Downloads;
            savePicker.FileTypeChoices.Add("APK 文件", new[] { ".apk" });
            savePicker.SuggestedFileName = $"{pkg1}.apk";
            var hwnd = WindowNative.GetWindowHandle(App.MainWindowInstance);
            InitializeWithWindow.Initialize(savePicker, hwnd);
            var file = await savePicker.PickSaveFileAsync();
            if (file is null) { StatusText.Text = "已取消"; return; }
            var localPath = Path.GetTempFileName();
            // 设备端路径要加引号：含空格的路径不加引号会被拆成两个参数
            await RunAdb($"-s {serial} pull \"{apkPath1}\" \"{localPath}\"");
            File.Copy(localPath, file.Path, true);
            try { File.Delete(localPath); } catch { }
            Logs.Log("ok", $"[+] APK 已保存: {file.Path}");
            StatusText.Text = $"已提取到: {file.Path}";
        }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); StatusText.Text = $"失败: {ErrorText.Describe(ex)}"; }
    }

    private async void OnUninstall(object sender, RoutedEventArgs e)
    {
        var pkgs = GetTargetPkgs();
        if (pkgs.Count == 0) { StatusText.Text = "请先选择一个应用"; return; }
        var what = pkgs.Count == 1 ? $"卸载 {pkgs[0]}？" : $"卸载选中的 {pkgs.Count} 个应用？";
        var dlg = new ContentDialog
        {
            Title = "确认卸载",
            Content = what + "\n\n普通应用会正常卸载；系统预装应用只会对当前用户卸载，系统分区里的预装文件仍会保留。",
            PrimaryButtonText = "卸载",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var serial = await GetSerial();
        if (string.IsNullOrEmpty(serial)) { StatusText.Text = "未检测到设备"; return; }
        foreach (var pkg in pkgs) await UninstallPackageAsync(pkg, serial, keepData: false);
    }

    private async void OnUninstallKeepData(object sender, RoutedEventArgs e)
    {
        var pkgs = GetTargetPkgs();
        if (pkgs.Count == 0) { StatusText.Text = "请先选择一个应用"; return; }
        var what = pkgs.Count == 1 ? $"保留数据卸载 {pkgs[0]}？" : $"保留数据卸载选中的 {pkgs.Count} 个应用？";
        var dlg = new ContentDialog { Title = "确认卸载", Content = what, PrimaryButtonText = "卸载", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var serial = await GetSerial();
        if (string.IsNullOrEmpty(serial)) { StatusText.Text = "未检测到设备"; return; }
        foreach (var pkg in pkgs) await UninstallPackageAsync(pkg, serial, keepData: true);
    }

    /// <summary>按设备实际包类型卸载：普通应用全局卸载，系统应用仅从当前用户移除；
    /// 检查包管理器回执并复查当前用户的包列表，避免 adb 进程退出码为 0 就误报成功。</summary>
    private async Task<bool> UninstallPackageAsync(string packageName, string serial, bool keepData)
    {
        var description = keepData ? $"保留数据卸载 {packageName}" : $"卸载 {packageName}";
        if (!IsValidPackageName(packageName))
        {
            Logs.Log("err", $"[-] 拒绝卸载无效包名：{packageName}");
            return false;
        }

        StatusText.Text = $"正在识别应用类型：{packageName}";
        try
        {
            var userLines = await RunAdb($"-s {serial} shell am get-current-user", timeout: TimeSpan.FromSeconds(10));
            if (userLines.Count == 0 || !int.TryParse(userLines[^1], out var userId) || userId < 0)
            {
                Logs.Log("err", $"[-] 无法确定当前 Android 用户，已取消卸载：{packageName}");
                StatusText.Text = "无法确定当前 Android 用户，未卸载";
                return false;
            }

            var userArg = $"--user {userId}";
            var expectedLine = $"package:{packageName}";
            var systemPackages = await RunAdb(
                $"-s {serial} shell pm list packages {userArg} -s {packageName}",
                timeout: TimeSpan.FromSeconds(15));
            var thirdPartyPackages = await RunAdb(
                $"-s {serial} shell pm list packages {userArg} -3 {packageName}",
                timeout: TimeSpan.FromSeconds(15));
            var isSystem = systemPackages.Any(line => string.Equals(line, expectedLine, StringComparison.Ordinal));
            var isThirdParty = thirdPartyPackages.Any(line => string.Equals(line, expectedLine, StringComparison.Ordinal));
            if (!isSystem && !isThirdParty)
            {
                Logs.Log("err", $"[-] 无法确认 {packageName} 是系统应用还是普通应用，未执行卸载");
                StatusText.Text = $"无法识别应用类型：{packageName}，未卸载";
                return false;
            }

            var keepArg = keepData ? "-k " : "";
            var userScope = isSystem ? $"{userArg} " : "";
            var command = $"shell pm uninstall {keepArg}{userScope}{packageName}";
            Logs.Log("info", $"[*] {description}（{(isSystem ? $"系统应用，仅用户 {userId}" : "普通应用")}）: adb -s {serial} {command}");
            StatusText.Text = $"正在{description}…";

            var output = await RunAdb($"-s {serial} {command}", timeout: TimeSpan.FromSeconds(60));
            if (!output.Any(line => string.Equals(line, "Success", StringComparison.OrdinalIgnoreCase)))
            {
                var detail = output.Count == 0 ? "设备未返回卸载结果" : string.Join(" | ", output);
                Logs.Log("err", $"[-] {description}失败：{detail}");
                StatusText.Text = $"{description}失败：{detail}";
                try { EncryptedLogger.Log("ERROR", "应用卸载结果", $"pkg={packageName}, system={isSystem}, user={userId}, result={detail}"); } catch { }
                return false;
            }

            var remaining = await RunAdb(
                $"-s {serial} shell pm list packages --user {userId} {packageName}",
                timeout: TimeSpan.FromSeconds(15));
            if (remaining.Any(line => string.Equals(line, expectedLine, StringComparison.Ordinal)))
            {
                const string detail = "设备返回 Success，但应用仍在当前用户的已安装列表中";
                Logs.Log("err", $"[-] {description}未生效：{detail}");
                StatusText.Text = $"{description}未生效：{detail}";
                try { EncryptedLogger.Log("ERROR", "应用卸载结果", $"pkg={packageName}, system={isSystem}, user={userId}, result=Success, verify=still-installed"); } catch { }
                return false;
            }

            _allApps.RemoveAll(app => string.Equals(app.PackageName, packageName, StringComparison.Ordinal));
            if (string.Equals(_currentPkg, packageName, StringComparison.Ordinal)) _currentPkg = "";
            ApplyFilter();

            var scopeNote = isSystem ? $"（仅从当前用户 {userId} 移除，系统预装文件仍保留）" : "";
            Logs.Log("ok", $"[+] {description}成功{scopeNote}");
            StatusText.Text = $"{description}完成{scopeNote}";
            try { EncryptedLogger.Log("INFO", "应用卸载结果", $"pkg={packageName}, system={isSystem}, user={userId}, keepData={keepData}, ok=true"); } catch { }
            return true;
        }
        catch (Exception ex)
        {
            Logs.Log("err", $"[-] {description}失败：{ErrorText.Describe(ex)}");
            StatusText.Text = $"{description}失败：{ErrorText.Describe(ex)}";
            try { EncryptedLogger.Log("ERROR", "应用卸载结果", $"pkg={packageName}, keepData={keepData}, error={ex}"); } catch { }
            return false;
        }
    }

    private async void OnClearData(object sender, RoutedEventArgs e)
    {
        var pkgs = GetTargetPkgs();
        if (pkgs.Count == 0) { StatusText.Text = "请先选择一个应用"; return; }
        var what = pkgs.Count == 1 ? $"清除 {pkgs[0]} 的全部数据？不可恢复！" : $"清除选中 {pkgs.Count} 个应用的全部数据？不可恢复！";
        var dlg = new ContentDialog { Title = "确认清除数据", Content = what, PrimaryButtonText = "清除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var serial = await GetSerial();
        if (string.IsNullOrEmpty(serial)) { StatusText.Text = "未检测到设备"; return; }
        foreach (var pkg in pkgs) await RunAdbCommand($"清除数据 {pkg}", $"shell pm clear {pkg}", serial);
    }

    private bool _startingCast;

    /// <summary>投屏：单选=单独投屏；多选=多应用同时投屏（每个应用一个虚拟屏窗口，Android 14+）。</summary>
    private async void OnCastApp(object sender, RoutedEventArgs e)
    {
        if (_startingCast) return;
        var pkgs = GetTargetPkgs();
        if (pkgs.Count == 0) { StatusText.Text = "请先选择一个应用"; return; }

        _startingCast = true;
        try
        {
            var serial = await GetSerial();
            if (string.IsNullOrEmpty(serial))
            {
                StatusText.Text = "未检测到设备";
                Logs.Log("warn", "[!] 应用投屏：未检测到设备");
                return;
            }

            var scrcpyPath = AndroidTools.ToolPath("scrcpy.exe");
            if (scrcpyPath is null)
            {
                StatusText.Text = "未找到 scrcpy.exe（内置工具缺失）";
                Logs.Log("err", "[-] 应用投屏：未找到 tools\\platform-tools\\scrcpy.exe，请在组件更新中修复投屏工具");
                return;
            }

            int started = 0, dup = 0, fail = 0;
            foreach (var pkg in pkgs)
            {
                var app = _allApps.FirstOrDefault(a => a.PackageName == pkg);
                var name = app?.AppName ?? pkg;
                if (CastSessionManager.TryLaunch(scrcpyPath, serial, pkg, name, out var err))
                {
                    started++;
                    Logs.Log("info", $"[*] 正在启动投屏窗口: {name} ({pkg})");
                }
                else if (err == "已在投屏")
                {
                    dup++;
                    Logs.Log("info", $"[*] {pkg} 已在投屏，跳过");
                }
                else
                {
                    fail++;
                    Logs.Log("err", $"[-] {pkg} 投屏失败: {err}");
                }
            }

            var msg = $"已发起 {started} 个投屏窗口";
            if (dup > 0) msg += $"，{dup} 个已在投屏";
            if (fail > 0) msg += $"，{fail} 个失败";
            StatusText.Text = msg;
            Logs.Log(started > 0 ? "info" : "warn", $"[*] {msg}（投屏控制页可全部停止）");
            try { EncryptedLogger.Log("INFO", "应用-投屏", $"selected={pkgs.Count}, started={started}, dup={dup}, fail={fail}, total={CastSessionManager.Count}"); } catch { }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"投屏失败: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 应用投屏失败: {ex.Message}");
        }
        finally { _startingCast = false; }
    }

    private void RefreshApkList()
    {
        ApkList.ItemsSource = _apkFiles.Count > 0 ? _apkFiles : null;
        ApkList.Visibility = _apkFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ApkPathBox.Text = _apkFiles.Count == 1 ? Path.GetFileName(_apkFiles[0].Path) : $"已选择 {_apkFiles.Count} 个文件";
        InstallCountText.Text = _apkFiles.Count > 0 ? $"共 {_apkFiles.Count} 个 APK 待安装" : " ";
    }

    private async void OnChooseApk(object sender, RoutedEventArgs e)
    {
        try
        {
            if (App.MainWindowInstance is not Microsoft.UI.Xaml.Window window) return;
            // 原生 FileOpenPicker 多选，消除自定义 COM 对话框打不开/只能单选的问题
            var picker = PickerHelper.NewFilePicker(window, "选择 APK 文件", new[] { ".apk", ".apks" });
            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;
            var before = _apkFiles.Count;
            foreach (var f in files)
            {
                if (!_apkFiles.Any(x => x.Path == f.Path)
                    && (f.Path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)
                        || f.Path.EndsWith(".apks", StringComparison.OrdinalIgnoreCase)))
                    _apkFiles.Add(new ApkEntry { Path = f.Path });
            }
            RefreshApkList();
            Logs.Log("info", $"[*] 本次添加 {_apkFiles.Count - before} 个 APK，共 {_apkFiles.Count} 个");
        }
        catch (Exception ex)
        {
            Logs.Log("warn", $"[*] 选择 APK 失败: {ex.Message}");
        }
    }

    private void OnClearApkList(object sender, RoutedEventArgs e)
    {
        _apkFiles.Clear();
        RefreshApkList();
    }

    private bool _installing;

    private async void OnInstallApk(object sender, RoutedEventArgs e)
    {
        if (_installing) return; // 双击会对同一 APK 并发 adb install
        var selected = _apkFiles.Where(x => x.IsChecked).Select(x => x.Path).ToList();
        if (_apkFiles.Count == 0) { StatusText.Text = "请先选择 APK 文件"; return; }
        if (selected.Count == 0) { StatusText.Text = "没有勾选要安装的 APK"; Logs.Log("warn", "[!] 没有勾选要安装的 APK"); return; }
        // 守卫必须在第一个 await 之前落下：GetSerial 在全局序列号为空时会真的跑 adb devices（最长 10 秒），
        // 双击窗口内两次都能过守卫 → 并发两个 adb install
        _installing = true;
        InstallApkBtn.IsEnabled = false;
        var serial = await GetSerial();
        if (string.IsNullOrEmpty(serial))
        {
            StatusText.Text = "未检测到设备";
            _installing = false; // 提前 return 不走 finally，手动复位
            InstallApkBtn.IsEnabled = true;
            return;
        }

        try
        {
            if (Adb is null) { StatusText.Text = "未找到 adb.exe"; return; }

            if (selected.Count == 1)
            {
                StatusText.Text = $"正在安装 {Path.GetFileName(selected[0])}...";
                Logs.Log("info", $"[*] 安装: {selected[0]}");
                try { EncryptedLogger.Log("INFO", "APK安装", $"apk={selected[0]}, serial={serial}"); } catch { }
                var lines = await AndroidTools.RunToolLines(Adb, $"-s {serial} install -r \"{selected[0]}\"", CancellationToken.None, TimeSpan.FromSeconds(120));
                var result = string.Join("\n", lines);
                if (result.Contains("Success")) { Logs.Log("ok", "[+] 安装成功"); StatusText.Text = "安装成功"; }
                else { Logs.Log("warn", $"[*] {result}"); StatusText.Text = result; }
                try { EncryptedLogger.Log("INFO", "APK安装结果", $"apk={Path.GetFileName(selected[0])}, success={result.Contains("Success")}"); } catch { }
            }
            else
            {
                var success = 0;
                var fail = 0;
                try { EncryptedLogger.Log("INFO", "APK批量安装", $"count={selected.Count}, serial={serial}"); } catch { }
                for (var i = 0; i < selected.Count; i++)
                {
                    var apk = selected[i];
                    StatusText.Text = $"正在安装 {i + 1}/{selected.Count}: {Path.GetFileName(apk)}...";
                    Logs.Log("info", $"[{i + 1}/{selected.Count}] 安装: {Path.GetFileName(apk)}");
                    try
                    {
                        var lines = await AndroidTools.RunToolLines(Adb, $"-s {serial} install -r \"{apk}\"", CancellationToken.None, TimeSpan.FromSeconds(120));
                        var result = string.Join("\n", lines);
                        if (result.Contains("Success")) { success++; Logs.Log("ok", $"[+] {Path.GetFileName(apk)} 安装成功"); }
                        else { fail++; Logs.Log("warn", $"[-] {Path.GetFileName(apk)}: {result}"); }
                    }
                    catch { fail++; }
                }
                StatusText.Text = $"批量安装完成: 成功 {success}, 失败 {fail}";
                Logs.Log("ok", $"[+] 批量安装完成: 成功 {success}, 失败 {fail}");
                try { EncryptedLogger.Log("INFO", "APK批量安装结果", $"success={success}, fail={fail}"); } catch { }
            }
        }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); StatusText.Text = $"失败: {ErrorText.Describe(ex)}"; }
        finally
        {
            _installing = false;
            InstallApkBtn.IsEnabled = true;
        }
    }
}
