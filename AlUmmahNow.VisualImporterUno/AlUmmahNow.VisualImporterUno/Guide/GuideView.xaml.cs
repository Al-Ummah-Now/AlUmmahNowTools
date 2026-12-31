using AlUmmahNow.VisualImporterUno.Shell;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Guide;

/// <summary>
/// The guide: all topics, one topic, or what a search found. On the Guide page, and over the sign-in screen for somebody who
/// can't get in, where nothing links to a page (<see cref="LinksToApp"/>).
/// </summary>
public sealed partial class GuideView : UserControl
{
    /// <summary>From here on the contents stand beside a topic.</summary>
    internal const double WideFrom = 860;

    /// <summary>Of a link to a section of the front page: "in:settings"</summary>
    internal const string SectionPrefix = "in:";

    /// <summary>Before the id of a part among the places: an entry may have the same one.</summary>
    private const string PartPrefix = "part/";

    private static readonly Lazy<GuideSearch> Search = new(() => new GuideSearch(GuideBook.Current));

    private readonly GuideBook _book = GuideBook.Current;
    private readonly bool _arabic = Loc.IsArabic;
    /// <summary>What a link can bring to the top, by its id on the page shown.</summary>
    private readonly Dictionary<string, FrameworkElement> _places = [];
    private GuideTopic? _topic;
    private string? _asked;

    public GuideView()
    {
        InitializeComponent();
        // The arrow of the way back points to where the line starts
        BackIcon.Glyph = _arabic ? "\uE72A" : "\uE72B";
        AutomationProperties.SetName(SearchBox, Loc.Get("Guide_Search/PlaceholderText"));
        Root.SizeChanged += (_, _) => FitContents();
        Loaded += (_, _) =>
        {
            if (Leave is not null) (LeaveButton.Visibility, LeaveButton.Content) = (Visibility.Visible, Loc.Get("Guide_Close"));
            // Filled once it is in the window: the links in it are those of the pages the menu has by then
            if (_asked is { } part) Open(part);
            else if (PageContent.Children.Count == 0) ShowHome();
            _asked = null;
        };
        if (ShellState.Current?.Demo is not null && Environment.GetEnvironmentVariable("TOOLS_DEMO_GUIDE_SEARCH") is { Length: > 0 } words)
            Loaded += (_, _) =>
            {
                SearchBox.Text = words.Replace('_', ' ');
                ShowResults(SearchBox.Text);
            };
    }

    /// <summary>Topics have buttons that open the pages they describe.</summary>
    public bool LinksToApp { get; init; } = true;

    /// <summary>Closes the guide where it is not a page of the menu; without it there is no button for that.</summary>
    public Action? Leave { get; init; }

    /// <summary>Where a link leads: "topic", "topic:entry", "topic:part" or "in:section".</summary>
    public void Open(string part)
    {
        if (!IsLoaded)
        {
            _asked = part;
            return;
        }
        if (part.StartsWith(SectionPrefix, StringComparison.Ordinal))
        {
            ShowHome();
            Bring(part);
            return;
        }
        var (id, item) = part.Split(':', 2) is [var topicId, var itemId] ? (topicId, itemId) : (part, null);
        if (_book.Find(id) is not { } topic) return;
        ShowTopic(topic);
        if (item is not null) Bring(_places.ContainsKey(item) ? item : PartPrefix + item);
    }

    private void ShowHome()
    {
        _topic = null;
        Fill(HomeContent());
    }

    private void ShowTopic(GuideTopic topic)
    {
        _topic = topic;
        Fill(TopicContent(topic));
        FillContents();
        // A screen reader starts at the new page, not at the button that is gone
        FrameworkElementAutomationPeer.FromElement(PageContent)?.RaiseAutomationEvent(AutomationEvents.LayoutInvalidated);
    }

    private void ShowResults(string query)
    {
        _topic = null;
        Fill(ResultContent(query, Search.Value.Find(query, _arabic)));
    }

    private void Fill(IEnumerable<FrameworkElement> content)
    {
        var list = content.ToList();
        PageContent.Children.Clear();
        foreach (var element in list) PageContent.Children.Add(element);
        PageScroll.ChangeView(null, 0, null, true);
        var searching = !string.IsNullOrWhiteSpace(SearchBox.Text);
        BackButton.Visibility = _topic is not null ? Visibility.Visible : Visibility.Collapsed;
        BackText.Text = Loc.Get(searching ? "Guide_BackToResults" : "Guide_All");
        AutomationProperties.SetName(BackButton, BackText.Text);
        FitContents();
    }

    /// <summary>The entry goes to the top once the page has its height.</summary>
    private void Bring(string place)
    {
        if (!_places.TryGetValue(place, out var found)) return;
        if (found.IsLoaded) PagePart.Show(found);
        else found.Loaded += OnLoaded;

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            found.Loaded -= OnLoaded;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => PagePart.Show(found));
        }
    }

    private void FitContents()
    {
        var beside = _topic is not null && ActualWidth >= WideFrom;
        ContentsScroll.Visibility = beside ? Visibility.Visible : Visibility.Collapsed;
        PageContent.Padding = new Thickness(beside ? 12 : 24, 0, 24, 24);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SearchBox.Text)) ShowHome();
        else ShowResults(SearchBox.Text);
    }

    private void Leave_Click(object sender, RoutedEventArgs e) => Leave?.Invoke();

    private void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(sender.Text))
        {
            // Cleared in a topic, the topic stays
            if (_topic is null) ShowHome();
            else BackText.Text = Loc.Get("Guide_All");
        }
        else ShowResults(sender.Text);
    }

    private void Search_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (Search.Value.Find(sender.Text, _arabic) is [var first, ..]) Open(first.Part);
    }
}
