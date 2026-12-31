using AlUmmahNow.VisualImporterUno.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Guide;

// What the guide shows, made from its topics
public sealed partial class GuideView
{
    // ----- All topics

    private IEnumerable<FrameworkElement> HomeContent()
    {
        _places.Clear();
        yield return StartCard();
        foreach (var section in _book.Sections)
        {
            var tiles = new TileGrid { MinItemWidth = 250, MaxColumns = 3, Spacing = 12 };
            // The first topic has the card above
            foreach (var topic in _book.In(section.Id).Where(t => t != _book.Topics[0])) tiles.Children.Add(Tile(topic));
            var title = Words(T(section.Title), "ToolsCardTitle");
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
            yield return _places[SectionPrefix + section.Id] = Column(10, title, tiles);
        }
    }

    /// <summary>The question asked most: which of the two pages that upload. Its answer comes from the topic about it.</summary>
    private Border StartCard()
    {
        var topic = _book.Topics[0];
        var first = topic.Parts.First(p => p.Kind == GuidePartKind.Compare).Items[0];
        var ways = new TileGrid { MinItemWidth = 270, MaxColumns = 2, Spacing = 12 };
        ways.Children.Add(Way("import", first.A));
        ways.Children.Add(Way("channel-folders", first.B));
        return Card(Column(14,
            Beside(Symbol(topic), Column(4, Heading(T(topic.Title)), Words(T(topic.What), "ToolsBody"))),
            ways,
            Link(Loc.Get("Guide_Compare"), () => Open(topic.Id))));

        Border Way(string id, GuideText? use)
        {
            var to = _book.Find(id)!;
            var name = T(to.Title);
            var buttons = new WrapRow { Spacing = 16 };
            var how = Link(Loc.Get("Guide_How"), () => Open(id));
            AutomationProperties.SetName(how, Loc.Get("Guide_How") + ". " + name);
            buttons.Children.Add(how);
            foreach (var open in OpenLinks(to).Take(1)) buttons.Children.Add(open);
            return new Border
            {
                Style = AppStyle("ToolsInsetCard"),
                Child = Column(8, Beside(Glyph(to.Glyph), Words(name, "GuideItemName")), Words(T(use), "ToolsBody"), buttons),
            };
        }
    }

    private Button Tile(GuideTopic topic)
    {
        var title = T(topic.Title);
        var about = FirstSentence(T(topic.What));
        var tile = new Button
        {
            Style = OwnStyle("GuideTile"),
            Content = Beside(Glyph(topic.Glyph), Column(3, Words(title, "GuideItemName"), Words(about, "ToolsMuted"))),
        };
        AutomationProperties.SetName(tile, title + ". " + about);
        tile.Click += (_, _) => Open(topic.Id);
        return tile;
    }

    internal static string FirstSentence(string text)
    {
        var end = text.IndexOf(". ", StringComparison.Ordinal);
        return end < 0 ? text : text[..(end + 1)];
    }

    // ----- What a search found

    private IEnumerable<FrameworkElement> ResultContent(string query, IReadOnlyList<GuideHit> hits)
    {
        _places.Clear();
        var count = Words(hits.Count == 0 ? Loc.Get("Guide_NothingFound") : Loc.Plural("Guide_Found", hits.Count), "ToolsBody");
        AutomationProperties.SetLiveSetting(count, AutomationLiveSetting.Polite);
        yield return count;
        if (hits.Count == 0)
        {
            yield return Words(Loc.Get("Guide_NothingFoundHint"), "ToolsMuted");
            yield return Link(Loc.Get("Guide_All"), () => SearchBox.Text = "");
            yield break;
        }
        var list = new StackPanel { Spacing = 8 };
        foreach (var hit in hits)
        {
            var text = Column(3, Words(hit.Title, "GuideItemName"), Words(hit.Text, "ToolsMuted"));
            // Where an entry is; a topic says it itself
            if (hit.Item is not null) text.Children.Insert(0, Words(T(hit.Topic.Title), "ToolsLabel"));
            var row = new Button { Style = OwnStyle("GuideTile"), Content = Beside(Glyph(hit.Topic.Glyph), text) };
            AutomationProperties.SetName(row, hit.Item is null ? hit.Title : T(hit.Topic.Title) + ". " + hit.Title);
            row.Click += (_, _) => Open(hit.Part);
            list.Children.Add(row);
        }
        yield return list;
    }

    // ----- One topic

    private IEnumerable<FrameworkElement> TopicContent(GuideTopic topic)
    {
        _places.Clear();
        yield return TopicHead(topic);
        foreach (var part in topic.Parts)
        {
            var body = Column(12, Heading(T(part.Title)));
            if (part.Intro is not null) body.Children.Add(Words(T(part.Intro), "ToolsBody"));
            body.Children.Add(PartBody(part));
            yield return _places[PartPrefix + part.Id] = Card(body);
        }
        yield return TopicFoot(topic);
    }

    private Border TopicHead(GuideTopic topic)
    {
        var title = Words(T(topic.Title), "ToolsPageTitle");
        title.FontSize = 22;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        var words = Column(6, title, Words(T(topic.What), "ToolsBody"));
        if (topic.When is not null) words.Children.Add(Words(T(topic.When), "ToolsMuted"));
        var head = Column(14, Beside(Symbol(topic), words));

        if (topic.Needs is { } needs) head.Children.Add(new Border { Style = OwnStyle("GuidePill"), Child = Words(Loc.Get(needs == "windows" ? "Guide_NeedsWindows" : "Guide_NeedsSuperAdmin"), "GuidePillText") });
        if (OpenLinks(topic).ToList() is { Count: > 0 } links)
        {
            var row = new WrapRow { Spacing = 16 };
            foreach (var link in links) row.Children.Add(link);
            head.Children.Add(row);
        }
        if (topic.Parts.Length > 2)
        {
            // Every part of a long topic, without scrolling for it
            var jumps = new WrapRow { Spacing = 8 };
            foreach (var part in topic.Parts)
            {
                var jump = new Button { Style = AppStyle("ToolsSecondaryButton"), MinHeight = 34, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(17), Content = T(part.Title) };
                AutomationProperties.SetName(jump, T(part.Title));
                jump.Click += (_, _) => Bring(PartPrefix + part.Id);
                jumps.Children.Add(jump);
            }
            head.Children.Add(jumps);
        }
        return Card(head);
    }

    private FrameworkElement PartBody(GuidePart part)
    {
        if (part.Kind == GuidePartKind.Compare) return Comparison(part);
        var list = new StackPanel { Spacing = part.Kind is GuidePartKind.Options or GuidePartKind.States or GuidePartKind.Files ? 8 : 12 };
        for (var i = 0; i < part.Items.Length; i++)
        {
            var item = part.Items[i];
            FrameworkElement entry = part.Kind switch
            {
                GuidePartKind.Steps => Beside(StepNumber(i + 1), Entry(item)),
                GuidePartKind.Notes => Beside(Glyph("\uE73E", 14), Entry(item)),
                _ => new Border { Style = AppStyle("ToolsInsetCard"), Child = Entry(item) },
            };
            list.Children.Add(entry);
            if (item.Id is { } id) _places[id] = entry;
        }
        return list;
    }

    private StackPanel Entry(GuideItem item)
    {
        var entry = Column(6);
        if (item.Name is not null)
        {
            var name = new WrapRow { Spacing = 8 };
            var text = Words(T(item.Name), "GuideItemName");
            text.VerticalAlignment = VerticalAlignment.Center;
            name.Children.Add(text);
            if (item.Default is not null)
                name.Children.Add(new Border { Style = OwnStyle("GuidePill"), Child = Words(item.Default.Key == "Guide_IsDefault" ? T(item.Default) : Loc.Format("Guide_Default", T(item.Default)), "GuidePillText") });
            entry.Children.Add(name);
        }
        if (item.Text is not null) entry.Children.Add(Words(T(item.Text), "ToolsBody"));
        if (item.Code is { } code) entry.Children.Add(Code(code));
        if (item.Do is not null)
            entry.Children.Add(Column(2, Words(Loc.Get("Guide_WhatToDo"), "ToolsLabel"), Words(T(item.Do), "ToolsBody")));
        if (item.Messages.Length > 0)
        {
            // Told apart from the guide's own words by the line beside them
            var quotes = Column(4);
            foreach (var message in item.Messages.Select(m => _book.Label(m, _arabic)).Distinct())
                quotes.Children.Add(new LinesText { Text = Loc.KeepLastWords(message), TextStyle = AppStyle("ToolsMuted") });
            entry.Children.Add(Column(4, Words(Loc.Get("Guide_Messages"), "ToolsLabel"), new Border { Style = OwnStyle("GuideQuote"), Child = quotes }));
        }
        return entry;
    }

    /// <summary>Import beside Channel folders, row by row; under each other in a narrow window, each named.</summary>
    private FrameworkElement Comparison(GuidePart part)
    {
        var rows = Column(12);
        foreach (var item in part.Items)
        {
            var sides = new TileGrid { MinItemWidth = 240, MaxColumns = 2, Spacing = 10 };
            sides.Children.Add(Side("import", item.A));
            sides.Children.Add(Side("channel-folders", item.B));
            rows.Children.Add(Column(6, Words(T(item.Name), "GuideItemName"), sides));
        }
        return rows;

        Border Side(string topic, GuideText? text) => new()
        {
            Style = AppStyle("ToolsInsetCard"),
            Child = Column(4, Beside(Glyph(_book.Find(topic)!.Glyph, 14), Words(T(_book.Find(topic)!.Title), "ToolsLabel")), Words(T(text), "ToolsBody")),
        };
    }

    private FrameworkElement TopicFoot(GuideTopic topic)
    {
        var foot = Column(12);
        var see = new WrapRow { Spacing = 16 };
        foreach (var other in topic.See.Select(_book.Find).OfType<GuideTopic>())
            see.Children.Add(Link(T(other.Title), () => Open(other.Id)));
        if (see.Children.Count > 0) foot.Children.Add(Column(6, Words(Loc.Get("Guide_See"), "ToolsLabel"), see));
        return foot;
    }

    private void FillContents()
    {
        Contents.Children.Clear();
        FrameworkElement? chosen = null;
        foreach (var section in _book.Sections)
        {
            var title = Words(T(section.Title), "ToolsLabel");
            title.Margin = new Thickness(10, Contents.Children.Count == 0 ? 4 : 16, 0, 4);
            Contents.Children.Add(title);
            foreach (var topic in _book.In(section.Id))
            {
                var here = topic == _topic;
                var line = new Button { Style = OwnStyle(here ? "GuideContentsChosen" : "GuideContentsButton"), Content = Words(T(topic.Title), here ? "GuideContentsChosenText" : "GuideContentsText") };
                AutomationProperties.SetName(line, T(topic.Title));
                if (here) AutomationProperties.SetItemStatus(line, Loc.Get("Shell_Selected"));
                line.Click += (_, _) => Open(topic.Id);
                Contents.Children.Add(line);
                if (here) chosen = line;
            }
        }
        // The topic that is open stays in sight in the list
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (chosen is not { IsLoaded: true } || ContentsScroll.Visibility != Visibility.Visible) return;
            var top = chosen.TransformToVisual(Contents).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            if (top < ContentsScroll.VerticalOffset || top + chosen.ActualHeight > ContentsScroll.VerticalOffset + ContentsScroll.ViewportHeight)
                ContentsScroll.ChangeView(null, Math.Max(0, top - ContentsScroll.ViewportHeight / 3), null, true);
        });
    }

    // ----- Pieces

    private string T(GuideText? text) => _book.Text(text, _arabic);

    private static Style AppStyle(string key) => (Style)Application.Current.Resources[key];

    private Style OwnStyle(string key) => (Style)Resources[key];

    private TextBlock Words(string text, string style) =>
        new() { Text = Loc.KeepLastWords(text), Style = Resources.TryGetValue(style, out var own) ? (Style)own : AppStyle(style) };

    private TextBlock Heading(string text)
    {
        var heading = Words(text, "ToolsCardTitle");
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level3);
        return heading;
    }

    private static Border Card(UIElement content) => new() { Style = AppStyle("ToolsCard"), Child = content };

    private static StackPanel Column(double spacing, params UIElement[] children)
    {
        var column = new StackPanel { Spacing = spacing };
        foreach (var child in children) column.Children.Add(child);
        return column;
    }

    private static Grid Beside(FrameworkElement mark, FrameworkElement words)
    {
        var row = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = new(1, GridUnitType.Star) } } };
        Grid.SetColumn(words, 1);
        words.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(mark);
        row.Children.Add(words);
        return row;
    }

    private Border Symbol(GuideTopic topic)
    {
        var glyph = Glyph(topic.Glyph);
        glyph.Margin = default;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        return new() { Style = OwnStyle("GuideSymbol"), Child = glyph };
    }

    private FontIcon Glyph(string glyph, double size = 18) =>
        new() { Glyph = glyph, Style = OwnStyle("GuideGlyph"), FontSize = size, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };

    private Border StepNumber(int number) => new() { Style = OwnStyle("GuideStep"), Child = Words(Loc.Number(number), "GuideStepText") };

    /// <summary>Names as they are typed, left to right in either language.</summary>
    private Border Code(string code)
    {
        var lines = Column(2);
        lines.FlowDirection = FlowDirection.LeftToRight;
        foreach (var line in code.Split('\n')) lines.Children.Add(new TextBlock { Text = line, Style = OwnStyle("GuideCodeText") });
        return new() { Style = OwnStyle("GuideCode"), Child = lines };
    }

    private HyperlinkButton Link(string text, Action click)
    {
        var link = new HyperlinkButton { Style = AppStyle("ToolsLinkButton"), Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } };
        AutomationProperties.SetName(link, text);
        link.Click += (_, _) => click();
        return link;
    }

    /// <summary>To the pages this account and this computer have.</summary>
    private IEnumerable<HyperlinkButton> OpenLinks(GuideTopic topic)
    {
        if (!LinksToApp) return [];
        return topic.Opens.Select(AppLink.Parse).Where(link => link.Exists).DistinctBy(link => link.Page)
            .Select(link => Link(Loc.Format("Guide_Open", Loc.Get($"Page_{link.Page}_Title")), () => link.Open()));
    }
}
