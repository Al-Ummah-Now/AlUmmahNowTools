using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Linq;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The videos found: "Use all N suggested titles", the bar that adds them, and what reaches the queue.</summary>
[Collection("CultureSensitive")]
public sealed class ImportReviewBarTests : IDisposable, IAsyncLifetime
{
    private static readonly TitleSuggestion Pair = new("شرح كتاب الزكاة", "Explanation of the Book of Zakah");
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly Server _server = new();
    private readonly ShellState _shell = ShellState.Start("", new ShellDemo(new ToolsPreferences { PrimaryLanguage = "en" }, "staff"));
    private readonly ImportWorkspace _workspace;
    private readonly BulkImportViewModel _view;

    private sealed class Server : HttpMessageHandler
    {
        public bool Refuse;
        public Action? Meanwhile;
        /// <summary>The title the video has on the site already</summary>
        public string? LiveTitle;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Titles = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Meanwhile?.Invoke();
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("title", StringComparison.Ordinal) || path.EndsWith("title-suggestion", StringComparison.Ordinal))
            {
                Titles.Enqueue(path[(path.LastIndexOf('/') + 1)..]);
                var found = LiveTitle is null ? "null" : $$"""{"itemId":"item","videoId":"video","title":"{{LiveTitle}}","snapshot":"s"}""";
                return Task.FromResult(path.EndsWith("suggestion", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("{\"success\":false,\"code\":\"suggestion_failed\",\"error\":\"x\"}", Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true,\"result\":" + found + "}", Encoding.UTF8, "application/json") });
            }
            return Answer();
        }

        private Task<HttpResponseMessage> Answer() => Task.FromResult(Refuse
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"success\":false,\"code\":\"forbidden\",\"error\":\"x\"}", Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true,\"result\":{\"batch\":{\"id\":\"batch_1\",\"channelId\":\"ch\",\"name\":null}}}", Encoding.UTF8, "application/json") });
    }

    public ImportReviewBarTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        _workspace = new ImportWorkspace(_shell, new ImportQueue(Path.Combine(_folder.FullName, "queue.json"), []), _server);
        _view = new BulkImportViewModel(_shell, _workspace, dispatcher: null);
    }

    // Signed in: a batch is made with the person's token
    public Task InitializeAsync() => _shell.Session.RestoreAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _culture;
        _view.Dispose();
        _workspace.Dispose();
        _shell.Session.Dispose();
        _folder.Delete(recursive: true);
    }

    private string Channel => _view.SelectedChannel!.Id;

    private ReviewRow[] Found(params string[] titles)
    {
        _view.ShowScan(new ScanResult(titles.Select(title => new ScannedVideo(Path.Combine(_folder.FullName, title + ".mp4"), 12, 0, "video/mp4", [], null, null, null,
            new ImportMetadata { FallbackTitle = title }, [])).ToArray(), []));
        return _view.ReviewRows.ToArray();
    }

    private ReviewRow WithCaptions()
    {
        string At(string name) => Path.Combine(_folder.FullName, name);
        File.WriteAllText(At("video 1.mp4"), "video");
        File.WriteAllText(At("video 1.en.srt"), "1\n00:00:01,000 --> 00:00:04,000\nWhen does zakah become due on gold and silver?\n");
        // Only what the test asks for is loaded
        _view.Detach();
        _view.ShowScan(FolderScanner.Scan(_folder.FullName, true, null));
        _view.TitlePost = act => act();
        return _view.ReviewRows.Single();
    }

    [Fact]
    public async Task A_suggestion_that_fails_counts_once_and_what_is_typed_then_stays_when_they_are_loaded_again()
    {
        var row = WithCaptions();
        await _view.LoadTitleAsync(row, Channel, CancellationToken.None);
        Assert.Equal(["placeholder-title", "title-suggestion"], _server.Titles);
        Assert.Equal((true, true), (row.TitleFailed, row.TypesTitle));
        row.SuggestedTitleEn = "Zakah on Gold";
        await _view.LoadTitleAsync(row, Channel, CancellationToken.None);
        Assert.Equal((2, "Zakah on Gold", true), (_server.Titles.Count, row.SuggestedTitleEn, row.HasTypedTitle));
        // The person asked for it
        await _view.LoadTitleAsync(row, Channel, CancellationToken.None, asked: true);
        Assert.Equal((4, "Zakah on Gold"), (_server.Titles.Count, row.SuggestedTitleEn));
    }

    [Fact]
    public async Task A_video_that_is_up_already_has_no_fields_to_type_in_when_nothing_could_be_suggested()
    {
        _server.LiveTitle = "video 1";
        var row = WithCaptions();
        await _view.LoadTitleAsync(row, Channel, CancellationToken.None);
        Assert.Equal(["placeholder-title", "title-suggestion"], _server.Titles);
        Assert.Equal((true, false, false), (row.TitleFailed, row.TypesTitle, row.ShowTitleFields));
    }

    private ReviewRow[] Suggested(int count)
    {
        var rows = Found(Enumerable.Range(1, count).Select(n => $"video {n}").ToArray());
        foreach (var row in rows) row.ShowSuggestion(Pair, null, Channel);
        return rows;
    }

    [Theory]
    [InlineData("en", "The folder’s info table can’t be read", "It can’t be added yet")]
    [InlineData("ar", "تعذّرت قراءة جدول بيانات المجلد", "لا يمكن إضافته بعد")]
    public async Task A_video_whose_info_file_cannot_be_read_is_not_added_and_says_why(string language, string table, string held)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        void Write(string name, string text) => File.WriteAllText(Path.Combine(_folder.FullName, name), text);
        void Find() => _view.ShowScan(FolderScanner.Scan(_folder.FullName, true, null));
        Directory.CreateDirectory(Path.Combine(_folder.FullName, "series"));
        foreach (var name in new[] { "broken.mp4", "fine.mp4", "unclear.mp4", "series/one.mp4" }) Write(name, "video");
        Write("broken.json", "{\"publishAt\":\"20");
        Write("unclear.json", "{\"publishAt\":\"31/02/2099\"}");
        Write("series/metadata.csv", "no file column\n");
        Find();
        ReviewRow Row(string name) => _view.ReviewRows.Single(r => r.FileName == name);
        Assert.Equal(1, _view.SelectedCount);
        _view.SelectAllCommand.Execute(null);
        Assert.Equal((1, true, false), (_view.SelectedCount, Row("fine.mp4").IsSelected, Row("broken.mp4").IsSelected));
        foreach (var name in new[] { "broken.mp4", "unclear.mp4", "one.mp4" }) Assert.Contains(held, Row(name).Notes.Replace('\u00A0', ' '));
        Assert.Contains("broken.json", Row("broken.mp4").Notes);
        Assert.Contains("31/02/2099", Row("unclear.mp4").Notes);
        Assert.Contains(table, Row("one.mp4").Notes.Replace('\u00A0', ' '));

        await _view.AddToQueueCommand.ExecuteAsync(null);
        Assert.Equal(["fine.mp4"], _workspace.Queue.Items.Select(i => i.Video.FileName));
        // Corrected, and found again
        Write("broken.json", "{\"publishAt\":\"2099-01-01\"}");
        Find();
        Assert.True(Row("broken.mp4").IsSelected);
        await _view.AddToQueueCommand.ExecuteAsync(null);
        Assert.StartsWith("2099-01-01", _workspace.Queue.Items.Single(i => i.Video.FileName == "broken.mp4").Video.Metadata.PublishAt);
    }

    // ---------------------------------------------------------------- Use all N suggested titles

    [Fact]
    public void The_link_is_absent_for_real_titles_and_for_a_single_suggestion()
    {
        var rows = Found("The Fiqh of Fasting, lesson 1", "The Fiqh of Fasting, lesson 2");
        foreach (var row in rows) row.ShowSuggestion(Pair, null, Channel);
        Assert.False(_view.ShowAcceptAllTitles);

        Suggested(1);
        Assert.False(_view.ShowAcceptAllTitles);
    }

    [Fact]
    public void The_link_follows_suggestions_as_they_arrive_are_edited_accepted_and_unticked()
    {
        var rows = Found("video 1", "video 2", "video 3");
        rows[0].ShowSuggestion(Pair, null, Channel);
        Assert.False(_view.ShowAcceptAllTitles);
        rows[1].ShowSuggestion(Pair, null, Channel);
        Assert.True(_view.ShowAcceptAllTitles);
        Assert.Equal("Use all 2 suggested titles", _view.AcceptAllTitlesLabel);
        rows[2].ShowSuggestion(Pair, null, Channel);
        Assert.Equal("Use all 3 suggested titles", _view.AcceptAllTitlesLabel);

        rows[2].SuggestedTitleAr = "";
        Assert.Equal("Use all 2 suggested titles", _view.AcceptAllTitlesLabel);
        rows[1].ToggleTitleCommand.Execute(null);
        Assert.False(_view.ShowAcceptAllTitles);
        rows[1].ToggleTitleCommand.Execute(null);
        Assert.True(_view.ShowAcceptAllTitles);
        rows[1].IsSelected = false;
        Assert.False(_view.ShowAcceptAllTitles);
        _view.SelectAllCommand.Execute(null);
        Assert.True(_view.ShowAcceptAllTitles);
        _view.SelectNoneCommand.Execute(null);
        Assert.False(_view.ShowAcceptAllTitles);
    }

    [Fact]
    public void The_link_goes_when_the_channel_changes_or_a_new_folder_is_shown()
    {
        var rows = Suggested(2);
        var first = _view.SelectedChannel;
        _view.SelectedChannel = new ImportChannel("another", "Another", "another", null);
        Assert.False(_view.ShowAcceptAllTitles);
        foreach (var row in rows) row.ShowSuggestion(Pair, null, "another");
        Assert.True(_view.ShowAcceptAllTitles);
        _view.SelectedChannel = first;
        Assert.False(_view.ShowAcceptAllTitles);

        Suggested(2);
        Assert.True(_view.ShowAcceptAllTitles);
        Found("A real title");
        Assert.False(_view.ShowAcceptAllTitles);
    }

    [Fact]
    public void Pressing_it_takes_the_ticked_rows_says_how_many_and_leaves_the_unticked_open()
    {
        var rows = Suggested(4);
        rows[3].IsSelected = false;
        Assert.Equal("Use all 3 suggested titles", _view.AcceptAllTitlesLabel);

        _view.AcceptAllTitlesCommand.Execute(null);

        Assert.False(_view.ShowAcceptAllTitles);
        Assert.Equal("3 titles accepted", _view.TitlesAccepted);
        Assert.Equal(new[] { true, true, true, false }, rows.Select(r => r.TitleAccepted));
        Assert.Equal("video 4", rows[3].ForQueue(Channel).Video.Metadata.Title);
        rows[0].ToggleTitleCommand.Execute(null);
        Assert.Equal("", _view.TitlesAccepted);
    }

    [Fact]
    public void An_accepted_title_can_be_edited_and_taken_back()
    {
        var row = Suggested(1)[0];
        Assert.Equal("Accept title", row.TitleButtonLabel);
        row.ToggleTitleCommand.Execute(null);
        row.SuggestedTitleEn = "Zakah: An Introduction";
        Assert.Equal("Zakah: An Introduction", row.ForQueue(Channel).Video.Metadata.Title);

        row.SuggestedTitleEn = "";
        Assert.Equal(Loc.Get("ImportTitle_Incomplete"), row.TitleStatus);
        Assert.Equal("video 1", row.ForQueue(Channel).Video.Metadata.Title);
        row.SuggestedTitleEn = "Zakah";
        Assert.Equal(Loc.Get("ImportTitle_Accepted"), row.TitleStatus);

        // The same suggestion asked for again does not undo what the person wrote
        row.ShowSuggestion(Pair, null, Channel);
        Assert.Equal("Zakah", row.ForQueue(Channel).Video.Metadata.Title);

        Assert.Equal("Don’t use this title", row.TitleButtonLabel);
        row.ToggleTitleCommand.Execute(null);
        Assert.Equal("video 1", row.ForQueue(Channel).Video.Metadata.Title);
        Assert.Equal(Loc.Get("ImportTitle_Ready"), row.TitleStatus);
    }

    [Fact]
    public void An_accepted_title_heads_its_row_until_it_is_taken_back()
    {
        var row = Suggested(1)[0];
        var told = new List<string?>();
        row.PropertyChanged += (_, e) => told.Add(e.PropertyName);
        Assert.Equal(("video 1", false), (row.Title, row.HasOtherTitle));

        row.ToggleTitleCommand.Execute(null);
        Assert.Equal((Pair.En, Pair.Ar), (row.Title, row.OtherTitle));
        Assert.Contains(nameof(row.Title), told);
        Assert.Contains(nameof(row.HasOtherTitle), told);
        // The heading is the title the video goes up with, in either language
        Assert.Equal(row.Title, row.ForQueue(Channel).Video.Metadata.Title);
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        Assert.Equal((Pair.Ar, Pair.En), (row.Title, row.OtherTitle));
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");

        row.SuggestedTitleEn = "Zakah: An Introduction";
        Assert.Equal("Zakah: An Introduction", row.Title);
        row.SuggestedTitleEn = "";
        Assert.Equal("video 1", row.Title);
        row.SuggestedTitleEn = Pair.En;
        row.ToggleTitleCommand.Execute(null);
        Assert.Equal(("video 1", false), (row.Title, row.HasOtherTitle));
    }

    [Fact]
    public void Dubs_are_counted_only_when_there_are_any()
    {
        Found("Lesson one of the series");
        Assert.DoesNotContain("dub", _view.ReviewSummary);
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        Found("Lesson one of the series");
        Assert.DoesNotContain("دبلج", _view.ReviewSummary);
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        var video = Found("Lesson one of the series")[0].Video;
        _view.ShowScan(new ScanResult([video with { Dubs = [new DubFile("fr", "lesson.fr.mp3")] }], []));
        Assert.Contains("1 dub", _view.ReviewSummary);
    }

    [Fact]
    public async Task Accepted_titles_reach_the_queue_with_the_uploaded_video_they_rename()
    {
        var rows = Found("video 1", "video 2", "video 3");
        var target = new ExistingPlaceholderTitle("item", "video", "video 1", "version");
        rows[0].ShowSuggestion(Pair, target, Channel);
        rows[1].ShowSuggestion(Pair, null, Channel);
        rows[2].ShowSuggestion(Pair, null, Channel);
        _view.AcceptAllTitlesCommand.Execute(null);
        rows[2].ToggleTitleCommand.Execute(null);

        await _view.AddToQueueCommand.ExecuteAsync(null);

        var items = _workspace.Queue.Items.ToDictionary(i => i.Video.FileName);
        Assert.Equal((Pair.Ar, Pair.En), (items["video 1.mp4"].Video.Metadata.TitleAr, items["video 1.mp4"].Video.Metadata.TitleEn));
        Assert.Equal(target, items["video 1.mp4"].AcceptedTitleTarget);
        Assert.Equal(Pair.En, items["video 2.mp4"].Video.Metadata.Title);
        Assert.Equal("video 3", items["video 3.mp4"].Video.Metadata.Title);
        Assert.False(_view.ShowAcceptAllTitles);
        Assert.Equal("", _view.TitlesAccepted);
    }

    [Theory]
    [InlineData(2, "استخدام العنوانين المقترحين", "قُبل عنوانان")]
    [InlineData(4, "استخدام ٤ عناوين مقترحة", "قُبلت ٤ عناوين")]
    [InlineData(12, "استخدام ١٢ عنوانًا مقترحًا", "قُبل ١٢ عنوانًا")]
    [InlineData(100, "استخدام ١٠٠ عنوان مقترح", "قُبل ١٠٠ عنوان")]
    public void Arabic_counts_titles_in_its_own_forms(int count, string link, string accepted)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        Suggested(count);
        Assert.Equal(link, _view.AcceptAllTitlesLabel);
        _view.AcceptAllTitlesCommand.Execute(null);
        Assert.Equal(accepted, _view.TitlesAccepted);
    }

    // ---------------------------------------------------------------- The bar

    [Fact]
    public void The_bar_counts_the_ticks_without_reading_the_list_again()
    {
        Found(Enumerable.Range(1, 230).Select(n => $"Lesson {n} of the series").ToArray());
        Assert.Equal("230 of 230 selected", _view.ReviewSelectedText);
        for (var i = 0; i < 16; i++) _view.ReviewRows[i].IsSelected = false;
        Assert.Equal("214 of 230 selected", _view.ReviewSelectedText);
        Assert.Equal("Send 214 videos to the queue", _view.AddButtonText);

        // A tick changes the count by one, whatever the other rows say: it never walks them
        _view.ReviewRows[20].LeftReview = true;
        _view.ReviewRows[20].IsSelected = false;
        _view.ReviewRows[0].IsSelected = true;
        Assert.Equal("215 of 230 selected", _view.ReviewSelectedText);

        _view.SelectNoneCommand.Execute(null);
        Assert.Equal("0 of 230 selected", _view.ReviewSelectedText);
        Assert.False(_view.AddToQueueCommand.CanExecute(null));
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        Assert.Equal("المحدد: ٠ من ٢٣٠", _view.ReviewSelectedText);
    }

    [Fact]
    public async Task Sending_some_says_so_in_the_bar_and_sending_the_rest_on_the_page()
    {
        var rows = Found("Lesson one of the series", "Lesson two of the series", "Lesson three of the series");
        var queued = new List<(bool Review, int Queue)>();
        _view.Added += () => queued.Add((_view.HasReview, _workspace.Queue.Count));
        rows[2].IsSelected = false;
        await _view.AddToQueueCommand.ExecuteAsync(null);
        Assert.StartsWith("2 videos sent to the queue for", _view.AddStatus);
        Assert.Equal("", _view.Sent);
        Assert.Equal("0 of 1 selected", _view.ReviewSelectedText);

        _view.SelectAllCommand.Execute(null);
        await _view.AddToQueueCommand.ExecuteAsync(null);
        Assert.StartsWith("1 video sent to the queue for", _view.Sent);
        Assert.Equal("", _view.AddStatus);
        Assert.Equal((false, true, false), (_view.HasReview, _view.HasSent, _view.ShowEmptyReview));
        // The queue has the files by the time the page says so
        Assert.Equal([(true, 2), (false, 3)], queued);
    }

    [Fact]
    public async Task A_refused_batch_says_why_in_the_bar_and_keeps_the_videos()
    {
        Found("Lesson one of the series");
        _server.Refuse = true;
        await _view.AddToQueueCommand.ExecuteAsync(null);
        Assert.NotEqual("", _view.AddError);
        Assert.True(_view.HasReview);
        Assert.Equal(0, _workspace.Queue.Count);
        _server.Refuse = false;
        await _view.AddToQueueCommand.ExecuteAsync(null);
        Assert.Equal("", _view.AddError);
    }

    [Fact]
    public void The_page_has_one_add_button_in_a_bar_outside_what_scrolls_and_the_choices_above_the_list()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var page = XDocument.Load(Path.Combine(Here(), "..", "AlUmmahNow.VisualImporterUno", "Views", "ImportView.xaml"));
        var all = page.Descendants().ToList();
        XElement Named(string name) => all.Single(e => (string?)e.Attribute(x + "Name") == name);
        var add = Assert.Single(all, e => ((string?)e.Attribute("Command"))?.Contains("AddToQueueCommand") == true);
        Assert.Contains(Named("ReviewBar"), add.Ancestors());
        Assert.DoesNotContain(Named("PageScroll"), add.Ancestors());
        Assert.True(all.IndexOf(Named("EncodeCard")) < all.IndexOf(Named("SpeechCard")) && all.IndexOf(Named("SpeechCard")) < all.IndexOf(Named("ReviewCard")));
        // Tab goes through the page, then the bar; and the list is laid out by the page's own scrolling, so only rows near the window exist
        Assert.True(all.IndexOf(Named("PageScroll")) < all.IndexOf(Named("ReviewBar")));
        Assert.Equal("ItemsRepeater", Named("ReviewList").Name.LocalName);
        Assert.Equal([Named("PageScroll")], Named("ReviewList").Ancestors().Where(e => e.Name.LocalName == "ScrollViewer"));
    }

    [Fact]
    public void The_queue_is_on_its_own_page_with_its_buttons_in_a_bar_outside_what_scrolls()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XDocument Page(string name) => XDocument.Load(Path.Combine(Here(), "..", "AlUmmahNow.VisualImporterUno", "Views", name + ".xaml"));
        var all = Page("QueueView").Descendants().ToList();
        XElement Named(string name) => all.Single(e => (string?)e.Attribute(x + "Name") == name);
        foreach (var command in new[] { "PauseAllCommand", "ResumeAllCommand", "RecheckAllCommand", "ClearFinishedCommand" })
            Assert.Contains(Named("QueueBar"), Assert.Single(all, e => ((string?)e.Attribute("Command"))?.Contains(command) == true).Ancestors());
        Assert.DoesNotContain(Named("PageScroll"), Named("QueueBar").Ancestors());
        Assert.True(all.IndexOf(Named("PageScroll")) < all.IndexOf(Named("QueueBar")));
        Assert.DoesNotContain(Page("ImportView").Descendants().Attributes().Select(a => a.Value), value => value.Contains("ViewModel.Queue"));
    }

    [Theory]
    // Everything fits in one row
    [InlineData(1000, 4)]
    // One lone button would wrap: it and the one that makes room for More go in the menu
    [InlineData(850, 2)]
    [InlineData(600, 0)]
    // The buttons that stay take two rows by themselves: none of the others adds a third
    [InlineData(375, 0)]
    public void The_queue_bar_never_gets_a_row_more_for_the_buttons_that_can_go_in_its_menu(double width, int shown)
    {
        double[] always = [156, 114, 134], extras = [183, 130, 124, 92];
        Assert.Equal(shown, BarFit.Shown(always, extras, 88, width, 8));
        double[] bar = [.. always, .. extras.Take(shown), .. shown < extras.Length ? new[] { 88d } : []];
        Assert.Equal(BarFit.Rows([.. always, 88], width, 8), BarFit.Rows(bar, width, 8));
    }

    [Fact]
    public void The_labels_of_the_two_titles_are_outside_the_boxes_that_have_their_own_direction()
    {
        var page = XDocument.Load(Path.Combine(Here(), "..", "AlUmmahNow.VisualImporterUno", "Shell", "VideoFields.xaml"));
        var boxes = page.Descendants().Where(e => e.Name.LocalName == "TextBox" && ((string?)e.Attribute("Text"))?.Contains("SuggestedTitle") == true).ToList();
        Assert.Equal(2, boxes.Count);
        Assert.All(boxes, box =>
        {
            Assert.Null(box.Attribute("Header"));
            var label = box.ElementsBeforeSelf().Last();
            Assert.Equal("TextBlock", label.Name.LocalName);
            Assert.Null(label.Attribute("FlowDirection"));
            Assert.Equal((string?)label.Attribute("Text"), (string?)box.Attribute("AutomationProperties.Name"));
        });
    }

    private static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    [Fact]
    public async Task What_the_scan_said_goes_with_the_folder_that_was_sent_and_the_queue_opens_on_its_channel()
    {
        ScannedVideo Video(string name) => new(Path.Combine(_folder.FullName, name), 12, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = name }, []);
        void Scan() => _view.ShowScan(new ScanResult([Video(Guid.NewGuid() + ".mp4")], []) { Unfinished = [Video("half.mp4")] });
        _view.FolderPath = "/Volumes/Media/Lessons";
        Scan();
        _view.ScanMessage = "1 file was left out.";
        var sentTo = Channel;
        await _view.AddToQueueCommand.ExecuteAsync(null);
        Assert.Equal(("", "", false, 0, sentTo), (_view.FolderPath, _view.ScanMessage, _view.HasUnfinished, _view.UnfinishedRows.Count, _view.SentTo));

        // Another folder was typed while that one was on its way
        _view.FolderPath = "/Volumes/Media/Lessons";
        Scan();
        _server.Meanwhile = () => _view.FolderPath = "/Volumes/Media/Next";
        await _view.AddToQueueCommand.ExecuteAsync(null);
        Assert.Equal(("/Volumes/Media/Next", true), (_view.FolderPath, _view.HasSent));
        // Chosen after sending: the queue still opens on the one that was sent to
        _view.SelectedChannel = new ImportChannel("ch-next", "Next", "next", null);
        Assert.Equal(sentTo, _view.SentTo);
    }

    [Fact]
    public void The_way_to_the_queue_opens_on_what_was_sent_and_its_boxes_have_their_labels()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var views = Path.Combine(Here(), "..", "AlUmmahNow.VisualImporterUno", "Views");
        Assert.Contains("QueueView.Open(ViewModel.SentTo, QueueHold.ByHand, QueueGroup.All)", File.ReadAllText(Path.Combine(views, "ImportView.xaml.cs")));
        var all = XDocument.Load(Path.Combine(views, "QueueView.xaml")).Descendants().ToList();
        foreach (var box in new[] { "ChannelBox", "SourceBox" })
        {
            Assert.Equal($"{{Binding ElementName={box}Label}}", (string?)all.Single(e => (string?)e.Attribute(x + "Name") == box).Attribute("AutomationProperties.LabeledBy"));
            Assert.Equal("TextBlock", all.Single(e => (string?)e.Attribute(x + "Name") == box + "Label").Name.LocalName);
        }
    }
}
