using System.Collections.Concurrent;
using System.Globalization;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>"Check titles on the channel": what the site is asked, what is changed there, and what never is.</summary>
[Collection("CultureSensitive")]
public sealed class TitleCheckTests : IDisposable
{
    private sealed class Site : ITitleSite
    {
        public List<FolderFile> Files = [];
        public readonly ConcurrentQueue<string> Asked = new();
        public readonly List<(string Item, string Expected, string Snapshot, string Ar, string En)> Updated = [];
        public Func<string, ExistingPlaceholderTitle?> Find = hash => new("item-" + hash, "video-" + hash, hash, "snapshot-" + hash);
        public Func<ExistingPlaceholderTitle, Exception?> Refuse = _ => null;
        public HashSet<string> Away = [];
        public IReadOnlyList<CaptionFile> Captions = [];

        public IReadOnlyList<FolderFile> OnChannel(string pair) => Files;
        public IReadOnlyDictionary<string, ScannedVideo> Read(string pair, IReadOnlyCollection<string> paths, CancellationToken ct) => paths.Where(p => !Away.Contains(p)).ToDictionary(p => p, p =>
            new ScannedVideo("/f/" + p, 5, 0, "video/mp4", Captions, null, null, null, new ImportMetadata { FallbackTitle = Path.GetFileNameWithoutExtension(p) }, []));
        public Task<ExistingPlaceholderTitle?> FindAsync(string channel, string sha256, CancellationToken ct)
        {
            Assert.Equal("ch_seerah", channel);
            Asked.Enqueue(sha256);
            return Task.FromResult(Find(sha256));
        }
        public readonly ConcurrentQueue<(string Excerpt, string Video, string Channel)> Suggested = new();
        public Func<TitleSuggestion> Suggest = () => throw new ImportApiException(409, "captions_unavailable", "");
        public Task<TitleSuggestion> SuggestAsync(string excerpt, string video, string channel)
        {
            Suggested.Enqueue((excerpt, video, channel));
            try { return Task.FromResult(Suggest()); }
            catch (Exception ex) { return Task.FromException<TitleSuggestion>(ex); }
        }
        public Task? Sending;
        public int Sent;
        public async Task UpdateAsync(ExistingPlaceholderTitle target, TitleSuggestion title)
        {
            Interlocked.Increment(ref Sent);
            if (Sending is { } sending) await sending;
            if (Refuse(target) is { } why) throw why;
            Updated.Add((target.ItemId, target.Title!, target.Snapshot!, title.Ar, title.En));
        }
    }

    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly Site _site = new();
    private readonly BlockingCollection<Action> _window = new();
    private readonly FolderPairRow _row = new("pair");

    public TitleCheckTests() => CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");

    public void Dispose() => CultureInfo.CurrentUICulture = _culture;

    private FolderAskList List => _row.Fixes;

    private static FolderFile File(string name, string? hash = null) => new() { Path = name + ".mp4", Size = 5, State = FolderFileState.OnChannel, Sha256 = hash ?? name };

    private static readonly FolderPair Pair = new() { Id = "pair", ChannelId = "ch_seerah", Folder = "/f", FirstCheckDone = true };

    private void ShowRow(FolderPair? other = null) => Show(_row, other ?? Pair);

    private static void Show(FolderPairRow row, FolderPair pair)
    {
        row.Show(new FolderSnapshot(new FolderPairView(pair, FolderProblem.None, FolderWork.None, false, null, null, 9, 9, 0, 0, 0, 0, false, true), [], [], null, [], false));
    }

    private async Task<TitleCheck> CheckAsync()
    {
        List.Post = _window.Add;
        List.Resume();
        var check = new TitleCheck(_site, Pair, () => { });
        ShowRow();
        List.Show(check);
        Settle();
        await check.RunAsync();
        ShowRow();
        Settle();
        return check;
    }

    private void Settle()
    {
        while (_window.TryTake(out var act, List.IsIdle ? 50 : 3_000)) act();
    }

    private static string Plain(string text) => text.Replace('\u00A0', ' ');

    [Fact]
    public void Nothing_is_shown_before_it_is_asked_for()
    {
        ShowRow();
        Assert.Equal((false, true), (List.IsShown, _row.CanCheckTitles));
    }

    [Fact]
    public async Task The_site_is_asked_once_and_only_about_files_with_a_number_as_their_title()
    {
        var titled = File("0005");
        titled.Answer = new FolderAnswer { TitleEn = "Given here" };
        var unread = File("0003");
        unread.Sha256 = null;
        _site.Files = [File("0001"), File("Zakah on Gold"), File("0002"), unread, File("0004"), titled];
        _site.Away = ["0004.mp4"];
        // The title there was written by somebody: the site says so with no title
        _site.Find = hash => hash == "0002" ? new("item", "video", null, null) : new("item-" + hash, "video-" + hash, hash, "snapshot");
        var check = await CheckAsync();
        Assert.Equal(["0001", "0002"], _site.Asked);
        Assert.Equal((5, 5, 2, false), (check.Total, check.Done, check.NotChecked, check.IsRunning));
        Assert.Equal((1, 1, 1), (check.Away, check.NeedRecheck, check.Titled));
        Assert.Equal("0001.mp4", Assert.Single(List.Rows).File.Path);
        Assert.Equal("On the channel without a real title: 1", List.Title);
        Assert.Contains("because their files can’t be read right now: 1. Try again later.", Plain(List.Body));
        Assert.Contains("without reading them whole: 1. Do a full recheck first", Plain(List.Body));
        Assert.Contains("because their files have a real title: 1", Plain(List.Body));
        Assert.Contains("A new title shows on the site at once.", Plain(List.Body));
        Assert.Empty(_site.Updated);
    }

    [Fact]
    public async Task A_title_needs_both_languages_and_is_sent_with_what_the_site_had()
    {
        _site.Files = [File("0001")];
        await CheckAsync();
        var row = Assert.Single(List.Rows);
        Assert.Equal(("Use this title", "Leave it as it is", false, false, false), (row.SendText, row.LeaveText, row.HasAsItIs, row.HasTags, List.CanUploadAll));
        row.Video.SuggestedTitleEn = "Zakah on Gold";
        Assert.Equal((false, "Fill in both titles, each in its own language, to use them."), (row.CanSend, Plain(row.Video.TitleHint)));
        row.Video.SuggestedTitleAr = "زكاة الذهب";
        Assert.True(row.CanSend);
        await List.SendAsync(row);
        Assert.Equal([("item-0001", "0001", "snapshot-0001", "زكاة الذهب", "Zakah on Gold")], _site.Updated);
        ShowRow();
        Assert.Empty(List.Rows);
        Assert.Equal(("No title to change was found", "Titles changed: 1"), (List.Title, Plain(List.Body)));
    }

    [Fact]
    public async Task A_title_written_on_the_site_meanwhile_stays_and_another_failure_gives_the_video_back()
    {
        _site.Files = [File("0001"), File("0002")];
        _site.Refuse = target => target.ItemId == "item-0001" ? new ImportApiException(409, "title_changed", "") : new ImportApiException(500, "server_error", "");
        await CheckAsync();
        foreach (var row in List.Rows) (row.Video.SuggestedTitleAr, row.Video.SuggestedTitleEn) = ("زكاة الذهب", "Zakah on Gold");
        await List.SendAsync(List.Rows[0]);
        Assert.False(List.HasError);
        Assert.Contains("changed on the site meanwhile: 1", Plain(List.Body));
        await List.SendAsync(List.Rows[0]);
        Settle();
        Assert.StartsWith("The title couldn’t be changed.", Plain(List.Error));
        Assert.Equal(("0002.mp4", "Zakah on Gold"), (Assert.Single(List.Rows).File.Path, List.Rows[0].Video.SuggestedTitleEn));
        Assert.Empty(_site.Updated);
    }

    [Fact]
    public async Task Left_as_it_is_changes_nothing_and_closing_takes_the_list_away()
    {
        _site.Files = [File("0001"), File("0002")];
        await CheckAsync();
        await List.LeaveOutAsync(List.Rows[0]);
        ShowRow();
        Settle();
        Assert.Equal("0002.mp4", Assert.Single(List.Rows).File.Path);
        Assert.Empty(_site.Updated);
        List.Show((TitleCheck?)null);
        Assert.Equal((false, 0), (List.IsShown, List.Rows.Count));
    }

    [Fact]
    public async Task A_check_that_the_site_ends_says_so_and_keeps_what_was_found()
    {
        _site.Files = [File("0001"), File("0002"), File("0003")];
        _site.Find = hash => hash == "0002" ? throw new ImportApiException(403, "forbidden", "") : new("item", "video", hash, "snapshot");
        var check = await CheckAsync();
        Assert.Equal((false, 1, 1), (check.IsRunning, check.Done, List.Rows.Count));
        Assert.NotNull(check.Error);
        Assert.Equal(2, _site.Asked.Count);
    }

    private static void Type(FolderAskRow row) => (row.Video.SuggestedTitleAr, row.Video.SuggestedTitleEn) = ("زكاة الذهب", "Zakah on Gold");

    [Fact]
    public async Task What_was_not_checked_is_said_with_what_helps()
    {
        FolderFile Unread(string name, MatchedBy by, long size = 5) => new() { Path = name + ".mp4", Size = 5, State = FolderFileState.OnChannel, Matched = by, MatchedSize = size };
        var gone = File("0005");
        gone.Gone = true;
        // The site knows nothing of a file that was not uploaded with Tools
        _site.Files = [Unread("0001", MatchedBy.Name), Unread("0002", MatchedBy.NameLength), Unread("0003", MatchedBy.Person, 0), Unread("0004", MatchedBy.Person), gone, File("0006")];
        _site.Find = _ => null;
        var check = await CheckAsync();
        Assert.Equal((2, 3, 1, 6), (check.NeedRecheck, check.Elsewhere, check.Gone, check.NotChecked));
        Assert.Equal(["0006"], _site.Asked);
        Assert.Equal("The titles couldn’t all be checked", List.Title);
        Assert.Contains("can’t ask the site about them: 3.", Plain(List.Body));
        Assert.Contains("no longer in the folder: 1", Plain(List.Body));

        // Only what a full recheck changes has the advice to do one
        _site.Files = [Unread("0002", MatchedBy.NameLength)];
        await CheckAsync();
        Assert.Equal("The titles couldn’t all be checked", List.Title);
        Assert.DoesNotContain("full recheck", Plain(List.Body));
    }

    [Theory]
    [InlineData("ch_other", "/f")]
    [InlineData("ch_seerah", "/other")]
    public async Task The_list_closes_once_the_folder_is_for_another_channel_or_is_another(string channel, string folder)
    {
        _site.Files = [File("0001")];
        await CheckAsync();
        var row = Assert.Single(List.Rows);
        Type(row);
        ShowRow(Pair with { ChannelId = channel, Folder = folder });
        Settle();
        Assert.Equal((false, 0, null), (List.IsShown, List.Rows.Count, List.Check));
        await List.SendAsync(row);
        Assert.Empty(_site.Updated);
    }

    [Fact]
    public async Task Without_a_caption_file_the_site_is_asked_for_a_title_from_its_own()
    {
        _site.Files = [File("0001")];
        _site.Suggest = () => new("زكاة الذهب", "Zakah on Gold");
        await CheckAsync();
        Assert.Equal([("", "video-0001", "ch_seerah")], _site.Suggested);
        var row = Assert.Single(List.Rows);
        Assert.Equal((true, true, "Title on the channel now: 0001"), (row.Video.HasTitleSuggestion, row.CanSend, Plain(row.Video.LivePlaceholderTitle)));
    }

    [Fact]
    public async Task Without_a_suggestion_the_row_says_why_and_shows_the_title_that_is_there()
    {
        _site.Files = [File("0001")];
        await CheckAsync();
        var video = Assert.Single(List.Rows).Video;
        Assert.Equal((true, "This video has no captions yet."), (video.ShowTitleFields, Plain(video.TitleStatus)));
        Assert.Equal((true, "Title on the channel now: 0001"), (video.HasLivePlaceholderTitle, Plain(video.LivePlaceholderTitle)));
    }

    [Theory]
    [InlineData("", "Zakah on Gold", "Fill in both titles")]
    [InlineData("زكاة الذهب", "0142", "A number or a video ID isn’t a title.")]
    [InlineData("فيديو عن الزكاة", "Zakah on Gold", "write “مرئي” instead of “فيديو”")]
    [InlineData("زكاة الذهب Gold", "Zakah on Gold", "can’t contain Latin letters")]
    [InlineData("زكاة {الذهب}", "Zakah on Gold", "can’t contain signs")]
    [InlineData("Zakah on Gold", "زكاة الذهب", "Write each title in its own language.")]
    [InlineData("زكاة الذهب", "Zakah on Gold", "")]
    public async Task The_hint_says_what_is_wrong_with_the_titles(string ar, string en, string hint)
    {
        _site.Files = [File("0001")];
        await CheckAsync();
        var row = Assert.Single(List.Rows);
        (row.Video.SuggestedTitleAr, row.Video.SuggestedTitleEn) = (ar, en);
        Assert.Equal(hint.Length == 0, row.CanSend);
        if (hint.Length == 0) Assert.Equal("", row.Video.TitleHint);
        else Assert.Contains(hint, Plain(row.Video.TitleHint));
    }

    [Fact]
    public async Task Two_copies_of_one_file_are_one_video()
    {
        _site.Files = [File("0001", "same"), File("0002", "same")];
        var check = await CheckAsync();
        Assert.Equal("0001.mp4", Assert.Single(List.Rows).File.Path);
        Assert.Equal((2, 0), (check.Done, check.NotChecked));
    }

    [Fact]
    public async Task A_title_whose_answer_was_lost_is_not_said_to_be_somebody_elses()
    {
        _site.Files = [File("0001"), File("0002")];
        _site.Refuse = _ => new ImportApiException(0, "unreachable", "");
        await CheckAsync();
        Type(List.Rows[0]);
        await List.SendAsync(List.Rows[0]);
        Settle();
        Assert.True(List.HasError);
        Assert.Equal(2, List.Rows.Count);
        // It had arrived, so the site refuses the second time
        _site.Refuse = _ => new ImportApiException(409, "title_changed", "");
        await List.SendAsync(List.Rows[0]);
        Assert.Contains("perhaps from your first try: 1", Plain(List.Body));
        Assert.DoesNotContain("changed on the site meanwhile", Plain(List.Body));
    }

    [Fact]
    public async Task A_video_that_is_gone_from_the_site_is_left_alone()
    {
        _site.Files = [File("0001")];
        _site.Refuse = _ => new ImportApiException(404, "video_not_found", "");
        await CheckAsync();
        Type(List.Rows[0]);
        await List.SendAsync(List.Rows[0]);
        Assert.False(List.HasError);
        Assert.Empty(List.Rows);
        Assert.Contains("changed on the site meanwhile: 1", Plain(List.Body));
    }

    [Fact]
    public async Task Using_all_stops_at_the_first_that_fails()
    {
        _site.Files = [File("0001"), File("0002"), File("0003")];
        _site.Suggest = () => new("زكاة الذهب", "Zakah on Gold");
        _site.Refuse = target => target.ItemId == "item-0002" ? new ImportApiException(500, "server_error", "") : null;
        await CheckAsync();
        Assert.True(List.CanUseAll);
        await List.UseSuggestedAsync();
        Settle();
        Assert.Equal(["item-0001"], _site.Updated.Select(u => u.Item));
        Assert.True(List.HasError);
        Assert.Equal(["0002.mp4", "0003.mp4"], List.Rows.Select(r => r.File.Path));
    }

    /// <summary>A check whose lookup of 0001 waits until the returned source says so.</summary>
    private (TitleCheck Check, Task Run, TaskCompletionSource Go) Started()
    {
        var (asked, go) = (new ManualResetEventSlim(), new TaskCompletionSource());
        var find = _site.Find;
        _site.Files = [File("0001"), File("0002"), File("0003")];
        _site.Find = hash =>
        {
            asked.Set();
            go.Task.Wait(5_000);
            return find(hash);
        };
        List.Post = _window.Add;
        List.Resume();
        var check = new TitleCheck(_site, Pair, () => { });
        ShowRow();
        List.Show(check);
        var run = Task.Run(check.RunAsync);
        Assert.True(asked.Wait(5_000));
        return (check, run, go);
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("another")]
    [InlineData("channel")]
    public async Task A_check_ends_with_its_list(string how)
    {
        var (_, run, go) = Started();
        if (how == "closed") List.Show((TitleCheck?)null);
        else if (how == "another") List.Show(new TitleCheck(_site, Pair, () => { }));
        else ShowRow(Pair with { ChannelId = "ch_other" });
        go.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["0001"], _site.Asked);
    }

    [Fact]
    public async Task A_check_waits_while_its_page_is_left()
    {
        var (check, run, go) = Started();
        List.Pause();
        go.SetResult();
        await Task.Delay(150);
        Assert.Equal((1, true, false), (_site.Asked.Count, check.IsRunning, run.IsCompleted));
        List.Resume();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((3, 3), (_site.Asked.Count, check.Done));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_check_goes_on_on_the_page_in_another_language(bool nextComesFirst)
    {
        var (check, run, go) = Started();
        var next = new FolderPairRow("pair");
        next.Fixes.Post = _window.Add;
        if (!nextComesFirst) List.Pause();
        next.Fixes.TakeChoices(List);
        next.Fixes.Resume();
        if (nextComesFirst) List.Pause();
        go.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((3, 3), (_site.Asked.Count, check.Done));
    }

    [Fact]
    public async Task A_lookup_is_tried_again_after_a_short_failure()
    {
        BulkImportViewModel.RetryWait = _ => TimeSpan.Zero;
        try
        {
            var (find, failed) = (_site.Find, false);
            _site.Files = [File("0001")];
            _site.Find = hash => failed ? find(hash) : throw (failed = true, new ImportApiException(503, "unavailable", "")).Item2;
            var check = await CheckAsync();
            Assert.Null(check.Error);
            Assert.Single(List.Rows);
            Assert.Equal(2, _site.Asked.Count);
        }
        finally
        {
            BulkImportViewModel.RetryWait = null;
        }
    }

    [Fact]
    public async Task The_page_in_another_language_keeps_the_check_and_hears_what_comes_back()
    {
        _site.Files = [File("0001"), File("0002"), File("0003")];
        var check = await CheckAsync();
        await List.LeaveOutAsync(List.Rows[2]);
        var sent = new TaskCompletionSource();
        _site.Sending = sent.Task;
        _site.Refuse = _ => new ImportApiException(500, "server_error", "");
        Type(List.Rows[0]);
        var sending = List.SendAsync(List.Rows[0]);

        var next = new FolderPairRow("pair");
        next.Fixes.Post = _window.Add;
        next.Fixes.Resume();
        next.Fixes.TakeChoices(List);
        // The page before goes after the next one came: it has no say in the check any more
        List.Pause();
        void Settled()
        {
            Show(next, Pair);
            while (_window.TryTake(out var act, next.Fixes.IsIdle ? 50 : 3_000)) act();
        }
        Settled();
        Assert.Same(check, next.Fixes.Check);
        Assert.Equal("0002.mp4", Assert.Single(next.Fixes.Rows).File.Path);

        sent.SetResult();
        await sending;
        Settled();
        Assert.True(next.Fixes.HasError);
        Assert.Equal(["0001.mp4", "0002.mp4"], next.Fixes.Rows.Select(r => r.File.Path));
        Assert.Equal("Zakah on Gold", next.Fixes.Rows[0].Video.SuggestedTitleEn);
    }

    /// <summary>"Use all" of three videos, whose first title is on its way until the returned source says so.</summary>
    private async Task<(Task Using, TaskCompletionSource Sent)> UsingAllAsync()
    {
        _site.Files = [File("0001"), File("0002"), File("0003")];
        _site.Suggest = () => new("زكاة الذهب", "Zakah on Gold");
        await CheckAsync();
        Assert.Equal(3, List.Rows.Count(r => r.CanSend));
        var sent = new TaskCompletionSource();
        _site.Sending = sent.Task;
        var all = List.UseSuggestedAsync();
        Assert.True(SpinWait.SpinUntil(() => _site.Sent == 1, 5_000));
        _site.Sending = null;
        return (all, sent);
    }

    private FolderPairRow Next()
    {
        var next = new FolderPairRow("pair");
        next.Fixes.Post = _window.Add;
        next.Fixes.Resume();
        next.Fixes.TakeChoices(List);
        List.Pause();
        Settle(next);
        return next;
    }

    private void Settle(FolderPairRow row)
    {
        Show(row, Pair);
        while (_window.TryTake(out var act, row.Fixes.IsIdle ? 50 : 3_000)) act();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(500)]
    public async Task Using_all_ends_with_its_check_and_says_nothing_in_the_next_one(int status)
    {
        var (all, sent) = await UsingAllAsync();
        _site.Refuse = target => status > 0 && target.ItemId == "item-0001" ? new ImportApiException(status, status == 409 ? "title_changed" : "", "") : null;
        List.Show((TitleCheck?)null);
        await CheckAsync();
        var body = List.Body;
        sent.SetResult();
        await all.WaitAsync(TimeSpan.FromSeconds(5));
        ShowRow();
        Settle();
        Assert.Equal((1, status == 0 ? 1 : 0), (_site.Sent, _site.Updated.Count));
        Assert.Equal((3, false, body), (List.Rows.Count, List.HasError, List.Body));
    }

    [Fact]
    public async Task Another_check_counts_from_the_start()
    {
        _site.Files = [File("0001"), File("0002"), File("0003"), File("0004")];
        await CheckAsync();
        foreach (var row in List.Rows) Type(row);
        await List.SendAsync(List.Rows[0]);
        _site.Refuse = _ => new ImportApiException(409, "title_changed", "");
        await List.SendAsync(List.Rows[0]);
        _site.Refuse = _ => new ImportApiException(500, "", "");
        await List.SendAsync(List.Rows[0]);
        Settle();
        Assert.Contains("Titles changed: 1", Plain(List.Body));
        Assert.Contains("changed on the site meanwhile: 1", Plain(List.Body));
        Assert.True(List.HasError);
        await CheckAsync();
        Assert.Equal(4, List.Rows.Count);
        Assert.DoesNotContain("Titles changed", Plain(List.Body));
        Assert.DoesNotContain("meanwhile", Plain(List.Body));
        Assert.False(List.HasError);
    }

    [Fact]
    public async Task Using_all_ends_when_the_page_comes_in_another_language()
    {
        var (all, sent) = await UsingAllAsync();
        var next = Next();
        sent.SetResult();
        await all.WaitAsync(TimeSpan.FromSeconds(5));
        Settle(next);
        Assert.Equal(["item-0001"], _site.Updated.Select(u => u.Item));
        Assert.Equal(["0002.mp4", "0003.mp4"], next.Fixes.Rows.Select(r => r.File.Path));
        Assert.Contains("Titles changed: 1", Plain(next.Fixes.Body));
        Assert.True(next.Fixes.CanUseAll);
    }

    [Fact]
    public async Task A_failure_and_a_lost_answer_are_known_on_the_page_in_another_language()
    {
        _site.Files = [File("0001")];
        _site.Refuse = _ => new ImportApiException(0, "unreachable", "");
        await CheckAsync();
        Type(List.Rows[0]);
        // It comes back before the next page is there
        await List.SendAsync(List.Rows[0]);
        var said = List.Error;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        var next = Next();
        Assert.StartsWith("تعذّر تغيير العنوان.", Plain(next.Fixes.Error));
        Assert.NotEqual(said, next.Fixes.Error);

        _site.Refuse = _ => new ImportApiException(409, "title_changed", "");
        await next.Fixes.SendAsync(Assert.Single(next.Fixes.Rows));
        Assert.Contains("من محاولتك الأولى", Plain(next.Fixes.Body));
        Assert.False(next.Fixes.HasError);
    }

    [Fact]
    public async Task A_caption_file_that_went_away_leaves_the_title_to_the_sites_own_captions()
    {
        _site.Files = [File("0001")];
        _site.Captions = [new CaptionFile("ar", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "0001.ar.vtt"))];
        _site.Suggest = () => new("زكاة الذهب", "Zakah on Gold");
        await CheckAsync();
        Assert.Equal([("", "video-0001", "ch_seerah")], _site.Suggested);
        Assert.True(Assert.Single(List.Rows).CanSend);
    }

    // ---------------------------------------------------------------- What is really asked

    private sealed class Api() : ImportApiClient(new Uri("https://admin.example"), _ => Task.FromResult<string?>(null))
    {
        public readonly List<string> Calls = [];
        public override Task<TitleSuggestion> SuggestTitleAsync(string excerpt, string? videoId, string? channelId, CancellationToken ct)
        {
            Calls.Add($"suggest {excerpt} {videoId} {channelId}");
            return Task.FromResult(new TitleSuggestion("زكاة الذهب", "Zakah on Gold"));
        }
        public override Task<ExistingPlaceholderTitle?> FindPlaceholderTitleAsync(string channelId, string sha256, CancellationToken ct)
        {
            Calls.Add($"find {channelId} {sha256}");
            return Task.FromResult<ExistingPlaceholderTitle?>(null);
        }
        public override Task UpdatePlaceholderTitleAsync(string itemId, string expected, string snapshot, TitleSuggestion suggestion, CancellationToken ct)
        {
            Calls.Add($"update {itemId} {expected} {snapshot} {suggestion.Ar} {suggestion.En}");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task The_site_hears_which_video_is_meant_and_what_its_title_was()
    {
        var api = new Api();
        var site = new TitleSite(api, null);
        await site.FindAsync("ch", "hash", default);
        await site.SuggestAsync("words", "video", "ch");
        await site.UpdateAsync(new("item", "video", "0142", "snapshot"), new("زكاة الذهب", "Zakah on Gold"));
        Assert.Equal(["find ch hash", "suggest words video ch", "update item 0142 snapshot زكاة الذهب Zakah on Gold"], api.Calls);
        Assert.Empty(site.OnChannel("pair"));
    }

    [Theory]
    [InlineData(FolderFileState.OnChannel, true)]
    [InlineData(FolderFileState.New, false)]
    [InlineData(FolderFileState.Queued, false)]
    [InlineData(FolderFileState.LeftOut, false)]
    [InlineData(FolderFileState.Deleted, false)]
    [InlineData(FolderFileState.Changed, false)]
    public void Only_what_is_on_the_channel_is_looked_at(FolderFileState state, bool up) => Assert.Equal(up, TitleSite.IsUp(new FolderFile { Path = "a.mp4", State = state }));
}
