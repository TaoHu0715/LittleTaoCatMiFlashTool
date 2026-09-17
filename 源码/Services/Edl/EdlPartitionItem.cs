using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace RomExtractor.Services.Edl;

/// <summary>EDL 页面里的一个分区行（GPT 信息 + 匹配到的镜像文件 + 勾选状态）。</summary>
public sealed class EdlPartitionItem : INotifyPropertyChanged
{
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
    private void OnPropertyChanged([CallerMemberName] string? n = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
