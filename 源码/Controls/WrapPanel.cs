using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace RomExtractor.Controls;

/// <summary>
/// 横向排布、放不下自动换行的简易面板（WinUI 没有内置 WrapPanel）。
/// 用于 Logcat 的应用选中 chips：横向 StackPanel 装不下时会溢出窗口右缘。
/// </summary>
public class WrapPanel : Panel
{
    public static readonly DependencyProperty ItemSpacingProperty =
        DependencyProperty.Register(nameof(ItemSpacing), typeof(double), typeof(WrapPanel), new PropertyMetadata(4.0));
    public static readonly DependencyProperty LineSpacingProperty =
        DependencyProperty.Register(nameof(LineSpacing), typeof(double), typeof(WrapPanel), new PropertyMetadata(4.0));

    /// <summary>同排相邻子项的水平间距。</summary>
    public double ItemSpacing { get => (double)GetValue(ItemSpacingProperty); set => SetValue(ItemSpacingProperty, value); }

    /// <summary>排与排之间的垂直间距。</summary>
    public double LineSpacing { get => (double)GetValue(LineSpacingProperty); set => SetValue(LineSpacingProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxW = double.IsInfinity(availableSize.Width) ? double.MaxValue : availableSize.Width;
        double x = 0, y = 0, lineH = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(maxW, double.PositiveInfinity));
            var w = child.DesiredSize.Width;
            var h = child.DesiredSize.Height;
            if (x > 0 && x + w > maxW) { x = 0; y += lineH + LineSpacing; lineH = 0; }
            x += w + ItemSpacing;
            lineH = Math.Max(lineH, h);
        }
        return new Size(maxW, y + lineH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0, y = 0, lineH = 0;
        foreach (var child in Children)
        {
            var w = child.DesiredSize.Width;
            var h = child.DesiredSize.Height;
            if (x > 0 && x + w > finalSize.Width) { x = 0; y += lineH + LineSpacing; lineH = 0; }
            child.Arrange(new Rect(x, y, w, h));
            x += w + ItemSpacing;
            lineH = Math.Max(lineH, h);
        }
        return finalSize;
    }
}
