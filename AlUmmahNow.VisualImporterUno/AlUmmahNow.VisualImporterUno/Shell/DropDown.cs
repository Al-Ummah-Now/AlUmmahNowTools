using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// A drop-down's list reads in the direction of its box. Uno opens the list in a popup outside the page, which doesn't take the
/// page's direction: in Arabic its lines stood at the left. Set for every ComboBox by the style in Tools.Styles.xaml.
/// </summary>
public static class DropDown
{
    public static readonly DependencyProperty ReadsAsPageProperty = DependencyProperty.RegisterAttached(
        "ReadsAsPage", typeof(bool), typeof(DropDown), new PropertyMetadata(false, Changed));

    public static bool GetReadsAsPage(DependencyObject element) => (bool)element.GetValue(ReadsAsPageProperty);
    public static void SetReadsAsPage(DependencyObject element, bool value) => element.SetValue(ReadsAsPageProperty, value);

    private static void Changed(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not ComboBox box) return;
        box.Loaded -= Turn;
        box.DropDownOpened -= TurnOpened;
        if (e.NewValue is not true) return;
        // Before a line is drawn; a box in a folded part of a page has its parts only once it is opened
        box.Loaded += Turn;
        box.DropDownOpened += TurnOpened;
    }

    private static void Turn(object sender, RoutedEventArgs e) => Turn((ComboBox)sender);
    private static void TurnOpened(object? sender, object e) => Turn((ComboBox)sender!);

    private static void Turn(ComboBox box)
    {
        if (List(box)?.Child is FrameworkElement list && list.FlowDirection != box.FlowDirection) list.FlowDirection = box.FlowDirection;
    }

    private static Popup? List(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as Popup ?? List(child)) is { } found) return found;
        }
        return null;
    }
}
