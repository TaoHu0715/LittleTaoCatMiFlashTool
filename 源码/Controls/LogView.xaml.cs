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
    private bool _collapsed;

    public LogView()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        LogList.ItemsSource = _items;
        _items.CollectionChanged += OnItemsChanged;
        ToolTipService.SetToolTip(LogToggle, "折叠日志");
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && _items.Count > 0)
        {
            LogList.ScrollIntoView(_items[^1]);
        }
    }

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

    public void Log(string level, string message)
    {
        _queue.TryEnqueue(() =>
        {
            var brush = level switch
            {
                "ok" => ResolveBrush("SystemFillColorSuccessBrush", Microsoft.UI.Colors.SeaGreen),
                "err" => ResolveBrush("SystemFillColorCriticalBrush", Microsoft.UI.Colors.IndianRed),
                "warn" => ResolveBrush("SystemFillColorCautionBrush", Microsoft.UI.Colors.DarkOrange),
                _ => ResolveBrush("TextFillColorSecondaryBrush", Microsoft.UI.Colors.SlateGray)
            };
            _items.Add(new LogEntry(message, brush));
            if (_items.Count > 2000)
            {
                for (int i = 0; i < 1000; i++) _items.RemoveAt(0);
            }
            UpdateCount();
        });
    }

    public void Clear()
    {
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
