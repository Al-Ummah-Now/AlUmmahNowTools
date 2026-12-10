using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>Keeps a multiline message in one selectable TextBlock. A separate LineBreak prevents
/// Uno Skia from shaping the newline as a missing glyph at the visual end of an Arabic run.</summary>
public static class SelectableLines
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(SelectableLines), new PropertyMetadata("", OnTextChanged));

    public static string GetText(TextBlock block) => (string)block.GetValue(TextProperty);
    public static void SetText(TextBlock block, string value) => block.SetValue(TextProperty, value);

    private static void OnTextChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var block = (TextBlock)sender;
        block.Inlines.Clear();
        WriteInlines((string?)args.NewValue ?? "",
            text => block.Inlines.Add(new Run { Text = text }),
            () => block.Inlines.Add(new LineBreak()));
    }

    internal static void WriteInlines(string text, Action<string> addRun, Action addBreak)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) addBreak();
            if (lines[i].Length > 0) addRun(lines[i]);
        }
    }
}
