using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using RomExtractor.Services;

namespace RomExtractor.Controls;

public sealed partial class LogView : UserControl
{
    private readonly ObservableCollection<LogEntry> _items = new();
    private readonly DispatcherQueue _queue;
    private readonly ConcurrentQueue<(string Level, string Msg)> _pending = new();
    private readonly DispatcherQueueTimer _flush;
    private bool _collapsed;

    // 语义刷子按主题分池：日志行创建时按当前主题取色；主题切换时对已有行重刷（见 ActualThemeChanged）。
    // 不再走 Application.Current.Resources 查主题刷——那个查到的是"进程默认主题"的份例，
    // 应用内切浅色后仍旧发深色主题的浅字（实证）
    private static readonly Dictionary<string, SolidColorBrush> _lightBrushes = new()
    {
        ["info"] = Solid(0xFF5F5F5F),
        ["ok"] = Solid(0xFF107C41),
        ["err"] = Solid(0xFFC42B1C),
        ["warn"] = Solid(0xFFB45309),
    };
    private static readonly Dictionary<string, SolidColorBrush> _darkBrushes = new()
    {
        ["info"] = Solid(0xFF9AA0A6),
        ["ok"] = Solid(0xFF3FB970),
        ["err"] = Solid(0xFFD64545),
        ["warn"] = Solid(0xFFD6862E),
    };

    private static SolidColorBrush Solid(uint rgb) =>
        new(Windows.UI.Color.FromArgb((byte)(rgb >> 24), (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    private static Dictionary<string, SolidColorBrush> BrushPool() =>
        (App.MainWindowInstance?.Content as FrameworkElement)?.ActualTheme == ElementTheme.Light
            ? _lightBrushes : _darkBrushes;

    private static SolidColorBrush BrushOf(string level) =>
        BrushPool().TryGetValue(level, out var b) ? b : BrushPool()["info"];

    public LogView()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        LogList.ItemsSource = _items;
        _items.CollectionChanged += OnItemsChanged;
        ToolTipService.SetToolTip(LogToggle, "折叠日志");
        // 记住上次的折叠状态：日志面板占 168 DIP，折叠与否对页面高度影响很大
        if (AppSettings.GetString("LogCollapsed") == "1") SetCollapsed(true);

        // 批量冲刷：工具输出/下载日志经常一秒几十上百行，逐行入列 = 逐行 dispatcher 跳转 +
        // 逐行 ScrollIntoView（每次都强制滚动布局）。攒 150ms 合成一批，布局合并成一次。
        _flush = _queue.CreateTimer();
        _flush.Interval = TimeSpan.FromMilliseconds(150);
        _flush.IsRepeating = false;
        _flush.Tick += (_, _) => Flush();

        // 主题切换：给已有日志行重刷颜色（LogEntry 带 INPC，改 Brush 即时生效）；
        // 日志框底/描边也随主题换——浅色用白霜底，深色保留原终端黑底
        Loaded += (_, _) =>
        {
            ApplyLogChrome();
            if (App.MainWindowInstance?.Content is FrameworkElement fe)
                fe.ActualThemeChanged += (_, _) => _queue.TryEnqueue(() =>
                {
                    foreach (var i in _items) i.Brush = BrushOf(i.Level);
                    ApplyLogChrome();
                });
        };
    }

    /// <summary>日志框底色/描边按主题切换（实证：硬编码 #C6080B12 深底在浅色主题下糊成一团黑）。</summary>
    private void ApplyLogChrome()
    {
        var light = (App.MainWindowInstance?.Content as FrameworkElement)?.ActualTheme == ElementTheme.Light;
        LogList.Background = light
            ? Solid(0xD9FFFFFF) // 统一深玻璃后浅色日志框加白到 85%，深字才可读
            : Solid(0xC6080B12);
        LogList.BorderBrush = light
            ? Solid(0x1A000000)
            : Solid(0x33FFFFFF);
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 滚动改为每批一次（Flush 里做），不再逐行 ScrollIntoView
    }

    private void Flush()
    {
        _flushPending = false;
        EnsureScroller(); // UI 线程：首次拿到 ListView 内部的 ScrollViewer 以跟踪滚动位置
        var added = 0;
        while (_pending.TryDequeue(out var line))
        {
            _items.Add(new LogEntry(line.Msg, BrushOf(line.Level), line.Level));
            added++;
        }
        if (added == 0) return;
        if (_items.Count > 2000)
        {
            for (int i = 0; i < 1000; i++) _items.RemoveAt(0);
        }
        UpdateCount();
        // 只在用户本来就停在底部时才自动滚动：
        // 之前无条件 ScrollIntoView，用户往上翻旧日志会被新日志强行拽回底部，根本没法看
        if (!_collapsed && _items.Count > 0 && _stickBottom) ScrollIntoView(_items[^1]);
    }

    private ScrollViewer? _listScroller;
    private bool _stickBottom = true;

    private void EnsureScroller()
    {
        if (_listScroller is not null) return;
        _listScroller = FindScroller(LogList);
        if (_listScroller is null) return;
        _listScroller.ViewChanged += (_, _) =>
        {
            var sv = _listScroller!;
            _stickBottom = sv.ScrollableHeight <= 0 || sv.VerticalOffset >= sv.ScrollableHeight - 24;
        };
    }

    private static ScrollViewer? FindScroller(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer sv) return sv;
            var hit = FindScroller(child);
            if (hit is not null) return hit;
        }
        return null;
    }

    private void ScrollIntoView(LogEntry entry)
    {
        try { LogList.ScrollIntoView(entry); } catch { }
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
        try { AppSettings.Set("LogCollapsed", collapsed ? "1" : "0"); } catch { }
    }
}

public sealed class LogEntry : System.ComponentModel.INotifyPropertyChanged
{
    public string Time { get; }
    public string Text { get; }
    public string Level { get; }

    private Brush _brush;
    public Brush Brush
    {
        get => _brush;
        set { _brush = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Brush))); }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public LogEntry(string text, SolidColorBrush brush, string level)
    {
        Time = DateTime.Now.ToString("HH:mm:ss");
        Text = text;
        Brush = brush;
        Level = level;
    }
}
