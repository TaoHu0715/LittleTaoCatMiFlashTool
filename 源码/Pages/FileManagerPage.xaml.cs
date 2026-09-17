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

    public FileManagerPage()
    {
        this.InitializeComponent();
        _ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _adbPath = AndroidTools.ToolPath("adb.exe");
        MainWindow.SelectedSerialChanged += OnGlobalSerialChanged;
        _serial = MainWindow.SelectedSerial ?? "";
        _ = LoadDirectory(_currentPath);
    }

    private void OnGlobalSerialChanged(string? serial)
    {
        _serial = serial ?? "";
        _ = LoadDirectory(_currentPath);
    }

    private async Task<string> Shell(string cmd)
    {
        if (string.IsNullOrEmpty(_serial) || _adbPath is null) return "";
        // 非 root: adb shell <cmd>
        // root:    adb shell su 0 sh -c "<cmd>" (KernelSU) 或 adb shell su -c "<cmd>" (Magisk)
        var final = cmd;
        if (_isRootMode)
        {
            // DetectSuPrefix 按 spfx 分设备缓存，必须带上 serial，否则会套用其它机型的 su 风格
            var su = await AndroidTools.DetectSuPrefix(_adbPath, $"-s {_serial} ");
            final = AndroidTools.SuShell(su, cmd);
        }
        var result = await RunAdbCommand($"shell {final}");
        try { EncryptedLogger.LogCommand($"shell {final}", result, 0, TimeSpan.Zero); } catch { }
        return result;
    }

    private async Task<string> RunAdbCommand(string args)
    {
        if (_adbPath is null) return "";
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
            return output;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            try { proc.Kill(true); } catch { }
            try { EncryptedLogger.LogCommand($"adb -s {_serial} {args}", "", -1, sw.Elapsed); } catch { }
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
            }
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
}
