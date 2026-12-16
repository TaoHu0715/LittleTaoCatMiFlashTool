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

public sealed partial class PatchPage
{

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
