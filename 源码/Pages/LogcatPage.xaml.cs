using System.Text;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using RomExtractor.Models;
using RomExtractor.Services;

namespace RomExtractor.Pages;

/// <summary>独立的 logcat 抓取页：流式落盘 + 实时预览。
/// 支持缓冲选择（默认/全部/仅崩溃/radio/events/kernel）、dmesg 内核日志、级别过滤、
/// 关键字过滤（空格分隔=AND）、写入大小上限自动停止、bugreport 整包抓取。
/// 页面 NavigationCacheMode=Required，抓取期间切走再回来仍是同一实例、同一份状态。</summary>
public sealed partial class LogcatPage : Page
{
    private RomExtractor.Controls.LogView Logs => MainWindow.GlobalLogs!;
    private readonly DispatcherQueue _queue;

    // —— 抓取状态 ——
    private CancellationTokenSource? _logcatCts;
    private StreamWriter? _logcatWriter;
    private long _logcatLines;    // 写入文件的行数（关键字过滤后）
    private long _logcatRaw;      // 从 adb 收到的原始行数（过滤前）
    private long _logcatBytes;    // 估算写入字节数（UTF-8）
    private long _logcatCapBytes; // 0 = 不限
    private volatile bool _logcatCapHit;
    private string[] _logcatKeywords = Array.Empty<string>();
    private string _logcatFile = "";
    private readonly Queue<string> _logcatPreview = new();
    private readonly object _logcatLock = new();
    private int _logcatFlushPending;

    // 预览增量刷新：绝不整体替换 TextBox.Text（日志高峰期每秒上百次重建文本会让 UI 线程卡死）。
    // 改为按块追加到底部，超过上限再从顶部裁掉；裁剪本身做节流。
    private const int PreviewMaxLines = 300;
    private const int PreviewTrimSlack = 100; // 超过 400 行才裁回 300，避免每行都触发一次裁剪
    private int _previewLineCount;
    private int _previewTrimPending;
    private ScrollViewer? _previewScroll;
    private bool _previewFollow = true; // 预览是否跟随滚动；用户向上翻看时暂停
    private bool _bugreportRunning;
    private bool _logcatStarting; // 同步占位：状态检查/清缓冲的 await 期间挡住第二次点击
    private long _lastPreviewFlushTicks; // 预览刷新最小间隔（Stopwatch ticks）

    public LogcatPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        LogcatSourceBox.SelectionChanged += OnLogcatSourceChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 缓存页面反复导航时先移除旧订阅，再绑定当前模板里的滚动条。
        DetachPreviewScroll();
        _previewScroll = FindScrollViewer(LogcatPreviewBox);
        if (_previewScroll is not null) _previewScroll.ViewChanged += OnPreviewScrollChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => DetachPreviewScroll();

    private void DetachPreviewScroll()
    {
        if (_previewScroll is not null) _previewScroll.ViewChanged -= OnPreviewScrollChanged;
        _previewScroll = null;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is ScrollViewer sv) return sv;
            if (FindScrollViewer(c) is { } found) return found;
        }
        return null;
    }

    /// <summary>用户滚回底部 → 恢复跟随并把缓冲的最新内容补齐上屏；向上翻 → 暂停预览更新。</summary>
    private void OnPreviewScrollChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_previewScroll is null) return;
        var atBottom = _previewScroll.ScrollableHeight - _previewScroll.VerticalOffset < 12;
        if (!_previewFollow && atBottom)
        {
            _previewFollow = true;
            // 暂停期间错过的行已在环形缓冲里；增量追加会按公共后缀对齐补齐尾部
            if (_logcatCts is not null) FlushLogcatPreview();
        }
        else if (!atBottom)
        {
            _previewFollow = false;
        }
    }

    /// <summary>dmesg 模式没有 logcat 的缓冲/级别/清空语义，相应控件禁用。</summary>
    private void OnLogcatSourceChanged(object? sender, SelectionChangedEventArgs e)
    {
        var dmesg = LogcatSourceBox.SelectedIndex == 1;
        LogcatBufferBox.IsEnabled = !dmesg && _logcatCts is null;
        LogcatLevelBox.IsEnabled = !dmesg && _logcatCts is null;
        LogcatClearFirst.IsEnabled = !dmesg && _logcatCts is null;
    }

    /// <summary>开始实时抓取：adb 流式输出经关键字过滤后写入文件，界面滚动预览最近 300 行。
    /// 高频输出走后台泵线程，UI 只做节流刷新（每帧最多一次替换预览文本），避免刷屏卡死界面。</summary>
    private async void OnLogcatStart(object sender, RoutedEventArgs e)
    {
        if (_logcatCts is not null || _logcatStarting || _bugreportRunning) return; // 已有抓取/报告在跑
        _logcatStarting = true; // 先占位：下面有多个 await，不占位快速双击会并发起两条 adb 抓取
        string? file = null;
        try
        {
            file = await StartLogcatCaptureAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogcatStatusText.Text = $"logcat 启动失败: {ex.Message}";
            Logs.Log("err", $"[-] logcat 启动失败: {ex.Message}");
        }
        finally
        {
            // 启动检查、PID 解析、创建文件和实际抓取共用同一个收尾出口。
            lock (_logcatLock)
            {
                var writer = _logcatWriter;
                _logcatWriter = null;
                try { writer?.Dispose(); } catch { }
            }
            _logcatCts?.Dispose();
            _logcatCts = null;
            _logcatStarting = false;
            SetCaptureUi(busy: false);
        }
        if (file is not null) CompleteLogcatCapture(file);
    }

    private async Task<string?> StartLogcatCaptureAsync()
    {
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { LogcatStatusText.Text = "未找到 adb.exe"; return null; }
        var serial = ResolveTargetSerial();
        if (string.IsNullOrEmpty(serial)) { LogcatStatusText.Text = "请先连接一台 adb 设备并选中它（右上角设备列表）"; return null; }

        // 只有真正处于 device 状态才开流：离线/未授权时 adb 会把错误文本当内容吐进文件
        var state = (await SafeLinesAsync(adb, $"-s {serial} get-state", CancellationToken.None)).FirstOrDefault()?.Trim();
        if (state != "device") { LogcatStatusText.Text = "设备不在 adb 状态（未连接 / 未授权 / 离线），请检查后重试"; return null; }

        var dmesg = LogcatSourceBox.SelectedIndex == 1;
        var wantRoot = LogcatRootFirst.IsChecked == true;
        var dir = Path.Combine(TaoCatPaths.DownloadRoot(), "logcat");
        var prefix = dmesg ? "dmesg" : "logcat";
        Interlocked.Exchange(ref _logcatRaw, 0);
        lock (_logcatLock) { _logcatBytes = 0; _logcatPreview.Clear(); }
        _logcatCapHit = false;
        _previewFollow = true;
        _logcatKeywords = LogcatKeywordBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _logcatCapBytes = LogcatCapBox.SelectedIndex switch
        {
            1 => 100L << 20,
            2 => 200L << 20,
            3 => 500L << 20,
            4 => 1L << 30,
            _ => 0
        };
        LogcatPreviewBox.Text = "";
        _previewLineCount = 0;

        // 提权：先探测 su（首次可能弹授权框）。失败时明确告知，别让用户以为抓的是 root 日志
        var spfx = $"-s {serial} ";
        var suPrefix = "";
        if (wantRoot)
        {
            LogcatStatusText.Text = "检测 root 权限（请留意手机上的授权提示）…";
            suPrefix = await AndroidTools.DetectSuPrefix(adb, spfx);
            var probe = await AndroidTools.RunToolLines(adb,
                AndroidTools.Sh(spfx, suPrefix, "id"), CancellationToken.None, TimeSpan.FromSeconds(10));
            if (!probe.Any(l => l.Contains("uid=0", StringComparison.OrdinalIgnoreCase)))
            {
                LogcatStatusText.Text = "未取得 root（设备未 root / 拒绝授权 / su 不可用），已中止；取消勾选「用 root 抓取」可按普通权限抓";
                Logs.Log("err", "[-] logcat: 勾选了 root 抓取但 su 未授权");
                return null;
            }
        }
        if (dmesg && suPrefix.Length == 0)
        {
            // Android 6+ 默认关闭 dmesg 非 root 读取，普通权限多半输出空/权限错误，提前提示原因
            Logs.Log("warn", "[!] dmesg 通常需要 root 才能完整读取；若结果为空请勾选「用 root 抓取」");
        }

        if (!dmesg && LogcatClearFirst.IsChecked == true)
        {
            LogcatStatusText.Text = "正在清空设备日志缓冲…";
            var clearCmd = LogcatBufferBox.SelectedIndex switch
            {
                1 => "logcat -b all -c",
                2 => "logcat -b crash -c",
                3 => "logcat -b radio -c",
                4 => "logcat -b events -c",
                5 => "logcat -b kernel -c",
                6 => "logcat -b security -c",
                _ => "logcat -c"
            };
            var clearArgs = suPrefix.Length > 0
                ? AndroidTools.Sh(spfx, suPrefix, clearCmd)
                : $"-s {serial} {clearCmd}";
            try { await AndroidTools.RunToolLines(adb, clearArgs, CancellationToken.None, TimeSpan.FromSeconds(8)); } catch { }
        }

        _logcatCts = new CancellationTokenSource();
        var ct = _logcatCts.Token;
        SetCaptureUi(busy: true);
        LogcatStatusText.Text = dmesg ? "抓取中…（dmesg）" : "抓取中…";

        // 只抓指定进程：先按包名/进程名解析成 PID（多进程应用会有多个 PID）
        var pidArg = "";
        var tag = "";
        var procSel = GetSelectedProcesses();
        if (procSel.Count > 0 && !dmesg)
        {
            LogcatStatusText.Text = "正在解析进程 PID…";
            var pids = new List<string>();
            foreach (var sel in procSel)
            {
                var resolved = await ResolvePidsAsync(adb, serial, spfx, sel, suPrefix);
                if (resolved.Count == 0)
                    Logs.Log("warn", $"[!] 未找到进程：{sel}（可能没在运行，抓取将不会包含它）");
                foreach (var p in resolved)
                    if (!pids.Contains(p)) pids.Add(p);
            }
            if (pids.Count == 0)
            {
                LogcatStatusText.Text = $"选中的进程都没在运行：{string.Join("、", procSel)}；请先启动目标应用或点「刷新列表」";
                Logs.Log("err", "[-] logcat: 进程过滤未匹配到任何 PID");
                return null;
            }
            pidArg = string.Join(",", pids);
            Logs.Log("info", $"[*] 进程过滤：{string.Join("、", procSel)} → PID {pidArg}");
            // 文件名带上进程标识，一眼看出这份日志是谁的
            tag = SafeTag(procSel[0].Replace(":", "_").Replace(".", "_"));
        }

        var file = Path.Combine(dir, $"{prefix}_{SafeTag(serial)}{(tag.Length > 0 ? "_" + tag : "")}_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        try
        {
            Directory.CreateDirectory(dir);
            _logcatWriter = new StreamWriter(file, false, new UTF8Encoding(false)) { AutoFlush = false };
        }
        catch (Exception ex) { LogcatStatusText.Text = $"无法创建输出文件: {ex.Message}"; return null; }
        _logcatFile = file;
        Interlocked.Exchange(ref _logcatLines, 0);
        Interlocked.Exchange(ref _logcatRaw, 0);
        lock (_logcatLock) { _logcatBytes = 0; _logcatPreview.Clear(); }
        _logcatCapHit = false;
        _previewFollow = true;
        LogcatPreviewBox.Text = "";
        _previewLineCount = 0;

        Logs.Log("info", $"[*] 开始抓取 {prefix}（{serial}{(suPrefix.Length > 0 ? "，root" : "")}{(pidArg.Length > 0 ? "，进程 " + string.Join("、", procSel) : "")}）→ {file}");
        try { EncryptedLogger.Log("INFO", "抓取logcat开始", $"serial={serial}, source={prefix}, root={suPrefix.Length > 0}, pid={pidArg}, keywords={string.Join('|', _logcatKeywords)}, cap={_logcatCapBytes}"); } catch { }

        // su 路径必须走 AndroidTools.Sh：su -c 的内层命令要作为一个 adb 参数原样送到设备端，
        // 裸拼 -s X shell su -c '...' 会被 Windows argv 和 adb 的多参数 join 吃掉引号
        string args;
        var pidOpt = pidArg.Length > 0 ? $" --pid={pidArg}" : "";
        if (suPrefix.Length > 0)
        {
            var suCmd = dmesg
                ? "dmesg -w"
                : "logcat -v threadtime" + (LogcatBufferBox.SelectedIndex switch { 1 => " -b all", 2 => " -b crash", 3 => " -b radio", 4 => " -b events", 5 => " -b kernel", 6 => " -b security", _ => "" })
                  + " " + (LogcatLevelBox.SelectedIndex switch { 1 => "*:D", 2 => "*:I", 3 => "*:W", 4 => "*:E", _ => "*:V" }) + pidOpt;
            args = AndroidTools.Sh(spfx, suPrefix, suCmd);
        }
        else if (dmesg)
        {
            args = $"-s {serial} shell dmesg -w";
        }
        else
        {
            var buf = LogcatBufferBox.SelectedIndex switch { 1 => " -b all", 2 => " -b crash", 3 => " -b radio", 4 => " -b events", 5 => " -b kernel", 6 => " -b security", _ => "" };
            var level = LogcatLevelBox.SelectedIndex switch { 1 => "*:D", 2 => "*:I", 3 => "*:W", 4 => "*:E", _ => "*:V" };
            args = $"-s {serial} logcat -v threadtime{buf} {level}{pidOpt}";
        }

        try
        {
            // 停止 = 取消令牌杀掉 adb 进程树（RunToolStreaming 内部处理）；无超时，跑到用户停止或设备断开
            await Task.Run(() => AndroidTools.RunToolStreaming(adb, args, OnLogcatLine, ct), CancellationToken.None);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _queue.TryEnqueue(() => Logs.Log("err", $"[-] logcat 抓取出错: {ex.Message}")); }
        return file;
    }

    private void CompleteLogcatCapture(string file)
    {
        // 回到 UI 线程收尾（async void 的延续上下文）；设备拔线时 adb 自然退出也走这里
        // 结束时预览若还停在暂停态，把最终尾部内容刷上屏（之后不会再有更新）
        if (!_previewFollow)
        {
            _previewFollow = true;
            FlushLogcatPreview();
        }
        var lines = Interlocked.Read(ref _logcatLines);
        var raw = Interlocked.Read(ref _logcatRaw);
        if (lines == 0)
        {
            try { File.Delete(file); } catch { } // 空文件没有价值，不留垃圾
            LogcatStatusText.Text = raw > 0
                ? $"没有匹配关键字的行（共读取 {raw:N0} 行）"
                : "没有抓到内容（设备可能已断开 / 该缓冲没有输出）";
            LogcatOpenFolderBtn.IsEnabled = false;
            Logs.Log("err", raw > 0 ? $"[-] logcat 无匹配行（共读取 {raw:N0} 行）" : "[-] logcat 没有抓到内容");
        }
        else
        {
            var filtered = raw > lines ? $"（关键字过滤：共读取 {raw:N0} 行）" : "";
            LogcatStatusText.Text = _logcatCapHit
                ? $"已达大小上限 {FmtBytes(_logcatCapBytes)}，已停止并保存 {lines:N0} 行 → {file}"
                : $"已保存 {lines:N0} 行{filtered} → {file}";
            LogcatOpenFolderBtn.IsEnabled = File.Exists(file);
            Logs.Log("ok", $"[+] logcat 已保存 {lines:N0} 行 → {file}");
        }
        try { EncryptedLogger.Log(lines > 0 ? "INFO" : "ERROR", "抓取logcat结果", $"lines={lines}, raw={raw}, capHit={_logcatCapHit}, file={file}"); } catch { }
    }

    private void SetCaptureUi(bool busy)
    {
        LogcatStartBtn.IsEnabled = !busy;
        LogcatStopBtn.IsEnabled = busy;
        LogcatOpenFolderBtn.IsEnabled = !busy && File.Exists(_logcatFile);
        LogcatLevelBox.IsEnabled = !busy && LogcatSourceBox.SelectedIndex != 1;
        LogcatBufferBox.IsEnabled = !busy && LogcatSourceBox.SelectedIndex != 1;
        LogcatClearFirst.IsEnabled = !busy && LogcatSourceBox.SelectedIndex != 1;
        LogcatSourceBox.IsEnabled = !busy;
        LogcatKeywordBox.IsEnabled = !busy;
        LogcatCapBox.IsEnabled = !busy;
        LogcatRootFirst.IsEnabled = !busy;
        LogcatProcList.IsEnabled = !busy;
        LogcatShowAllProcs.IsEnabled = !busy;
        LogcatProcSearchBox.IsEnabled = !busy;
        LogcatAddProcBtn.IsEnabled = !busy;
        LogcatClearProcBtn.IsEnabled = !busy;
        LogcatProcChips.IsEnabled = !busy;
        LogcatRefreshProcBtn.IsEnabled = !busy;
        LogcatBugreportBtn.IsEnabled = !busy && !_bugreportRunning;
    }

    /// <summary>adb 输出泵线程回调：关键字过滤 → 写文件 + 进预览环形缓冲 + 上限检查 + 触发节流刷新。</summary>
    private void OnLogcatLine(string line)
    {
        if (_logcatCapHit || _logcatCts is null) return;
        Interlocked.Increment(ref _logcatRaw);
        if (_logcatKeywords.Length > 0)
        {
            foreach (var kw in _logcatKeywords)
                if (!line.Contains(kw, StringComparison.OrdinalIgnoreCase)) return;
        }

        long bytes;
        lock (_logcatLock)
        {
            try { _logcatWriter?.WriteLine(line); } catch { }
            _logcatPreview.Enqueue(line);
            while (_logcatPreview.Count > PreviewMaxLines) _logcatPreview.Dequeue();
            bytes = _logcatBytes += Encoding.UTF8.GetByteCount(line) + 2;
        }
        Interlocked.Increment(ref _logcatLines);

        // 写入量到上限 → 取消令牌杀 adb 进程树，收尾逻辑照常保存已写内容
        if (_logcatCapBytes > 0 && bytes >= _logcatCapBytes)
        {
            _logcatCapHit = true;
            try { _logcatCts?.Cancel(); } catch { }
        }

        // 节流：pending 期间新到的行只进缓冲，由 UI 队列一次性刷上屏
        if (Interlocked.CompareExchange(ref _logcatFlushPending, 1, 0) == 0)
        {
            if (!_queue.TryEnqueue(OnPreviewFlushTick))
                Interlocked.Exchange(ref _logcatFlushPending, 0);
        }
    }

    /// <summary>UI 线程节流刷新：距上次刷新不足 250ms 就延迟补一次，行保留在缓冲里不丢。
    /// pending 标志保持到真正刷新为止，期间新行只入缓冲，不会堆积 UI 任务。</summary>
    private void OnPreviewFlushTick()
    {
        var since = Environment.TickCount64 - _lastPreviewFlushTicks;
        if (since < 250)
        {
            Task.Delay((int)(250 - since)).ContinueWith(_ => _queue.TryEnqueue(OnPreviewFlushTick),
                TaskScheduler.Default);
            return;
        }
        Interlocked.Exchange(ref _logcatFlushPending, 0);
        _lastPreviewFlushTicks = Environment.TickCount64;
        FlushLogcatPreview();
    }

    /// <summary>UI 线程：跟随状态下把新增行**追加**到预览（不整体替换文本），超出上限再从顶部裁剪；
    /// 用户向上翻看时只更新状态栏。同时 flush 文件缓冲，防意外退出丢日志。</summary>
    private void FlushLogcatPreview()
    {
        string[] snap;
        long bytes;
        lock (_logcatLock) { snap = _logcatPreview.ToArray(); bytes = _logcatBytes; }
        var written = Interlocked.Read(ref _logcatLines);
        var raw = Interlocked.Read(ref _logcatRaw);
        try { _logcatWriter?.Flush(); } catch { }

        if (_previewFollow) AppendToPreview(snap);

        var cap = _logcatCapBytes > 0 ? $" / 上限 {FmtBytes(_logcatCapBytes)}" : "";
        var filter = _logcatKeywords.Length > 0 ? $"（共读取 {raw:N0} 行）" : "";
        LogcatStatusText.Text = $"抓取中… 已写 {written:N0} 行（{FmtBytes(bytes)}）{filter}{cap}"
            + (_previewFollow ? "" : " · 预览已暂停（滚到底部恢复）");
    }

    /// <summary>增量刷新预览。快照是最近 N 行的环形缓冲，与已显示内容可能在顶部重叠；
    /// 用公共后缀对齐只需追加新行，开销与新增行数成正比，与总行数无关。</summary>
    private void AppendToPreview(string[] snap)
    {
        var box = LogcatPreviewBox;

        if (_previewLineCount == 0)
        {
            // 首次/重置后：整块写入一次即可（此时空文本，代价可控）
            var all = string.Join("\n", snap);
            box.Text = all;
            _previewLineCount = snap.Length;
        }
        else
        {
            // TextBox 会把 \n 归一成 \r；先把显示文本还原成 \n 再做逐行比较
            var shown = box.Text.Replace("\r\n", "\n").Replace('\r', '\n');
            var common = CommonSuffixLines(shown, snap);
            var addFrom = snap.Length - common;
            if (addFrom == snap.Length && common == 0)
            {
                // 无重叠（快照整段都是新内容）
                addFrom = 0;
            }
            if (addFrom < snap.Length)
            {
                var sb = new StringBuilder(shown);
                for (var i = addFrom; i < snap.Length; i++) sb.Append('\n').Append(snap[i]);
                box.Text = sb.ToString();
                _previewLineCount += snap.Length - addFrom;
            }

            // 超过松弛上限 → 从顶部裁回 PreviewMaxLines（节流：裁剪频率与行数无关）
            if (_previewLineCount > PreviewMaxLines + PreviewTrimSlack
                && Interlocked.CompareExchange(ref _previewTrimPending, 1, 0) == 0)
            {
                // TextBox 会把 \n 归一成 \r，按 \n 切会切不动 → 统一按 \r 处理换行
                var lines = box.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                var cut = lines.Length - PreviewMaxLines;
                if (cut > 0)
                {
                    box.Text = string.Join("\n", lines, cut, PreviewMaxLines);
                    _previewLineCount = PreviewMaxLines;
                }
                Interlocked.Exchange(ref _previewTrimPending, 0);
            }
        }

        // 用 ScrollViewer 直接滚到底，不走 SelectionStart（选区移动会重排整个文本缓冲）
        _previewScroll?.ChangeView(null, _previewScroll.ScrollableHeight, null, disableAnimation: true);
    }

    /// <summary>计算已显示文本尾部与新快照的公共后缀行数（最多取快照长度）。</summary>
    private static int CommonSuffixLines(string shown, string[] snap)
    {
        if (shown.Length == 0 || snap.Length == 0) return 0;
        var i = shown.Length;
        var lines = 0;
        var k = snap.Length - 1;
        while (k >= 0)
        {
            var start = shown.LastIndexOf('\n', i - 1) + 1;
            var seg = shown.Substring(start, i - start);
            if (!string.Equals(seg, snap[k], StringComparison.Ordinal)) break;
            lines++;
            i = start - 1;
            k--;
            if (i <= 0) break;
        }
        return lines;
    }

    private void OnLogcatStop(object sender, RoutedEventArgs e)
    {
        try { _logcatCts?.Cancel(); } catch { }
    }

    private void OnLogcatOpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(_logcatFile)) return;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "explorer.exe", $"/select,\"{_logcatFile}\"")
            { UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>抓取 bugreport 整包（logcat + dmesg + dumpsys 打成 zip），完成后定位到文件。
    /// 部分 adb 版本不认指定文件名，会自行生成 bugreport-*.zip → 完成后按最新文件兜底。</summary>
    private async void OnLogcatBugreport(object sender, RoutedEventArgs e)
    {
        if (_logcatCts is not null || _logcatStarting || _bugreportRunning) return;
        _bugreportRunning = true; // 同步占位，防止状态检查的 await 期间重复点击
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { LogcatStatusText.Text = "未找到 adb.exe"; _bugreportRunning = false; return; }
        var serial = ResolveTargetSerial();
        if (string.IsNullOrEmpty(serial)) { LogcatStatusText.Text = "请先连接一台 adb 设备并选中它（右上角设备列表）"; _bugreportRunning = false; return; }

        var state = (await SafeLinesAsync(adb, $"-s {serial} get-state", CancellationToken.None)).FirstOrDefault()?.Trim();
        if (state != "device") { LogcatStatusText.Text = "设备不在 adb 状态（未连接 / 未授权 / 离线），请检查后重试"; _bugreportRunning = false; return; }

        var dir = Path.Combine(TaoCatPaths.DownloadRoot(), "logcat");
        var file = Path.Combine(dir, $"bugreport_{SafeTag(serial)}_{DateTime.Now:yyyyMMdd_HHmmss}.zip");
        try { Directory.CreateDirectory(dir); } catch (Exception ex) { LogcatStatusText.Text = $"无法创建输出目录: {ex.Message}"; _bugreportRunning = false; return; }

        LogcatStartBtn.IsEnabled = false;
        LogcatBugreportBtn.IsEnabled = false;
        LogcatStatusText.Text = "正在生成 bugreport（收集日志与 dumpsys，通常 1–3 分钟）…";
        Logs.Log("info", $"[*] 开始抓取 bugreport（{serial}）→ {file}");
        try
        {
            await Task.Run(() => AndroidTools.RunToolStreaming(
                adb, $"-s {serial} bugreport \"{file}\"",
                line => _queue.TryEnqueue(() => LogcatStatusText.Text = "正在生成 bugreport… " + line.Trim()),
                CancellationToken.None, TimeSpan.FromMinutes(15)));
        }
        catch (Exception ex) { Logs.Log("err", $"[-] bugreport 出错: {ex.Message}"); }
        finally
        {
            _bugreportRunning = false;
            LogcatStartBtn.IsEnabled = true;
            LogcatBugreportBtn.IsEnabled = true;

            var zip = File.Exists(file)
                ? file
                : SafeNewestZip(dir);
            if (zip is not null && File.Exists(zip))
            {
                _logcatFile = zip;
                LogcatOpenFolderBtn.IsEnabled = true;
                var mb = new FileInfo(zip).Length / 1048576.0;
                LogcatStatusText.Text = $"bugreport 已保存（{mb:0.#} MB）→ {zip}";
                Logs.Log("ok", $"[+] bugreport 已保存 → {zip}");
                try { EncryptedLogger.Log("INFO", "抓取bugreport结果", $"ok=true, file={zip}"); } catch { }
            }
            else
            {
                LogcatStatusText.Text = "bugreport 未生成（设备可能拒绝或中断），详见下方日志";
                Logs.Log("err", "[-] bugreport 未生成");
                try { EncryptedLogger.Log("ERROR", "抓取bugreport结果", "ok=false"); } catch { }
            }
        }
    }

    private static string? SafeNewestZip(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return null;
            return Directory.GetFiles(dir, "bugreport*.zip")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>文件名的设备标识：只留字母数字（无线序列号含 . _ - 等字符），截断防过长。</summary>
    private static string SafeTag(string serial)
    {
        var sb = new StringBuilder();
        foreach (var c in serial)
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        var s = sb.ToString();
        return s.Length == 0 ? "dev" : s.Length > 16 ? s[..16] : s;
    }

    private static string FmtBytes(long b) => b < 1048576 ? $"{b / 1024.0:0.#} KB"
        : b < 1073741824 ? $"{b / 1048576.0:0.#} MB"
        : $"{b / 1073741824.0:0.##} GB";

    // ==================== 进程 / 应用过滤 ====================

    private readonly List<ProcEntry> _allProcs = new();

    /// <summary>按设备缓存的「包名 → 显示名」。list_apps 每次要 16 秒，同一会话内没必要重复跑。</summary>
    private static readonly Dictionary<string, Dictionary<string, string>> _appNamesCache = new(StringComparer.Ordinal);

    /// <summary>已选的进程/包名（全局唯一、按添加顺序）。</summary>
    private readonly List<string> _selectedProcs = new();

    /// <summary>列表显示条数上限。这台设备有 382 应用 + 824 进程；不设上限时搜索框随手一敲
    /// 就要重建上千个虚拟项，实测会卡；留空搜索时也只显示运行中的应用。</summary>
    private const int ProcListMax = 300;

    private static string NormalizeProcItem(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return raw.Trim();
    }

    private List<string> GetSelectedProcesses() => new(_selectedProcs);

    private void AddProcess(string name)
    {
        var n = NormalizeProcItem(name);
        if (n.Length == 0 || _selectedProcs.Contains(n)) return;
        _selectedProcs.Add(n);
        RenderProcChips();
    }

    private void OnAddProcess(object sender, RoutedEventArgs e)
    {
        var picked = LogcatProcList.SelectedItems.OfType<ProcEntry>().Select(x => x.Name).ToList();
        if (picked.Count == 0)
        {
            // 没在列表里选中：把手输内容当包名/进程名添加
            var typed = LogcatProcSearchBox.Text.Trim();
            if (typed.Length > 0 && !_allProcs.Any(x => x.Name == typed || x.DisplayName == typed))
                AddProcess(typed);
            else
                LogcatProcHintText.Text = "请先在列表里选中一项（可按住 Ctrl 多选）";
            return;
        }
        foreach (var p in picked) AddProcess(p);
        LogcatProcList.SelectedItems.Clear();
    }

    private void OnClearProcesses(object sender, RoutedEventArgs e)
    {
        _selectedProcs.Clear();
        RenderProcChips();
    }

    private void OnProcSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var n = LogcatProcList.SelectedItems.Count;
        if (n > 0) LogcatProcHintText.Text = $"已选 {n} 项，点「添加所选」";
    }

    private void OnShowAllProcsChanged(object sender, RoutedEventArgs e)
    {
        ApplyProcFilter(LogcatProcSearchBox.Text);
    }

    /// <summary>搜索框变化 → 按显示名/包名/进程名过滤列表（大小写不敏感）。</summary>
    private void OnProcSearchChanged(object sender, TextChangedEventArgs e)
    {
        ApplyProcFilter(LogcatProcSearchBox.Text);
    }

    /// <summary>重建列表内容。只往 ListView 塞 ≤ ProcListMax 条，虚拟化负责渲染。</summary>
    private void ApplyProcFilter(string query)
    {
        var q = (query ?? "").Trim();
        var showAll = LogcatShowAllProcs.IsChecked == true;
        IEnumerable<ProcEntry> src = _allProcs;
        if (q.Length == 0 && !showAll)
            src = _allProcs.Where(x => x.IsApp); // 默认列全部应用（运行中的排在最前），不含系统进程与内核线程
        if (q.Length > 0)
            src = src.Where(x => x.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                              || x.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase));

        var shown = new List<ProcEntry>();
        var total = 0;
        foreach (var it in src)
        {
            total++;
            if (shown.Count < ProcListMax) shown.Add(it);
        }
        LogcatProcList.ItemsSource = shown;

        var tail = total > shown.Count ? $"（共 {total} 项，只显示前 {shown.Count} 项，请输入关键字缩小范围）" : "";
        LogcatProcHintText.Text = _selectedProcs.Count == 0
            ? $"留空抓全部 · {shown.Count} 项{tail}"
            : $"已选 {_selectedProcs.Count} 个 · {shown.Count} 项{tail}";
    }

    /// <summary>重画已选 chip（每个带 × 移除）。</summary>
    private void RenderProcChips()
    {
        LogcatProcChips.Items.Clear();
        foreach (var name in _selectedProcs)
        {
            var display = _allProcs.FirstOrDefault(x => x.Name == name)?.DisplayName;
            var text = string.IsNullOrEmpty(display) || display == name ? name : $"{display} ({name})";
            var chip = new Button
            {
                Content = text + "  ✕",
                FontSize = 11,
                Padding = new Thickness(8, 2, 8, 2),
                Tag = name,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(chip, "点击移除");
            chip.Click += (_, _) => { _selectedProcs.Remove(name); RenderProcChips(); };
            LogcatProcChips.Items.Add(chip);
        }
        LogcatProcHintText.Text = _selectedProcs.Count == 0
            ? (_allProcs.Count == 0 ? "留空抓全部" : $"留空抓全部（可选 {_allProcs.Count} 项）")
            : $"已选 {_selectedProcs.Count} 个";
    }

    /// <summary>取当前目标设备：优先全局选中项；没有选中但有设备在线时自动用第一台。
    /// 全局选择在设备列表刷新瞬间可能为空（刚连上还没落进下拉框），此时直接 return 会让
    /// 「刷新列表」看起来点了没反应——用户会反复点，误以为卡死。</summary>
    private static string? ResolveTargetSerial()
    {
        var sel = MainWindow.SelectedSerial;
        if (!string.IsNullOrEmpty(sel)) return sel;
        try
        {
            var first = DeviceMonitor.Devices.FirstOrDefault();
            return string.IsNullOrEmpty(first.Serial) ? null : first.Serial;
        }
        catch { return null; }
    }

    /// <summary>刷新进程列表：应用（带显示名，来自 tools\list_apps）+ 运行中的进程（ps -A）。
    /// 应用名字优先展示——用户想抓的是「微信」，不是 com.tencent.mm。
    /// list_apps 实测要 16 秒（要枚举全机应用包），因此：结果按设备缓存，重启应用前只跑一次。</summary>
    private async void OnRefreshProcesses(object sender, RoutedEventArgs e)
    {
        var adb = AndroidTools.ToolPath("adb.exe");
        if (adb is null) { LogcatStatusText.Text = "未找到 adb.exe"; return; }
        var serial = ResolveTargetSerial();
        if (string.IsNullOrEmpty(serial)) { LogcatStatusText.Text = "请先连接一台 adb 设备并选中它"; return; }

        LogcatRefreshProcBtn.IsEnabled = false;
        LogcatProcHintText.Text = "正在读取应用与进程（首次约 15 秒）…";
        try
        {
            // 1) 应用显示名：复用 AppsPage 的 list_apps（输出 "uid packageName displayName"，
            //    displayName 可含空格 → 最多切 3 段）。失败不影响主流程，退化为只显示包名
            var displayNames = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (_appNamesCache.TryGetValue(serial, out var cached))
                {
                    displayNames = cached;
                }
                else
                {
                    var listAppsPath = Path.Combine(AppContext.BaseDirectory, "tools", "list_apps");
                    if (File.Exists(listAppsPath))
                    {
                        await AndroidTools.RunToolLines(adb, $"-s {serial} push \"{listAppsPath}\" /data/local/tmp/",
                            CancellationToken.None, TimeSpan.FromSeconds(20));
                        await AndroidTools.RunToolLines(adb, $"-s {serial} shell chmod 755 /data/local/tmp/list_apps",
                            CancellationToken.None, TimeSpan.FromSeconds(10));
                        // 跑在后台线程：16 秒期间 UI 线程不能有任何阻塞动作
                        var outLines = await Task.Run(() => AndroidTools.RunToolLines(
                            adb, $"-s {serial} shell /data/local/tmp/list_apps",
                            CancellationToken.None, TimeSpan.FromSeconds(60)));
                        foreach (var line in outLines)
                        {
                            var parts = line.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length == 3) displayNames[parts[1]] = parts[2];
                            else if (parts.Length == 2) displayNames[parts[0]] = parts[1];
                        }
                        if (displayNames.Count > 0) _appNamesCache[serial] = displayNames;
                    }
                    LogcatProcHintText.Text = "正在读取运行中的进程…";
                }
            }
            catch (Exception ex) { Logs.Log("warn", $"[!] 读取应用名称失败（只显示包名）: {ex.Message}"); }

            // 2) 运行中的进程
            var ps = await AndroidTools.RunToolLines(adb, $"-s {serial} shell ps -A -o PID,NAME",
                CancellationToken.None, TimeSpan.FromSeconds(20));
            var pids = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var l in ps)
            {
                var parts = l.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || !int.TryParse(parts[0], out _)) continue;
                if (!pids.TryGetValue(parts[1], out var pidList)) pids[parts[1]] = pidList = new List<string>();
                pidList.Add(parts[0]);
            }
            var runningPkg = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in pids.Keys)
            {
                var colon = name.IndexOf(':');
                runningPkg.Add(colon > 0 ? name[..colon] : name);
            }

            // 3) 组装：应用在前（运行中的优先，再按显示名排序），系统进程在后。
            //    关键：只有「进程名 == 包名」或「进程名以 包名: 开头」才算应用在运行；
            //    list_apps 的清单里混着大量系统包（cache、qms 之类），无脑当应用会把 1300+ 个
            //    系统服务全标成「运行中」的应用，把真正的应用淹掉
            var list = new List<ProcEntry>();
            var appsRunning = new List<ProcEntry>();
            var appsInstalled = new List<ProcEntry>();
            foreach (var kv in displayNames)
            {
                var pkg = kv.Key;
                var dn = kv.Value;
                var running = runningPkg.Contains(pkg);
                var entry = new ProcEntry(pkg, dn, true, running ? "运行中" : "");
                (running ? appsRunning : appsInstalled).Add(entry);
                runningPkg.Remove(pkg); // 已归类，系统进程段不再重复
            }
            // list_apps 完全不可用（没读到任何应用名）时才从运行进程里兜底造应用项；
            // 读到过应用清单就说明设备正常，此时剩余进程名是内核线程/系统进程，不能再当应用补进来
            if (appsRunning.Count == 0 && appsInstalled.Count == 0)
            {
                foreach (var pkg in runningPkg.ToList())
                {
                    if (!pkg.Contains('.')) continue; // 内核线程名（[kworker]、.adservices 等）不是包名
                    appsRunning.Add(new ProcEntry(pkg, pkg, true, "运行中"));
                    runningPkg.Remove(pkg);
                }
            }
            static int ByName(ProcEntry a, ProcEntry b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCulture);
            appsRunning.Sort(ByName);
            appsInstalled.Sort(ByName);
            list.AddRange(appsRunning);
            list.AddRange(appsInstalled);
            // 剩余的是系统进程：用户进程（init、system_server 等）在前，内核线程（kworker、[xxx]）在后
            var sysProcs = pids
                .Where(kv => !displayNames.ContainsKey(kv.Key))
                .OrderBy(kv => kv.Key.StartsWith("[", StringComparison.Ordinal) || kv.Key.StartsWith(".", StringComparison.Ordinal) ? 1 : 0)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal);
            foreach (var kv in sysProcs)
                list.Add(new ProcEntry(kv.Key, kv.Key, false, string.Join(",", kv.Value)));

            _allProcs.Clear();
            _allProcs.AddRange(list);
            Logs.Log("info", $"[*] 进程列表：应用 {appsRunning.Count + appsInstalled.Count}（运行中 {appsRunning.Count}），系统进程 {pids.Count}，合计 {_allProcs.Count}；前 3 项=" +
                     string.Join(" | ", _allProcs.Take(3).Select(x => $"{x.DisplayName}[app={x.IsApp},run={x.IsRunning}]")));
            ApplyProcFilter(LogcatProcSearchBox.Text); // 内部会按当前搜索词/开关重建列表并更新提示
            RenderProcChips();
            ApplyProcFilter(LogcatProcSearchBox.Text); // RenderProcChips 会覆盖提示文本，按当前视图再刷一次
            LogcatRefreshProcBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            LogcatProcHintText.Text = "读取失败";
            LogcatRefreshProcBtn.IsEnabled = true;
            Logs.Log("err", $"[-] 读取进程列表失败: {ex.Message}");
        }
    }

    /// <summary>把一个包名或进程名解析成 PID 列表：进程名可以精确匹配，包名则找「以该包名开头」的所有进程
    /// （多进程应用的子进程名形如 com.xxx:remote / com.xxx.push，也要一并抓）。</summary>
    private static async Task<List<string>> ResolvePidsAsync(string adb, string serial, string spfx,
        string name, string suPrefix)
    {
        var result = new List<string>();
        var psCmd = "ps -A -o PID,NAME";
        var lines = await AndroidTools.RunToolLines(adb, $"{spfx}shell {psCmd}",
            CancellationToken.None, TimeSpan.FromSeconds(15));
        if (lines.Count == 0 && suPrefix.Length > 0)
        {
            // 部分设备普通权限下 ps 输出为空/受限，退回 su 再试一次
            lines = await AndroidTools.RunToolLines(adb, AndroidTools.Sh(spfx, suPrefix, psCmd),
                CancellationToken.None, TimeSpan.FromSeconds(15));
        }
        foreach (var l in lines)
        {
            var parts = l.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !int.TryParse(parts[0], out _)) continue;
            var pname = parts[1];
            if (pname == name || pname.StartsWith(name + ":", StringComparison.Ordinal))
                result.Add(parts[0]);
        }
        return result;
    }

    // —— adb 小工具（自 DeviceInfoPage 迁来；各页按惯例自带副本）——

    private static async Task<List<string>> SafeLinesAsync(string exe, string args, CancellationToken ct)
    {
        try
        {
            var lines = await AndroidTools.RunToolLines(exe, args, ct, TimeSpan.FromSeconds(3));
            // 过滤 adb 错误输出：「device not found」「error:」等
            return lines.Where(l => !IsAdbError(l)).ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>判断一行是否为 adb 错误信息（不应作为设备属性值显示）。</summary>
    private static bool IsAdbError(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return true;
        var l = line.Trim();
        if (l.Contains('\t')) return false;
        if (l.StartsWith("adb", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("not found", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.StartsWith("error", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("failed to", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("no devices", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("more than one", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)) return true;
        if (l.Contains("offline", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
