using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.IO.Compression;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using RomExtractor.Models;
using RomExtractor.Services;

namespace RomExtractor.Pages;

public sealed partial class PatchPage
{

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
                            info.HasAction = info.HasAction || await CheckModuleAction(adb, spfx, info.Id);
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
                            var info = ModuleJsonParser.Parse(root);
                            info.HasWebUi = info.HasWebUi || await CheckModuleWebUi(adb, spfx, info.Id);
                            info.HasAction = info.HasAction || await CheckModuleAction(adb, spfx, info.Id);
                            _moduleIds.Add(info.Id);
                            _moduleHasWebUi[info.Id] = info.HasWebUi;
                            _moduleInfoList.Add(info);
                        }
                        // 如果不是单个模块对象，可能是嵌套结构，尝试遍历
                        else
                        {
                            foreach (var prop in root.EnumerateObject())
                            {
                                if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.Object)
                                {
                                    var info = ModuleJsonParser.Parse(prop.Value, prop.Name);
                                    info.HasWebUi = info.HasWebUi || await CheckModuleWebUi(adb, spfx, info.Id);
                                    info.HasAction = info.HasAction || await CheckModuleAction(adb, spfx, info.Id);
                                    _moduleIds.Add(info.Id);
                                    _moduleHasWebUi[info.Id] = info.HasWebUi;
                                    _moduleInfoList.Add(info);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logs.Log("warn", $"[!] JSON 解析失败: {ex.Message}，降级目录列表");
                    await ListModulesViaLs(adb, spfx, provider);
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

            await RefreshPendingRemovalStatesAsync(adb, spfx, su);
            await RefreshPendingApplyStatesAsync(adb, spfx, su, provider);

            if (_moduleInfoList.Count == 0 && _moduleIds.Count == 0)
            {
                // 所有方案都失败，降级目录列表
                Logs.Log("warn", "[!] 常规方式未读取到模块，尝试目录列表…");
                await ListModulesViaLs(adb, spfx, provider);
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
                ModuleMgrStatusText.Text = GetModuleCountSummary(_moduleInfoList);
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
            (m.DisplayName.Length > 0 ? $"{m.Id} ({m.DisplayName})" : m.Id) +
            (m.Enabled ? "" : " [已禁用]") +
            (m.PendingApply switch
            {
                true => " [待重启生效]",
                false => "",
                null => " [应用状态未知]"
            }) +
            (m.PendingRemoval switch
            {
                true => " [待重启卸载]",
                false => "",
                null => " [卸载状态未知]"
            })));

    private static string GetModuleCountSummary(IReadOnlyCollection<ModuleInfo> modules)
    {
        var details = new List<string>();
        var pendingApply = modules.Count(module => module.PendingApply == true);
        var unknownApply = modules.Count(module => module.PendingApply is null);
        var pendingRemoval = modules.Count(module => module.PendingRemoval == true);
        var unknownRemoval = modules.Count(module => module.PendingRemoval is null);
        if (pendingApply > 0) details.Add($"{pendingApply} 个待重启生效");
        if (unknownApply > 0) details.Add($"{unknownApply} 个应用状态未知");
        if (pendingRemoval > 0) details.Add($"{pendingRemoval} 个待重启卸载");
        if (unknownRemoval > 0) details.Add($"{unknownRemoval} 个卸载状态未知");
        return details.Count == 0
            ? $"共 {modules.Count} 个模块"
            : $"共 {modules.Count} 个模块（{string.Join("，", details)}）";
    }

    private static bool IsValidModuleId(string id) =>
        !string.IsNullOrWhiteSpace(id) && Regex.IsMatch(id, @"^[A-Za-z0-9._-]+$");

    /// <summary>remove 标记在重启前不会删除模块目录；单独读取标记以显示“待重启卸载”。</summary>
    private async Task<bool?> ReadPendingRemovalAsync(string adb, string spfx, string su, string id)
    {
        if (!IsValidModuleId(id)) return null;
        try
        {
            var output = await AndroidTools.RunToolLines(adb,
                AndroidTools.Sh(spfx, su,
                    $"if [ \"$(id -u)\" != \"0\" ]; then echo TAO_REMOVE_UNKNOWN; elif [ -f /data/adb/modules/{id}/remove ]; then echo TAO_REMOVE_PENDING; else echo TAO_REMOVE_CLEAR; fi"),
                timeout: TimeSpan.FromSeconds(4));
            if (output.Any(line => line.Trim() == "TAO_REMOVE_PENDING")) return true;
            if (output.Any(line => line.Trim() == "TAO_REMOVE_CLEAR")) return false;
        }
        catch (Exception ex)
        {
            Logs.Log("warn", $"[!] 无法读取模块 {id} 的卸载标记: {ex.Message}");
        }
        return null;
    }

    private async Task RefreshPendingRemovalStatesAsync(string adb, string spfx, string su)
    {
        foreach (var module in _moduleInfoList)
            module.PendingRemoval = await ReadPendingRemovalAsync(adb, spfx, su, module.Id);
    }

    /// <summary>KernelSU 把新安装/更新暂存到重启阶段；update 标记或暂存目录存在时尚未生效。</summary>
    private async Task<bool?> ReadPendingApplyAsync(string adb, string spfx, string su, string id)
    {
        if (!IsValidModuleId(id)) return null;
        try
        {
            var output = await AndroidTools.RunToolLines(adb,
                AndroidTools.Sh(spfx, su,
                    $"if [ \"$(id -u)\" != \"0\" ]; then echo TAO_APPLY_UNKNOWN; elif [ -d /data/adb/modules/{id} ] && [ ! -e /data/adb/modules/{id}/update ]; then echo TAO_APPLY_CLEAR; else echo TAO_APPLY_PENDING; fi"),
                timeout: TimeSpan.FromSeconds(4));
            if (output.Any(line => line.Trim() == "TAO_APPLY_PENDING")) return true;
            if (output.Any(line => line.Trim() == "TAO_APPLY_CLEAR")) return false;
        }
        catch (Exception ex)
        {
            Logs.Log("warn", $"[!] 无法读取 KernelSU 模块 {id} 的待应用状态: {ex.Message}");
        }
        return null;
    }

    private async Task RefreshPendingApplyStatesAsync(string adb, string spfx, string su, string provider)
    {
        foreach (var module in _moduleInfoList)
            module.PendingApply = provider == "kernelsu"
                ? await ReadPendingApplyAsync(adb, spfx, su, module.Id)
                : false;
    }

    private async Task<bool> MarkModuleForRemovalAsync(
        string adb, string spfx, string su, string provider, string moduleId)
    {
        if (!IsValidModuleId(moduleId))
        {
            ModuleMgrStatusText.Text = $"模块 ID 无效，未卸载：{moduleId}";
            Logs.Log("err", $"[-] 拒绝对无效模块 ID 写卸载标记: {moduleId}");
            return false;
        }

        Logs.Log("info", $"> 标记卸载模块: {moduleId}");
        var result = await AndroidTools.RunToolLines(adb,
            AndroidTools.Sh(spfx, su, $"touch /data/adb/modules/{moduleId}/remove"),
            timeout: TimeSpan.FromSeconds(10));
        foreach (var line in result) Logs.Log("info", $"   {line.Trim()}");

        var pending = await ReadPendingRemovalAsync(adb, spfx, su, moduleId);
        if (pending != true)
        {
            var detail = pending is null ? "无法确认 remove 标记是否写入" : "设备上未发现 remove 标记";
            ModuleMgrStatusText.Text = $"卸载标记失败：{detail}";
            Logs.Log("err", $"[-] 模块 {moduleId} {detail}");
            try { EncryptedLogger.Log("ERROR", "模块卸载标记", $"id={moduleId}, provider={provider}, result={detail}"); } catch { }
            return false;
        }

        ModuleMgrStatusText.Text = $"模块 {moduleId} 已标记待重启卸载；重启前仍可能保持运行";
        Logs.Log("ok", $"[+] 模块 {moduleId} 已标记待重启卸载（重启前仍可能保持运行）");
        try { EncryptedLogger.Log("INFO", "模块卸载标记", $"id={moduleId}, provider={provider}, pendingReboot=true"); } catch { }
        return true;
    }

    private async Task ListModulesViaLs(string adb, string spfx, string provider)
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
                var hasAction = await CheckModuleAction(adb, spfx, id);
                _moduleHasWebUi[id] = hasWebUi;
                _moduleInfoList.Add(new ModuleInfo
                {
                    Id = id,
                    DisplayName = name,
                    Version = !string.IsNullOrEmpty(version) ? $"v{version}" : "",
                    Author = author,
                    Description = desc,
                    HasWebUi = hasWebUi,
                    HasAction = hasAction,
                    Enabled = !disabled
                });
                Logs.Log("info", $"   模块 {id}: name={name}, webui={hasWebUi}, action={hasAction}");
            }

            await RefreshPendingRemovalStatesAsync(adb, spfx, su);
            await RefreshPendingApplyStatesAsync(adb, spfx, su, provider);

            if (_moduleInfoList.Count == 0)
            {
                ModuleMgrStatusText.Text = "没有已安装的模块";
                Logs.Log("info", "[*] 设备上没有已安装的模块");
            }
            else
            {
                ModuleMgrStatusText.Text = GetModuleCountSummary(_moduleInfoList);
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
            "sukisu" => ("SukiSU-Nova/SukiSU-Nova", @"^SukiSU.*\.apk$"),
            "resukisu" => ("Baka-SU/BakaSU", @"^(?:BakaSU|ReSukiSU).*\.apk$"),
            "apatch" => ("bmax121/APatch", @"^APatch_.*\.apk$"),
            _ => throw new InvalidOperationException($"未配置 {provider} 的管理器下载来源")
        };
    }

    /// <summary>获取管理器和一键 Root 共用同一个下载来源。</summary>
    private async Task<(string Path, string Name, string Version)> PrepareManagerApkAsync(string provider,
        IProgress<(long Got, long Total)>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (repo, pattern) = ManagerApkSource(provider);
        var dir = TaoCatPaths.RootManagerDir();
        Directory.CreateDirectory(dir);
        var rel = await ToolsUpdateService.GetReleaseCachedAsync(repo, ct)
            ?? throw new Exception("上游没有可用 Release");
        var apks = rel.Assets.Where(a => a.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)).ToArray();
        var matches = apks.Where(a => Regex.IsMatch(a.Name, pattern, RegexOptions.IgnoreCase)).ToArray();
        if (matches.Length == 0) throw new InvalidDataException($"{repo} 的 {rel.TagName} 没有匹配该方案的管理器 APK");
        var asset = matches.FirstOrDefault(a => a.Name.Contains("arm64-v8a", StringComparison.OrdinalIgnoreCase))
            ?? matches.FirstOrDefault(a => a.Name.Contains("universal", StringComparison.OrdinalIgnoreCase))
            ?? matches.FirstOrDefault(a => !Regex.IsMatch(a.Name, @"(?:armeabi|riscv|x86|x64|arm32)", RegexOptions.IgnoreCase))
            ?? throw new Exception("Release 里没有可用于 ARM64 设备的管理器 APK");
        var name = Path.GetFileName(asset.Name);
        if (name.Equals("app-release.apk", StringComparison.OrdinalIgnoreCase))
        {
            var tag = string.Concat(rel.TagName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            name = $"{provider}-{tag}.apk";
        }
        var target = Path.Combine(dir, name);
        Logs.Log("info", $"[*] 获取管理器 APK: {repo} tag={rel.TagName} asset={asset.Name}");
        var download = await DownloadManager.AddAndWatchAsync(asset.BrowserDownloadUrl, _queue,
            dir, name, task =>
            {
                // 进度快照在多线程分段合并时可能短暂高于 Release 大小。
                // 回调抛错只会中断本方法的等待，不会停止底层下载，造成“报失败但文件后来下载成功”。
                // 这里只汇报进度；完成后再按最终文件长度作权威校验。
                var got = task.DownloadedBytes;
                progress?.Report((asset.Size > 0 ? Math.Min(got, asset.Size) : got, asset.Size));
            }, ct);
        if (!download.ok || download.task is null)
            throw new IOException("内置多线程下载失败");

        var downloaded = download.task;
        var downloadedFile = new FileInfo(downloaded.DestPath);
        if (!downloadedFile.Exists)
            throw new FileNotFoundException("下载任务已完成，但目标 APK 文件不存在", downloaded.DestPath);
        if (asset.Size > 0 && downloadedFile.Length != asset.Size)
            throw new InvalidDataException($"下载大小与 GitHub Release 记录不符（实际 {downloadedFile.Length}，预期 {asset.Size} 字节）");
        if (!string.IsNullOrWhiteSpace(asset.Digest))
        {
            DownloadManager.ConfigureManagedTask(downloaded, asset.Digest);
            if (!await downloaded.VerifyFileAsync(ct))
            {
                DownloadManager.Remove(downloaded);
                throw new InvalidDataException("下载 APK 的 SHA-256 与 GitHub Release digest 不符");
            }
        }
        try
        {
            using var zip = ZipFile.OpenRead(downloaded.DestPath);
            if (zip.GetEntry("AndroidManifest.xml") is not { Length: > 0 })
                throw new InvalidDataException("APK 缺少有效的 AndroidManifest.xml");
        }
        catch (InvalidDataException)
        {
            DownloadManager.Remove(downloaded);
            throw;
        }
        target = downloaded.DestPath;
        _lastManagerApkPath = target;
        Logs.Log("ok", $"[+] 已保存 {target}");
        return (target, name, rel.TagName);
    }

    /// <summary>一键 Root 最后一步（刷入并重启进系统后）：自动下载并安装对应 root 管理器。
    /// 调用前需确认设备已开机进系统、adb 就绪（由第 7 步轮询 sys.boot_completed 保证）。
    /// 已安装则跳过，其余从对应仓库的 GitHub Release 下载；
    /// 任何失败都不影响已完成的刷入（返回 false，日志写明可手动装）。</summary>
    private async Task<bool> InstallManagerForOneClickAsync(string provider, string adb, string serial, CancellationToken ct)
    {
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

            RootStatusText.Text = "准备管理器 APK…";
            var lastPct = -1;
            var progress = new Progress<(long Got, long Total)>(p =>
            {
                var pct = p.Total > 0 ? (int)(p.Got * 100 / p.Total) : 0;
                if (pct == lastPct) return;
                lastPct = pct;
                RootLog($"[prog]{pct}");
            });
            var (dest, apkName, _) = await PrepareManagerApkAsync(provider, progress, ct);

            RootStatusText.Text = "安装管理器…";
            var outLines = await AndroidTools.RunToolLines(adb, $"-s {serial} install -r \"{dest}\"",
                ct, TimeSpan.FromMinutes(5));
            if (!outLines.Any(l => l.Contains("Success", StringComparison.OrdinalIgnoreCase)))
                throw new Exception("adb install 未返回 Success: " + string.Join(" ", outLines.Take(3)));
            Logs.Log("ok", $"[+] 管理器已安装: {apkName}");
            try { EncryptedLogger.Log("INFO", "Root-一键", $"manager installed, provider={provider}, apk={apkName}"); } catch { }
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

    private void OnLocateManagerApk(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = Directory.CreateDirectory(TaoCatPaths.RootManagerDir());
            var apk = _lastManagerApkPath;
            if (apk is null)
                apk = folder.EnumerateFiles("*.apk").OrderByDescending(file => file.LastWriteTimeUtc)
                    .ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault()?.FullName;
            Shell.OpenDirectory(folder.FullName, File.Exists(apk) ? apk : null);
        }
        catch (Exception ex)
        {
            ManagerInfoText.Text = $"无法打开管理器下载目录：{ErrorText.Describe(ex)}";
        }
    }

    private void OnGetManagerApk(object sender, RoutedEventArgs e)
    {
        if (_getApkBusy) { ManagerInfoText.Text = "正在获取管理器安装包…"; return; }

        // 总是弹选择，不再检测到什么就直接下什么：排序按「当前 root 方案 → 已检测到的
        // 管理器 → 其余」，首项即默认（root 方案默认 KernelSU 时首项就是 KSU）。
        // 检测结果只做标注，要不要换别的管理器由用户自己点。
        var labels = new Dictionary<string, string>
        {
            ["kernelsu"] = "KernelSU",
            ["sukisu"] = "SukiSU Nova",
            ["resukisu"] = "BakaSU",
            ["magisk"] = "Magisk",
            ["magisk-alpha"] = "Magisk Alpha",
            ["magisk-delta"] = "Magisk Delta / Kitsune",
            ["apatch"] = "APatch",
        };
        var scheme = (RootProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "kernelsu";
        var family = labels.ContainsKey(scheme) ? scheme : "kernelsu";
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

    /// <summary>从本地组件或上游 Release 获取管理器 APK；有设备时安装后重检测。</summary>
    private async Task GetManagerApkAsync(string provider)
    {
        if (_getApkBusy) return;
        _getApkBusy = true;
        GetManagerApkBtn.IsEnabled = false;
        var adb = AndroidTools.ToolPath("adb.exe");
        var serial = MainWindow.SelectedSerial;
        var hasDevice = adb is not null && !string.IsNullOrEmpty(serial);
        static string Trim(string s, int max)
        {
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > max ? s[..max] + "…" : s;
        }
        var downloading = true;
        string? savedPath = null;
        try
        {
            ManagerInfoText.Text = "准备管理器 APK…";
            var lastPct = -1;
            var progress = new Progress<(long Got, long Total)>(p =>
            {
                if (!downloading || p.Total <= 0) return;
                var pct = (int)(p.Got * 100 / p.Total);
                if (pct == lastPct) return;
                lastPct = pct;
                ManagerInfoText.Text = $"获取管理器 APK… {pct}%";
            });
            var (dest, apkName, releaseVersion) = await PrepareManagerApkAsync(provider, progress, CancellationToken.None);
            downloading = false;
            savedPath = dest;

            if (!hasDevice)
            {
                ManagerInfoText.Text = $"已保存：{dest}（未连接设备，未装机）";
                try { EncryptedLogger.Log("INFO", "管理器安装包", $"provider={provider} tag={releaseVersion} 仅下载"); } catch { }
                return;
            }

            ManagerInfoText.Text = "安装到设备…";
            var spfx = $"-s {serial} ";
            // -d 允许降级：管理器 App 都是 debuggable 包，换渠道（Alpha → 官方）版本号回退是常态
            var lines = await AndroidTools.RunToolLines(adb!, $"{spfx}install -r -d \"{dest}\"", CancellationToken.None, TimeSpan.FromSeconds(120));
            var result = string.Join("\n", lines);
            Logs.Log("info", $"[*] adb install → {Trim(result, 200)}");
            try { EncryptedLogger.Log("INFO", "管理器安装包", $"provider={provider} tag={releaseVersion} install={result.Contains("Success")}"); } catch { }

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
                ManagerInfoText.Text = $"已保存：{dest}；安装失败：{Trim(result, 60)}";
            }
        }
        catch (Exception ex)
        {
            var msg = ex.InnerException is { } im && !string.Equals(im.Message, ex.Message, StringComparison.Ordinal)
                ? $"{ex.Message}（{im.Message}）"
                : ex.Message;
            ManagerInfoText.Text = savedPath is null ? $"获取失败：{Trim(msg, 80)}" : $"已保存：{savedPath}；安装失败：{Trim(msg, 80)}";
            Logs.Log("err", $"[-] 获取管理器安装包失败: {msg}");
        }
        finally
        {
            _getApkBusy = false;
            downloading = false;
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

    private async Task<bool> CheckModuleAction(string adb, string spfx, string moduleId)
    {
        if (!IsValidModuleId(moduleId)) return false;
        try
        {
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);
            var output = await AndroidTools.RunToolRaw(adb,
                AndroidTools.Sh(spfx, su, $"test -f /data/adb/modules/{moduleId}/action.sh && echo TAO_ACTION_PRESENT"),
                timeout: TimeSpan.FromSeconds(3));
            return output.Contains("TAO_ACTION_PRESENT", StringComparison.Ordinal);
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

    private static int GetModuleWebUiPort(string moduleId)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(moduleId));
        var value = ((uint)hash[0] << 24) | ((uint)hash[1] << 16) | ((uint)hash[2] << 8) | hash[3];
        return 20000 + (int)(value % 40000);
    }

    private async void OnModuleWebUiClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is ModuleInfo module)
        {
            if (!Regex.IsMatch(module.Id, @"\A[A-Za-z0-9_.-]+\z"))
            {
                ModuleMgrStatusText.Text = "模块 ID 无效，无法安全打开 WebUI";
                Logs.Log("warn", $"[!] 拒绝包含非法字符的模块 ID: {module.Id}");
                return;
            }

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
            var devicePort = GetModuleWebUiPort(module.Id);
            Logs.Log("info", $"[*] 设备端口: {devicePort}, webroot: {webRoot}");

            // 每个模块使用稳定的独立端口，复用已启动的服务。不能在打开另一个模块时
            // pkill 所有 busybox httpd，否则已有 WebUI 会失去后续页面和 API 请求。
            const string checkCommand = "busybox netstat -tlnp 2>/dev/null || netstat -tlnp 2>/dev/null";
            var checkPort = await AndroidTools.RunToolRaw(adb,
                AndroidTools.Sh(spfx, su, checkCommand), timeout: TimeSpan.FromSeconds(5));
            var hasListen = checkPort.Contains($":{devicePort}") && checkPort.Contains("LISTEN");
            Logs.Log("info", $"[*] 端口 {devicePort} 已监听: {hasListen}");

            if (!hasListen)
            {
                // AndroidTools.SuShell 已把各 Root 管理器的 busybox 目录加入 PATH。
                Logs.Log("info", $"[*] 启动 WebUI httpd，port={devicePort}...");
                var httpdCmd = AndroidTools.Sh(spfx, su,
                    $"busybox httpd -p {devicePort} -h {webRoot}");
                Logs.Log("info", $"[*] adb 命令: {httpdCmd}");
                var httpdResult = await AndroidTools.RunToolRaw(adb, httpdCmd, timeout: TimeSpan.FromSeconds(5));
                Logs.Log("info", $"[*] httpd 结果: '{httpdResult}'");
                await Task.Delay(1000);
                checkPort = await AndroidTools.RunToolRaw(adb,
                    AndroidTools.Sh(spfx, su, checkCommand), timeout: TimeSpan.FromSeconds(5));
                hasListen = checkPort.Contains($":{devicePort}") && checkPort.Contains("LISTEN");
            }

            Logs.Log("info", $"[*] 端口 {devicePort} 监听: {hasListen}");
            if (!hasListen)
            {
                // 列出所有 busybox 进程
                var busyboxProcs = await AndroidTools.RunToolRaw(adb,
                    AndroidTools.Sh(spfx, su, "ps -ef | grep '[b]usybox httpd'"), timeout: TimeSpan.FromSeconds(3));
                Logs.Log("info", $"[*] busybox 进程: {busyboxProcs}");
            }

            if (!hasListen)
            {
                Logs.Log("warn", "[!] httpd 未成功启动");
                ModuleMgrStatusText.Text = "WebUI 启动失败";
                return;
            }

            // 每个窗口使用独立的本机转发端口；设备端的模块服务可以安全复用。
            Logs.Log("info", "[*] 建立 ADB 端口转发...");
            var forwardResult = await AndroidTools.RunToolRaw(adb,
                $"{spfx}forward tcp:0 tcp:{devicePort}", timeout: TimeSpan.FromSeconds(5));
            Logs.Log("info", $"[*] 转发结果: '{forwardResult}'");
            if (!int.TryParse(forwardResult.Trim(), out var forwardedPort) || forwardedPort is < 1 or > 65535)
            {
                ModuleMgrStatusText.Text = "WebUI 端口转发失败";
                Logs.Log("warn", "[!] 未获得独立的本机转发端口，已停止打开 WebUI。");
                return;
            }
            var url = $"http://localhost:{forwardedPort}/";
            Logs.Log("info", $"[*] 内置 WebView2 打开: {url}");
            ModuleMgrStatusText.Text = $"WebUI: {url}（内置窗口）";
            try
            {
                var win = new WebUiWindow(adb, serial, url, forwardedPort, module.Id);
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

            if (await MarkModuleForRemovalAsync(adb, spfx, su, provider, module.Id))
                OnRefreshModules(sender, e);
        }
    }

    private async void OnModuleActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not ModuleInfo module) return;
        if (!IsValidModuleId(module.Id))
        {
            ModuleMgrStatusText.Text = "模块 ID 无效，无法运行 action.sh";
            Logs.Log("warn", $"[!] 拒绝运行包含非法字符的模块 ID: {module.Id}");
            return;
        }

        var adb = AndroidTools.ToolPath("adb.exe");
        var serial = MainWindow.SelectedSerial;
        if (adb is null || string.IsNullOrWhiteSpace(serial))
        {
            ModuleMgrStatusText.Text = adb is null ? "未找到 adb.exe" : "未检测到设备";
            return;
        }

        btn.IsEnabled = false;
        try
        {
            var spfx = $"-s {serial} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);
            var suLines = await AndroidTools.RunToolLines(adb,
                AndroidTools.Sh(spfx, su, "id"), timeout: TimeSpan.FromSeconds(8));
            if (!suLines.Any(line => line.Contains("uid=0", StringComparison.OrdinalIgnoreCase)))
            {
                ModuleMgrStatusText.Text = "Root 授权不可用，无法运行模块动作";
                Logs.Log("err", $"[-] 模块 {module.Id} action.sh 未运行：su 未获得 root");
                return;
            }

            var provider = _cachedSerial == serial && !string.IsNullOrWhiteSpace(_cachedProvider)
                ? _cachedProvider
                : await DetectRootMethodAsync(adb, spfx);
            var command = provider == "kernelsu"
                ? $"ksud module action {module.Id}"
                : $"cd /data/adb/modules/{module.Id} && sh action.sh";
            var runCommand = AndroidTools.SuCommand(spfx, command, pty: true);

            ModuleMgrStatusText.Text = $"正在运行 {module.DisplayName} 的 action.sh…";
            Logs.Log("info", $"[*] 运行模块 action.sh: {module.Id}（{provider}）");
            var exitCode = await AndroidTools.RunToolStreaming(adb, runCommand,
                line => Logs.Log("info", $"[模块动作 {module.Id}] {line}"));

            if (exitCode == 0)
            {
                ModuleMgrStatusText.Text = $"模块 {module.DisplayName} 的动作已结束";
                Logs.Log("ok", $"[+] 模块 {module.Id} action.sh 执行结束");
            }
            else
            {
                ModuleMgrStatusText.Text = $"模块 {module.DisplayName} 的动作退出码：{exitCode}";
                Logs.Log("err", $"[-] 模块 {module.Id} action.sh 执行失败，退出码 {exitCode}");
            }
        }
        catch (Exception ex)
        {
            ModuleMgrStatusText.Text = $"运行模块动作失败：{ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] 模块 {module.Id} action.sh 执行异常: {ex.Message}");
        }
        finally
        {
            btn.IsEnabled = true;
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

            if (await MarkModuleForRemovalAsync(adb, spfx, su, provider, moduleId))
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
}
