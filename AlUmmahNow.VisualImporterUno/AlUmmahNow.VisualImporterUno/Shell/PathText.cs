using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// A folder or file path that reads left to right on English and Arabic pages alike. A long one goes on under itself, and can be selected.
/// </summary>
/// <remarks>
/// The text has its own left-to-right direction: in the page's, the "/" that starts "/Volumes/Media" would stand after the path on an Arabic page.
/// </remarks>
public sealed partial class PathText : Grid
{
    public static readonly DependencyProperty PathProperty =
        DependencyProperty.Register(nameof(Path), typeof(string), typeof(PathText), new PropertyMetadata(null, (d, _) => ((PathText)d).Update()));

    private readonly TextBlock _text = new() { FlowDirection = FlowDirection.LeftToRight };

    public PathText()
    {
        FlowDirection = FlowDirection.LeftToRight;
        HorizontalAlignment = HorizontalAlignment.Left;
        if (Application.Current.Resources.TryGetValue("ToolsMuted", out var style) && style is Style muted) _text.Style = muted;
        Wrap();
        Children.Add(_text);
    }

    /// <summary>Set again after each style, whose own wrapping must not undo it.</summary>
    private void Wrap()
    {
        _text.TextWrapping = TextWrapping.Wrap;
        _text.IsTextSelectionEnabled = true;
    }

    /// <summary>The text's style, by its key; <c>ToolsMuted</c> unless given.</summary>
    public string TextStyle
    {
        get => _textStyle;
        set
        {
            _textStyle = value;
            if (!Application.Current.Resources.TryGetValue(value, out var style) || style is not Style given) return;
            _text.Style = given;
            Wrap();
        }
    }

    private string _textStyle = "ToolsMuted";

    public string? Path
    {
        get => (string?)GetValue(PathProperty);
        set => SetValue(PathProperty, value);
    }

    private void Update() => _text.Text = Path ?? string.Empty;
}
