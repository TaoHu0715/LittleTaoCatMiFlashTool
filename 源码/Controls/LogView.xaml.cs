using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace RomExtractor.Controls;

public sealed partial class LogView : UserControl
{
    private readonly ObservableCollection<LogEntry> _items = new();
    private readonly DispatcherQueue _queue;
    private readonly ConcurrentQueue<(string Level, string Msg)> _pending = new();
    private readonly DispatcherQueueTimer _flush;
    private bool _collapsed;

    // 语义刷子按级别缓存：日志刷屏时不再每行查资源字典 + 分配刷子
    private static readonly SolidColorBrush InfoBrush =
        ResolveBrush("TextFillColorSecondaryBrush", Microsoft.UI.Colors.SlateGray);
    private static readonly SolidColorBrush OkBrush =
        ResolveBrush("SystemFillColorSuccessBrush", Microsoft.UI.Colors.SeaGreen);
    private static readonly SolidColorBrush ErrBrush =
        ResolveBrush("SystemFillColorCriticalBrush", Microsoft.UI.Colors.IndianRed);
    private static readonly SolidColorBrush WarnBrush =
        ResolveBrush("SystemFillColorCautionBrush", Microsoft.UI.Colors.DarkOrange);

    public LogView()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        LogList.ItemsSource = _items;
        _items.CollectionChanged += OnItemsChanged;
        ToolTipService.SetToolTip(LogToggle, "折叠日志");

        // 批量冲刷：工具输出/下载日志经常一秒几十上百行，逐行入列 = 逐行 dispatcher 跳转 +
        // 逐行 ScrollIntoView（每次都强制滚动布局）。攒 150ms 合成一批，布局合并成一次。
        _flush = _queue.CreateTimer();
        _flush.Interval = TimeSpan.FromMilliseconds(150);
        _flush.IsRepeating = false;
        _flush.Tick += (_, _) => Flush();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 滚动改为每批一次（Flush 里做），不再逐行 ScrollIntoView
    }

    private void Flush()
    {
        _flushPending = false;
        var added = 0;
        while (_pending.TryDequeue(out var line))
        {
            _items.Add(new LogEntry(line.Msg, BrushOf(line.Level)));
            added++;
        }
        if (added == 0) return;
        if (_items.Count > 2000)
        {
            for (int i = 0; i < 1000; i++) _items.RemoveAt(0);
        }
        UpdateCount();
        if (!_collapsed && _items.Count > 0) ScrollIntoView(_items[^1]);
    }

    private void ScrollIntoView(LogEntry entry)
    {
        try { LogList.ScrollIntoView(entry); } catch { }
    }

    private static SolidColorBrush BrushOf(string level) => level switch
    {
        "ok" => OkBrush,
        "err" => ErrBrush,
        "warn" => WarnBrush,
        _ => InfoBrush
    };

    /// <summary>从主题资源取语义刷；取不到时回退固定色。</summary>
    private static SolidColorBrush ResolveBrush(string key, Windows.UI.Color fallback)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var val))
            {
                if (val is SolidColorBrush b) return b;
                if (val is Windows.UI.Color c) return new SolidColorBrush(c);
            }
        }
        catch { /* 回退 */ }
        return new SolidColorBrush(fallback);
    }

    /// <summary>可能从后台线程调用：入队线程安全；计时器 Start 必须回 UI 线程，且一批只排一次。</summary>
    private volatile bool _flushPending;

    public void Log(string level, string message)
    {
        _pending.Enqueue((level, message));
        if (_flushPending) return;
        _flushPending = true;
        _queue.TryEnqueue(() => _flush.Start());
    }

    public void Clear()
    {
        _pending.Clear();
        _queue.TryEnqueue(() => { _items.Clear(); UpdateCount(); });
    }

    private void UpdateCount() => LogCount.Text = _items.Count + " 条";

    private void OnToggleClick(object sender, RoutedEventArgs e) => SetCollapsed(!_collapsed);

    private void OnClearClick(object sender, RoutedEventArgs e) => Clear();

    /// <summary>折叠时只留标题行，父级用 Auto 行高即可自动收缩。</summary>
    private void SetCollapsed(bool collapsed)
    {
        _collapsed = collapsed;
        LogList.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        LogToggleIcon.Glyph = collapsed ? "\uE70D" : "\uE70E";
        ToolTipService.SetToolTip(LogToggle, collapsed ? "展开日志" : "折叠日志");
    }
}

public sealed class LogEntry
{
    public string Text { get; }
    public SolidColorBrush Brush { get; }

    public LogEntry(string text, SolidColorBrush brush)
    {
        Text = text;
        Brush = brush;
    }
}
