using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>A link to a place in the app: <c>&lt;shell:AppLinkButton Opens="Settings/EncodingCard" TextKey="Choice_Change" /&gt;</c>.</summary>
public sealed partial class AppLinkButton : HyperlinkButton
{
    private string _textKey = "";

    public AppLinkButton()
    {
        Style = (Style)Application.Current.Resources["ToolsLinkButton"];
        Click += (_, _) => AppLink.Parse(Opens).Open();
    }

    /// <summary>An <see cref="AppLink"/></summary>
    public string Opens { get; set; } = "";

    public string TextKey
    {
        get => _textKey;
        set
        {
            _textKey = value;
            var text = Loc.Get(value);
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetName(this, text);
        }
    }
}

/// <summary>What is chosen in Settings, in one line, with the link that opens its card there.</summary>
public sealed partial class ChoiceLine : UserControl
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(ChoiceLine), new PropertyMetadata("", (d, _) => ((ChoiceLine)d).ShowText()));

    private readonly TextBlock _text = new() { Style = (Style)Application.Current.Resources["ToolsBody"], VerticalAlignment = VerticalAlignment.Center };
    private readonly AppLinkButton _link = new() { TextKey = "Choice_Change", VerticalAlignment = VerticalAlignment.Center };

    public ChoiceLine()
    {
        IsTabStop = false;
        Content = new WrapRow { Spacing = 12, Children = { _text, _link } };
    }

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    /// <summary>The card in Settings: an <see cref="AppLink"/></summary>
    public string Opens { get => _link.Opens; set => _link.Opens = value; }

    private void ShowText()
    {
        _text.Text = Loc.KeepLastWords(Text);
        // The links of a page are told apart by what they change
        AutomationProperties.SetName(_link, Loc.Get("Choice_Change") + ". " + Text);
    }
}
