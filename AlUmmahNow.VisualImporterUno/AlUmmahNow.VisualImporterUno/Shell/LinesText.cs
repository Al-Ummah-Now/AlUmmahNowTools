using AlUmmahNow.VisualImporterUno.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// Text of several lines, one TextBlock per line. Uno 6.5's Skia text draws a missing-glyph box where an Arabic line ends at
/// a line break (#148), so text joined with "\n" (a sentence, then a file name or the system's words on their own line) never
/// goes into one TextBlock. Each line takes its own direction as <see cref="ShownLine"/> does: a line of Latin words on an
/// Arabic page reads left to right from the start edge.
/// </summary>
public sealed partial class LinesText : StackPanel
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(LinesText), new PropertyMetadata("", (d, _) => ((LinesText)d).Rebuild()));

    public static readonly DependencyProperty TextStyleProperty =
        DependencyProperty.Register(nameof(TextStyle), typeof(Style), typeof(LinesText), new PropertyMetadata(null, (d, _) => ((LinesText)d).Rebuild()));

    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(LinesText), new PropertyMetadata(null, (d, _) => ((LinesText)d).Rebuild()));

    public static readonly DependencyProperty IsTextSelectionEnabledProperty =
        DependencyProperty.Register(nameof(IsTextSelectionEnabled), typeof(bool), typeof(LinesText), new PropertyMetadata(false, (d, _) => ((LinesText)d).Rebuild()));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public Style? TextStyle { get => (Style?)GetValue(TextStyleProperty); set => SetValue(TextStyleProperty, value); }
    public Brush? Foreground { get => (Brush?)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <summary>Each line can be selected and copied (an address, a reference, the system's words).</summary>
    public bool IsTextSelectionEnabled { get => (bool)GetValue(IsTextSelectionEnabledProperty); set => SetValue(IsTextSelectionEnabledProperty, value); }

    private void Rebuild()
    {
        Children.Clear();
        foreach (var line in ShownLine.Of(Text ?? ""))
        {
            var block = new TextBlock { Text = line.Text, TextWrapping = TextWrapping.Wrap, FlowDirection = line.Direction, HorizontalAlignment = line.Align, IsTextSelectionEnabled = IsTextSelectionEnabled };
            if (TextStyle is not null) block.Style = TextStyle;
            if (Foreground is not null) block.Foreground = Foreground;
            Children.Add(block);
        }
    }
}
