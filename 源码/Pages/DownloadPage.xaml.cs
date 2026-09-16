using System.Collections.ObjectModel;
using System.Diagnostics;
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
        if (!string.IsNullOrEmpty(saved)) OutDirBox.Text = saved;
        var limit = DownloadManager.GlobalSpeedLimit;
        SpeedLimitText.Text = limit > 0 ? $"限速 {limit / 1e6:0.#} MB/s" : "不限速";
        ConcurrencyText.Text = $"同时下载 {DownloadManager.MaxConcurrent}";
        // 加载代理设置
        var proxy = ProxySettings.Load();
        DownloadManager.Engine.UpdateProxy(proxy);
        ProxyText.Text = proxy.GetDescription();
        RestoreSavedTasks();
        UpdateEmptyState();

        // 下载历史
        DownloadManager.LoadHistory();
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
        var dir = Path.GetDirectoryName(r.DestPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); } catch { }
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
    }

    private void OnResetOutDir(object sender, RoutedEventArgs e)
    {
        DownloadManager.CustomOutDir = null;
        DownloadManager.SaveOutDir("");
        OutDirBox.Text = "";
        HintText.Text = "已恢复默认：下载文件夹\\TaoCat\\，暂停后重新开始自动续传";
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
            var added = await DownloadManager.ShowAddDialogAsync(XamlRoot, urls[0], _queue);
            if (!added)
            {
                HintText.Text = "该链接已在任务列表中";
                Logs.Log("warn", $"[!] 链接已在任务列表: {urls[0]}");
                return;
            }
            UrlBox.Text = "";
            HintText.Text = $"已添加 · 保存到 {(DownloadManager.CustomOutDir is { Length: > 0 } d ? d + "\\" : "默认 下载文件夹\\TaoCat\\设备代号_版本号\\")}，暂停后重新开始自动续传";
            Logs.Log("ok", $"[+] 已添加下载任务: {urls[0]}");
            return;
        }

        // 多个链接：批量导入（默认参数）
        var count = await DownloadManager.ImportLinksAsync(text, _queue);
        if (count > 0)
        {
            UrlBox.Text = "";
            HintText.Text = $"已批量导入 {count} 个下载链接";
            Logs.Log("ok", $"[+] 批量导入 {count} 个链接");
        }
        else
        {
            HintText.Text = "未新增任务（链接已在列表中或无效）";
            Logs.Log("warn", "[!] 批量导入未新增任务");
        }
    }

    private void OnTaskWorkersChanged(object sender, NumberBoxValueChangedEventArgs e)
    {
        if (sender is not NumberBox nb || nb.DataContext is not DownloadTask task) return;
        if (double.IsNaN(e.NewValue)) return;
        task.Workers = (int)Math.Clamp(Math.Round(e.NewValue), 1, 128);
        if (task.IsRunning)
        {
            HintText.Text = $"任务「{task.FileName}」线程已改为 {task.Workers}，正在下载中，暂停后重新开始生效";
        }
    }

    private void OnPauseResume(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadTask task) return;
        if (task.IsRunning || task.State is TaskState.Downloading or TaskState.Waiting)
        {
            // 真正在下载 / 排队 → 暂停
            task.Pause();
            SetPauseGlyph(sender, "\uE768"); // 继续
            Logs.Log("warn", $"[!] 已暂停: {task.FileName}");
        }
        else if (task.State is TaskState.Paused or TaskState.Failed or TaskState.Added)
        {
            // 暂停 / 失败 / 待启动 → 继续
            task.Resume();
            SetPauseGlyph(sender, "\uE769"); // 暂停
            Logs.Log("info", $"[*] 已继续: {task.FileName}");
        }
    }

    private static void SetPauseGlyph(object sender, string glyph)
    {
        if (sender is Button b && b.Content is FontIcon fi) fi.Glyph = glyph;
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadTask task) return;
        var dlg = new ContentDialog
        {
            Title = "确认删除",
            Content = $"删除下载任务「{task.FileName}」？\n将同时清除未完成的不完整文件。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        DownloadManager.Remove(task);
        Logs.Log("warn", $"[!] 已删除任务: {task.FileName}");
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadTask task) return;
        task.OpenFolder();
    }

    private void OnPauseAll(object sender, RoutedEventArgs e)
    {
        DownloadManager.PauseAll();
        Logs.Log("warn", "[!] 已全部暂停");
    }

    private void OnResumeAll(object sender, RoutedEventArgs e)
    {
        DownloadManager.ResumeAll();
        Logs.Log("info", "[*] 已全部继续");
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
    }

    /// <summary>首次创建时从保存的任务恢复未完成任务。</summary>
    private void RestoreSavedTasks()
    {
        var restored = DownloadManager.RestoreTasks(_queue);
        if (restored > 0)
        {
            HintText.Text = $"已从上次会话恢复 {restored} 个未完成任务（默认暂停，点「继续」或「全部继续」开始）";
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
        DownloadManager.Engine.UpdateProxy(proxy);
        ProxyText.Text = proxy.GetDescription();
        HintText.Text = $"代理已设置: {proxy.GetDescription()}";
        Logs.Log("info", $"[*] 代理已更新: {proxy.GetDescription()}");
    }
}