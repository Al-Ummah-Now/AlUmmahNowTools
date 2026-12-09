using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>Gives a text box an alignment of its own and lays it out again (Tools #153).</summary>
internal static class BoxAlignment
{
    /// <summary>
    /// The assignments that leave a box with its own <paramref name="wanted"/> alignment. Uno lays a box out again only when
    /// the value changes, and by then it has laid the box out once. A box with no alignment of its own is aligned by its
    /// text (a Latin name to the left), and its default, Left, is the same value as Start, so setting Start alone changes
    /// nothing and the box stays as it was. Another value first, then the wanted one, makes the change.
    /// </summary>
    internal static IReadOnlyList<TextAlignment> Steps(TextAlignment? local, TextAlignment current, TextAlignment wanted)
    {
        if (local == wanted) return [];
        return current == wanted ? [wanted == TextAlignment.Right ? TextAlignment.Left : TextAlignment.Right, wanted] : [wanted];
    }

    public static void Set(TextBox box, TextAlignment wanted)
    {
        var local = box.ReadLocalValue(TextBox.TextAlignmentProperty) is TextAlignment set ? set : (TextAlignment?)null;
        foreach (var step in Steps(local, box.TextAlignment, wanted)) box.TextAlignment = step;
    }
}
