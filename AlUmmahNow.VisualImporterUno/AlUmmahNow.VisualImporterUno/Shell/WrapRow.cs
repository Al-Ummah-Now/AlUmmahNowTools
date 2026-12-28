using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// A row of buttons or short texts, each as wide as its words, that goes on in a next row where the width ends. Hidden ones take no place.
/// Right-to-left mirrors the order through the usual FlowDirection.
/// </summary>
public sealed partial class WrapRow : Panel
{
    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(WrapRow), new PropertyMetadata(8d, (row, _) => ((WrapRow)row).InvalidateMeasure()));

    /// <summary>Between the buttons of a row, and between the rows</summary>
    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    /// <summary>A mark between two others (·), which is not shown where a row starts or ends.</summary>
    public static readonly DependencyProperty IsBetweenProperty = DependencyProperty.RegisterAttached("IsBetween", typeof(bool), typeof(WrapRow), new PropertyMetadata(false));

    public static bool GetIsBetween(DependencyObject element) => (bool)element.GetValue(IsBetweenProperty);
    public static void SetIsBetween(DependencyObject element, bool value) => element.SetValue(IsBetweenProperty, value);

    private const double LeastRest = 160;

    /// <summary>The last control, which takes what its row has left, or a row of its own when that is too little.</summary>
    public UIElement? Rest { get; set; }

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
        double y = 0, widest = 0;
        foreach (var row in Rows(width))
        {
            double x = 0;
            var height = row.Max(c => c.DesiredSize.Height);
            foreach (var child in row)
            {
                var size = SizeOf(child, width);
                // A label beside a taller box stands in the middle of the row
                var top = child is FrameworkElement { VerticalAlignment: VerticalAlignment.Center } ? (height - size.Height) / 2 : 0;
                if (arrange) child.Arrange(new Rect(x, y + top, child == Rest ? Math.Max(0, width - x) : size.Width, size.Height));
                widest = Math.Max(widest, x + size.Width);
                x += size.Width + Spacing;
            }
            y += height + Spacing;
        }
        return new Size(widest, Math.Max(0, y - Spacing));
    }

    private Size SizeOf(UIElement child, double width) =>
        child == Rest ? new Size(Math.Min(width, Math.Max(LeastRest, child.DesiredSize.Width)), child.DesiredSize.Height) : child.DesiredSize;

    private List<List<UIElement>> Rows(double width)
    {
        var rows = new List<List<UIElement>>();
        double x = 0;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            var needs = SizeOf(child, width).Width;
            // Half a pixel of rounding never breaks a row that fits
            if (rows.Count == 0 || (x > 0 && x + needs > width + 0.5))
            {
                rows.Add([]);
                x = 0;
            }
            rows[^1].Add(child);
            x += needs + Spacing;
        }
        // A dot between two texts goes when they are not in one row
        foreach (var row in rows)
        {
            while (row.Count > 1 && GetIsBetween(row[0])) Hide(row, 0);
            while (row.Count > 1 && GetIsBetween(row[^1])) Hide(row, row.Count - 1);
            foreach (var child in row) if (GetIsBetween(child)) child.Opacity = 1;
        }
        return rows;

        static void Hide(List<UIElement> row, int at)
        {
            row[at].Opacity = 0;
            row.RemoveAt(at);
        }
    }
}
