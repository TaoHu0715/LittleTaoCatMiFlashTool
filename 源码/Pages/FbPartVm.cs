using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace RomExtractor.Pages;

public class FbPartVm : INotifyPropertyChanged
{
    private bool _isSelected;
    private string _label = "";
    private string _sizeText = "";
    private string _filePath = "";

    public string Name { get; set; } = "";

    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; Notify(); } }
    }

    public string Label
    {
        get => _label;
        set { if (_label != value) { _label = value; Notify(); } }
    }

    public long SizeBytes { get; set; }

    public string SizeText
    {
        get => _sizeText;
        set { if (_sizeText != value) { _sizeText = value; Notify(); } }
    }

    public string FilePath
    {
        get => _filePath;
        set { if (_filePath != value) { _filePath = value; Notify(); } }
    }

    public string Display => SizeText.Length > 0
        ? $"{Name}  ·  {SizeText}"
        : (Label.Length > 0 && Label != Name ? $"{Name}  ·  {Label}" : Name);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify([CallerMemberName] string name = "")
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
