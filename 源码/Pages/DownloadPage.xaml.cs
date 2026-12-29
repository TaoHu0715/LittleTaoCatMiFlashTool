using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RomExtractor.AbDownload.Utils;
using RomExtractor.Models;
using RomExtractor.Services;

namespace RomExtractor.Pages;

public sealed partial class DownloadPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private readonly DispatcherQueue _queue;

    public DownloadPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        AbLog.Sink = (lvl, step, detail) => EncryptedLogger.Log(lvl, step, detail);
        TaskList.ItemsSource = DownloadManager.Tasks;
        DownloadManager.Tasks.CollectionChanged += (_, _) => UpdateEmptyState();
        var saved = DownloadManager.LoadOutDir();
        OutDirBox.Text = string.IsNullOrWhiteSpace(saved) ? TaoCatPaths.ManagedDownloadsDir() : saved;
        var limit = DownloadManager.GlobalSpeedLimit;
        SpeedLimitText.Text = limit > 0 ? $"限速 {limit / 1e6:0.#} MB/s" : "不限速";
        ConcurrencyText.Text = $"同时下载 {DownloadManager.MaxConcurrent}";
        // 加载代理设置（探活是异步的，fire-and-forget；应用默认客户端是直连，探活结果只影响后续请求）
        var proxy = ProxySettings.Load();
        ProxyText.Text = proxy.GetDescription();
        _ = DownloadManager.Engine.UpdateProxyAsync(proxy);
        // 历史必须先加载：恢复任务时会把「已完成但当时没写历史」的补进 History，
        // 去重靠 History 已有内容，顺序颠倒就会补出重复记录
        DownloadManager.LoadHistory();
        RestoreSavedTasks();
        UpdateEmptyState();

        // 下载历史
        HistoryList.ItemsSource = DownloadManager.History;
        DownloadManager.History.CollectionChanged += (_, _) => UpdateHistoryEmpty();
        UpdateHistoryEmpty();
    }

    private void UpdateEmptyState()
        => EmptyState.Visibility = DownloadManager.Tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateHistoryEmpty()
        => HistoryEmpty.Visibility = DownloadManager.History.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnOpenHistoryFolder(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadHistoryRecord r) return;
        LocateDownload(r.DestPath, completed: true);
    }

    private void LocateDownload(string path, bool completed)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            HintText.Text = "这条下载记录没有保存路径";
            return;
        }
        var dir = Path.GetDirectoryName(path);
        if (File.Exists(path))
        {
            Shell.OpenDirectory(dir, path);
            HintText.Text = $"文件位置：{path}";
            return;
        }
        var info = completed ? "文件已移动或删除" : "下载尚未生成最终文件";
        HintText.Text = $"{info}。保存位置：{path}";
        if (Directory.Exists(dir)) Shell.OpenDirectory(dir);
    }

    private async void OnClearHistory(object sender, RoutedEventArgs e)
    {
        if (DownloadManager.History.Count == 0) return;
        var dlg = new ContentDialog
        {
            Title = "确认清空",
            Content = "清空全部下载历史？（只清记录，文件保留）",
            PrimaryButtonText = "清空",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        DownloadManager.ClearHistory();
        Logs.Log("info", "[*] 已清空下载历史");
        try { EncryptedLogger.Log("INFO", "下载-清空历史", ""); } catch { }
    }

    private async void OnPickOutDir(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var folder = await PickerHelper.NewFolderPicker(window, "选择下载目录").PickSingleFolderAsync();
        if (folder is null) return;
        DownloadManager.CustomOutDir = folder.Path;
        DownloadManager.SaveOutDir(folder.Path);
        OutDirBox.Text = folder.Path;
        HintText.Text = $"将保存到 {folder.Path}\\，暂停后重新开始自动续传";
        try { EncryptedLogger.Log("INFO", "下载-设置目录", $"dir={folder.Path}"); } catch { }
    }

    private void OnResetOutDir(object sender, RoutedEventArgs e)
    {
        DownloadManager.CustomOutDir = null;
        DownloadManager.SaveOutDir("");
        OutDirBox.Text = TaoCatPaths.ManagedDownloadsDir();
        HintText.Text = $"新任务将保存到 {OutDirBox.Text}";
        try { EncryptedLogger.Log("INFO", "下载-恢复默认目录", ""); } catch { }
    }

    private void OnUrlChanged(object sender, TextChangedEventArgs e)
    {
        AddBtn.IsEnabled = !string.IsNullOrWhiteSpace(UrlBox.Text);
    }

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        var text = UrlBox.Text.Trim();
        if (text.Length == 0) return;

        var urls = text.Split(new[] { '\r', '\n', '\t', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                     || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (urls.Count == 0)
        {
            HintText.Text = "未找到有效的 HTTP/HTTPS 链接";
            Logs.Log("warn", "[!] 未找到有效链接");
            return;
        }

        // 单个链接：弹窗配置线程数/保存目录
        if (urls.Count == 1)
        {
            var (added, canceled) = await DownloadManager.ShowAddDialogAsync(XamlRoot, urls[0], _queue);
            if (canceled) return; // 用户关闭弹窗：不是「重复」，不能误报
            if (!added)
            {
                HintText.Text = "该链接已在任务列表中（未完成的可在列表点继续重试；需重新下载请先删除旧任务）";
                Logs.Log("warn", $"[!] 链接已在任务列表: {urls[0]}");
                return;
            }
            UrlBox.Text = "";
            var savedDir = DownloadManager.Tasks.FirstOrDefault(t =>
                string.Equals(t.Url, urls[0], StringComparison.OrdinalIgnoreCase))?.OutDir;
            HintText.Text = $"已添加 · 保存到 {(savedDir is { Length: > 0 } d ? d : TaoCatPaths.ManagedDownloadsDir())}";
            Logs.Log("ok", $"[+] 已添加下载任务: {urls[0]}");
            try { EncryptedLogger.Log("INFO", "下载-添加任务", $"url={urls[0]}, workers=single"); } catch { }
            return;
        }

        // 多个链接：批量导入（默认参数）
        var count = await DownloadManager.ImportLinksAsync(text, _queue);
        if (count > 0)
        {
            UrlBox.Text = "";
            HintText.Text = $"已批量导入 {count} 个下载链接";
            Logs.Log("ok", $"[+] 批量导入 {count} 个链接");
            try { EncryptedLogger.Log("INFO", "下载-批量导入", $"count={count}"); } catch { }
        }
        else
        {
            HintText.Text = "未新增任务（链接已在列表中或无效）";
            Logs.Log("warn", "[!] 批量导入未新增任务");
            try { EncryptedLogger.Log("WARN", "下载-批量导入", "count=0"); } catch { }
        }
    }

    private void OnTaskWorkersChanged(object sender, NumberBoxValueChangedEventArgs e)
    {
        if (sender is not NumberBox nb || nb.DataContext is not DownloadTask task) return;
        if (double.IsNaN(e.NewValue)) return;
        task.Workers = (int)Math.Clamp(Math.Round(e.NewValue), DownloadTask.MinWorkers, DownloadTask.MaxWorkers);
        if (task.IsRunning)
        {
            HintText.Text = $"任务「{task.FileName}」线程已改为 {task.Workers}，正在下载中，新增连接会立即补上";
        }
    }

    private void OnPauseResume(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadTask task) return;
        if (task.IsPausing)
        {
            // 暂停收尾中（引擎在停段/存断点）：此时继续会被引擎静默跳过，任务会卡住
            HintText.Text = $"「{task.FileName}」正在保存断点，马上就好，请稍候";
            return;
        }
        if (task.IsRunning || task.State is TaskState.Downloading or TaskState.Waiting)
        {
            // 真正在下载 / 排队 → 暂停
            task.Pause();
            SetPauseGlyph(sender, "\uE768"); // 继续
            Logs.Log("warn", $"[!] 已暂停: {task.FileName}");
            try { EncryptedLogger.Log("WARN", "下载-暂停", $"file={task.FileName}"); } catch { }
        }
        else if (task.State is TaskState.Paused or TaskState.Failed or TaskState.Added)
        {
            // 暂停 / 失败 / 待启动 → 继续
            task.Resume();
            SetPauseGlyph(sender, "\uE769"); // 暂停
            Logs.Log("info", $"[*] 已继续: {task.FileName}");
            try { EncryptedLogger.Log("INFO", "下载-继续", $"file={task.FileName}"); } catch { }
        }
    }

    private static void SetPauseGlyph(object sender, string glyph)
    {
        if (sender is Button b && b.Content is FontIcon fi) fi.Glyph = glyph;
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadTask task) return;
        var hasFile = File.Exists(task.DestPath);
        var dlg = new ContentDialog
        {
            Title = "确认删除",
            Content = hasFile
                ? $"删除下载任务「{task.FileName}」？\n已下载的文件将一并删除：\n{task.DestPath}"
                : $"删除下载任务「{task.FileName}」？\n将同时清除未完成的不完整文件。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        DownloadManager.Remove(task);
        Logs.Log("warn", hasFile ? $"[!] 已删除任务及文件: {task.FileName}" : $"[!] 已删除任务: {task.FileName}");
        try { EncryptedLogger.Log("WARN", "下载-删除任务", $"file={task.FileName} fileDeleted={hasFile}"); } catch { }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadTask task) return;
        LocateDownload(task.DestPath, task.State == TaskState.Finished);
    }

    private void OnPauseAll(object sender, RoutedEventArgs e)
    {
        DownloadManager.PauseAll();
        Logs.Log("warn", "[!] 已全部暂停");
        try { EncryptedLogger.Log("WARN", "下载-全部暂停", ""); } catch { }
    }

    private void OnResumeAll(object sender, RoutedEventArgs e)
    {
        DownloadManager.ResumeAll();
        Logs.Log("info", "[*] 已全部继续");
        try { EncryptedLogger.Log("INFO", "下载-全部继续", ""); } catch { }
    }

    private void OnClearFinished(object sender, RoutedEventArgs e)
    {
        var done = DownloadManager.Tasks.Count(t => t.State == TaskState.Finished);
        if (done == 0)
        {
            HintText.Text = "没有已完成任务可清理";
            return;
        }
        DownloadManager.ClearFinished();
        HintText.Text = $"已清理 {done} 个已完成任务（文件保留）";
        Logs.Log("info", $"[*] 已清理 {done} 个已完成任务（文件保留）");
        try { EncryptedLogger.Log("INFO", "下载-清理已完成", $"count={done}"); } catch { }
    }

    private void OnSetPriority(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadTask task) return;

        var menu = new MenuFlyout();
        var highItem = new MenuFlyoutItem { Text = "高优先级", Icon = new SymbolIcon(Symbol.Up) };
        var normalItem = new MenuFlyoutItem { Text = "普通优先级", Icon = new SymbolIcon(Symbol.View) };
        var lowItem = new MenuFlyoutItem { Text = "低优先级", Icon = new SymbolIcon(Symbol.Cancel) };
        var frontItem = new MenuFlyoutItem { Text = "移到最前", Icon = new SymbolIcon(Symbol.Forward) };
        var backItem = new MenuFlyoutItem { Text = "移到最后", Icon = new SymbolIcon(Symbol.Back) };

        highItem.Click += (_, _) => { DownloadManager.SetPriority(task, DownloadPriority.High); HintText.Text = $"已将 {task.FileName} 设为高优先级"; };
        normalItem.Click += (_, _) => { DownloadManager.SetPriority(task, DownloadPriority.Normal); HintText.Text = $"已将 {task.FileName} 设为普通优先级"; };
        lowItem.Click += (_, _) => { DownloadManager.SetPriority(task, DownloadPriority.Low); HintText.Text = $"已将 {task.FileName} 设为低优先级"; };
        frontItem.Click += (_, _) => { DownloadManager.MoveToFront(task); HintText.Text = $"已将 {task.FileName} 移到最前"; };
        backItem.Click += (_, _) => { DownloadManager.MoveToBack(task); HintText.Text = $"已将 {task.FileName} 移到最后"; };

        menu.Items.Add(highItem);
        menu.Items.Add(normalItem);
        menu.Items.Add(lowItem);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(frontItem);
        menu.Items.Add(backItem);

        if (sender is Button btn)
        {
            menu.ShowAt(btn);
        }
    }

    private async void OnSetSpeedLimit(object sender, RoutedEventArgs e)
    {
        var box = new NumberBox
        {
            Header = "全局限速（MB/s，0 = 不限速）",
            Minimum = 0,
            Maximum = 1024,
            Value = DownloadManager.GlobalSpeedLimit > 0
                ? DownloadManager.GlobalSpeedLimit / 1e6
                : 0,
            SmallChange = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Width = 200,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var dlg = new ContentDialog
        {
            Title = "下载限速",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    box,
                    new TextBlock
                    {
                        Text = "对所有正在/即将下载的任务生效；设为 0 表示不限速。",
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                    }
                }
            },
            PrimaryButtonText = "应用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var mbps = double.IsNaN(box.Value) ? 0 : Math.Max(0, box.Value);
        DownloadManager.GlobalSpeedLimit = (long)(mbps * 1e6);
        SpeedLimitText.Text = mbps > 0 ? $"限速 {mbps:0.#} MB/s" : "不限速";
        Logs.Log("info", mbps > 0 ? $"[*] 全局限速设为 {mbps:0.#} MB/s" : "[*] 已取消全局限速");
        try { EncryptedLogger.Log("INFO", "下载-限速", $"limit={mbps}MB/s"); } catch { }
    }

    private async void OnSetConcurrency(object sender, RoutedEventArgs e)
    {
        var box = new NumberBox
        {
            Header = "同时下载任务数（1-16）",
            Minimum = 1,
            Maximum = 16,
            Value = DownloadManager.MaxConcurrent,
            SmallChange = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Width = 200,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var dlg = new ContentDialog
        {
            Title = "同时下载数",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    box,
                    new TextBlock
                    {
                        Text = "超出此数量的任务自动排队，前面的完成后再开始。",
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                    }
                }
            },
            PrimaryButtonText = "应用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var v = double.IsNaN(box.Value) ? 3 : (int)Math.Clamp(Math.Round(box.Value), 1, 16);
        DownloadManager.MaxConcurrent = v;
        ConcurrencyText.Text = $"同时下载 {v}";
        Logs.Log("info", $"[*] 同时下载任务数设为 {v}");
        try { EncryptedLogger.Log("INFO", "下载-并发", $"maxConcurrent={v}"); } catch { }
    }

    /// <summary>任务恢复已在 App 启动时完成（幂等，这里的调用只为兜住老路径）；提示文案取启动时的恢复结果。</summary>
    private void RestoreSavedTasks()
    {
        DownloadManager.RestoreTasks(_queue);
        var restored = DownloadManager.LastRestoreCount;
        if (restored > 0)
        {
            HintText.Text = $"已处理上次会话的 {restored} 个任务（未完成可继续，已完成已移入下载历史）";
        }
        else if (restored < 0)
        {
            // 任务列表 JSON 损坏：文件已备份为 .corrupt-*，必须让用户知道任务没能恢复
            HintText.Text = "上次任务列表读取失败（文件已备份），未能恢复下载任务";
            Logs.Log("err", "[-] download_tasks.json 读取失败，已备份为 .corrupt-*，未能恢复任务");
        }
    }

    private async void OnSetProxy(object sender, RoutedEventArgs e)
    {
        var current = DownloadManager.Engine.CurrentProxy;
        var typeBox = new ComboBox
        {
            Header = "代理类型",
            ItemsSource = new[] { "不使用代理", "HTTP", "SOCKS5" },
            SelectedIndex = current.Type switch
            {
                ProxyType.Http => 1,
                ProxyType.Socks5 => 2,
                _ => 0
            },
            Width = 200,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var addrBox = new TextBox
        {
            Header = "代理地址",
            PlaceholderText = "127.0.0.1",
            Text = current.Address,
            Width = 200,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var portBox = new NumberBox
        {
            Header = "端口",
            Value = current.Port > 0 ? current.Port : 1080,
            Minimum = 1,
            Maximum = 65535,
            Width = 200,
            HorizontalAlignment = HorizontalAlignment.Left,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
        };
        var userBox = new TextBox
        {
            Header = "用户名（可选）",
            PlaceholderText = "留空表示无认证",
            Text = current.Username,
            Width = 200,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var passBox = new PasswordBox
        {
            Header = "密码（可选）",
            PlaceholderText = "留空表示无认证",
            Width = 200,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(typeBox);
        panel.Children.Add(addrBox);
        panel.Children.Add(portBox);
        panel.Children.Add(userBox);
        panel.Children.Add(passBox);

        var dlg = new ContentDialog
        {
            Title = "代理设置",
            Content = panel,
            PrimaryButtonText = "应用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var proxyType = typeBox.SelectedIndex switch
        {
            1 => ProxyType.Http,
            2 => ProxyType.Socks5,
            _ => ProxyType.None
        };

        var proxy = new ProxySettings
        {
            Type = proxyType,
            Address = addrBox.Text.Trim(),
            Port = (int)(double.IsNaN(portBox.Value) ? 1080 : portBox.Value),
            Username = userBox.Text.Trim(),
            Password = passBox.Password
        };

        proxy.Save();
        await DownloadManager.Engine.UpdateProxyAsync(proxy);
        ProxyText.Text = proxy.GetDescription();
        HintText.Text = $"代理已设置: {proxy.GetDescription()}";
        Logs.Log("info", $"[*] 代理已更新: {proxy.GetDescription()}");
        try { EncryptedLogger.Log("INFO", "下载-代理设置", $"desc={proxy.GetDescription()}, type={proxy.Type}"); } catch { }
    }
}
