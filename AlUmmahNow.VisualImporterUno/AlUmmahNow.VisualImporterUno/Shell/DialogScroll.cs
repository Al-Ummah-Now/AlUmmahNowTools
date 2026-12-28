using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// Content that can scroll with the bar beside it, never over it. A ScrollViewer draws its bar on top of the content, at the end
/// side (the left in Arabic). In a dialog the bar goes into the dialog's own padding: the content keeps its place and its width
/// between the title and the buttons, whether it scrolls or not, and has room for the outline of what has the keyboard.
/// </summary>
internal static class DialogScroll
{
    /// <summary>The bar at its widest, with the pointer over it (Uno's ScrollViewer template).</summary>
    internal const double Bar = 16;

    /// <summary>From the content's edge to the dialog's: ContentDialogPadding. The bar, and what is left beside it.</summary>
    internal const double Room = 24;

    /// <summary>Outlines are drawn around a control, and a ScrollViewer cuts at its own edge.</summary>
    private const double Outline = 4;

    /// <summary>The one scrolling area of a dialog.</summary>
    public static ScrollViewer Of(FrameworkElement content)
    {
        content.Margin = new Thickness(Outline, Outline, Room, Outline);
        return new ScrollViewer
        {
            Content = content,
            Margin = new Thickness(-Outline, -Outline, -Room, -Outline),
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
    }

    /// <summary>A dialog whose content is not in a scrolling area yet: in a short window it scrolls, and the title and buttons stay.</summary>
    public static void Put(ContentDialog dialog)
    {
        if (dialog.Content is not FrameworkElement content || content is ScrollViewer) return;
        dialog.Content = null;
        dialog.Content = Of(content);
    }
}
