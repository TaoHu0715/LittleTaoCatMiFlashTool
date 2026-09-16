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

#region COM Interop for Multi-Select File Picker
[ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IFileOpenDialog
{
    [PreserveSig] int Show(IntPtr hwndOwner);
    void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
    void SetFileTypeIndex(uint iFileType);
    void GetFileTypeIndex(out uint piFileType);
    void Advise(IntPtr pfde, out uint pdwCookie);
    void Unadvise(uint dwCookie);
    void SetOptions(FOS fos);
    void GetOptions(out FOS pfos);
    void SetFolder(IShellItem psi);
    void GetFolder(out IShellItem ppsi);
    void GetCurrentSelection(out IShellItem ppsi);
    void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
    void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
    void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
    void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
    void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
    void GetResult(out IShellItem ppsi);
    void AddPlace(IShellItem psi, int fdap);
    void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
    void Close(int hr);
    void SetClientGuid(ref Guid guid);
    void ClearClientData();
    void SetFilter(IntPtr pFilter);
    void SetDefaultFolder(IShellItem psi);
    void GetResults(out IShellItemArray ppenum);
    void GetSelectedItems(out IShellItemArray ppsai);
}

[ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IShellItem
{
    void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
    void GetParent(out IShellItem ppsi);
    void GetDisplayName(SIGDN sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
    void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
    void Compare(IShellItem psi, uint hint, out int piOrder);
}

[ComImport, Guid("b63ea76d-1c86-4e18-bc64-f67b5e4baebf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IShellItemArray
{
    void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
    void PropertyStore(uint flags, ref Guid riid, out IntPtr ppv);
    void GetPropertyDescriptionList(ref IntPtr keyType, ref Guid riid, out IntPtr ppv);
    void GetAttributes(int AttribFlags, uint sfgaoMask, out uint psfgaoAttribs);
    void GetCount(out uint pdwNumItems);
    void GetItemAt(uint dwIndex, out IShellItem ppsi);
    void EnumItems(out IntPtr ppenumShellItems);
}

[Flags]
enum FOS : uint
{
    FOS_OVERWRITEPROMPT = 0x00000002,
    FOS_STRICTFILETYPES = 0x00000004,
    FOS_NOCHANGEDIR = 0x00000008,
    FOS_PICKFOLDERS = 0x00000020,
    FOS_FORCEFILESYSTEM = 0x00000040,
    FOS_ALLNONSTORAGEITEMS = 0x00000080,
    FOS_NOVALIDATE = 0x00000100,
    FOS_ALLOWMULTISELECT = 0x00000200,
    FOS_PATHMUSTEXIST = 0x00000800,
    FOS_FILEMUSTEXIST = 0x00001000,
    FOS_CREATEPROMPT = 0x00002000,
    FOS_SHAREAWARE = 0x00004000,
    FOS_NOREADONLYRETURN = 0x00008000,
    FOS_NOTESTFILECREATE = 0x00010000,
    FOS_HIDEMRUPLACES = 0x00020000,
    FOS_HIDEPINNEDPLACES = 0x00040000,
    FOS_NODEREFERENCELINKS = 0x00100000,
    FOS_DONTADDTORECENT = 0x02000000,
    FOS_FORCESHOWHIDDEN = 0x10000000,
    FOS_DEFAULTNOMINIMODE = 0x20000000,
    FOS_FORCEPREVIEWPANEON = 0x40000000,
}

enum SIGDN : uint
{
    SIGDN_NORMALDISPLAY = 0x00000000,
    SIGDN_PARENTRELATIVEPARSING = 0x80018001,
    SIGDN_DESKTOPABSOLUTEPARSING = 0x80028000,
    SIGDN_PARENTRELATIVEEDITING = 0x80031001,
    SIGDN_DESKTOPABSOLUTEEDITING = 0x8004C000,
    SIGDN_FILESYSPATH = 0x80058000,
    SIGDN_URL = 0x80068000,
    SIGDN_PARENTRELATIVEFORADDRESSBAR = 0x8007C001,
    SIGDN_PARENTRELATIVE = 0x80080001,
}

[ComImport, Guid("00000102-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IEnumShellItems
{
    void Next(uint celt, out IShellItem rgelt, out uint pceltFetched);
    void Skip(uint celt);
    void Reset();
    void Clone(out IEnumShellItems ppenum);
}

class FileOpenDialogNative
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FILTERSPEC
    {
        public IntPtr pszName;
        public IntPtr pszSpec;
    }

    public static List<string> ShowMultiSelectDialog(IntPtr hwnd, string title, Action<string>? log = null)
    {
        var result = new List<string>();
        IFileOpenDialog? dialog = null;
        try
        {
            log?.Invoke("[COM] 创建对话框...");
            var dialogType = Type.GetTypeFromCLSID(new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7"));
            if (dialogType is null) { log?.Invoke("[COM] 错误: 无法获取 COM 类型"); return result; }
            dialog = (IFileOpenDialog)Activator.CreateInstance(dialogType)!;
            log?.Invoke("[COM] 对话框创建成功");

            dialog.SetTitle(title);
            dialog.SetOptions(FOS.FOS_FILEMUSTEXIST | FOS.FOS_ALLOWMULTISELECT | FOS.FOS_FORCEFILESYSTEM);
            log?.Invoke("[COM] 选项设置完成");

            // 设置文件类型过滤
            try
            {
                var allName = Marshal.StringToCoTaskMemUni("所有文件");
                var allSpec = Marshal.StringToCoTaskMemUni("*.*");
                var apkName = Marshal.StringToCoTaskMemUni("APP File");
                var apkSpec = Marshal.StringToCoTaskMemUni("*.apk;*.apks");
                var fsaPtr = Marshal.AllocHGlobal(Marshal.SizeOf<FILTERSPEC>() * 2);
                Marshal.StructureToPtr(new FILTERSPEC { pszName = allName, pszSpec = allSpec }, fsaPtr, false);
                Marshal.StructureToPtr(new FILTERSPEC { pszName = apkName, pszSpec = apkSpec }, fsaPtr + Marshal.SizeOf<FILTERSPEC>(), false);
                dialog.SetFileTypes(2, fsaPtr);
                dialog.SetFileTypeIndex(2);
                Marshal.FreeHGlobal(fsaPtr);
                Marshal.FreeCoTaskMem(allName);
                Marshal.FreeCoTaskMem(allSpec);
                Marshal.FreeCoTaskMem(apkName);
                Marshal.FreeCoTaskMem(apkSpec);
                log?.Invoke("[COM] 类型过滤设置完成");
            }
            catch (Exception ex) { log?.Invoke($"[COM] 类型过滤失败: {ex.Message}"); }

            log?.Invoke("[COM] 显示对话框...");
            var hr = dialog.Show(hwnd);
            log?.Invoke($"[COM] Show 返回: 0x{hr:X8}");
            if (hr != 0) return result;

            log?.Invoke("[COM] 获取结果...");
            IShellItemArray? items = null;
            try
            {
                dialog.GetResults(out items);
                if (items is null) { log?.Invoke("[COM] GetResults 返回 null"); return result; }
                items.GetCount(out var count);
                log?.Invoke($"[COM] 共 {count} 个文件");
                for (uint i = 0; i < count; i++)
                {
                    IShellItem? item = null;
                    try
                    {
                        items.GetItemAt(i, out item);
                        item.GetDisplayName(SIGDN.SIGDN_FILESYSPATH, out var path);
                        result.Add(path);
                    }
                    finally
                    {
                        if (item is not null) Marshal.ReleaseComObject(item);
                    }
                }
            }
            finally
            {
                if (items is not null) Marshal.ReleaseComObject(items);
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[COM] 异常: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (dialog is not null) Marshal.ReleaseComObject(dialog);
        }
        return result;
    }
}
#endregion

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
    }

    private string? Adb => AndroidTools.ToolPath("adb.exe");

    private async Task<List<string>> RunAdb(string args, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        if (Adb is null) { Logs.Log("err", "[-] 未找到 adb.exe"); return new(); }
        return await AndroidTools.RunToolLines(Adb, args, ct, timeout ?? TimeSpan.FromSeconds(10));
    }

    private async Task<string> GetSerial()
    {
        var lines = await RunAdb("devices");
        var hit = lines.FirstOrDefault(l => l.Contains('\t') && !l.Contains("List") && !l.Contains("offline") && !l.Contains("unauthorized"));
        return hit?.Split('\t')[0] ?? "";
    }

    private async Task<string> RunAdbCommand(string description, string args)
    {
        var serial = await GetSerial();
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
            StatusText.Text = $"失败: {ex.Message}";
            return ex.Message;
        }
    }

    private async void OnLoadApps(object sender, RoutedEventArgs e)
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
            var showSystem = ShowSystemToggle.IsOn;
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

            // 3. 获取包列表
            var pkgCmd = showSystem ? "shell pm list packages" : "shell pm list packages -3";
            var pkgLines = await RunAdb($"-s {serial} {pkgCmd}", ct);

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
            StatusText.Text = $"获取到 {_allApps.Count} 个应用";
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); StatusText.Text = $"失败: {ex.Message}"; }
    }

    private async Task LoadAppsFallback(string serial, CancellationToken ct)
    {
        var pkgCmd = ShowSystemToggle.IsOn ? "shell pm list packages" : "shell pm list packages -3";
        var pkgLines = await RunAdb($"-s {serial} {pkgCmd}", ct);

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
        StatusText.Text = $"获取到 {_allApps.Count} 个应用";
    }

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
            // 过滤系统应用（非 -3 开头的为系统应用）
            if (!showSystem && !app.PackageName.StartsWith("-3") && !IsThirdPartyApp(app.PackageName))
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
        if (AppListView.SelectedItem is AppInfo app)
        {
            _currentPkg = app.PackageName;
            StatusText.Text = $"已选择: {app.AppName} ({app.PackageName})";
        }
    }

    private async void OnLaunch(object sender, RoutedEventArgs e)
    {
        if (!IsValidPackageName(_currentPkg)) { StatusText.Text = "请先选择一个应用"; return; }
        var serial = await GetSerial();
        if (string.IsNullOrEmpty(serial)) { StatusText.Text = "未检测到设备"; return; }
        var lines = await RunAdb($"-s {serial} shell monkey -p {_currentPkg} -c android.intent.category.LAUNCHER 1");
        StatusText.Text = $"已启动 {_currentPkg}";
    }

    private async void OnForceStop(object sender, RoutedEventArgs e)
    {
        if (!IsValidPackageName(_currentPkg)) { StatusText.Text = "请先选择一个应用"; return; }
        await RunAdbCommand($"强制停止 {_currentPkg}", $"shell am force-stop {_currentPkg}");
    }

    private async void OnActivate(object sender, RoutedEventArgs e)
    {
        if (!IsValidPackageName(_currentPkg)) { StatusText.Text = "请先选择一个应用"; return; }
        await RunAdbCommand($"激活 {_currentPkg}", $"shell pm enable {_currentPkg}");
    }

    private async void OnDisable(object sender, RoutedEventArgs e)
    {
        if (!IsValidPackageName(_currentPkg)) { StatusText.Text = "请先选择一个应用"; return; }
        var dlg = new ContentDialog { Title = "确认禁用", Content = $"禁用 {_currentPkg}？禁用后应用将从界面消失。", PrimaryButtonText = "禁用", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        await RunAdbCommand($"禁用 {_currentPkg}", $"shell pm disable-user --user 0 {_currentPkg}");
    }

    private async void OnEnable(object sender, RoutedEventArgs e)
    {
        if (!IsValidPackageName(_currentPkg)) { StatusText.Text = "请先选择一个应用"; return; }
        await RunAdbCommand($"启用 {_currentPkg}", $"shell pm enable {_currentPkg}");
    }

    private async void OnExtractApk(object sender, RoutedEventArgs e)
    {
        if (!IsValidPackageName(_currentPkg)) { StatusText.Text = "请先选择一个应用"; return; }
        var serial = await GetSerial();
        if (string.IsNullOrEmpty(serial)) { StatusText.Text = "未检测到设备"; return; }
        try
        {
            StatusText.Text = $"正在提取 {_currentPkg} 的 APK...";
            var lines = await RunAdb($"-s {serial} shell pm path {_currentPkg}");
            var apkPath = lines.FirstOrDefault(l => l.StartsWith("package:"))?.Replace("package:", "").Trim();
            if (string.IsNullOrEmpty(apkPath)) { StatusText.Text = "无法获取 APK 路径"; return; }
            var savePicker = new FileSavePicker();
            savePicker.SuggestedStartLocation = PickerLocationId.Downloads;
            savePicker.FileTypeChoices.Add("APK 文件", new[] { ".apk" });
            savePicker.SuggestedFileName = $"{_currentPkg}.apk";
            var hwnd = WindowNative.GetWindowHandle(App.MainWindowInstance);
            InitializeWithWindow.Initialize(savePicker, hwnd);
            var file = await savePicker.PickSaveFileAsync();
            if (file is null) { StatusText.Text = "已取消"; return; }
            var localPath = Path.GetTempFileName();
            await RunAdb($"-s {serial} pull {apkPath} {localPath}");
            File.Copy(localPath, file.Path, true);
            try { File.Delete(localPath); } catch { }
            Logs.Log("ok", $"[+] APK 已保存: {file.Path}");
            StatusText.Text = $"已提取到: {file.Path}";
        }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); StatusText.Text = $"失败: {ex.Message}"; }
    }

    private async void OnUninstall(object sender, RoutedEventArgs e)
    {
        if (!IsValidPackageName(_currentPkg)) { StatusText.Text = "请先选择一个应用"; return; }
        var dlg = new ContentDialog { Title = "确认卸载", Content = $"卸载 {_currentPkg}？", PrimaryButtonText = "卸载", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        await RunAdbCommand($"卸载 {_currentPkg}", $"shell pm uninstall {_currentPkg}");
    }

    private async void OnUninstallKeepData(object sender, RoutedEventArgs e)
    {
        if (!IsValidPackageName(_currentPkg)) { StatusText.Text = "请先选择一个应用"; return; }
        var dlg = new ContentDialog { Title = "确认卸载", Content = $"保留数据卸载 {_currentPkg}？", PrimaryButtonText = "卸载", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        await RunAdbCommand($"保留数据卸载 {_currentPkg}", $"shell pm uninstall -k {_currentPkg}");
    }

    private async void OnClearData(object sender, RoutedEventArgs e)
    {
        if (!IsValidPackageName(_currentPkg)) { StatusText.Text = "请先选择一个应用"; return; }
        var dlg = new ContentDialog { Title = "确认清除数据", Content = $"清除 {_currentPkg} 的全部数据？不可恢复！", PrimaryButtonText = "清除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        await RunAdbCommand($"清除数据 {_currentPkg}", $"shell pm clear {_currentPkg}");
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

    private async void OnInstallApk(object sender, RoutedEventArgs e)
    {
        var selected = _apkFiles.Where(x => x.IsChecked).Select(x => x.Path).ToList();
        if (_apkFiles.Count == 0) { StatusText.Text = "请先选择 APK 文件"; return; }
        if (selected.Count == 0) { StatusText.Text = "没有勾选要安装的 APK"; Logs.Log("warn", "[!] 没有勾选要安装的 APK"); return; }
        var serial = await GetSerial();
        if (string.IsNullOrEmpty(serial)) { StatusText.Text = "未检测到设备"; return; }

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
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); StatusText.Text = $"失败: {ex.Message}"; }
    }
}
