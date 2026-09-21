using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RomExtractor.Services;

namespace RomExtractor.Pages;

public sealed partial class ExtractPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;

    private CancellationTokenSource? _cts;
    private List<string> _partitions = new();
    private string? _localPkg;

    /// <summary>免整包下载：远端镜像直链。列分区/提取都只按需取字节，失败则回退 _localPkg。</summary>
    private string? _remoteUrl;

    /// <summary>旧版 MIUI 卡刷包（无 payload.bin）的 sdat/img 条目；与 _legacyUrl 配套。</summary>
    private List<LegacySdat.LegacyPart>? _legacyParts;
    private string? _legacyUrl;

    /// <summary>当前 ROM 的镜像直链（已测速排序）与下载页地址（缓存命名用）。</summary>
    private List<string> _mirrors = new();
    private string _pageUrl = "";
    private readonly DispatcherQueue _queue;

    public ExtractPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(App.PendingUrl))
        {
            UrlBox.Text = App.PendingUrl;
            App.PendingUrl = null;
        }
    }

    private void OnPivotChanged(object sender, SelectionChangedEventArgs e)
    {
        Logs.Clear();
        ProgressBar.Value = 0;
        ProgressBar.Visibility = Visibility.Collapsed;
        ProgressText.Text = "0%";
        ProgressText.Visibility = Visibility.Collapsed;
        SpeedText.Text = " ";
        SpeedText.Visibility = Visibility.Collapsed;
        StatusText.Text = " ";
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var text = ResultBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            var path = text.Contains('\n') ? text.Split('\n')[0].Trim() : text;
            if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
            else if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    // ═══════════════════════════════════════════
    //  共用：日志 + 进度
    // ═══════════════════════════════════════════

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
                    Logs.Log("info", line);
                });
            }
            return;
        }
        if (line.StartsWith("[spd]", StringComparison.Ordinal))
        {
            var s = line[5..].Trim();
            if (double.TryParse(s, out var d) && d > 0)
            {
                _queue.TryEnqueue(() =>
                {
                    SpeedText.Text = $"▼ {d:0.0} MB/s";
                    SpeedText.Visibility = Visibility.Visible;
                    Logs.Log("info", line);
                });
            }
            return;
        }
        var level = line.StartsWith("[-]", StringComparison.Ordinal) ||
                     line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("failed", StringComparison.OrdinalIgnoreCase)
            ? "err" : "info";
        // 失败/回退原因同步落盘到会话日志：这些行只进 UI 日志，重启就没了，事后没法排查
        if (level == "err" || line.StartsWith("[!]", StringComparison.Ordinal))
        {
            try { EncryptedLogger.Log(level == "err" ? "ERROR" : "WARN", "Extract", line); } catch { }
        }
        _queue.TryEnqueue(() => Logs.Log(level, line));
    }

    private void SetBusy(bool busy)
    {
        ListBtn.IsEnabled = !busy;
        DownloadBtn.IsEnabled = !busy;
        GoButton.IsEnabled = !busy;
        ListPayloadBtn.IsEnabled = !busy;
        ExtractPayloadBtn.IsEnabled = !busy;
        ExtractSuperBtn.IsEnabled = !busy;
    }

    // ═══════════════════════════════════════════
    //  Tab 1: 链接提取
    // ═══════════════════════════════════════════

    private void OnUrlChanged(object sender, TextChangedEventArgs e)
    {
        var has = !string.IsNullOrWhiteSpace(UrlBox.Text);
        ListBtn.IsEnabled = has;
        DownloadBtn.IsEnabled = has;
        PartList.Items.Clear();
        _partitions.Clear();
    }

    private async void OnPickOut(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var folder = await PickerHelper.NewFolderPicker(window, "选择输出目录").PickSingleFolderAsync();
        if (folder is not null) OutBox.Text = folder.Path;
    }

    private async void OnListParts(object sender, RoutedEventArgs e)
    {
        var url = UrlBox.Text.Trim();
        if (url.Length == 0) return;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        SetBusy(true);
        GoButton.IsEnabled = false;
        PartList.Items.Clear();
        _partitions.Clear();
        ProgressBar.Value = 0;
        ProgressBar.Visibility = Visibility.Collapsed;
        ProgressText.Text = "0%";
        ProgressText.Visibility = Visibility.Collapsed;
        SpeedText.Text = " ";
        SpeedText.Visibility = Visibility.Collapsed;
        StatusText.Text = "列出分区中…";
        Logs.Clear();
        Logs.Log("info", "[*] 开始列出分区…");

        try
        {
            // 解析镜像直链（下载页里的 onclick window.open）
            var mirrors = await RomUrlTools.ResolveMirrorsAsync(url, LogLine, ct);
            Logs.Log("info", $"[*] 解析到 {mirrors.Count} 个镜像直链：\n{string.Join("\n", mirrors)}");
            if (mirrors.Count == 0)
            {
                StatusText.Text = "未解析到镜像直链（可能被拦截，见日志）";
                Logs.Log("err", "[-] 无可用镜像直链");
                return;
            }

            // 链接提取：优先「免整包下载」——只读远端 zip 里的 payload 清单；
            // 不行（不支持 Range / 线刷包 / 非 zip）再回退成下载整包后用 payload-dumper-go 解析。
            // 各镜像差别极大（有的 403、有的几十 KB/s），先测速排序再挑。
            var ranked = await RemotePayloadFetcher.RankMirrorsAsync(mirrors, LogLine, ct);
            UrlBox.Text = ranked[0];
            _pageUrl = url;
            _mirrors = ranked;
            // 默认输出目录 = 下载文件夹\TaoCat\设备代号_版本号（与输入框占位符承诺一致）
            if (OutBox.Text.Trim().Length == 0) OutBox.Text = DefaultOutDir();
            _localPkg = null;
            _remoteUrl = null;
            _legacyParts = null;
            _legacyUrl = null;

            StatusText.Text = "读取远端 payload 清单中…";
            Logs.Log("info", "[*] 尝试免整包下载：只读远端 payload 清单…");
            List<FirmwareExtractor.PartInfo>? parts = null;
            var noPayloadInZip = false;
            foreach (var m in ranked)
            {
                List<FirmwareExtractor.PartInfo>? listed;
                (listed, var definitive) = await RemotePayloadFetcher.TryListExAsync(m, LogLine, ct);
                parts = listed;
                if (parts is { Count: > 0 }) { _remoteUrl = m; UrlBox.Text = m; break; }
                if (definitive) { noPayloadInZip = true; break; }   // 确认包里没有 payload.bin，换镜像也一样
            }

            if (_remoteUrl is not null)
            {
                Logs.Log("ok", "[+] 已直接从远端 payload 读到分区表（未下载整包）");
            }
            else if (noPayloadInZip)
            {
                // 旧版 MIUI 卡刷包（Android 7~9 时代）没有 payload.bin，而是
                // <分区>.new.dat.br + <分区>.transfer.list（sdat），外加 boot.img / firmware-update/*.img。
                // 照样能按 Range 现取，无需下载整包。
                StatusText.Text = "按旧版 MIUI 格式解析中…";
                Logs.Log("info", "[*] 未找到 payload.bin，改按旧版 MIUI 卡刷包（sdat/img）解析…");
                foreach (var m in ranked)
                {
                    ct.ThrowIfCancellationRequested();
                    using var raw = await HttpRangeSource.OpenAsync(m, LogLine, ct);
                    if (raw is null) continue;
                    var legacy = await LegacySdat.ListAsync(raw, LogLine, ct);
                    if (legacy.Count == 0) continue;
                    _legacyUrl = m;
                    _legacyParts = legacy;
                    UrlBox.Text = m;
                    break;
                }

                if (_legacyParts is { Count: > 0 })
                {
                    foreach (var lp in _legacyParts)
                        PartList.Items.Add(string.IsNullOrEmpty(lp.Size) ? lp.Name : $"{lp.Name} — {lp.Size}");
                    _partitions = _legacyParts.Select(p => p.Name).ToList();
                    StatusText.Text = $"共 {_legacyParts.Count} 个分区（旧版 MIUI 格式，免整包下载），请选择后提取";
                    Logs.Log("ok", $"[+] 共 {_legacyParts.Count} 个分区（旧版 MIUI sdat/img）");
                    return;
                }

                StatusText.Text = "该固件不含可提取的分区";
                Logs.Log("warn", "[!] 该包既无 payload.bin，也未能按旧版 MIUI（sdat/img）识别出分区。"
                    + "已跳过整包下载。");
                return;
            }
            else
            {
                Logs.Log("warn", "[!] 免下载模式不可用，回退：下载整包后再解析");
                var local = await FetchWholePackageAsync(ct);
                if (local is null) return;
                _localPkg = local;

                parts = await FirmwareExtractor.ListPayloadAsync(local, LogLine, ct);
            }

            if (parts is null || parts.Count == 0)
            {
                StatusText.Text = "解析失败（见日志）";
                Logs.Log("err", "[-] payload 解析失败");
                return;
            }
            foreach (var p in parts)
                PartList.Items.Add(string.IsNullOrEmpty(p.Size) ? p.Name : $"{p.Name} — {p.Size}");
            _partitions = parts.Select(p => p.Name).ToList();
            StatusText.Text = _remoteUrl is not null
                ? $"共 {parts.Count} 个分区（免整包下载），请选择后提取"
                : $"共 {parts.Count} 个分区，请选择后提取";
            Logs.Log("ok", $"[+] 共 {parts.Count} 个分区");
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; Logs.Log("warn", "[!] 已取消"); }
        catch (Exception ex) { StatusText.Text = $"错误: {ex.Message}"; Logs.Log("err", $"[-] {ex.Message}"); }
        finally { SetBusy(false); GoButton.IsEnabled = PartList.Items.Count > 0; }
    }

    /// <summary>回退路径：按镜像顺序下载整包，返回本地路径（已下载过就直接复用）。</summary>
    private async Task<string?> FetchWholePackageAsync(CancellationToken ct)
    {
        var mirrors = _mirrors.Count > 0 ? _mirrors : new List<string> { UrlBox.Text.Trim() };
        var first = mirrors.FirstOrDefault(m => m.Length > 0);
        if (first is null) return null;

        var cacheDir = Path.Combine(Path.GetTempPath(), "romdl");
        Directory.CreateDirectory(cacheDir);
        var ext = first.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ? ".tgz" : ".zip";
        var local = Path.Combine(cacheDir, Sanitize(_pageUrl.Length > 0 ? _pageUrl : first) + ext);
        if (File.Exists(local)) { Logs.Log("info", $"[*] 复用已下载: {local}"); return local; }

        StatusText.Text = "下载 ROM 包中…";
        foreach (var m in mirrors)
        {
            if (await RomUrlTools.DownloadAsync(m, local, LogLine, ct)) return local;
            Logs.Log("warn", $"[!] 该镜像下载失败，换下一个：{m}");
        }
        StatusText.Text = "下载失败（见日志）";
        Logs.Log("err", "[-] 所有镜像下载均失败");
        return null;
    }

    private static string Sanitize(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Length > 120 ? s[^120..] : s;
    }

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        PartList.SelectedItems.Clear();
        foreach (var item in PartList.Items) PartList.SelectedItems.Add(item);
    }

    private void OnClearSelection(object sender, RoutedEventArgs e) => PartList.SelectedItems.Clear();

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        var url = UrlBox.Text.Trim();
        if (url.Length == 0) return;
        _cts?.Cancel(); _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        ResultBox.Text = "";
        OpenFolderBtn.Visibility = Visibility.Collapsed;
        StatusText.Text = "下载刷机包中…";
        ProgressBar.Value = 0; ProgressBar.Visibility = Visibility.Collapsed;
        ProgressText.Text = "0%"; ProgressText.Visibility = Visibility.Collapsed;
        SpeedText.Text = " "; SpeedText.Visibility = Visibility.Collapsed;
        Logs.Clear();
        Logs.Log("info", "[*] 开始下载完整刷机包…");
        try
        {
            var mirrors = await RomUrlTools.ResolveMirrorsAsync(url, LogLine, ct);
            if (mirrors.Count == 0) { StatusText.Text = "未解析到镜像直链"; Logs.Log("err", "[-] 无可用镜像"); return; }
            Logs.Log("info", $"[*] 解析到 {mirrors.Count} 个镜像直链：\n{string.Join("\n", mirrors)}");
            var ranked = await RemotePayloadFetcher.RankMirrorsAsync(mirrors, LogLine, ct);
            _pageUrl = url;
            _mirrors = ranked;

            var outDir = OutBox.Text.Trim();
            if (outDir.Length == 0) outDir = Path.Combine(Path.GetTempPath(), "romdl");
            var dest = Path.Combine(outDir, GetFileNameFromUrl(ranked[0]));
            var ok = false;
            foreach (var m in ranked)
            {
                if (await RomUrlTools.DownloadAsync(m, dest, LogLine, ct)) { ok = true; break; }
                Logs.Log("warn", $"[!] 该镜像下载失败，换下一个：{m}");
            }
            if (!ok) { StatusText.Text = "下载失败（见日志）"; Logs.Log("err", "[-] 下载失败"); return; }
            _localPkg = dest;
            _localPkg = dest;
            _remoteUrl = null;   // 用户显式下了整包，后续提取走本地文件
            StatusText.Text = "下载完成"; ResultBox.Text = dest;
            OpenFolderBtn.Visibility = Visibility.Visible;
            Logs.Log("ok", $"[+] 下载完成: {dest}");
            ProgressBar.Value = 100; ProgressBar.Visibility = Visibility.Visible;
            ProgressText.Text = "100%"; ProgressText.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; Logs.Log("warn", "[!] 已取消"); }
        catch (Exception ex) { StatusText.Text = $"错误: {ex.Message}"; Logs.Log("err", $"[-] {ex.Message}"); }
        finally { SetBusy(false); }
    }

    private static string GetFileNameFromUrl(string u)
    {
        try
        {
            var n = Path.GetFileName(new Uri(u).AbsolutePath);
            return string.IsNullOrEmpty(n) ? "rom.zip" : n;
        }
        catch { return "rom.zip"; }
    }

    /// <summary>
    /// 链接提取默认输出目录：下载文件夹\TaoCat\设备代号_版本号。
    /// 从镜像文件名推断（如 miui_DIPPER_V9.5.6.0.OEACNFA_3dcc….zip → DIPPER_V9.5.6.0.OEACNFA），
    /// 推不出就用文件名，再不行兜底成一个固定名。与输入框占位符承诺的路径保持一致。
    /// </summary>
    private string DefaultOutDir()
    {
        var src = _mirrors.FirstOrDefault(m => m.Length > 0) ?? UrlBox.Text.Trim();
        var file = GetFileNameFromUrl(src);
        var stem = Path.GetFileNameWithoutExtension(file);

        var m = Regex.Match(stem, @"^miui_([A-Za-z0-9]+)_([A-Za-z0-9.]+?)_[0-9a-f]{8,}",
            RegexOptions.IgnoreCase);
        var name = m.Success ? $"{m.Groups[1].Value}_{m.Groups[2].Value}" : stem;
        if (name.Length == 0) name = "rom_extract";
        return Path.Combine(TaoCatPaths.DownloadRoot(), Sanitize(name));
    }

    private async void OnGo(object sender, RoutedEventArgs e)
    {
        var selected = PartList.SelectedItems.Select(x => x.ToString() ?? "")
            .Select(s => s.Contains(" — ") ? s.Split(" — ")[0] : s)
            .Where(s => s.Length > 0).ToList();
        if (selected.Count == 0) { StatusText.Text = "请先选择分区"; return; }
        var outDir = OutBox.Text.Trim();
        if (outDir.Length == 0) { outDir = DefaultOutDir(); OutBox.Text = outDir; }

        if (_remoteUrl is null && _legacyUrl is null && (_localPkg is null || !File.Exists(_localPkg)))
        {
            StatusText.Text = "请先点「列出分区」";
            Logs.Log("warn", "[!] 尚未准备 ROM/payload");
            return;
        }

        _cts?.Cancel(); _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        SetBusy(true);
        ResultBox.Text = "";
        OpenFolderBtn.Visibility = Visibility.Collapsed;
        StatusText.Text = "提取中…";
        Logs.Log("info", $"[*] 开始提取 {selected.Count} 个分区…");
        try
        {
            // 旧版 MIUI 包：直接用 Range 从远端 zip 现取（完整 img 直取 / sdat 重建）
            if (_legacyUrl is not null && _legacyParts is { Count: > 0 })
            {
                using var raw = await HttpRangeSource.OpenAsync(_legacyUrl, LogLine, ct);
                if (raw is null) { StatusText.Text = "镜像不可用（见日志）"; return; }

                var wanted = _legacyParts.Where(p => selected.Contains(p.Name, StringComparer.Ordinal)).ToList();
                if (wanted.Count == 0) { StatusText.Text = "所选分区不存在"; return; }

                var produced = 0;
                foreach (var lp in wanted)
                {
                    ct.ThrowIfCancellationRequested();
                    StatusText.Text = $"提取 {lp.Name} 中…";
                    var path = await LegacySdat.ExtractAsync(
                        raw, lp, outDir, LogLine, p => LogLine($"[prog]{p}"), ct);
                    if (path is not null) produced++;
                }

                if (produced > 0)
                {
                    StatusText.Text = "提取完成"; ResultBox.Text = outDir;
                    OpenFolderBtn.Visibility = Visibility.Visible;
                    Logs.Log("ok", $"[+] 提取完成（{produced} 个分区）→ {outDir}");
                    ProgressBar.Value = 100; ProgressBar.Visibility = Visibility.Visible;
                    ProgressText.Text = "100%"; ProgressText.Visibility = Visibility.Visible;
                }
                else { StatusText.Text = "提取失败（见日志）"; Logs.Log("err", "[-] 提取失败"); }
                return;
            }

            // 免下载：只把所选分区的数据区间取回本地稀疏 payload.bin，再交给 payload-dumper-go
            var payloadFile = _localPkg;
            if (_remoteUrl is not null)
            {
                var cacheDir = Path.Combine(Path.GetTempPath(), "romdl");
                Directory.CreateDirectory(cacheDir);
                StatusText.Text = "按需获取所选分区数据…";
                payloadFile = await RemotePayloadFetcher.TryMaterializeAsync(
                    _remoteUrl, cacheDir, selected, LogLine, p => LogLine($"[prog]{p}"), ct);
                if (payloadFile is null)
                {
                    // 免下载取数失败（镜像抽风/网络中断）：退回整包下载，别让用户卡死
                    Logs.Log("warn", "[!] 免下载提取失败，回退：下载整包后提取");
                    payloadFile = await FetchWholePackageAsync(ct);
                    if (payloadFile is null) return;
                }
            }
            if (payloadFile is null)
            {
                StatusText.Text = "请先点「列出分区」";
                return;
            }

            var ok = await FirmwareExtractor.ExtractPayloadAsync(payloadFile, selected, outDir, LogLine, ct);
            if (ok)
            {
                StatusText.Text = "提取完成"; ResultBox.Text = outDir;
                OpenFolderBtn.Visibility = Visibility.Visible;
                Logs.Log("ok", "[+] 提取完成");
                ProgressBar.Value = 100; ProgressBar.Visibility = Visibility.Visible;
                ProgressText.Text = "100%"; ProgressText.Visibility = Visibility.Visible;
            }
            else { StatusText.Text = "提取失败（见日志）"; Logs.Log("err", "[-] 提取失败"); }
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; Logs.Log("warn", "[!] 已取消"); }
        catch (Exception ex) { StatusText.Text = $"错误: {ex.Message}"; Logs.Log("err", $"[-] {ex.Message}"); }
        finally { SetBusy(false); GoButton.IsEnabled = PartList.Items.Count > 0; }
    }

    // ═══════════════════════════════════════════
    //  Tab 2: 本地解析 — payload.bin
    // ═══════════════════════════════════════════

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

    private async void OnListPayload(object sender, RoutedEventArgs e)
    {
        var file = PayloadBox.Text.Trim();
        if (file.Length == 0) return;
        _cts?.Cancel(); _cts?.Dispose();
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
            if (parts.Count == 0) { StatusText.Text = "解析失败（见日志）"; Logs.Log("err", "[-] payload 解析失败"); return; }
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
            .Where(s => s.Length > 0).ToList();
        if (file.Length == 0 || selected.Count == 0) { Logs.Log("warn", "[!] 请选择要提取的分区"); return; }
        var outDir = PayloadOutBox.Text.Trim();
        if (outDir.Length == 0)
        {
            outDir = Path.Combine(Path.GetDirectoryName(file) ?? ".", Path.GetFileNameWithoutExtension(file) + "_extracted");
            PayloadOutBox.Text = outDir;
        }
        _cts?.Cancel(); _cts?.Dispose();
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
                ProgressBar.Value = 100; ProgressBar.Visibility = Visibility.Visible;
                ProgressText.Text = "100%"; ProgressText.Visibility = Visibility.Visible;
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

    private void OnPayloadClearSel(object sender, RoutedEventArgs e) => PayloadList.SelectedItems.Clear();

    // ═══════════════════════════════════════════
    //  Tab 2: 本地解析 — super.img
    // ═══════════════════════════════════════════

    private async void OnPickSuper(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var file = await PickerHelper.NewFilePicker(window, "选择 super.img", ".img").PickSingleFileAsync();
        if (file is not null) { SuperBox.Text = file.Path; OnListSuper(sender, e); }
    }

    private async void OnPickSuperOut(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null) return;
        var folder = await PickerHelper.NewFolderPicker(window, "选择输出目录").PickSingleFolderAsync();
        if (folder is not null) SuperOutBox.Text = folder.Path;
    }

    private async void OnListSuper(object sender, RoutedEventArgs e)
    {
        var file = SuperBox.Text.Trim();
        if (file.Length == 0) return;
        _cts?.Cancel(); _cts?.Dispose();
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
            if (parts.Count == 0) { StatusText.Text = "解析失败（见日志）"; Logs.Log("err", "[-] super 解析失败"); return; }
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
            .Where(s => s.Length > 0).ToList();
        if (file.Length == 0 || selected.Count == 0) { Logs.Log("warn", "[!] 请选择要提取的分区"); return; }
        var outDir = SuperOutBox.Text.Trim();
        if (outDir.Length == 0)
        {
            outDir = Path.Combine(Path.GetDirectoryName(file) ?? ".", Path.GetFileNameWithoutExtension(file) + "_extracted");
            SuperOutBox.Text = outDir;
        }
        _cts?.Cancel(); _cts?.Dispose();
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
                ProgressBar.Value = 100; ProgressBar.Visibility = Visibility.Visible;
                ProgressText.Text = "100%"; ProgressText.Visibility = Visibility.Visible;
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

    private void OnSuperClearSel(object sender, RoutedEventArgs e) => SuperList.SelectedItems.Clear();
}
