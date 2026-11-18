using System.Runtime.CompilerServices;
using RomExtractor.ViewModels;

namespace RomExtractor.Pages;

public class FbPartVm : ViewModelBase
{
    private bool _isSelected;
    private string _label = "";
    private string _sizeText = "";
    private string _filePath = "";

    public string Name { get; set; } = "";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public string Label
    {
        get => _label;
        set
        {
            if (SetProperty(ref _label, value))
                OnPropertyChanged(nameof(Display));
        }
    }

    public long SizeBytes { get; set; }

    public string SizeText
    {
        get => _sizeText;
        set
        {
            if (SetProperty(ref _sizeText, value))
                OnPropertyChanged(nameof(Display));
        }
    }

    public string FilePath
    {
        get => _filePath;
        set => SetProperty(ref _filePath, value);
    }

    /// <summary>这个镜像是用户手动选的（自动匹配时不覆盖）。</summary>
    public bool ManualFile { get; set; }

    public string Display => SizeText.Length > 0
        ? $"{Name}  ·  {SizeText}"
        : (Label.Length > 0 && Label != Name ? $"{Name}  ·  {Label}" : Name);
}
