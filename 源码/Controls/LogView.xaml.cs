using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using RomExtractor.Services;
using VirtualKey = Windows.System.VirtualKey;

namespace RomExtractor.Controls;

public sealed partial class LogView : UserControl
{
    private readonly ObservableCollection<LogEntry> _items = new();
    private readonly DispatcherQueue _queue;
    private readonly ConcurrentQueue<(string Level, string Msg)> _pending = new();
    private readonly DispatcherQueueTimer _flush;
    private bool _collapsed;
    private FrameworkElement? _themeRoot;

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
        ToolTipService.SetToolTip(LogToggle, "折叠日志");
        // 记住上次的折叠状态：日志面板占 168 DIP，折叠与否对页面高度影响很大
        if (AppSettings.GetString("LogCollapsed") == "1") SetCollapsed(true);

        // 批量冲刷：工具输出/下载日志经常一秒几十上百行，逐行入列 = 逐行 dispatcher 跳转 +
        // 逐行 ScrollIntoView（每次都强制滚动布局）。攒 150ms 合成一批，布局合并成一次。
        _flush = _queue.CreateTimer();
        _flush.Interval = TimeSpan.FromMilliseconds(150);
        _flush.IsRepeating = false;
        _flush.Tick += (_, _) => Flush();
        LogList.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnLogPointerWheelChanged), true);
        LogList.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnLogPointerPressed), true);
        LogList.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnLogPointerReleased), true);
        LogList.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnLogPointerReleased), true);
        LogList.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnLogKeyDown), true);
        LogList.LayoutUpdated += OnLogLayoutUpdated;

        // 主题切换：给已有日志行重刷颜色（LogEntry 带 INPC，改 Brush 即时生效）；
        // 日志框底/描边也随主题换——浅色用白霜底，深色保留原终端黑底
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        DetachThemeRoot();
        _themeRoot = App.MainWindowInstance?.Content as FrameworkElement;
        if (_themeRoot is not null) _themeRoot.ActualThemeChanged += OnActualThemeChanged;
        RefreshTheme();
        EnsureScroller();
        RequestScrollToBottom();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachThemeRoot();
        DetachScroller();
    }

    private void DetachThemeRoot()
    {
        if (_themeRoot is not null) _themeRoot.ActualThemeChanged -= OnActualThemeChanged;
        _themeRoot = null;
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) =>
        _queue.TryEnqueue(RefreshTheme);

    private void RefreshTheme()
    {
        foreach (var item in _items) item.Brush = BrushOf(item.Level);
        ApplyLogChrome();
    }

    /// <summary>日志框底色/描边按主题切换：半透明让壁纸透进来。</summary>
    private void ApplyLogChrome()
    {
        var light = (App.MainWindowInstance?.Content as FrameworkElement)?.ActualTheme == ElementTheme.Light;
        LogList.Background = light
            ? Solid(0x20FFFFFF) // 13% 白，避免日志框成为独立实底
            : Solid(0x40080B12); // 25% 深蓝黑，让壁纸透进来
        LogList.BorderBrush = light
            ? Solid(0x1A000000)
            : Solid(0x33FFFFFF);
    }

    private void Flush()
    {
        _flushPending = false;
        EnsureScroller(); // UI 线程：首次拿到 ListView 内部的 ScrollViewer 以跟踪滚动位置
        var added = 0;
        _updatingItems = true;
        try
        {
            while (_pending.TryDequeue(out var line))
            {
                _items.Add(new LogEntry(line.Msg, BrushOf(line.Level), line.Level));
                added++;
            }
            if (_items.Count > 2000)
            {
                for (int i = 0; i < 1000; i++) _items.RemoveAt(0);
            }
        }
        finally { _updatingItems = false; }
        if (added == 0) return;
        UpdateCount();
        RequestScrollToBottom();
    }

    private ScrollViewer? _listScroller;
    private bool _stickBottom = true;
    private bool _updatingItems;
    private bool _scrollQueued;
    private bool _scrollingToBottom;
    private bool _userManipulating;
    private bool _scrollbarDragging;
    private bool IsUserScrolling => _userManipulating || _scrollbarDragging;

    private void EnsureScroller()
    {
        if (_listScroller is not null) return;
        _listScroller = FindScroller(LogList);
        if (_listScroller is null) return;
        _listScroller.ViewChanged += OnLogViewChanged;
        _listScroller.DirectManipulationStarted += OnLogDirectManipulationStarted;
        _listScroller.DirectManipulationCompleted += OnLogDirectManipulationCompleted;
    }

    private void DetachScroller()
    {
        if (_listScroller is not null)
        {
            _listScroller.ViewChanged -= OnLogViewChanged;
            _listScroller.DirectManipulationStarted -= OnLogDirectManipulationStarted;
            _listScroller.DirectManipulationCompleted -= OnLogDirectManipulationCompleted;
            _listScroller = null;
        }
        _userManipulating = false;
        _scrollbarDragging = false;
    }

    private static bool IsAtBottom(ScrollViewer viewer, double tolerance = 0.5) =>
        viewer.ScrollableHeight <= tolerance || viewer.VerticalOffset >= viewer.ScrollableHeight - tolerance;

    private void OnLogViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_collapsed || _updatingItems || _scrollingToBottom || IsUserScrolling || sender is not ScrollViewer viewer) return;
        // ViewChanged 也会由虚拟化、裁剪旧日志和 ScrollIntoView 的延迟布局触发。
        // 不能把这些位置回跳当成人工上翻；只有实际输入处理器可以暂停跟随。
        if (!_stickBottom && IsAtBottom(viewer, 24)) _stickBottom = true;
        if (_stickBottom && !IsAtBottom(viewer)) RequestScrollToBottom();
    }

    private void OnLogLayoutUpdated(object? sender, object args)
    {
        if (!IsLoaded || _collapsed || !_stickBottom || _updatingItems || _scrollingToBottom || IsUserScrolling) return;
        EnsureScroller();
        if (_listScroller is not null && !IsAtBottom(_listScroller)) RequestScrollToBottom();
    }

    private void OnLogPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var properties = e.GetCurrentPoint(LogList).Properties;
        if (!properties.IsHorizontalMouseWheel && properties.MouseWheelDelta > 0) _stickBottom = false;
    }

    private void OnLogKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Up or VirtualKey.PageUp or VirtualKey.Home) _stickBottom = false;
        else if (e.Key == VirtualKey.End)
        {
            _stickBottom = true;
            RequestScrollToBottom();
        }
    }

    private void OnLogPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        for (var element = e.OriginalSource as DependencyObject; element is not null && element != LogList; element = VisualTreeHelper.GetParent(element))
        {
            if (element is not ScrollBar { Orientation: Orientation.Vertical }) continue;
            _scrollbarDragging = true;
            _stickBottom = false;
            break;
        }
    }

    private void OnLogPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrollbarDragging) return;
        // 延后读取位置，等 IsDeferredScrollingEnabled 的滚动条释放提交完成。
        _queue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_scrollbarDragging) return;
            _scrollbarDragging = false;
            _stickBottom = _listScroller is not null && IsAtBottom(_listScroller, 24);
            if (_stickBottom) RequestScrollToBottom();
        });
    }

    private void OnLogDirectManipulationStarted(object? sender, object args)
    {
        _userManipulating = true;
        _stickBottom = false;
    }

    private void OnLogDirectManipulationCompleted(object? sender, object args)
    {
        if (!_userManipulating) return;
        _userManipulating = false;
        _stickBottom = _listScroller is not null && IsAtBottom(_listScroller, 24);
        if (_stickBottom) RequestScrollToBottom();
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

    private void RequestScrollToBottom()
    {
        if (!IsLoaded || _collapsed || !_stickBottom || _items.Count == 0 || _scrollQueued || IsUserScrolling) return;
        _scrollQueued = true;
        if (!_queue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            try
            {
                if (!IsLoaded || _collapsed || !_stickBottom || _items.Count == 0 || IsUserScrolling) return;
                _scrollingToBottom = true;
                LogList.UpdateLayout();
                EnsureScroller();
                LogList.ScrollIntoView(_items[^1]);
                LogList.UpdateLayout();
                // ScrollIntoView 只保证末项可见；长日志还需滚到该项的实际底部。
                _listScroller?.ChangeView(null, _listScroller.ScrollableHeight, null, true);
            }
            catch { }
            finally
            {
                _scrollingToBottom = false;
                _scrollQueued = false;
            }
        })) _scrollQueued = false;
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
        void ClearOnUi()
        {
            _updatingItems = true;
            try { _items.Clear(); }
            finally { _updatingItems = false; }
            _userManipulating = false;
            _scrollbarDragging = false;
            _stickBottom = true;
            UpdateCount();
        }
        if (_queue.HasThreadAccess) ClearOnUi();
        else _queue.TryEnqueue(ClearOnUi);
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
        if (!collapsed) RequestScrollToBottom();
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
        _brush = brush;
        Level = level;
    }
}
