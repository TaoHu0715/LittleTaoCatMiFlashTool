using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace RomExtractor.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is bool b)
        {
            var invert = parameter?.ToString() == "Inverse";
            return invert ? (b ? Visibility.Collapsed : Visibility.Visible) : (b ? Visibility.Visible : Visibility.Collapsed);
        }
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        if (value is Visibility v)
        {
            var invert = parameter?.ToString() == "Inverse";
            return invert ? (v == Visibility.Collapsed) : (v == Visibility.Visible);
        }
        return false;
    }
}
