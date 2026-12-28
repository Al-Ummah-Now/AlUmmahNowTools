using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// In a grid narrower than <c>Narrow.Below</c>, the children with <c>Narrow.Under</c> go in the next row, from that column to the
/// end: a button beside a name goes under it instead of squeezing the name to a word per line. The grid declares both rows.
/// </summary>
public static class Narrow
{
    public static readonly DependencyProperty BelowProperty = DependencyProperty.RegisterAttached("Below", typeof(double), typeof(Narrow), new PropertyMetadata(0d, OnBelow));

    public static readonly DependencyProperty UnderProperty = DependencyProperty.RegisterAttached("Under", typeof(int), typeof(Narrow), new PropertyMetadata(-1));

    /// <summary>The child's column while there is room, kept while it is under.</summary>
    private static readonly DependencyProperty BesideProperty = DependencyProperty.RegisterAttached("Beside", typeof(int), typeof(Narrow), new PropertyMetadata(-1));

    public static double GetBelow(DependencyObject element) => (double)element.GetValue(BelowProperty);
    public static void SetBelow(DependencyObject element, double value) => element.SetValue(BelowProperty, value);

    public static int GetUnder(DependencyObject element) => (int)element.GetValue(UnderProperty);
    public static void SetUnder(DependencyObject element, int value) => element.SetValue(UnderProperty, value);

    private static void OnBelow(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not Grid grid) return;
        grid.SizeChanged -= OnSize;
        grid.SizeChanged += OnSize;
    }

    private static void OnSize(object sender, SizeChangedEventArgs e)
    {
        var grid = (Grid)sender;
        var under = e.NewSize.Width < GetBelow(grid);
        // Only then: an empty row would keep its spacing
        grid.RowSpacing = under ? 8 : 0;
        foreach (var child in grid.Children.OfType<FrameworkElement>())
        {
            var column = GetUnder(child);
            if (column < 0) continue;
            var beside = (int)child.GetValue(BesideProperty);
            if (under == beside >= 0) continue;
            child.SetValue(BesideProperty, under ? Grid.GetColumn(child) : -1);
            Grid.SetRow(child, under ? 1 : 0);
            Grid.SetColumn(child, under ? column : beside);
            Grid.SetColumnSpan(child, under ? Math.Max(1, grid.ColumnDefinitions.Count - column) : 1);
        }
    }
}
