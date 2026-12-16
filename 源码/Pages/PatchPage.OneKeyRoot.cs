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

    private void SetRootStep(int idx, string state)
    {
        _rootStepState[idx] = state;
        RenderRootSteps();
    }

    private void ResetRootSteps()
    {
        for (var i = 0; i < _rootStepState.Length; i++) _rootStepState[i] = null;
        RenderRootSteps();
    }

    private void MarkRunningStepsFailed()
    {
        for (var i = 0; i < _rootStepState.Length; i++)
            if (_rootStepState[i] == "run") _rootStepState[i] = "fail";
        RenderRootSteps();
    }

    private void RenderRootSteps()
    {
        _queue.TryEnqueue(() =>
        {
            RootStepsText.Inlines.Clear();
            for (var i = 0; i < _rootStepNames.Length; i++)
            {
                var st = _rootStepState[i];
                var (mark, suffix, resKey) = st switch
                {
                    "run" => ("◐", "…", "SystemFillColorCautionBrush"),
                    "ok" => ("✓", "", "SystemFillColorSuccessBrush"),
                    "fail" => ("✘", " ✗", "SystemFillColorCriticalBrush"),
                    "skip" => ("─", "（跳过）", "TextFillColorTertiaryBrush"),
                    _ => ("○", "", "TextFillColorTertiaryBrush"),
                };
                var run = new Microsoft.UI.Xaml.Documents.Run
                {
                    Text = $"{mark} {i + 1}. {_rootStepNames[i]}{suffix}\n",
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[resKey]
                };
                RootStepsText.Inlines.Add(run);
            }
        });
    }

    private static string G(Dictionary<string, string> props, string key)
        => props.TryGetValue(key, out var v) ? v.Trim() : "";

    private void RootLog(string msg)
    {
        if (msg.StartsWith("[prog]", StringComparison.Ordinal) && int.TryParse(msg[6..], out var p))
        {
            _queue.TryEnqueue(() =>
            {
                if (!_rootBusy) return;
                RootProgress.Visibility = Visibility.Visible;
                RootProgressText.Visibility = Visibility.Visible;
                RootProgress.Value = p;
                RootProgressText.Text = $"{p}%";
            });
            return;
        }
        if (msg.StartsWith("[spd]", StringComparison.Ordinal))
        {
            _queue.TryEnqueue(() => { if (_rootBusy) RootProgressText.Text = $"{msg[5..]} MB/s"; });
            return;
        }
        Logs.Log("info", msg);
    }

    /// <summary>回退下载整包时，把引擎任务的进度/速度/详情直接接到 Root 进度条。
    /// （RootLog 的 [prog]/[spd] 仍服务提取等其它步骤）</summary>
    private void RootDlTick(DownloadTask t)
    {
        _queue.TryEnqueue(() =>
        {
            if (!_rootBusy) return;
            RootProgress.Visibility = Visibility.Visible;
            RootProgressText.Visibility = Visibility.Visible;
            RootProgress.Value = t.Progress;
            RootProgressText.Text = t.Progress > 0
                ? $"{t.Progress:0}% · {t.Speed} · {t.Detail}"
                : t.Status;
        });
    }

    /// <summary>直连整包下载（勾选「跳过下载管理器」的回退路径）：单流下载，
    /// 进度经 RootLog 的 [prog]/[spd] 通道接到 Root 进度条；.part 落盘防半成品。</summary>
    private static async Task<bool> DownloadDirectAsync(string url, string dest, Action<string> log, CancellationToken ct)
    {
        try
        {
            using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(90) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            using var resp = await client.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? -1;

            var partPath = dest + ".part";
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None);
            var buf = new byte[81920];
            long done = 0;
            int n;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long lastReport = -1000;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (sw.ElapsedMilliseconds - lastReport >= 600)
                {
                    lastReport = sw.ElapsedMilliseconds;
                    var speed = done / 1048576.0 / Math.Max(sw.Elapsed.TotalSeconds, 0.1);
                    log($"[spd]{speed:0.0} MB/s");
                    if (total > 0) log($"[prog]{(int)(done * 100.0 / total)}");
                }
            }
            await dst.FlushAsync(ct);
            File.Move(partPath, dest, overwrite: true);
            log($"[prog]100");
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log($"[!] 直连下载失败: {ex.Message}");
            try { File.Delete(dest + ".part"); } catch { }
            return false;
        }
    }

    private static string MapRegion(string hwc, string osRegion)
    {
        var h = (hwc ?? "").Trim().ToUpperInvariant();
        var r = h switch
        {
            "CN" => "china",
            "GLOBAL" => "global",
            "INDIA" => "india",
            "EEA" => "europe",
            "RU" => "russia",
            "TU" => "turkey",
            "ID" => "indonesia",
            "JP" => "japan",
            "KR" => "korea",
            "TW" => "taiwan",
            _ => ""
        };
        if (r.Length > 0) return r;
        var o = (osRegion ?? "").Trim().ToLowerInvariant();
        return o switch
        {
            "china" => "china",
            "global" => "global",
            "europe" or "eea" => "europe",
            "india" => "india",
            "indonesia" => "indonesia",
            "russia" => "russia",
            "turkey" => "turkey",
            "japan" => "japan",
            "korea" => "korea",
            "taiwan" => "taiwan",
            _ => "china"
        };
    }

    private static string SanitizeName(string s) => Regex.Replace(s, @"[\\/:*?""<>|\s]+", "_");

    private static string GetUrlFileName(string u)
    {
        try
        {
            var n = Path.GetFileName(new Uri(u).AbsolutePath);
            return string.IsNullOrEmpty(n) ? "rom.zip" : n;
        }
        catch { return "rom.zip"; }
    }

    /// <summary>版本匹配：完全相等，或互为包含且「变体尾段」（如 VOQCNXM）一致——
    /// 防止 OS1.0.3.0.UNCCNXM 误配到 OS1.0.3.0.UNBCNXM（不同机型/地区，刷入会变砖）。</summary>
    private static bool VersionMatch(string romVer, string devVer)
    {
        var a = (romVer ?? "").Trim().ToUpperInvariant().Replace(" ", "");
        var b = (devVer ?? "").Trim().ToUpperInvariant().Replace(" ", "");
        if (a.Length == 0 || b.Length == 0) return false;
        var ta = a.Split('.')[^1];
        var tb = b.Split('.')[^1];
        if (ta.Length >= 5 && tb.Length >= 5 && !ta.Equals(tb, StringComparison.Ordinal)) return false;
        return a == b || a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal);
    }

    /// <summary>版本号数字段的绝对差之和（同变体之间挑「最接近」用）。</summary>
    private static long VersionDistance(string a, string b)
    {
        var na = Regex.Matches(a ?? "", @"\d+").Select(m => long.TryParse(m.Value, out var v) ? v : 0).ToList();
        var nb = Regex.Matches(b ?? "", @"\d+").Select(m => long.TryParse(m.Value, out var v) ? v : 0).ToList();
        long d = 0;
        for (var i = 0; i < Math.Max(na.Count, nb.Count); i++)
        {
            var x = i < na.Count ? na[i] : 0;
            var y = i < nb.Count ? nb[i] : 0;
            d += Math.Abs(x - y);
        }
        return d;
    }

    /// <summary>自动兜底选到不一致版本时的风险确认弹窗。</summary>
    private async Task<bool> ConfirmVersionMismatchAsync(string deviceVer, string pkgVer)
    {
        var dlg = new ContentDialog
        {
            Title = "未找到完全一致的卡刷包版本",
            Content = $"设备系统版本：{deviceVer}\n自动选择的卡刷包：{pkgVer}\n\n" +
                "两者版本号不完全一致。刷入不一致版本的 boot/init_boot 可能导致无法开机（需要线刷救回）。\n\n" +
                "如果当前是内测版本或刚推送的新版本，建议等站点收录后再刷。",
            PrimaryButtonText = "仍要使用该版本继续",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        var r = await dlg.ShowAsync();
        return r == ContentDialogResult.Primary;
    }

    /// <summary>自动匹配失败弹窗：让用户直接粘贴卡刷包链接继续。取消返回 null；
    /// 格式不对（非 http(s) 开头）带提示重开，不吞掉已输入的内容。</summary>
    private async Task<string?> PromptForPackageUrlAsync(string reason)
    {
        var hint = "";
        while (true)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = reason + hint, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock
            {
                Text = "可直接粘贴该版本的卡刷包链接继续（.zip 直链或下载页地址均可）：",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.75,
                Margin = new Thickness(0, 8, 0, 0)
            });
            var input = new TextBox { PlaceholderText = "https://…", Margin = new Thickness(0, 6, 0, 0) };
            panel.Children.Add(input);
            var dlg = new ContentDialog
            {
                Title = "未匹配到卡刷包版本",
                Content = panel,
                PrimaryButtonText = "用这个链接继续",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return null;
            var url = input.Text?.Trim() ?? "";
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return url;
            Logs.Log("warn", "[!] 弹窗里的链接需以 http:// 或 https:// 开头");
            hint = "\n\n[!] 上次填的链接需以 http:// 或 https:// 开头，请修改后再点「用这个链接继续」，或点「取消」中止。";
        }
    }

    /// <summary>解析本地文件/链接框（自动识别类型）：空 = 全自动；(文件, null) = 本地直通；
    /// (null, url) = 自定义链接；Valid=false = 内容无效（调用方应中止）。
    /// 判定无歧义：http(s):// 开头必是链接，其余必是本地路径——此前让用户手选类型纯属多余步骤。</summary>
    private (string? Local, string? Url, bool Valid) ResolveRootSource()
    {
        var p = RootLocalBox.Text.Trim();
        if (p.Length == 0) return (null, null, true);
        if (p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            p.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return (null, p, true);
        if (File.Exists(p)) return (p, null, true);
        // 不存在：按最可能的意图分别引导（像链接却没写协议头 / 像路径但文件没了）。
        // 缺协议头的链接形如 host/path（有 . 有 /），本地路径几乎必有 \ 或没有目录层级
        var looksLikeUrl = !p.Contains('\\', StringComparison.Ordinal)
                           && p.Contains('.', StringComparison.Ordinal) && p.Contains('/', StringComparison.Ordinal);
        RootStatusText.Text = looksLikeUrl
            ? "未识别为链接（需以 http:// 或 https:// 开头）；若是本地文件请确认路径存在"
            : "本地文件不存在；若是链接请以 http:// 或 https:// 开头";
        Logs.Log("warn", $"[!] 直通内容无效（既不是存在的本地文件也不是 http 链接）: {(p.Length > 80 ? p[..80] + "…" : p)}");
        return (null, null, false);
    }

    private async void OnOneKeyRoot(object sender, RoutedEventArgs e)
        => await StartFromSourceBoxAsync();

    private async Task StartFromSourceBoxAsync()
    {
        if (_rootBusy) return;
        var (local, url, valid) = ResolveRootSource();
        if (!valid) return;
        if (local is not null || url is not null)
        {
            // 直通框里有手动来源：开跑前弹窗确认。框里可能还留着上次的文件/链接，
            // 直接开跑会跳过在线匹配刷进去，措手不及；这里给一次反悔/忽略的机会
            var what = url is not null
                ? $"卡刷包链接：\n{(url.Length > 100 ? url[..100] + "…" : url)}"
                : $"本地文件：\n{local}";
            var dlg = new ContentDialog
            {
                Title = "使用你指定的来源？",
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = $"检测到你自行选择的来源，将跳过在线版本匹配直接使用：\n\n{what}\n\n" +
                           "用它提取 / 修补 / 刷入时，镜像与设备当前系统不一致有不开机风险。"
                },
                PrimaryButtonText = "用它继续",
                SecondaryButtonText = "忽略，走在线匹配",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot
            };
            var r = await dlg.ShowAsync();
            if (r == ContentDialogResult.None) return; // 取消：什么都不做
            if (r == ContentDialogResult.Secondary)
            {
                RootLocalBox.Text = "";
                Logs.Log("info", "[*] 已忽略直通框里的手动来源，走在线匹配");
                local = null;
                url = null;
            }
            else
            {
                Logs.Log("info", url is not null ? "[*] 确认使用自定义链接直通" : $"[*] 确认使用本地文件直通: {local}");
            }
        }
        await RunOneKeyRootAsync(local, url);
    }

    private void OnCancelRoot(object sender, RoutedEventArgs e) => _rootCts?.Cancel();

    private async void OnPickRootLocal(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择卡刷包 zip 或未修补 img", new[] { ".zip", ".img" }).PickSingleFileAsync();
        if (file is null) return;
        RootLocalBox.Text = file.Path;
        // 只填框不代跑：开始必须由用户点——选完文件直接开跑让人措手不及
        Logs.Log("info", $"[*] 本地文件已选择: {file.Path}，等「开始一键 Root」");
        RootStatusText.Text = $"已选择 {Path.GetFileName(file.Path)}，点「开始一键 Root」开始";
    }

    private void OnRootProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        var tag = (RootProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "magisk";
        var isKsu = tag is "kernelsu" or "sukisu" or "resukisu";
        RootKmiPanel.Visibility = isKsu ? Visibility.Visible : Visibility.Collapsed;
        // KMI 隐藏时 root 方案框占满整行，不留半边空位
        Grid.SetColumnSpan(RootProviderPanel, isKsu ? 1 : 2);
        RootAdbRootToggle.Visibility = isKsu ? Visibility.Visible : Visibility.Collapsed;
        RootAdbDebugToggle.Visibility = isKsu ? Visibility.Visible : Visibility.Collapsed;
        RootSkeyPanel.Visibility = tag == "apatch" ? Visibility.Visible : Visibility.Collapsed;
        // 本地 Magisk APK 选项仅 Magisk 家族显示；切走再切回，已选的 APK 保留
        RootMagiskApkPanel.Visibility = IsMagiskFamilyProvider(tag) ? Visibility.Visible : Visibility.Collapsed;
        RootProviderDesc.Text = tag switch
        {
            "kernelsu" or "sukisu" or "resukisu" =>
                "LKM 系方案：官方 ksud 修补 init_boot/boot 注入内核模块。KMI 在第 1 步读设备信息时直接从设备内核读取（adb uname -r，最准）并显示在上方设备信息里；只有自定义内核解析不出时才需手动选择。keepVerity/keepForceEncrypt 对本方案不生效。",
            "apatch" =>
                "内核级方案：kptools 把 kpimg 注入 boot 分区的内核——APatch 一律修补 boot（不是 init_boot）。superkey 刷入后无法更改，请牢记。",
            _ => "官方 boot_patch.sh 脚本修补。修补选项（保留 dm-verity / 强加密）与 Magisk 应用默认一致。"
        };
    }

    /// <summary>一键 Root 主流程。localFile=本地 zip/img 直通；customUrl=自定义卡刷包链接（跳过在线匹配）；
    /// 两者都空走在线匹配 + 免下载提取。</summary>
    private async Task RunOneKeyRootAsync(string? localFile, string? customUrl)
    {
        if (_rootBusy) return;
        var adb = AndroidTools.ToolPath("adb.exe");
        var fb = AndroidTools.ToolPath("fastboot.exe");
        if (adb is null) { Logs.Log("err", "[-] 未找到 adb.exe"); return; }
        if (fb is null) { Logs.Log("err", "[-] 未找到 fastboot.exe"); return; }
        var serial = MainWindow.SelectedSerial;
        if (string.IsNullOrEmpty(serial))
        {
            RootStatusText.Text = "请先连接设备并在顶部选择（需要 adb 在线）";
            Logs.Log("warn", "[!] 一键 Root 需要 adb 设备在线（读取设备信息 / 重启进 fastboot）");
            return;
        }

        _rootCts?.Cancel();
        _rootCts?.Dispose();
        _rootCts = new CancellationTokenSource();
        var ct = _rootCts.Token;

        var skipManager = SkipDlManagerCheck.IsChecked == true;
        _rootBusy = true;
        SkipDlManagerCheck.IsEnabled = false;
        RootStartBtn.IsEnabled = false;
        RootCancelBtn.Visibility = Visibility.Visible;
        RootProgress.Value = 0;
        RootProgress.Visibility = Visibility.Collapsed;
        RootProgressText.Visibility = Visibility.Collapsed;
        RootStatusText.Text = "进行中…";
        Logs.Clear();
        ResetRootSteps();
        _rootKmi = null;
        _rootKmiExact = false;

        try
        {
            // ---------- 1) 读取设备信息 ----------
            SetRootStep(0, "run");
            Logs.Log("info", $"[*] 一键 Root：读取设备信息（{serial}）…");
            try { EncryptedLogger.Log("INFO", "Root-一键", $"serial={serial}, local={localFile}, customUrl={customUrl}"); } catch { }
            var props = await ReadPropsAsync(adb, serial, ct);
            var device = G(props, "ro.product.device");
            var model = G(props, "ro.product.model");
            var marketName = G(props, "ro.product.marketname");
            var osIncr = G(props, "ro.mi.os.version.incremental");
            var buildIncr = G(props, "ro.build.version.incremental");
            var androidVer = G(props, "ro.build.version.release");
            var firstApiStr = G(props, "ro.product.first_api_level");
            var hwc = G(props, "ro.boot.hwc");
            var osRegion = G(props, "ro.mi.os.region");
            var flashLocked = G(props, "ro.boot.flash.locked");
            var vbState = G(props, "ro.boot.vbmeta.device_state");
            var slotSuffix = G(props, "ro.boot.slot_suffix");
            _ = int.TryParse(firstApiStr, out var firstApi);

            var version = osIncr.Length > 0 ? osIncr : buildIncr;
            var region = MapRegion(hwc, osRegion);
            var blUnlocked = flashLocked == "0" || vbState == "unlocked"
                ? true
                : flashLocked == "1" || vbState == "locked" ? false : (bool?)null;
            var blDetail = $"flash.locked={flashLocked}, vbmeta={vbState}";

            // 属性可能被隐藏环境伪造成「已锁」（resetprop 改 ro.boot.* 是环境隐藏的常规操作），说已锁就用
            // 内核启动参数复核——cmdline/bootconfig 运行中的系统改不了；复核不出（null）也不提前拦，
            // 放行走完流程，刷入前的 fastboot getvar unlocked 终审（步骤 6）才是最后裁判
            if (blUnlocked == false)
            {
                var kernelBl = await AndroidTools.CrossCheckBlFromBootParamsAsync(adb, serial, ct);
                if (kernelBl == true)
                {
                    blUnlocked = true;
                    blDetail += ", kernel=unlocked";
                    Logs.Log("warn", "[!] 属性显示 BL 已锁，但内核启动参数是解锁状态——疑似隐藏环境伪造属性，放行（刷入前 fastboot 仍会终审）");
                    try { EncryptedLogger.Log("WARN", "Root-一键", "ro.boot.* says locked but kernel params say unlocked"); } catch { }
                }
                else if (kernelBl is null)
                {
                    blUnlocked = null;
                    blDetail += ", kernel=?";
                    Logs.Log("warn", "[!] 属性显示 BL 已锁，内核参数里没有 BL 键、无法交叉复核——不提前拦截，刷入前 fastboot getvar 终审");
                }
                else
                {
                    blDetail += ", kernel=locked";
                }
            }
            _rootDev = new RootDeviceInfo(serial, device, model, marketName, version, androidVer, firstApi,
                region, blUnlocked, blDetail, slotSuffix);

            if (device.Length == 0)
            {
                SetRootStep(0, "fail");
                RootStatusText.Text = "读取设备信息失败（设备未授权或未连好）";
                Logs.Log("err", "[-] getprop 没读到 ro.product.device——检查设备授权弹窗");
                return;
            }
            if (blUnlocked == false)
            {
                SetRootStep(0, "fail");
                RootStatusText.Text = "Bootloader 未解锁——无法刷入";
                Logs.Log("err", "[-] BL 未解锁。请先：开发者选项 → 设备解锁状态 → 绑定账号和权限，再在电脑上用小米官方 Mi Unlock 工具解锁（有等待期）");
                try { EncryptedLogger.Log("WARN", "Root-一键", "BL locked, abort"); } catch { }
                await ShowRootBlockDialogAsync("Bootloader 未解锁",
                    "设备检测到 BL 处于锁定状态，无法刷入任何 boot 镜像。\n\n" +
                    "解锁步骤：\n" +
                    "① 手机：设置 → 更多设置 → 开发者选项 → 设备解锁状态 → 绑定账号和权限（需登录小米账号）\n" +
                    "② 电脑：安装小米官方 Mi Unlock 解锁工具，登录同一账号申请解锁（有等待期）\n" +
                    "③ 解锁成功后回到本页重新点「开始一键 Root」\n\n" +
                    "注：解锁会清除手机全部数据，请提前备份。");
                return;
            }

            // 清单不可用时才按设备属性尝试提取；实际修补/刷入目标由取得的镜像头确认。
            var rootProvider = (RootProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "magisk";
            var preferredTarget = rootProvider == "apatch" ? "boot"
                : firstApi >= 33 ? "init_boot"
                : firstApi is > 0 and < 33 ? "boot"
                : "";
            var targetPart = "";

            // KSU 系方案：第 1 步就把 KMI 从设备内核直读出来（此刻一定在 adb，最准），显示在设备信息里
            string? kmiLive = null;
            var kmiLiveExact = false;
            if (rootProvider is "kernelsu" or "sukisu" or "resukisu")
            {
                var unameLines = await AndroidTools.RunToolLines(adb, $"-s {serial} shell uname -r", ct, TimeSpan.FromSeconds(8));
                var uname = unameLines.FirstOrDefault()?.Trim() ?? "";
                kmiLive = AndroidTools.KmiFromUname(uname, out kmiLiveExact);
                _rootKmi = kmiLive;
                _rootKmiExact = kmiLiveExact;
                if (kmiLive is not null)
                {
                    Logs.Log(kmiLiveExact ? "info" : "warn", kmiLiveExact
                        ? $"[*] 设备内核直读 (uname -r = {uname}) → KMI {kmiLive}"
                        : $"[!] 内核 {uname} 不带 -androidNN- 标识（自定义内核？），推断 KMI {kmiLive}——请在 KMI 框确认");
                }
            }

            var dev = _rootDev;
            var isKsu = rootProvider is "kernelsu" or "sukisu" or "resukisu";
            _queue.TryEnqueue(() =>
            {
                RootInfoText.Text =
                    $"设备   : {(dev!.MarketName.Length > 0 ? dev.MarketName : dev.Model)}（{dev.Device}）\n" +
                    $"系统   : {(dev.Version.Length > 0 ? dev.Version : "未知")}（Android {dev.AndroidVer}）\n" +
                    $"地区   : {dev.Region}    first_api_level: {dev.FirstApi}\n" +
                    $"BL 锁  : {(dev.BlUnlocked == true ? "已解锁" : "未知（刷入前以 fastboot 校验为准）")}（{dev.BlDetail}）\n" +
                    $"槽位   : {(dev.Slot.Length > 0 ? dev.Slot : "-")}    目标分区: {(targetPart.Length > 0 ? targetPart : "提取后按镜像头判定")}" +
                    (isKsu
                        ? $"\nKMI    : {(kmiLive is null ? "未检测到（可手动选择）" : kmiLive + (kmiLiveExact ? "" : "（推断值，请确认）"))}"
                        : "");
            });

            // 直读成功时把 KMI 框预选成具体值（用户仍可改）
            if (kmiLive is not null && kmiLiveExact)
            {
                _queue.TryEnqueue(() =>
                {
                    for (var i = 1; i < RootKmiBox.Items.Count; i++)
                        if ((RootKmiBox.Items[i] as ComboBoxItem)?.Tag as string == kmiLive)
                        {
                            RootKmiBox.SelectedIndex = i;
                            break;
                        }
                });
            }
            SetRootStep(0, "ok");

            string imageFile;
            var usedVersion = version;
            var outDir = Path.Combine(TaoCatPaths.PatchDir(), "一键Root",
                SanitizeName(device + "_" + (localFile is null ? version : "local")));
            var selectedParts = new List<string>();

            if (localFile is not null && localFile.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
            {
                // 本地 img：跳过版本匹配与提取
                imageFile = localFile;
                SetRootStep(1, "skip");
                SetRootStep(2, "skip");
                Logs.Log("info", $"[*] 使用本地镜像: {imageFile}");
            }
            else
            {
                // ---------- 2) 版本匹配 / 3) 提取 ----------
                List<string>? availableParts;
                if (localFile is not null)
                {
                    // 本地卡刷包 zip
                    SetRootStep(1, "skip");
                    SetRootStep(2, "run");
                    RootStatusText.Text = "从本地卡刷包列出分区…";
                    availableParts = (await FirmwareExtractor.ListPayloadAsync(localFile, RootLog, ct))
                        .Select(p => p.Name).ToList();
                }
                else
                {
                    string? sourceUrl;
                    RomVersion? rv;
                    if (customUrl is not null)
                    {
                        // 自定义卡刷包链接：跳过在线版本匹配（链接即版本）
                        SetRootStep(1, "skip");
                        Logs.Log("info", $"[*] 使用自定义卡刷包链接: {customUrl}");
                        try { EncryptedLogger.Log("INFO", "Root-一键", $"customUrl={customUrl}"); } catch { }
                        sourceUrl = customUrl;
                        rv = null;
                    }
                    else
                    {
                        SetRootStep(1, "run");
                        rv = null; // 版本下拉已移除：总是自动匹配，匹配不上弹窗填链接
                        string? manualUrl = null;
                        if (rv is null)
                        {
                            var (candidates, selected) = await XiaomiSearch.QuickSearchAsync(device, region, "recovery",
                                m => Logs.Log("info", m), ct);
                            if (candidates.Count == 0 && marketName.Length > 0)
                                (candidates, selected) = await XiaomiSearch.QuickSearchAsync(marketName, region, "recovery",
                                    m => Logs.Log("info", m), ct);
                            if (selected.Length == 0)
                            {
                                // 机型未收录 → 弹窗让用户直接粘贴卡刷包链接，不再干等失败
                                manualUrl = await PromptForPackageUrlAsync(
                                    $"在版本索引里找不到机型 {device}（{region}），可能未收录。");
                                if (manualUrl is null)
                                {
                                    SetRootStep(1, "fail");
                                    RootStatusText.Text = "未匹配到机型——确认设备代号后重试，或用下方本地文件直通";
                                    Logs.Log("err", $"[-] 在 xiaomirom.com 索引里找不到 {device}（{region}）");
                                    return;
                                }
                                Logs.Log("warn", $"[!] 机型未收录，改用提供的链接: {manualUrl}");
                            }
                            else
                            {
                                Logs.Log("info", $"[*] 机型: {selected}（候选 {candidates.Count} 个）");
                                _rootVersions = await XiaomiSearch.GetVersionsAsync(selected, region, "recovery", m => Logs.Log("info", m), ct);
                                rv = _rootVersions.FirstOrDefault(v => VersionMatch(v.Version, version));
                                if (rv is null)
                                {
                                    // 自动兜底：没有完全一致的版本时，自动选同变体（同设备/地区/Android 代，尾部如 VOQCNXM
                                    // 一致）里版本号最接近的一个。版本不一致刷入有无法开机的风险，弹窗确认后才继续——不要求手选。
                                    var devTail = version.Contains('.') ? version.Split('.')[^1].ToUpperInvariant() : "";
                                    var best = devTail.Length >= 5
                                        ? _rootVersions
                                            .Where(v => v.Version.ToUpperInvariant().Contains(devTail, StringComparison.Ordinal))
                                            .OrderBy(v => VersionDistance(v.Version, version))
                                            .FirstOrDefault()
                                        : null;
                                    if (best is null)
                                    {
                                        // 同变体里也没有 → 弹窗让用户直接粘贴链接
                                        manualUrl = await PromptForPackageUrlAsync(
                                            $"版本列表（{_rootVersions.Count} 个）里没有与设备 {version} 同变体的卡刷包。");
                                        if (manualUrl is null)
                                        {
                                            SetRootStep(1, "fail");
                                            RootStatusText.Text = "没有找到匹配当前系统版本的卡刷包（内测/新版本可能尚未收录）";
                                            Logs.Log("err", $"[-] 版本列表（{_rootVersions.Count} 个）中没有与 {version} 同变体（{devTail}）的卡刷包，拒绝盲选");
                                            return;
                                        }
                                        Logs.Log("warn", $"[!] 无同变体版本，改用提供的链接: {manualUrl}");
                                    }
                                    else
                                    {
                                        if (!await ConfirmVersionMismatchAsync(version, best.Version))
                                        {
                                            SetRootStep(1, "fail");
                                            RootStatusText.Text = "已取消（版本不一致）";
                                            Logs.Log("warn", "[!] 用户取消了不一致版本的刷入");
                                            return;
                                        }
                                        rv = best;
                                        Logs.Log("warn", $"[!] 用户已确认：设备 {version} → 使用 {best.Version} 的卡刷包");
                                    }
                                }
                                else
                                {
                                    Logs.Log("ok", $"[+] 版本自动匹配: {rv.Version}");
                                }
                            }
                        }
                        if (manualUrl is not null)
                        {
                            // 用户提供的链接即版本：与自定义链接直通同语义，跳过匹配步骤
                            SetRootStep(1, "skip");
                            RootStatusText.Text = "使用提供的卡刷包链接继续…";
                            sourceUrl = manualUrl;
                            rv = null;
                        }
                        else if (rv is not null)
                        {
                            usedVersion = rv.Version;
                            sourceUrl = rv.DlUrl;
                        }
                        else
                        {
                            // 理论不可达（匹配块内失败路径均已 return）；保底保证 sourceUrl 确定赋值
                            SetRootStep(1, "fail");
                            RootStatusText.Text = "未匹配到机型——确认设备代号后重试，或用下方本地文件直通";
                            Logs.Log("err", $"[-] 版本匹配未产出结果（{device}/{region}）");
                            return;
                        }
                    }

                    SetRootStep(2, "run");
                    RootStatusText.Text = "解析镜像直链…";
                    var mirrors = await RomUrlTools.ResolveMirrorsAsync(sourceUrl, RootLog, ct, wantRecovery: true);
                    if (mirrors.Count == 0)
                    {
                        SetRootStep(2, "fail");
                        RootStatusText.Text = customUrl is not null
                            ? "自定义链接未解析到直链——请确认 .zip 直链可访问，或改填下载页地址"
                            : "未解析到卡刷包直链（见日志）";
                        return;
                    }
                    var ranked = await RemotePayloadFetcher.RankMirrorsAsync(
                        mirrors, RootLog, ct,
                        preferredHost: "bkt-sgp-miui-ota-update-alisgp.oss-ap-southeast-1.aliyuncs.com");

                    // 每次只提取一张。优先依据包内清单，取得镜像后再验证内容。
                    var parts = await RemotePayloadFetcher.TryListAsync(ranked[0], RootLog, ct);
                    if (parts is null)
                    {
                        var guess = preferredTarget.Length > 0 ? preferredTarget : "init_boot";
                        if (firstApi <= 0)
                            Logs.Log("warn", $"[!] 无法在线列出分区且 first_api_level 未知：先尝试提取 {guess}，取得镜像后再确认分区类型");
                        else
                            Logs.Log("warn", $"[!] 无法在线列出分区：按 first_api_level={firstApi} 只提取 {guess}，失败会自动换另一张");
                        selectedParts = new List<string> { guess };
                    }
                    else
                    {
                        selectedParts = RootImageSelection.PickParts(
                            parts.Select(p => p.Name).ToHashSet(StringComparer.Ordinal), rootProvider);
                    }
                    if (selectedParts.Count == 0)
                    {
                        SetRootStep(2, "fail");
                        RootStatusText.Text = "该包里没有 boot / init_boot 分区";
                        Logs.Log("err", "[-] payload 里既没有 boot 也没有 init_boot");
                        return;
                    }

                    Directory.CreateDirectory(outDir);
                    RootStatusText.Text = "免下载提取分区数据…";
                    var cacheDir = Path.Combine(Path.GetTempPath(), "romdl");
                    Directory.CreateDirectory(cacheDir);
                    var payloadFile = await RemotePayloadFetcher.TryMaterializeAsync(
                        ranked[0], cacheDir, selectedParts, RootLog, p => RootLog($"[prog]{p}"), ct);
                    if (payloadFile is null && rootProvider != "apatch" && selectedParts.Count == 1)
                    {
                        // 只点名了一张但包里没有（清单一律读不到时的猜测落空）：换另一张再试一次。
                        // EnsureAsync 对已拉取的范围有缓存，重试只补缺的部分；仍失败才走整包回退
                        var other = selectedParts[0] == "init_boot" ? "boot" : "init_boot";
                        Logs.Log("warn", $"[!] 包里没有 {selectedParts[0]}，改试 {other}…");
                        selectedParts = new List<string> { other };
                        payloadFile = await RemotePayloadFetcher.TryMaterializeAsync(
                            ranked[0], cacheDir, selectedParts, RootLog, p => RootLog($"[prog]{p}"), ct);
                    }
                    if (payloadFile is null)
                    {
                        Logs.Log("warn", "[!] 免下载提取失败，回退：下载整包（4-6GB，请耐心等待）…");
                        var dest = Path.Combine(outDir, GetUrlFileName(ranked[0]));
                        // 引擎完成才落正式名：已存在的成品即完整，直接复用不重下
                        if (File.Exists(dest))
                        {
                            Logs.Log("info", $"[*] 已存在完整文件，直接复用: {dest}");
                            payloadFile = dest;
                        }
                        else if (skipManager)
                        {
                            // 跳过下载管理器：直连下载整包（不进任务列表，进度走 Root 进度条）
                            Logs.Log("info", "[*] 已勾选跳过下载管理器：直连下载…");
                            foreach (var m in ranked)
                            {
                                if (await DownloadDirectAsync(m, dest, RootLog, ct)) { payloadFile = dest; break; }
                                Logs.Log("warn", $"[!] 该镜像失败，换下一个：{m}");
                            }
                        }
                        else
                        {
                            foreach (var m in ranked)
                            {
                                var (tk, okDl) = await DownloadManager.AddAndWatchAsync(
                                    m, _queue, outDir, GetUrlFileName(ranked[0]), RootDlTick, ct);
                                if (okDl && tk is not null) { payloadFile = tk.DestPath; break; }
                                Logs.Log("warn", $"[!] 该镜像失败，换下一个：{m}");
                            }
                        }
                        if (payloadFile is null) { SetRootStep(2, "fail"); RootStatusText.Text = "下载失败（见日志）"; return; }
                    }

                    localFile = payloadFile;
                    availableParts = null; // 用 selectedParts（已按远端清单求交）
                }

                if (availableParts is not null)
                {
                    // 本地包的清单是全量可信的，同样按需求只提一张
                    selectedParts = RootImageSelection.PickParts(
                        availableParts.ToHashSet(StringComparer.Ordinal), rootProvider);
                    if (selectedParts.Count == 0)
                    {
                        SetRootStep(2, "fail");
                        RootStatusText.Text = "该包里没有 boot / init_boot 分区";
                        return;
                    }
                }

                // 输出目录可复用，但输入镜像必须来自本次提取，避免命中旧文件。
                var extractDir = Path.Combine(outDir, "source_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(extractDir);
                var okEx = await FirmwareExtractor.ExtractPayloadAsync(localFile!, selectedParts, extractDir, RootLog, ct);
                if (!okEx)
                {
                    SetRootStep(2, "fail");
                    RootStatusText.Text = "提取失败（见日志）";
                    return;
                }

                var img = RootImageSelection.SelectExtractedImage(extractDir, selectedParts);
                if (img is null)
                {
                    SetRootStep(2, "fail");
                    RootStatusText.Text = $"提取完成但没找到本次选择的 {string.Join(" / ", selectedParts)} 镜像";
                    Logs.Log("err", $"[-] 提取目录: {extractDir}");
                    return;
                }
                imageFile = img;
                SetRootStep(2, "ok");
                Logs.Log("ok", $"[+] 提取完成: {imageFile}");
            }

            // ---------- 4) 修补 boot 镜像 ----------
            SetRootStep(3, "run");
            var resolvedTarget = RootImageSelection.ResolveTarget(imageFile, rootProvider);
            targetPart = resolvedTarget.Partition;
            if (selectedParts.Count > 0 && !selectedParts.Contains(targetPart))
                throw new InvalidDataException($"提取分区 {string.Join(" / ", selectedParts)} 与镜像内容 {targetPart} 不一致，请核对固件包");
            Logs.Log("info", $"[*] 按镜像内容确认分区: {targetPart}（{resolvedTarget.Reason}）");
            RootInfoText.Text = RootInfoText.Text.Replace("提取后按镜像头判定", targetPart);
            RootStatusText.Text = "修补中…";
            Logs.Log("info", $"[*] 修补目标分区: {targetPart}，方案: {rootProvider}");
            string? patched;
            if (rootProvider is "kernelsu" or "sukisu" or "resukisu")
            {
                // LKM 系：KMI 必须正确（错了 LKM 加载不上）。
                // 优先级：用户手选 > 第 1 步直读的内核版本 > 此刻现读 uname -r。
                var kmi = (RootKmiBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
                if (kmi.Length == 0)
                {
                    if (_rootKmi is not null && _rootKmiExact)
                    {
                        kmi = _rootKmi;
                        Logs.Log("info", $"[*] 使用第 1 步直读的设备内核 KMI: {kmi}");
                    }
                    else
                    {
                        var unameLines = await AndroidTools.RunToolLines(adb, $"-s {serial} shell uname -r", ct, TimeSpan.FromSeconds(8));
                        var uname = unameLines.FirstOrDefault()?.Trim() ?? "";
                        var kmiAuto = AndroidTools.KmiFromUname(uname, out var exact);
                        if (kmiAuto is null || !exact)
                        {
                            SetRootStep(3, "fail");
                            RootStatusText.Text = $"无法精确确定 KMI（uname -r = {uname}）——请在 KMI 框手动选择后重试，或改用 Magisk";
                            Logs.Log("err", $"[-] 内核版本 {uname} 解析不出精确 KMI（自定义内核？），KMI 选错的 LKM 会加载失败");
                            return;
                        }
                        kmi = kmiAuto;
                        Logs.Log("info", $"[*] 从设备内核直读 (uname -r = {uname}) → KMI {kmi}");
                    }
                }
                else
                {
                    Logs.Log("info", $"[*] 使用手动选择的 KMI: {kmi}");
                }
                // 手选与设备直读矛盾时必须弹窗确认：KMI 错了修补照样 exit 0、刷入也"成功"，
                // 重启后只是静默没有 root——只有这里能拦住「刷完才发现不生效」
                // （2026-10-13 实证：下拉框停在 android14-5.15，6.1 内核设备刷入后 su 丢失）
                if (kmi.Length > 0 && _rootKmiExact && _rootKmi is not null &&
                    !string.Equals(kmi, _rootKmi, StringComparison.Ordinal))
                {
                    var manualKmi = kmi;
                    var kmiDlg = new ContentDialog
                    {
                        Title = "KMI 与当前设备不符",
                        Content = new TextBlock
                        {
                            TextWrapping = TextWrapping.Wrap,
                            Text = $"设备内核直读 KMI = {_rootKmi}（uname -r 精确匹配），你手选的是 {manualKmi}。\n\n" +
                                   "KMI 不匹配的 LKM 刷入后加载不了：修补、刷入都会显示成功，但重启后完全没有 root。\n\n" +
                                   "只有镜像不属于这台设备、或你确知需要别的 KMI 时，才应该坚持手选值。"
                        },
                        PrimaryButtonText = $"改用 {_rootKmi}",
                        SecondaryButtonText = $"坚持 {manualKmi}",
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = Content.XamlRoot
                    };
                    var kmiR = await kmiDlg.ShowAsync();
                    if (kmiR != ContentDialogResult.Secondary)
                    {
                        kmi = _rootKmi;
                        Logs.Log("warn", $"[!] 手选 KMI {manualKmi} 与设备直读 {_rootKmi} 不符，已改用直读值");
                        try { EncryptedLogger.Log("WARN", "Root-KMI", $"manual={manualKmi} detected={_rootKmi} exact=true, using detected"); } catch { }
                        // 下拉框同步成选定值，避免下次运行又被旧手选值带偏
                        _queue.TryEnqueue(() =>
                        {
                            for (var i = 1; i < RootKmiBox.Items.Count; i++)
                                if ((RootKmiBox.Items[i] as ComboBoxItem)?.Tag as string == _rootKmi)
                                {
                                    RootKmiBox.SelectedIndex = i;
                                    break;
                                }
                        });
                    }
                    else
                    {
                        try { EncryptedLogger.Log("WARN", "Root-KMI", $"manual={manualKmi} detected={_rootKmi} exact=true, user insisted manual"); } catch { }
                    }
                }
                patched = await RunKsudBootPatchCoreAsync(rootProvider, imageFile, kmi, outDir, ct, _rootAdbRoot, _rootAdbDebug);
                try { EncryptedLogger.Log("INFO", "Root-一键修补", $"provider={rootProvider}, kmi={kmi}, adbRoot={_rootAdbRoot}, adbDebug={_rootAdbDebug}, out={patched}"); } catch { }
            }
            else if (rootProvider == "apatch")
            {
                if (targetPart != "boot")
                {
                    SetRootStep(3, "fail");
                    RootStatusText.Text = "APatch 需要修补 boot.img（内核所在分区）——当前拿到的是 " + targetPart;
                    Logs.Log("err", "[-] APatch 走 kptools 修补内核，请提供/提取 boot 分区镜像");
                    return;
                }
                var skey = RootSkeyBox.Password ?? "";
                if (skey.Length < 8)
                {
                    SetRootStep(3, "fail");
                    RootStatusText.Text = "APatch 需要 ≥8 位 superkey（并请牢记）";
                    return;
                }
                patched = await RunApatchPatchCoreAsync(imageFile, skey, outDir, ct);
                try { EncryptedLogger.Log("INFO", "Root-一键修补", $"provider=apatch, out={patched}"); } catch { }
            }
            else
            {
                string? customDir = null;
                try
                {
                    if (_rootCustomMagiskApk is not null)
                    {
                        RootLog($"[*] 使用本地 APK: {_rootCustomMagiskApk}");
                        customDir = MagiskBootPatcher.ExtractApkAssets(_rootCustomMagiskApk, RootLog);
                    }
                    var result = await MagiskBootPatcher.PatchAsync(imageFile, outDir, rootProvider,
                        keepVerity: RootKeepVerity.IsOn,
                        keepForceEncrypt: RootKeepForceEncrypt.IsOn,
                        forceAdbRoot: false, forceAdbDebug: false,
                        log: RootLog, ct,
                        customSourceDir: customDir);
                    try { EncryptedLogger.Log("INFO", "Root-一键修补", $"ok={result.Ok}, out={result.OutputPath}"); } catch { }
                    if (!result.Ok || result.OutputPath is null)
                    {
                        SetRootStep(3, "fail");
                        RootStatusText.Text = "修补失败（见日志）";
                        Logs.Log("err", $"[-] {result.Message}");
                        return;
                    }
                    patched = result.OutputPath;
                }
                finally
                {
                    if (customDir is not null) { try { Directory.Delete(customDir, true); } catch { } }
                }
            }
            if (patched is null)
            {
                SetRootStep(3, "fail");
                RootStatusText.Text = "修补失败（见日志）";
                return;
            }
            RootImageSelection.ValidatePatchedImage(patched, rootProvider, targetPart);
            Logs.Log("ok", $"[+] 修补完成: {patched}");
            SetRootStep(3, "ok");

            // ---------- 4) 重启进 Fastboot ----------
            SetRootStep(4, "run");
            RootStatusText.Text = "重启进入 Fastboot…";
            Logs.Log("info", "[*] adb reboot bootloader …");
            await AndroidTools.RunToolLines(adb, $"-s {serial} reboot bootloader", ct, TimeSpan.FromSeconds(20));
            string? fbSerial = null;
            for (var i = 0; i < 60; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(1000, ct);
                var devs = await AndroidTools.RunToolLines(fb, "devices", ct, TimeSpan.FromSeconds(10), logCmd: false);
                var l = devs.FirstOrDefault(x => x.Contains('\t'));
                if (l is not null) { fbSerial = l.Split('\t')[0].Trim(); break; }
            }
            if (fbSerial is null)
            {
                SetRootStep(4, "fail");
                RootStatusText.Text = "60 秒内未检测到 fastboot 设备——检查手机屏幕后可重试，或手动刷入";
                Logs.Log("err", "[-] 未等到 fastboot 设备（若手机停在授权界面请确认）");
                return;
            }
            Logs.Log("ok", $"[+] fastboot 设备: {fbSerial}");
            SetRootStep(4, "ok");

            // ---------- 5) 校验 BL + 刷入 ----------
            SetRootStep(5, "run");
            var unl = await AndroidTools.RunToolLines(fb, $"-s {fbSerial} getvar unlocked", ct, TimeSpan.FromSeconds(15));
            foreach (var l in unl) Logs.Log("info", $"[getvar] {l}");
            if (!unl.Any(l => l.Contains("unlocked: yes", StringComparison.OrdinalIgnoreCase)))
            {
                SetRootStep(5, "fail");
                var unlLine = unl.FirstOrDefault(l => l.Contains("unlocked", StringComparison.OrdinalIgnoreCase)) ?? "unlocked: ?（未读到）";
                RootStatusText.Text = "刷入被拦下：Bootloader 未解锁（fastboot 校验）";
                Logs.Log("err", $"[-] fastboot 校验未通过（{unlLine}），拒绝刷入");
                try { EncryptedLogger.Log("WARN", "Root-一键", $"flash blocked, {unlLine}"); } catch { }
                await ShowRootBlockDialogAsync("无法刷入：Bootloader 未解锁",
                    $"fastboot 校验结果：{unlLine}\n\n" +
                    "Bootloader 未解锁时刷入会被拒绝（对设备无损害）。\n\n" +
                    "解锁步骤：\n" +
                    "① 手机：设置 → 更多设置 → 开发者选项 → 设备解锁状态 → 绑定账号和权限（需登录小米账号）\n" +
                    "② 电脑：安装小米官方 Mi Unlock 解锁工具，登录同一账号申请解锁（有等待期）\n" +
                    "③ 解锁成功后重新执行一键 Root（修补好的镜像还在，重跑会直接复用）\n\n" +
                    "注：解锁会清除手机全部数据，请提前备份。",
                    fbSerial, offerReboot: true);
                return;
            }
            RootStatusText.Text = $"刷入 {targetPart}…";
            Logs.Log("warn", $"[!] fastboot flash {targetPart} \"{patched}\"");
            try { EncryptedLogger.Log("INFO", "Root-一键刷入", $"part={targetPart}, img={patched}"); } catch { }
            List<string> flashLines;
            try
            {
                flashLines = await AndroidTools.RunToolLines(fb,
                    $"-s {fbSerial} flash {targetPart} \"{patched}\"", ct, TimeSpan.FromSeconds(300));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SetRootStep(5, "fail");
                var desc = ErrorText.Describe(ex);
                RootStatusText.Text = $"刷入异常: {desc}";
                Logs.Log("err", $"[-] fastboot 执行异常: {desc}");
                try { EncryptedLogger.Log("ERROR", "Root-一键刷入", ex.ToString()); } catch { }
                await ShowRootBlockDialogAsync("刷入异常",
                    $"分区: {targetPart}\n错误: {desc}\n\n" +
                    "常见原因：\n" +
                    "• 数据线/USB 口不稳或驱动异常——换线换口重试\n" +
                    "• 设备中途掉出 fastboot（看手机屏幕是否还停留在 fastboot 界面）\n" +
                    "• fastboot.exe 被安全软件拦截\n\n" +
                    "完整输出见下方日志。修补好的镜像已保留，处理后重新点「开始一键 Root」即可。",
                    fbSerial, offerReboot: true);
                return;
            }
            foreach (var l in flashLines) Logs.Log("info", l);
            var bad = flashLines.Any(l => l.Contains("FAILED", StringComparison.OrdinalIgnoreCase) || l.Contains("error", StringComparison.OrdinalIgnoreCase));
            var okay = flashLines.Any(l => l.Contains("OKAY", StringComparison.OrdinalIgnoreCase));
            if (bad || !okay)
            {
                SetRootStep(5, "fail");
                var errLine = flashLines.FirstOrDefault(l =>
                    l.Contains("FAILED", StringComparison.OrdinalIgnoreCase) || l.Contains("error", StringComparison.OrdinalIgnoreCase))
                    ?? "未检测到 OKAY（fastboot 无响应？）";
                RootStatusText.Text = $"刷入 {targetPart} 失败（见弹窗/日志）";
                Logs.Log("err", $"[-] 刷入失败: {errLine}");
                try { EncryptedLogger.Log("ERROR", "Root-一键刷入", errLine); } catch { }
                await ShowRootBlockDialogAsync("刷入失败",
                    $"分区: {targetPart}\n错误: {errLine}\n\n" +
                    "常见原因：\n" +
                    "• 数据线/USB 口不稳——换线换口后重新点「开始一键 Root」\n" +
                    "• 设备中途掉出 fastboot（看手机屏幕是否还停留在 fastboot 界面）\n" +
                    "• 镜像与当前系统版本不匹配（确认设备信息里的版本号一致）\n" +
                    "• 厂商反降级保护（anti-rollback）：镜像版本低于设备允许的最低版本\n\n" +
                    "完整输出见下方日志。修补好的镜像已保留。",
                    fbSerial, offerReboot: true);
                return;
            }
            Logs.Log("ok", $"[+] {targetPart} 刷入完成");
            SetRootStep(5, "ok");

            // ---------- 6) 重启 ----------
            SetRootStep(6, "run");
            await AndroidTools.RunToolLines(fb, $"-s {fbSerial} reboot", ct, TimeSpan.FromSeconds(20));
            SetRootStep(6, "ok");

            var mgrOk = await FinishRootManagerAsync(skipManager, rootProvider, adb, serial, ct);
            Logs.Log("ok", "[+] 一键 Root 流程完成。首次开机会有几分钟系统优化，属正常现象");
            try { EncryptedLogger.Log("INFO", "Root-一键结果", $"ok=true, part={targetPart}, ver={usedVersion}, mgrOk={mgrOk}"); } catch { }
        }
        catch (OperationCanceledException)
        {
            RootStatusText.Text = "已取消";
            Logs.Log("warn", "[!] 已取消（已下载/提取/修补的文件会保留）");
            try { EncryptedLogger.Log("WARN", "Root-一键", "用户取消"); } catch { }
            MarkRunningStepsFailed();
        }
        catch (Exception ex)
        {
            RootStatusText.Text = $"错误: {ErrorText.Describe(ex)}";
            Logs.Log("err", $"[-] {ErrorText.Describe(ex)}");
            try { EncryptedLogger.Log("ERROR", "Root-一键", ex.ToString()); } catch { }
            MarkRunningStepsFailed();
        }
        finally
        {
            _rootBusy = false;
            RootProgress.Visibility = Visibility.Collapsed;
            RootProgressText.Visibility = Visibility.Collapsed;
            SkipDlManagerCheck.IsEnabled = true;
            RootStartBtn.IsEnabled = true;
            RootCancelBtn.Visibility = Visibility.Collapsed;
        }
    }

    private async Task<bool> FinishRootManagerAsync(bool skipManager, string provider, string adb, string serial, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (skipManager)
        {
            SetRootStep(7, "skip");
            RootStatusText.Text = "刷入完成，已发送重启指令；已跳过管理器安装。";
            Logs.Log("info", "[*] 按所选设置跳过管理器下载和安装。");
            return false;
        }

        SetRootStep(7, "run");
        RootStatusText.Text = "等待手机开机后安装管理器，请保持 USB 连接…";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                try
                {
                    var boot = await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop sys.boot_completed",
                        deadline.Token, TimeSpan.FromSeconds(10), logCmd: false);
                    if (boot.Any(line => line.Trim() == "1")) break;
                }
                catch (OperationCanceledException) { throw; }
                catch { /* 手机重启期间 ADB 可能暂时离线。 */ }
                await Task.Delay(5000, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            SetRootStep(7, "skip");
            RootStatusText.Text = "刷入完成；未等到手机开机，可在进桌面后手动安装管理器。";
            Logs.Log("warn", "[!] 等待手机开机超时，已跳过管理器安装。");
            return false;
        }

        ct.ThrowIfCancellationRequested();
        var installed = await InstallManagerForOneClickAsync(provider, adb, serial, ct);
        SetRootStep(7, installed ? "ok" : "skip");
        RootStatusText.Text = installed ? "刷入完成，管理器已安装。" : "刷入完成；管理器未安装，可通过「获取管理器」手动安装。";
        return installed;
    }

    /// <summary>一键 Root 流程中途的阻断弹窗（全自动流程卡住时必须弹窗告知，不能只写日志）。
    /// offerReboot=true 时提供「重启回系统」按钮（刷入被拒/失败时设备还停在 fastboot，可直接回系统）。</summary>
    private async Task ShowRootBlockDialogAsync(string title, string message, string? fbSerial = null, bool offerReboot = false)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "我知道了",
            XamlRoot = XamlRoot
        };
        if (offerReboot && !string.IsNullOrEmpty(fbSerial))
        {
            dlg.PrimaryButtonText = "重启回系统";
            dlg.PrimaryButtonClick += async (_, _) =>
            {
                try
                {
                    var fb = AndroidTools.ToolPath("fastboot.exe");
                    if (fb is not null)
                        await AndroidTools.RunToolLines(fb, $"-s {fbSerial} reboot", default, TimeSpan.FromSeconds(15));
                }
                catch { }
            };
        }
        try { await dlg.ShowAsync(); } catch { }
    }

    /// <summary>一次性读全 getprop 并解析为字典（[key]: [value] 格式）。</summary>
    private async Task<Dictionary<string, string>> ReadPropsAsync(string adb, string serial, CancellationToken ct)
    {
        var lines = await AndroidTools.RunToolLines(adb, $"-s {serial} shell getprop", ct, TimeSpan.FromSeconds(20));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var l in lines)
        {
            var m = Regex.Match(l, @"^\[([^\]]+)\]:\s*\[(.*)\]$");
            if (m.Success) map[m.Groups[1].Value] = m.Groups[2].Value;
        }
        return map;
    }
}
