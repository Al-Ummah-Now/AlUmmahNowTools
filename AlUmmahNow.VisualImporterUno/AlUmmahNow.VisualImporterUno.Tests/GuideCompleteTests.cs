using System.Text.RegularExpressions;
using System.Xml.Linq;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.ToolsCore.Social;
using AlUmmahNow.ToolsCore.Updates;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Guide;
using AlUmmahNow.VisualImporterUno.Shell;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// The guide explains everything the app has (docs/GUIDE.md). A new page, control, state or message fails here until
/// Guide/guide.json says something about it: as "@Key" or {Key} in a text, in "messages", or in "covers".
/// </summary>
public sealed class GuideCompleteTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly Regex Token = new(@"\{([A-Za-z][\w./-]*)\}");
    private static readonly GuideBook Book = GuideBook.Current;
    private static readonly HashSet<string> Covered = Cited(Book).Select(Plain).ToHashSet();

    /// <summary>Controls that say all there is to say themselves, or that the guide is made of. By uid, or by file and name.</summary>
    private static readonly HashSet<string> Obvious =
    [
        // The guide's own, and the ways into it
        "Guide_Search", "GuideView.BackButton", "GuideView.LeaveButton", "SignIn_Help", "WorkspaceView.PageHelp",
    ];

    /// <summary>Links to another part of the app: AppLinkTests follows them.</summary>
    private static readonly HashSet<string> Links = ["AppLinkButton", "HelpButton"];

    private static readonly HashSet<string> Interactive =
    [
        "Button", "ToggleSwitch", "ComboBox", "CheckBox", "RadioButton", "TextBox", "Slider", "AutoSuggestBox", "HyperlinkButton", "ToggleButton",
        "MenuFlyoutItem", "RadioMenuFlyoutItem", "ToggleMenuFlyoutItem", "MenuFlyoutSubItem", "NumberBox", "PasswordBox", "DropDownButton",
    ];

    private static readonly Type[] StateTypes =
    [
        typeof(SessionState), typeof(SignInFailure), typeof(UpdateStage), typeof(UpdateFailure),
        typeof(ItemPhase), typeof(StepWait), typeof(ImportStepKind), typeof(ScanNoteCode),
        typeof(FolderProblem), typeof(FolderWork), typeof(FolderFileState), typeof(FolderFound), typeof(MatchedBy), typeof(Likeness), typeof(SourcePhase),
        typeof(WidgetKind), typeof(WidgetPreset), typeof(WidgetPace), typeof(WidgetSize), typeof(WidgetProblem), typeof(SectionState), typeof(HealthState), typeof(CostProvenance),
    ];

    public static TheoryData<Type> States => new(StateTypes);

    [Fact]
    public void Every_page_has_a_topic_and_a_help_button_that_opens_it()
    {
        foreach (var (_, _, key, help) in WorkspaceView.Pages.Where(p => p.Key != AppLink.Guide))
        {
            Book.Topics.Should().Contain(t => t.Opens.Any(o => AppLink.Parse(o).Page == key), "the guide has a topic about the {0} page", key);
            help.Should().NotBeNull("the {0} page has a help button", key);
            AppLinkTests.LeadsSomewhere(new(AppLink.Guide, help)).Should().BeTrue("the help button of the {0} page opens {1}", key, help);
        }
    }

    [Fact]
    public void Every_card_of_the_settings_page_has_help_and_a_topic_that_opens_it()
    {
        var page = AppFiles.Xaml().Single(f => f.Name == "SettingsPage").Root;
        var cards = page.Descendants().Where(e => ((string?)e.Attribute(X + "Name"))?.EndsWith("Card") == true).ToList();
        cards.Should().HaveCountGreaterThan(5);
        foreach (var card in cards)
        {
            var name = (string)card.Attribute(X + "Name")!;
            card.Descendants().Should().Contain(e => e.Name.LocalName == "HelpRow", "{0} has a help button", name);
            Book.Topics.Should().Contain(t => t.Opens.Contains("Settings/" + name), "a topic opens {0}", name);
        }
    }

    [Fact]
    public void Every_control_is_explained()
    {
        var missing = new List<string>();
        foreach (var (file, root) in AppFiles.Xaml())
            foreach (var control in root.Descendants().Where(e => Interactive.Contains(e.Name.LocalName) && !Links.Contains(e.Name.LocalName)))
            {
                var names = NamesOf(file, control).ToList();
                if (!names.Any(n => Covered.Contains(Plain(n)) || Obvious.Contains(n))) missing.Add($"{file}: {control.Name.LocalName} {string.Join(" | ", names)}");
            }
        string.Join("\n", missing).Should().BeEmpty("each control has an entry in Guide/guide.json, under one of these names");
    }

    [Theory]
    [MemberData(nameof(States))]
    public void Every_state_is_explained(Type states) =>
        string.Join("\n", Enum.GetNames(states).Select(n => $"{states.Name}.{n}").Where(n => !Covered.Contains(n))).Should().BeEmpty("each state is in the covers of an entry of Guide/guide.json");

    /// <summary>What the app tells about a file, a folder, a source, an update or an account.</summary>
    [Theory]
    [InlineData("ImportError_|ImportEncodeError_|ImportTranscribeError_|ImportTranslateError_|ImportReason_")]
    [InlineData("ImportPhase_|ImportRow_|ImportVerdict_|ImportDrop_|ImportNote_|ImportDub_|Import_EncodeNote|ImportTitle_")]
    [InlineData("Folders_(Problem|Reason|State|Work|Kind|Note|MayBe|Matched)")]
    [InlineData("SocialError_|SocialReason_|SocialItemNote_|SocialItemState_|SocialJob_|SocialState_")]
    [InlineData("SignIn_Failure|Gate_\\w+Title|Update_Settings(?!Title|Version|LastChecked|Auto)|Widget_\\w+_Title|Video_\\w*(Missing|Broken|Failed|Invalid)|Widgets_Screen_")]
    public void Every_message_is_explained(string family) =>
        string.Join("\n", Book.English.Keys.Where(k => Regex.IsMatch(k, $"^({family})")).Select(Plain).Distinct().Where(k => !Covered.Contains(k)).Order())
            .Should().BeEmpty("each is in the messages or covers of an entry of Guide/guide.json");

    [Fact]
    public void What_the_guide_names_is_there()
    {
        var controls = AppFiles.Xaml().SelectMany(f => f.Root.Descendants().SelectMany(e => NamesOf(f.Name, e))).Select(Plain).ToHashSet();
        var states = StateTypes.SelectMany(t => Enum.GetNames(t).Select(n => t.Name + "." + n)).ToHashSet();
        var strings = Book.English.Keys.Select(Plain).ToHashSet();
        string.Join("\n", Cited(Book).Where(c => !controls.Contains(Plain(c)) && !states.Contains(c) && !strings.Contains(Plain(c))).Distinct())
            .Should().BeEmpty("the guide explains nothing the app no longer has");
    }

    /// <summary>All that the guide names of the app.</summary>
    internal static IEnumerable<string> Cited(GuideBook book)
    {
        foreach (var topic in book.Topics)
        {
            foreach (var cover in topic.Covers.Concat(topic.Items.SelectMany(i => i.Covers.Concat(i.Messages)))) yield return cover;
            foreach (var key in Texts(topic).SelectMany(KeysOf)) yield return key;
        }
    }

    internal static IEnumerable<string> KeysOf(GuideText text) =>
        text.Key is { } key ? [key] : Token.Matches(text.English).Select(m => m.Groups[1].Value);

    internal static IEnumerable<GuideText> Texts(GuideTopic t) =>
        new[] { t.Title, t.What, t.When }
            .Concat(t.Parts.SelectMany(p => new[] { p.Title, p.Intro }))
            .Concat(t.Items.SelectMany(i => new[] { i.Name, i.Text, i.Default, i.Do, i.A, i.B })).OfType<GuideText>();

    /// <summary>A control by its x:Uid, those of the texts in it, and by file with its x:Name or what it is bound to.</summary>
    private static IEnumerable<string> NamesOf(string file, XElement control)
    {
        foreach (var uid in control.DescendantsAndSelf().Select(e => (string?)e.Attribute(X + "Uid")).OfType<string>())
        {
            yield return uid;
            // The same words again on the page have a number: Folders_Pause2
            yield return Regex.Replace(uid, @"\d$", "");
        }
        if ((string?)control.Attribute(X + "Name") is { } name) yield return $"{file}.{name}";
        foreach (Match m in control.DescendantsAndSelf().Attributes().Where(a => a.Name.LocalName is "Command" or "Content" or "Text" or "Click" or "Header" or "IsOn" or "IsChecked" or "SelectedIndex").SelectMany(a => Regex.Matches(a.Value, @"^(?:\{x:Bind (?:ViewModel\.|Choices\.|Row\.|Asks\.|Fixes\.)?)?(\w+)")))
            yield return $"{file}.{m.Groups[1].Value}";
    }

    /// <summary>One name for the forms of a string: its number, its property, and the one for a queue nobody looks after.</summary>
    internal static string Plain(string key)
    {
        // A state, or a control without a uid: only the keys of strings have a line in them
        if (!key.Contains('_') || Regex.IsMatch(key, @"(View|Page|Shell)\.")) return key;
        key = Regex.Replace(key.Replace('/', '.'), @"\.(Text|Content|Header|Label|PlaceholderText|OnContent|OffContent)$", "");
        return Regex.Replace(Regex.Replace(key, "_(Zero|One|Two|Few|Many|Other)$", ""), "Quiet$", "");
    }
}
