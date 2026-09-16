using System.Text;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RomExtractor.Services;

namespace RomExtractor.Pages;

public sealed partial class LocalFwPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private CancellationTokenSource? _cts;
    private readonly DispatcherQueue _queue;

    public LocalFwPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
    }

    private void LogLine(string line)
    {
        line = line.TrimStart();
        if (line.StartsWith("[prog]", StringComparison.Ordinal))
        {
            if (int.TryParse(line[6..].Trim(), out var p))
            {
                p = Math.Clamp(p, 0, 100);
                _queue.TryEnqueue(() =>
                {
                    ProgressBar.Value = p;
                    ProgressBar.Visibility = Visibility.Visible;
                    ProgressText.Text = $"{p}%";
                    ProgressText.Visibility = Visibility.Visible;
                    if (!StatusText.Text.StartsWith("错误", StringComparison.Ordinal))
                        StatusText.Text = $"处理中 {p}%…";
                });
            }
            return;
        }
        if (line.StartsWith("[spd]", StringComparison.Ordinal))
        {
            var s = line[5..].Trim();
            if (double.TryParse(s, out var d) && d > 0)
            {
                _queue.TryEnqueue(() => StatusText.Text = $"▼ {d:0.0} MB/s");
            }
            return;
        }
        _queue.TryEnqueue(() => Logs.Log("info", line));
    }

    private void SetBusy(bool busy)
    {
        ListBtn.IsEnabled = !busy;
        ExtractBtn.IsEnabled = !busy;
        SuperExtractBtn.IsEnabled = !busy;
    }

    private async void OnPickPayload(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择 payload.bin 或 OTA zip",
            new[] { ".bin", ".zip" }).PickSingleFileAsync();
        if (file is not null) PayloadBox.Text = file.Path;
    }

    private async void OnPickPayloadOut(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var folder = await PickerHelper.NewFolderPicker(window, "选择输出目录").PickSingleFolderAsync();
        if (folder is not null) PayloadOutBox.Text = folder.Path;
    }

    private async void OnPickSuper(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择 super.img", ".img").PickSingleFileAsync();
        if (file is not null)
        {
            SuperBox.Text = file.Path;
            OnListSuper(sender, e);
        }
    }

    private async void OnPickSuperOut(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var folder = await PickerHelper.NewFolderPicker(window, "选择输出目录").PickSingleFolderAsync();
        if (folder is not null) SuperOutBox.Text = folder.Path;
    }

    private async void OnListPayload(object sender, RoutedEventArgs e)
    {
        var file = PayloadBox.Text.Trim();
        if (file.Length == 0) return;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        StatusText.Text = "解析 payload…";
        Logs.Clear();
        Logs.Log("info", "[*] 解析 payload 分区…");
        try
        {
            var parts = await FirmwareExtractor.ListPayloadAsync(file, msg => LogLine(msg), ct);
            PayloadList.Items.Clear();
            if (parts.Count == 0)
            {
                StatusText.Text = "解析失败（见日志）";
                Logs.Log("err", "[-] payload 解析失败");
                return;
            }
            foreach (var p in parts)
                PayloadList.Items.Add(string.IsNullOrEmpty(p.Size) ? p.Name : $"{p.Name} — {p.Size}");
            StatusText.Text = $"共 {parts.Count} 个分区";
            Logs.Log("ok", $"[+] 共 {parts.Count} 个分区");
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); }
        finally { SetBusy(false); }
    }

    private async void OnExtractPayload(object sender, RoutedEventArgs e)
    {
        var file = PayloadBox.Text.Trim();
        var selected = PayloadList.SelectedItems
            .Select(x => x.ToString() ?? "")
            .Select(s => s.Contains(" — ") ? s.Split(" — ")[0] : s.Split('\t')[0])
            .Where(s => s.Length > 0)
            .ToList();
        if (file.Length == 0 || selected.Count == 0)
        {
            Logs.Log("warn", "[!] 请选择要提取的分区");
            return;
        }
        var outDir = PayloadOutBox.Text.Trim();
        if (outDir.Length == 0)
        {
            outDir = Path.Combine(Path.GetDirectoryName(file) ?? ".", Path.GetFileNameWithoutExtension(file) + "_extracted");
            PayloadOutBox.Text = outDir;
        }
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        StatusText.Text = "提取中…";
        Logs.Log("info", $"[*] 从 payload 提取 {selected.Count} 个分区…");
        try
        {
            var ok = await FirmwareExtractor.ExtractPayloadAsync(file, selected, outDir, msg => LogLine(msg), ct);
            if (ok)
            {
                StatusText.Text = "提取完成";
                Logs.Log("ok", $"[+] 提取完成，输出目录: {outDir}");
                ProgressBar.Value = 100;
                ProgressBar.Visibility = Visibility.Visible;
                ProgressText.Text = "100%";
                ProgressText.Visibility = Visibility.Visible;
            }
            else Logs.Log("err", "[-] 提取失败（见日志）");
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); }
        finally { SetBusy(false); }
    }

    private void OnPayloadSelectAll(object sender, RoutedEventArgs e)
    {
        foreach (var item in PayloadList.Items) PayloadList.SelectedItems.Add(item);
    }

    private void OnPayloadClearSel(object sender, RoutedEventArgs e)
    {
        PayloadList.SelectedItems.Clear();
    }

    private async void OnListSuper(object sender, RoutedEventArgs e)
    {
        var file = SuperBox.Text.Trim();
        if (file.Length == 0) return;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        StatusText.Text = "解析 super…";
        Logs.Clear();
        Logs.Log("info", "[*] 解析 super.img 动态分区…");
        try
        {
            var parts = await FirmwareExtractor.ListSuperAsync(file, msg => LogLine(msg), ct);
            SuperList.Items.Clear();
            if (parts.Count == 0)
            {
                StatusText.Text = "解析失败（见日志）";
                Logs.Log("err", "[-] super 解析失败");
                return;
            }
            foreach (var p in parts)
                SuperList.Items.Add(string.IsNullOrEmpty(p.Size) ? p.Name : $"{p.Name} — {p.Size}");
            StatusText.Text = $"共 {parts.Count} 个动态分区";
            Logs.Log("ok", $"[+] 共 {parts.Count} 个动态分区");
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); }
        finally { SetBusy(false); }
    }

    private async void OnExtractSuper(object sender, RoutedEventArgs e)
    {
        var file = SuperBox.Text.Trim();
        var selected = SuperList.SelectedItems
            .Select(x => x.ToString() ?? "")
            .Select(s => s.Contains(" — ") ? s.Split(" — ")[0] : s.Split('\t')[0])
            .Where(s => s.Length > 0)
            .ToList();
        if (file.Length == 0 || selected.Count == 0)
        {
            Logs.Log("warn", "[!] 请选择要提取的分区");
            return;
        }
        var outDir = SuperOutBox.Text.Trim();
        if (outDir.Length == 0)
        {
            outDir = Path.Combine(Path.GetDirectoryName(file) ?? ".", Path.GetFileNameWithoutExtension(file) + "_extracted");
            SuperOutBox.Text = outDir;
        }
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        StatusText.Text = "提取中…";
        Logs.Log("info", $"[*] 从 super 提取 {selected.Count} 个分区…");
        try
        {
            var ok = await FirmwareExtractor.ExtractSuperAsync(file, selected, outDir, msg => LogLine(msg), ct);
            if (ok)
            {
                StatusText.Text = "提取完成";
                Logs.Log("ok", $"[+] 提取完成，输出目录: {outDir}");
                ProgressBar.Value = 100;
                ProgressBar.Visibility = Visibility.Visible;
                ProgressText.Text = "100%";
                ProgressText.Visibility = Visibility.Visible;
            }
            else Logs.Log("err", "[-] 提取失败（见日志）");
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex) { Logs.Log("err", $"[-] {ex.Message}"); }
        finally { SetBusy(false); }
    }

    private void OnSuperSelectAll(object sender, RoutedEventArgs e)
    {
        foreach (var item in SuperList.Items) SuperList.SelectedItems.Add(item);
    }

    private void OnSuperClearSel(object sender, RoutedEventArgs e)
    {
        SuperList.SelectedItems.Clear();
    }
}