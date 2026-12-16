using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;

namespace RomExtractor.Services.Edl;

/// <summary>EDL 页面里的一个分区行（GPT 信息 + 匹配到的镜像文件 + 勾选状态）。</summary>
public sealed class EdlPartitionItem : INotifyPropertyChanged
{
    /// <summary>可选的 UI 线程 DispatcherQueue：EDL 刷写循环在后台线程改 FilePath/IsSelected，
    /// 而 x:Bind 的 PropertyChanged 不会自动跨线程调度（同 EdlPage 的 _queue.TryEnqueue 模式）。
    /// 创建点没传时保持 null（非 UI 场景/单元测试），PropertyChanged 直接触发。</summary>
    private DispatcherQueue? _uiQueue;

    public EdlPartitionItem(DispatcherQueue? uiQueue = null) => _uiQueue = uiQueue;

    /// <summary>UI 线程队列（setter 便于在页面统一注入，如 PopulateParts 里 it.UiQueue = _queue）。</summary>
    public DispatcherQueue? UiQueue { get => _uiQueue; set => _uiQueue = value; }

    public string Name { get; init; } = "";
    public int PhysicalPartition { get; init; }

    /// <summary>是否为 LUN 分组标题行（不是真正的分区）。</summary>
    public bool IsHeader { get; init; }
    public string HeaderText { get; init; } = "";
    public Microsoft.UI.Xaml.Visibility HeaderVisibility =>
        IsHeader ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public Microsoft.UI.Xaml.Visibility RowVisibility =>
        IsHeader ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
    public long FirstLba { get; init; }   // GPT 512B LBA
    public long LastLba { get; init; }
    public long SizeBytes { get; init; }
    public string TypeGuid { get; init; } = "";

    /// <summary>刷写用的起始扇区（XML 来源为厂商精确值；GPT 来源按扇区大小换算）。</summary>
    public long StartSector { get; init; }
    /// <summary>rawprogram 中的末尾相对地址原样交给写入工具。</summary>
    public string? StartSectorExpression { get; init; }
    public string StartSectorArgument => StartSectorExpression ?? StartSector.ToString(CultureInfo.InvariantCulture);
    public long FileSectorOffset { get; init; }
    /// <summary>刷写用的扇区数。</summary>
    public long NumSectors { get; init; }
    /// <summary>刷写用的扇区大小。</summary>
    public int FlashSectorSize { get; init; } = 4096;
    /// <summary>来源：xml / gpt。</summary>
    public string Source { get; init; } = "";

    private string? _filePath;
    public string? FilePath
    {
        get => _filePath;
        set
        {
            if (_filePath == value) return;
            _filePath = value;
            OnPropertyChanged(nameof(FilePath));
            OnPropertyChanged(nameof(FileName));
            OnPropertyChanged(nameof(FileSizeText));
            OnPropertyChanged(nameof(HasFile));
        }
    }
    public bool HasFile => !string.IsNullOrEmpty(_filePath) && File.Exists(_filePath);
    public string FileName => string.IsNullOrEmpty(_filePath) ? "(无镜像)" : Path.GetFileName(_filePath);
    public string FileSizeText
    {
        get
        {
            if (!HasFile) return "";
            try { return Fmt(new FileInfo(_filePath!).Length); }
            catch { return ""; }
        }
    }

    private bool _selected;
    public bool IsSelected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RowBackground));
        }
    }

    /// <summary>选中时整行高亮（半透明强调色），让勾选状态更明显。刷子静态缓存——
    /// 上百行的列表勾选时频繁触发，每次新建刷子纯属浪费（主题切换后沿用旧色，可忽略）。</summary>
    public Microsoft.UI.Xaml.Media.Brush RowBackground
    {
        get
        {
            if (!IsSelected || IsHeader) return TransparentBrush;
            if (_accentBrush is null)
            {
                try
                {
                    var c = (Windows.UI.Color)Microsoft.UI.Xaml.Application.Current.Resources["SystemAccentColor"];
                    _accentBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(48, c.R, c.G, c.B));
                }
                catch { return TransparentBrush; }
            }
            return _accentBrush;
        }
    }

    private static Microsoft.UI.Xaml.Media.Brush? _accentBrush;

    private static readonly Microsoft.UI.Xaml.Media.Brush TransparentBrush =
        new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);

    public string LunText => PhysicalPartition.ToString();
    public string SizeText => Fmt(SizeBytes);
    public string LbaText => $"{FirstLba} – {LastLba}";

    public static string Fmt(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / 1073741824.0:0.##} GB" :
        bytes >= 1L << 20 ? $"{bytes / 1048576.0:0.##} MB" :
        $"{bytes / 1024.0:0.##} KB";

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>触发 PropertyChanged：刷写循环在后台线程改 FilePath 等绑定属性，
    /// x:Bind 不跨线程调度——有 UI 队列就投递回 UI 线程再触发（已有线程访问权则直接执行），
    /// 没有队列（非 UI 场景/单元测试）直接触发，行为与旧版一致。</summary>
    private void OnPropertyChanged([CallerMemberName] string? n = null)
    {
        var args = new PropertyChangedEventArgs(n);
        var q = _uiQueue;
        if (q is null || q.HasThreadAccess)
        {
            PropertyChanged?.Invoke(this, args);
            return;
        }
        if (!q.TryEnqueue(() => PropertyChanged?.Invoke(this, args)))
            PropertyChanged?.Invoke(this, args); // 队列关闭/入队失败兜底：至少别丢通知
    }
}
