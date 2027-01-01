using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>Frames of an open drop-down list, demo only: <c>TOOLS_DEMO_DROPDOWN=2</c> opens the page's second, counted from its top.</summary>
internal static class DemoDropDown
{
    public static async void Start(DependencyObject root)
    {
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO") != "1" || !int.TryParse(Environment.GetEnvironmentVariable("TOOLS_DEMO_DROPDOWN"), out var number)) return;
        // The window has its size by then, and the page its rows
        await Task.Delay(1500);
        if (Boxes(root).Where(box => box is { ActualWidth: > 0, IsEnabled: true }).ElementAtOrDefault(number - 1) is not { } asked) return;
        asked.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.3 });
        await Task.Delay(500);
        asked.IsDropDownOpen = true;
    }

    private static IEnumerable<ComboBox> Boxes(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ComboBox box) yield return box;
            else foreach (var deeper in Boxes(child)) yield return deeper;
        }
    }
}
