using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Missum.App.Controls;

/// <summary>Places its children side by side and goes on in the next line when one is full.</summary>
internal sealed partial class NativeThumbnailRow : Panel
{
    internal const double Gap = 8;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return Place(availableSize.Width, null);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Place(finalSize.Width, static (child, place) => child.Arrange(place));
        return finalSize;
    }

    private Size Place(double width, Action<UIElement, Rect>? arrange)
    {
        double x = 0, y = 0, height = 0, widest = 0;
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width + .5)
            {
                y += height + Gap;
                x = height = 0;
            }
            arrange?.Invoke(child, new Rect(x, y, size.Width, size.Height));
            x += size.Width + Gap;
            widest = Math.Max(widest, x - Gap);
            height = Math.Max(height, size.Height);
        }
        return new Size(widest, y + height);
    }
}
