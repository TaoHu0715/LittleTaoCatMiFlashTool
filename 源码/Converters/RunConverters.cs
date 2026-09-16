using Microsoft.UI;
using Microsoft.UI.Xaml.Data;
using Windows.UI;

namespace RomExtractor.Converters;

/// <summary>根据运行状态返回圆圈背景色（用于列表卡片左侧图标）。</summary>
public partial class RunStatusColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is Services.GhRun run)
        {
            return run.Conclusion switch
            {
                "success" => Colors.ForestGreen,
                "failure" or "cancelled" => Colors.IndianRed,
                _ => run.Status switch
                {
                    "in_progress" => Colors.DodgerBlue,
                    "queued" or "waiting" => Colors.Gray,
                    _ => Colors.DimGray
                }
            };
        }
        return Colors.DimGray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}

/// <summary>根据运行状态返回圆圈内图标文字（✅ / ⚠ / ⏳ / 📋）。</summary>
public partial class RunStatusIconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is Services.GhRun run)
        {
            return run.Conclusion switch
            {
                "success" => "✓",
                "failure" or "cancelled" => "✗",
                _ => run.Status switch
                {
                    "in_progress" => "…",
                    "queued" or "waiting" => "⏳",
                    _ => "—"
                }
            };
        }
        return "—";
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}

/// <summary>格式化创建时间（只显示日期 MM-dd HH:mm）。</summary>
public partial class RunDateConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is DateTime dt)
            return dt.ToLocalTime().ToString("MM-dd HH:mm");
        return value?.ToString() ?? "";
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}
