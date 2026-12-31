using AlUmmahNow.VisualImporterUno.Guide;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>The small round question mark that opens the guide where it explains this.</summary>
public sealed partial class HelpButton : Button
{
    private string _topic = "";

    public HelpButton()
    {
        Style = (Style)Application.Current.Resources["ToolsHelpButton"];
        Content = new FontIcon { Glyph = "\uE9CE", FontSize = 16 };
        Click += (_, _) => new AppLink(AppLink.Guide, Topic).Open();
    }

    /// <summary>The part of the guide: "encoding", "encoding:here" or "in:settings"</summary>
    public string Topic
    {
        get => _topic;
        set
        {
            _topic = value;
            var book = GuideBook.Current;
            var about = value.StartsWith(GuideView.SectionPrefix, StringComparison.Ordinal)
                ? book.Sections.FirstOrDefault(s => s.Id == value[GuideView.SectionPrefix.Length..])?.Title
                : book.Find(value.Split(':')[0])?.Title;
            // Told apart by what they explain
            var name = Loc.Format("Guide_HelpAbout", book.Text(about, Loc.IsArabic));
            AutomationProperties.SetName(this, name);
            ToolTipService.SetToolTip(this, new ToolTip { Content = Loc.PopupLine(name), FlowDirection = FlowDirection.LeftToRight });
        }
    }
}

/// <summary>The title of a card with its <see cref="HelpButton"/>: <c>&lt;shell:HelpRow Topic="encoding"&gt;&lt;TextBlock … /&gt;&lt;/shell:HelpRow&gt;</c>.</summary>
public sealed partial class HelpRow : Grid
{
    private readonly HelpButton _help = new() { VerticalAlignment = VerticalAlignment.Top };

    public HelpRow()
    {
        ColumnSpacing = 8;
        ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        SetColumn(_help, 1);
        Children.Add(_help);
    }

    public string Topic { get => _help.Topic; set => _help.Topic = value; }
}
