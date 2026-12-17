using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace OpticalBench.App.Controls;

/// <summary>极简自动换行面板：用于 BOM 型号 chip 排列（不引入 Toolkit 依赖）。</summary>
public sealed class WrapPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        double x = 0, y = 0, lineH = 0;
        bool wrap = !double.IsInfinity(availableSize.Width) && availableSize.Width > 0;
        foreach (UIElement child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var s = child.DesiredSize;
            if (wrap && x > 0 && x + s.Width > availableSize.Width)
            {
                x = 0;
                y += lineH;
                lineH = 0;
            }
            x += s.Width;
            lineH = Math.Max(lineH, s.Height);
        }
        double w = wrap ? availableSize.Width : x;
        return new Size(w, y + lineH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0, y = 0, lineH = 0;
        foreach (UIElement child in Children)
        {
            var s = child.DesiredSize;
            if (x > 0 && x + s.Width > finalSize.Width && finalSize.Width > 0)
            {
                x = 0;
                y += lineH;
                lineH = 0;
            }
            child.Arrange(new Windows.Foundation.Rect(x, y, s.Width, s.Height));
            x += s.Width;
            lineH = Math.Max(lineH, s.Height);
        }
        return new Size(finalSize.Width, y + lineH);
    }
}
