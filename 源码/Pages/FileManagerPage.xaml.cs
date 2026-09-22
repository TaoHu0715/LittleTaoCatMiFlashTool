using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using RomExtractor.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace RomExtractor.Pages;

public class FileItem
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public bool IsDir { get; set; }
    public string SizeText { get; set; } = "";
    public string Permissions { get; set; } = "";
    public string ModTime { get; set; } = "";
    public string IconGlyph => IsDir ? "\xE8B7" : "\xE7C3";
    private static readonly Brush _folderBrush = new SolidColorBrush(ColorHelper.FromArgb(255, 232, 168, 56));
    private static readonly Brush _fileBrush = new SolidColorBrush(Colors.Gray);
    public Brush IconBrush => IsDir ? _folderBrush : _fileBrush;
}

public sealed partial class FileManagerPage : Page
{
    private string _currentPath = "/storage/emulated/0";
    private bool _isRootMode;
    private string? _adbPath;
    private string _serial = "";
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _ui;
    private const string KeyMultiSelect = "FileManagerMultiSelect";

    /// <summary>界面下方的全局日志框（可能为 null：极早期构造时）。</summary>
    private static RomExtractor.Controls.LogView? Logs => MainWindow.GlobalLogs;

    /// <summary>
    /// 把「执行的命令」+「输出结果」回显到界面日志框（加密日志文件仍由各方法写入）。
    /// 单条输出最多回显 200 行，避免 ls 大目录把日志刷爆。
    /// </summary>
    private void LogCmd(string cmd, string? output, bool isError = false)
    {
        Logs?.Log("info", $"$ {cmd}");
        var text = (output ?? "").Trim();
        if (text.Length == 0) return;
        var lines = text.Split('\n');
        var shown = lines.Length > 200 ? lines.Take(200) : lines;
        foreach (var raw in shown)
        {
            var l = raw.TrimEnd('\r');
            if (l.Length == 0) continue;
            Logs?.Log(isError ? "err" : "info", "  " + l);
        }
        if (lines.Length > 200)
            Logs?.Log("warn", $"  …（输出过长，已截断，仅显示前 200 行，共 {lines.Length} 行）");
    }

    public FileManagerPage()
    {
        this.InitializeComponent();
        _ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _adbPath = AndroidTools.ToolPath("adb.exe");
        MainWindow.SelectedSerialChanged += OnGlobalSerialChanged;
        _serial = MainWindow.SelectedSerial ?? "";
        // 恢复上次的「多选模式」选择（默认开启，多选才好批量操作）。
        // 必须在 InitializeComponent 之后：赋值会触发 Toggled，处理器要访问 FileListView 等控件。
        MultiSelectToggle.IsOn = AppSettings.GetInt(KeyMultiSelect, 1) != 0;
        _ = LoadDirectory(_currentPath);
    }

    /// <summary>单选 / 多选切换：多选时每行显示复选框，可勾选多项批量操作。</summary>
    private void OnMultiSelectToggled(object sender, RoutedEventArgs e)
    {
        var multi = MultiSelectToggle.IsOn;
        FileListView.SelectionMode = multi ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single;
        FileListView.SelectedItems.Clear();
        // 全选 / 反选只在多选下有意义
        SelectAllBtn.IsEnabled = multi;
        InvertBtn.IsEnabled = multi;
        StatusText.Text = multi
            ? "多选模式：点行首复选框可勾选多项"
            : "单选模式：一次只选中一项";
        try { AppSettings.Set(KeyMultiSelect, multi ? 1 : 0); } catch { }
    }

    private void OnGlobalSerialChanged(string? serial)
    {
        _serial = serial ?? "";
        _ = LoadDirectory(_currentPath);
    }

    private async Task<string> Shell(string cmd, bool echo = true)
    {
        if (string.IsNullOrEmpty(_serial) || _adbPath is null) return "";
        var final = await BuildSuCommand(cmd);
        var result = await RunAdbCommand($"shell {final}", echo);
        try { EncryptedLogger.LogCommand($"shell {final}", result, 0, TimeSpan.Zero); } catch { }
        return result;
    }

    /// <summary>
    /// 按当前模式包装命令：非 root 直接 adb shell；root 用 su（KernelSU `su 0 sh -c` / Magisk `su -c`）。
    /// DetectSuPrefix 按 spfx 分设备缓存，必须带 serial，否则会套用其它机型的 su 风格。
    /// </summary>
    private async Task<string> BuildSuCommand(string cmd)
    {
        if (!_isRootMode || _adbPath is null || string.IsNullOrEmpty(_serial)) return cmd;
        var su = await AndroidTools.DetectSuPrefix(_adbPath, $"-s {_serial} ");
        return AndroidTools.SuShell(su, cmd);
    }

    /// <summary>
    /// 长时命令（复制/移动/删除大文件可能远超 adb 的 20s 默认超时）：
    /// 命令尾部需自带 `2>&1`，正常无输出 = 成功，返回非空即错误文本。
    /// </summary>
    private async Task<string> RunShellLong(string cmd, int timeoutMinutes = 30)
    {
        if (_adbPath is null) return "adb 不可用";
        if (string.IsNullOrEmpty(_serial)) return "未连接设备";
        var final = await BuildSuCommand(cmd);
        LogCmd($"adb -s {_serial} shell {final}", null);
        var psi = new ProcessStartInfo
        {
            FileName = _adbPath,
            Arguments = $"-s {_serial} shell {final}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        using var proc = Process.Start(psi);
        if (proc is null) return "启动 adb 失败";
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(timeoutMinutes));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // 先起异步读排空缓冲，再等退出，避免输出写满管道把进程卡死
            var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            sw.Stop();
            var text = ((await outTask) + (await errTask)).Trim();
            try { EncryptedLogger.LogCommand($"adb -s {_serial} shell {final}", text, proc.ExitCode, sw.Elapsed); } catch { }
            LogCmd($"adb -s {_serial} shell {final}", text, proc.ExitCode != 0);
            return text;
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(true); } catch { }
            Logs?.Log("warn", $"  （命令超时 {timeoutMinutes} 分钟，已终止）");
            return "操作超时（已强制终止）";
        }
        catch (Exception ex)
        {
            Logs?.Log("err", $"  {ex.Message}");
            return ex.Message;
        }
    }

    private async Task<string> RunAdbCommand(string args, bool echo = true)
    {
        if (_adbPath is null) return "";
        if (echo) LogCmd($"adb -s {_serial} {args}", null);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var psi = new ProcessStartInfo
        {
            FileName = _adbPath,
            Arguments = $"-s {_serial} {args}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        using var proc = Process.Start(psi);
        if (proc is null) return "";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            sw.Stop();
            var output = await outTask;
            try { EncryptedLogger.LogCommand($"adb -s {_serial} {args}", output, proc.ExitCode, sw.Elapsed); } catch { }
            if (echo) LogCmd($"adb -s {_serial} {args}", output, proc.ExitCode != 0);
            return output;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            try { proc.Kill(true); } catch { }
            try { EncryptedLogger.LogCommand($"adb -s {_serial} {args}", "", -1, sw.Elapsed); } catch { }
            if (echo) Logs?.Log("warn", "  （命令超时 20 秒，已终止）");
            return "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>后台执行 adb 命令；按 \r/\n 切帧解析「NN%」实时回调进度，另以 onPoll 轮询兜底。</summary>
    private async Task RunAdbCommandWithPoll(string args, Func<CancellationToken, Task<int?>> onPoll,
        Action<int> onProgress, CancellationToken inherit = default)
    {
        if (_adbPath is null) return;
        if (string.IsNullOrEmpty(_serial)) return;
        LogCmd($"adb -s {_serial} {args}", null);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var psi = new ProcessStartInfo
        {
            FileName = _adbPath,
            Arguments = $"-s {_serial} {args}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        using var proc = Process.Start(psi);
        if (proc is null) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(
            inherit, new CancellationTokenSource(TimeSpan.FromMinutes(30)).Token);

        // 逐帧读取（\r 或 \n 都算帧分隔），每帧解析「NN%」
        void FrameHandler(string frame)
        {
            if (string.IsNullOrWhiteSpace(frame)) return;
            var m = System.Text.RegularExpressions.Regex.Match(frame, @"(\d+)\s*%");
            if (m.Success && int.TryParse(m.Groups[1].Value, out var p))
            {
                onProgress(Math.Clamp(p, 0, 100));
                return; // 纯进度帧不回显，否则刷屏
            }
            // 非进度帧（错误/提示）回显到日志框
            Logs?.Log("info", "  " + frame.Trim());
        }

        async Task PumpFrames(StreamReader reader)
        {
            var buf = new StringBuilder();
            var cbuf = new char[4096];
            while (true)
            {
                int n;
                try { n = await reader.ReadAsync(cbuf.AsMemory(0, cbuf.Length), cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                if (n == 0) break;
                for (var i = 0; i < n; i++)
                {
                    var ch = cbuf[i];
                    if (ch == '\r' || ch == '\n')
                    {
                        if (buf.Length > 0) { FrameHandler(buf.ToString()); buf.Clear(); }
                    }
                    else buf.Append(ch);
                }
                // 帧尾无换行的部分先解析（adb 进度常无 \n 结尾）
                if (buf.Length > 0) { FrameHandler(buf.ToString()); buf.Clear(); }
            }
            if (buf.Length > 0) FrameHandler(buf.ToString());
        }

        var outTask = Task.Run(() => PumpFrames(proc.StandardOutput), cts.Token);
        var errTask = Task.Run(() => PumpFrames(proc.StandardError), cts.Token);

        // 进度轮询兜底（针对不输出进度的服务器）
        var pollTask = Task.Run(async () =>
        {
            while (!proc.HasExited && !cts.IsCancellationRequested)
            {
                try
                {
                    var pct = await onPoll(cts.Token).ConfigureAwait(false);
                    if (pct.HasValue) onProgress(Math.Clamp(pct.Value, 0, 100));
                }
                catch { }
                try { await Task.Delay(300, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }, cts.Token);

        try
        {
            await proc.WaitForExitAsync(cts.Token);
            await Task.WhenAll(outTask, errTask, pollTask);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(true); } catch { }
        }
        catch { }
        sw.Stop();
        try { EncryptedLogger.LogCommand($"adb -s {_serial} {args}", "(streaming)", proc.ExitCode, sw.Elapsed); } catch { }
    }

    /// <summary>查询设备文件大小（字节），失败返回 0。</summary>
    private async Task<long> RemoteFileSize(string path)
    {
        if (string.IsNullOrEmpty(_serial) || _adbPath is null) return 0;
        var s = (await Shell($"stat -c %s \"{path}\" 2>/dev/null")).Trim();
        return long.TryParse(s, out var v) ? v : 0;
    }

    /// <summary>
    /// adb shell 的 shell 用户访问不了 /sdcard（其指向 /storage/self/primary，是每进程的挂载命名空间），
    /// 统一规范化为 /storage/emulated/0，否则 ls 会 No such file。
    /// </summary>
    private static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "/storage/emulated/0";
        if (path == "/sdcard") return "/storage/emulated/0";
        if (path.StartsWith("/sdcard/", StringComparison.Ordinal))
            return "/storage/emulated/0" + path.Substring("/sdcard".Length);
        if (path.StartsWith("/storage/self/primary", StringComparison.Ordinal))
            return "/storage/emulated/0" + path.Substring("/storage/self/primary".Length);
        return path;
    }

    private async Task<List<FileItem>> Ls(string path)
    {
        var real = NormalizePath(path);

        // 一条命令获取全部信息（使用 -b 转义非打印字符）
        var output = await Shell($"ls -lab \"{real}\"");
        var items = new List<FileItem>();

        foreach (var line in output.Split('\n'))
        {
            var l = line.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(l) || l.StartsWith("total")) continue;

            // 解析: drwxrwx--x 13 sdcard_rw everybody 4096 2026-08-14 22:50 folder name with spaces
            // 使用正则提取字段，避免多空格问题
            var match = System.Text.RegularExpressions.Regex.Match(l,
                @"^(\S+)\s+(\d+)\s+(\S+)\s+(\S+)\s+(\d+)\s+(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})\s+(.+)$");
            if (!match.Success) continue;

            var perms = match.Groups[1].Value;
            var sizeStr = match.Groups[5].Value;
            var time = match.Groups[6].Value;
            var name = match.Groups[7].Value;

            if (string.IsNullOrEmpty(name)) continue;
            // ls 自带的「当前目录(.)」「上级(..)」条目：页面有上级按钮和地址栏，列出来纯属噪音
            if (name == "." || name == "..") continue;

            // 去掉符号链接目标（-> 后面的部分）
            var arrowIdx = name.IndexOf(" -> ");
            if (arrowIdx > 0) name = name.Substring(0, arrowIdx);

            var isDir = perms.StartsWith("d");
            var sizeText = "";
            if (!isDir && long.TryParse(sizeStr, out var bytes))
                sizeText = FormatSize(bytes);

            items.Add(new FileItem
            {
                Name = name,
                FullPath = real.TrimEnd('/') + "/" + name,
                IsDir = isDir,
                SizeText = sizeText,
                Permissions = perms,
                ModTime = time
            });
        }

        return items
            .OrderByDescending(x => x.IsDir)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task LoadDirectory(string path)
    {
        path = NormalizePath(path);
        if (string.IsNullOrEmpty(_serial))
        {
            FileListView.ItemsSource = null;
            StatusText.Text = "未连接设备";
            ItemCountText.Text = "";
            return;
        }
        StatusText.Text = "正在加载...";
        try
        {
            var items = await Ls(path);
            FileListView.ItemsSource = items;
            _currentPath = path;
            PathBox.Text = path;
            ItemCountText.Text = $"{items.Count(x => x.IsDir)} 个文件夹, {items.Count(x => !x.IsDir)} 个文件";
            StatusText.Text = items.Count == 0 ? "目录为空" : "";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"加载失败: {ex.Message}";
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1073741824) return $"{bytes / 1073741824.0:F1} GB";
        if (bytes >= 1048576) return $"{bytes / 1048576.0:F1} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }

    private async void OnGoUp(object sender, RoutedEventArgs e)
    {
        var parent = _currentPath.TrimEnd('/');
        var idx = parent.LastIndexOf('/');
        if (idx > 0) await LoadDirectory(parent.Substring(0, idx));
        else await LoadDirectory("/");
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await LoadDirectory(_currentPath);

    private async void OnPathKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            var path = PathBox.Text?.Trim();
            if (!string.IsNullOrEmpty(path)) await LoadDirectory(path);
        }
    }

    private async void OnFileDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (FileListView.SelectedItem is FileItem item && item.IsDir)
            await LoadDirectory(item.FullPath);
    }

    private async void OnGoRoot(object sender, RoutedEventArgs e) => await LoadDirectory("/");
    private async void OnGoSdcard(object sender, RoutedEventArgs e) => await LoadDirectory("/sdcard");
    private async void OnGoDownload(object sender, RoutedEventArgs e) => await LoadDirectory("/sdcard/Download");
    private async void OnGoDocuments(object sender, RoutedEventArgs e) => await LoadDirectory("/sdcard/Documents");
    private async void OnGoPictures(object sender, RoutedEventArgs e) => await LoadDirectory("/sdcard/Pictures");
    private async void OnGoMusic(object sender, RoutedEventArgs e) => await LoadDirectory("/sdcard/Music");
    private async void OnGoMovies(object sender, RoutedEventArgs e) => await LoadDirectory("/sdcard/Movies");
    private async void OnGoTmp(object sender, RoutedEventArgs e) => await LoadDirectory("/data/local/tmp");

    private void OnRootModeToggled(object sender, RoutedEventArgs e)
    {
        _isRootMode = RootModeToggle.IsOn;
        _ = LoadDirectory(_currentPath);
    }

    private async void OnUpload(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.SuggestedStartLocation = PickerLocationId.Downloads;
        picker.FileTypeFilter.Add("*");
        var hwnd = WindowNative.GetWindowHandle(App.MainWindowInstance);
        InitializeWithWindow.Initialize(picker, hwnd);
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;
        if (string.IsNullOrEmpty(_serial) || _adbPath is null) { StatusText.Text = "未检测到设备"; return; }

        var destPath = _currentPath.TrimEnd('/') + "/" + file.Name;
        ShowTransfer(true, 0, "上传中");
        StatusText.Text = $"正在上传 {file.Name}...";
        long total = new FileInfo(file.Path).Length;
        await RunAdbCommandWithPoll(
            $"push \"{file.Path}\" \"{destPath}\"",
            onPoll: async _ =>
            {
                var cur = await RemoteFileSize(destPath);
                return total > 0 ? (int?)(cur * 100 / total) : null;
            },
            onProgress: p => _ui.TryEnqueue(() => ShowTransfer(true, p, "上传中")));
        ShowTransfer(false, 100, "");
        StatusText.Text = $"已上传: {file.Name}";
        await LoadDirectory(_currentPath);
    }

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        if (FileListView.SelectedItem is not FileItem item) { StatusText.Text = "请先选择一个文件"; return; }
        if (string.IsNullOrEmpty(_serial) || _adbPath is null) { StatusText.Text = "未检测到设备"; return; }

        var savePicker = new FileSavePicker();
        savePicker.SuggestedStartLocation = PickerLocationId.Downloads;
        savePicker.SuggestedFileName = item.Name;
        // 保存框必须声明文件类型，否则 PickSaveFileAsync 不弹框
        var ext = System.IO.Path.GetExtension(item.Name);
        savePicker.FileTypeChoices.Add(string.IsNullOrEmpty(ext) ? "所有文件" : $"{ext} 文件", new[] { string.IsNullOrEmpty(ext) ? "*" : ext });
        var hwnd = WindowNative.GetWindowHandle(App.MainWindowInstance);
        InitializeWithWindow.Initialize(savePicker, hwnd);
        var file = await savePicker.PickSaveFileAsync();
        if (file is null) return;

        ShowTransfer(true, 0, "下载中");
        StatusText.Text = $"正在下载 {item.Name}...";
        long total = await RemoteFileSize(item.FullPath);
        await RunAdbCommandWithPoll(
            $"pull \"{item.FullPath}\" \"{file.Path}\"",
            onPoll: _ =>
            {
                long cur = File.Exists(file.Path) ? new FileInfo(file.Path).Length : 0;
                return Task.FromResult<int?>(total > 0 ? (int?)(cur * 100 / total) : null);
            },
            onProgress: p => _ui.TryEnqueue(() => ShowTransfer(true, p, "下载中")));
        ShowTransfer(false, 100, "");
        StatusText.Text = $"已下载: {file.Path}";
    }

    /// <summary>更新底部传输进度条及百分比文本（需在 UI 线程调用）。</summary>
    private void ShowTransfer(bool visible, int percent, string prefix)
    {
        TransferProgress.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        TransferProgress.Value = percent;
        TransferProgressText.Text = visible ? $"{prefix} {percent}%".Trim() : "";
    }

﻿    // ---------- 选中项操作：新建 / 重命名 / 复制 / 移动 / 删除 ----------

    private List<FileItem> AllItems() => FileListView.ItemsSource as List<FileItem> ?? new List<FileItem>();

    /// <summary>勾选项（SelectionMode=Multiple：点行首复选框或整行均可勾选）。</summary>
    private List<FileItem> GetSelected() => FileListView.SelectedItems.Cast<FileItem>().ToList();

    /// <summary>shell 单引号转义（' → '\''），整个路径包一层单引号，杜绝空格/特殊字符被拆词。</summary>
    private static string Sh(string s) => "'" + (s ?? "").Replace("'", "'\\''") + "'";

    private bool EnsureSelection(out List<FileItem> sel)
    {
        sel = GetSelected();
        if (sel.Count == 0) { StatusText.Text = "请先选择文件或文件夹"; return false; }
        return true;
    }

    private async Task<bool> ConfirmAsync(string title, string message, string primary)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = title,
            Content = message,
            PrimaryButtonText = primary,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task<string?> PromptAsync(string title, string placeholder, string initial)
    {
        var box = new TextBox
        {
            Text = initial ?? "",
            PlaceholderText = placeholder,
            SelectionStart = (initial ?? "").Length
        };
        var dlg = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = title,
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return null;
        var t = box.Text?.Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }

    /// <summary>右键落在未勾选的项上时，先把它变成唯一勾选项（资源管理器习惯，让右键菜单有明确目标）。</summary>
    private void OnFileRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not FileItem item) return;
        if (FileListView.SelectedItems.Contains(item)) return;
        if (FileListView.SelectionMode == ListViewSelectionMode.Single)
        {
            FileListView.SelectedItem = item;
        }
        else
        {
            FileListView.SelectedItems.Clear();
            FileListView.SelectedItems.Add(item);
        }
        StatusText.Text = $"已选中 1 项：{item.Name}";
    }

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        FileListView.SelectAll();
        StatusText.Text = $"已选中 {FileListView.SelectedItems.Count} 项";
    }

    private void OnInvertSelection(object sender, RoutedEventArgs e)
    {
        var sel = new HashSet<FileItem>(GetSelected());
        FileListView.SelectedItems.Clear();
        foreach (var it in AllItems().Where(x => !sel.Contains(x)))
            FileListView.SelectedItems.Add(it);
        StatusText.Text = $"已选中 {FileListView.SelectedItems.Count} 项";
    }

    private async void OnNewFolder(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_serial)) { StatusText.Text = "未连接设备"; return; }
        var name = await PromptAsync("新建文件夹", "文件夹名称", "新建文件夹");
        if (name is null) return;
        if (name.Contains('/')) { StatusText.Text = "名称不能包含 /"; return; }

        var target = _currentPath.TrimEnd('/') + "/" + name;
        StatusText.Text = $"正在新建 {name}…";
        var err = await RunShellLong($"mkdir -p -- {Sh(target)} 2>&1");
        if (err.Length > 0) { StatusText.Text = $"新建失败: {err}"; return; }
        StatusText.Text = $"已新建文件夹: {name}";
        await LoadDirectory(_currentPath);
    }

    private async void OnNewFile(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_serial)) { StatusText.Text = "未连接设备"; return; }
        var name = await PromptAsync("新建文件", "文件名（可带扩展名，如 note.txt）", "新建文件.txt");
        if (name is null) return;
        if (name.Contains('/')) { StatusText.Text = "名称不能包含 /"; return; }

        var target = _currentPath.TrimEnd('/') + "/" + name;
        StatusText.Text = $"正在新建 {name}…";
        // touch 不存在时(极老系统)退回 `: > file`，两者都只建空文件不覆盖已有内容
        var err = await RunShellLong(
            $"if ! touch -- {Sh(target)} 2>/dev/null; then : > {Sh(target)} || echo 无法创建文件; fi; "
            + $"[ -e {Sh(target)} ] || echo 无法创建文件");
        if (err.Length > 0) { StatusText.Text = $"新建失败: {err}"; return; }
        StatusText.Text = $"已新建文件: {name}";
        await LoadDirectory(_currentPath);
    }

    private async void OnRename(object sender, RoutedEventArgs e)
    {
        if (!EnsureSelection(out var sel)) return;
        if (sel.Count != 1) { StatusText.Text = "重命名一次只能选一项"; return; }
        var item = sel[0];

        var name = await PromptAsync("重命名", "新名称", item.Name);
        if (name is null || name == item.Name) return;
        if (name.Contains('/')) { StatusText.Text = "名称不能包含 /"; return; }

        var parent = item.FullPath.Substring(0, item.FullPath.Length - item.Name.Length).TrimEnd('/');
        var target = parent + "/" + name;
        StatusText.Text = $"正在重命名 {item.Name}…";
        var err = await RunShellLong($"mv -- {Sh(item.FullPath)} {Sh(target)} 2>&1");
        if (err.Length > 0) { StatusText.Text = $"重命名失败: {err}"; return; }
        StatusText.Text = $"已重命名为: {name}";
        await LoadDirectory(_currentPath);
    }

    /// <summary>复制/移动共用的目标目录选择：输入设备侧路径，默认当前目录。</summary>
    private async Task<string?> PickDestAsync(string title)
    {
        var dest = await PromptAsync(title, "设备上的目标目录，如 /storage/emulated/0/Download", _currentPath);
        if (dest is null) return null;
        return NormalizePath(dest).TrimEnd('/');
    }

    private async void OnCopyTo(object sender, RoutedEventArgs e) => await TransferAsync(move: false);
    private async void OnMoveTo(object sender, RoutedEventArgs e) => await TransferAsync(move: true);

    private async Task TransferAsync(bool move)
    {
        if (!EnsureSelection(out var sel)) return;
        var dest = await PickDestAsync(move ? "移动到目录" : "复制到目录");
        if (dest is null) return;

        // 目标就在当前目录里、且没换名 → 等于原地复制，直接拒绝更省事
        if (!move && sel.All(x => x.FullPath.StartsWith(dest + "/", StringComparison.Ordinal)))
        {
            StatusText.Text = "目标目录与源目录相同，请选择其它目录";
            return;
        }

        var verb = move ? "移动" : "复制";
        StatusText.Text = $"正在{verb} {sel.Count} 项…";
        var srcs = string.Join(" ", sel.Select(x => Sh(x.FullPath)));
        var cmd = move
            ? $"mv -- {srcs} {Sh(dest)}/ 2>&1"
            : $"cp -a -- {srcs} {Sh(dest)}/ 2>&1";
        var err = await RunShellLong(cmd);
        if (err.Length > 0) { StatusText.Text = $"{verb}失败: {err}"; return; }
        StatusText.Text = $"已{verb} {sel.Count} 项 → {dest}";
        await LoadDirectory(_currentPath);
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if (!EnsureSelection(out var sel)) return;

        var names = string.Join("\n", sel.Take(8).Select(x => "• " + x.Name));
        if (sel.Count > 8) names += $"\n…共 {sel.Count} 项";
        if (!await ConfirmAsync("删除确认",
                $"将永久删除以下 {sel.Count} 项，无法恢复：\n\n{names}", "删除"))
            return;

        StatusText.Text = $"正在删除 {sel.Count} 项…";
        var cmd = "rm -rf -- " + string.Join(" ", sel.Select(x => Sh(x.FullPath))) + " 2>&1";
        var err = await RunShellLong(cmd);
        if (err.Length > 0) { StatusText.Text = $"删除失败: {err}"; return; }
        StatusText.Text = $"已删除 {sel.Count} 项";
        await LoadDirectory(_currentPath);
    }
}
