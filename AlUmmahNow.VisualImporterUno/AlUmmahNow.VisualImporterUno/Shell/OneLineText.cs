using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// A name on one line. Where it does not fit it ends with "…" and the whole is in a tooltip: Uno's Skia text knows no
/// TextTrimming and cut it in the middle of a letter. It reads in its own direction, so the "…" is where the name goes on.
/// </summary>
public sealed partial class OneLineText : Panel
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(OneLineText), new PropertyMetadata("", (d, _) => ((OneLineText)d).Renew()));

    public static readonly DependencyProperty TextStyleProperty =
        DependencyProperty.Register(nameof(TextStyle), typeof(Style), typeof(OneLineText), new PropertyMetadata(null, (d, _) => ((OneLineText)d).Renew()));

    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(OneLineText), new PropertyMetadata(null, (d, _) => ((OneLineText)d).Renew()));

    public static readonly DependencyProperty LeftToRightProperty =
        DependencyProperty.Register(nameof(LeftToRight), typeof(bool), typeof(OneLineText), new PropertyMetadata(false, (d, _) => ((OneLineText)d).Renew()));

    private readonly TextBlock _shown = new();
    // Measures the text without changing the one that is shown, which would ask for another layout each time
    private readonly TextBlock _measure = new();

    public OneLineText() => Children.Add(_shown);

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public Style? TextStyle { get => (Style?)GetValue(TextStyleProperty); set => SetValue(TextStyleProperty, value); }
    public Brush? Foreground { get => (Brush?)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <summary>A file name reads left to right, whatever its letters.</summary>
    public bool LeftToRight { get => (bool)GetValue(LeftToRightProperty); set => SetValue(LeftToRightProperty, value); }

    private void Renew()
    {
        if (TextStyle is not null) _shown.Style = TextStyle;
        if (Foreground is not null) _shown.Foreground = Foreground;
        _shown.TextWrapping = _measure.TextWrapping = TextWrapping.NoWrap;
        var arabic = (Text ?? "").FirstOrDefault(char.IsLetter) is >= '\u0600' and <= '\u06FF';
        _shown.FlowDirection = arabic && !LeftToRight ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        AutomationProperties.SetName(_shown, Text ?? "");
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var text = Text ?? "";
        var fits = Fit(text, availableSize.Width, WidthOf);
        if (_shown.Text != fits)
        {
            _shown.Text = fits;
            ToolTipService.SetToolTip(this, fits == text ? null : text);
        }
        _shown.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        return new Size(Math.Min(_shown.DesiredSize.Width, availableSize.Width), _shown.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // At the start of the line: the right in the Arabic window
        _shown.Arrange(new Rect(0, 0, Math.Min(_shown.DesiredSize.Width, finalSize.Width), finalSize.Height));
        return finalSize;
    }

    private double WidthOf(string text)
    {
        (_measure.FontFamily, _measure.FontSize, _measure.FontWeight, _measure.CharacterSpacing) = (_shown.FontFamily, _shown.FontSize, _shown.FontWeight, _shown.CharacterSpacing);
        _measure.FlowDirection = _shown.FlowDirection;
        _measure.Text = text;
        _measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return _measure.DesiredSize.Width;
    }

    /// <summary>The text, or as much of it as there is room for and "…"; never half a character.</summary>
    internal static string Fit(string text, double room, Func<string, double> width)
    {
        if (text.Length == 0 || double.IsInfinity(room) || width(text) <= room + 0.5) return text;
        var starts = StringInfo.ParseCombiningCharacters(text);
        var (fits, over) = (0, starts.Length);
        while (over - fits > 1)
        {
            var middle = (fits + over) / 2;
            if (width(text[..starts[middle]].TrimEnd() + "…") <= room) fits = middle;
            else over = middle;
        }
        return text[..starts[fits]].TrimEnd() + "…";
    }
}
