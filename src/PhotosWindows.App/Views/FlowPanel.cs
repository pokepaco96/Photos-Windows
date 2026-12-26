using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace PhotosWindows.App.Views;

/// <summary>A row of buttons that goes on below when it does not fit: with the window small, or in Spanish, the last ones were cut.</summary>
public sealed partial class FlowPanel : Panel
{
    /// <summary>Between buttons, and between rows.</summary>
    public double Spacing { get; set; } = 8;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        return Place(availableSize.Width, arrange: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Place(finalSize.Width, arrange: true);
        return finalSize;
    }

    private Size Place(double width, bool arrange)
    {
        double x = 0, y = 0, row = 0, widest = 0;
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            if (size.Width <= 0) continue; // a hidden button leaves no gap
            if (x > 0 && x + size.Width > width + 0.5) (x, y, row) = (0, y + row + Spacing, 0);
            if (arrange) child.Arrange(new Rect(x, y, size.Width, size.Height));
            widest = Math.Max(widest, x + size.Width);
            x += size.Width + Spacing;
            row = Math.Max(row, size.Height);
        }

        return new Size(widest, y + row);
    }
}
