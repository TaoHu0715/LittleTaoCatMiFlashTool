using Microsoft.UI.Xaml.Data;

namespace RomExtractor.Converters;

/// <summary>宽度除以 2（用于双列网格每列宽度）。</summary>
public class HalfWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is double d ? (d - 8) / 2.0 : 320.0;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
