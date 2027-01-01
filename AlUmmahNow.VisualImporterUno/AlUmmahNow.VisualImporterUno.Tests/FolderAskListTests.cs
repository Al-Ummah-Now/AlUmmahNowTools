using System.Collections.Concurrent;
using System.Globalization;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The videos of a channel folder that wait for a title or a caption language: what is read, what is paid for, and the answers.</summary>
[Collection("CultureSensitive")]
public sealed class FolderAskListTests : IDisposable
{
    private sealed class Asks : IFolderAsks
    {
        public readonly ConcurrentQueue<string> Reads = new();
        public readonly ConcurrentQueue<string> Requests = new();
        public readonly ConcurrentQueue<(string Path, TitleSuggestion? Title, string? Refused)> Remembered = new();
        public readonly List<IReadOnlyDictionary<string, FolderAnswer>> Answers = [];
        public readonly List<string> LeftOut = [];
        public bool Refuses;
        public Func<string, string> Excerpt = name => name;
        public Func<string, Task<TitleSuggestion>> Suggest = _ => Task.FromResult(new TitleSuggestion("شروط وجوب الزكاة", "When Zakah Becomes Due"));
        public Func<string, ScannedVideo> Video = path => FolderAskListTests.Video(path, "ar");

        public IReadOnlyDictionary<string, ScannedVideo> Read(string pair, IReadOnlyCollection<string> paths)
        {
            foreach (var path in paths) Reads.Enqueue(path);
            return paths.ToDictionary(p => p, Video);
        }
        public Task<string> ExcerptAsync(ScannedVideo video, CancellationToken ct) => Task.FromResult(Excerpt(Path.GetFileNameWithoutExtension(video.Path)));
        public Task<TitleSuggestion> SuggestAsync(string excerpt, string path, string channel)
        {
            Assert.Equal("ch_seerah", channel);
            Requests.Enqueue(excerpt);
            return Suggest(excerpt);
        }
        public void Remember(string pair, string path, string seen, TitleSuggestion? title, string? refused) => Remembered.Enqueue((path, title, refused));
        public Task AnswerAsync(string pair, IReadOnlyDictionary<string, FolderAnswer> answers)
        {
            if (Refuses) throw new IOException("disk full");
            Answers.Add(answers);
            return Task.CompletedTask;
        }
        public void LeaveOut(string pair, string path) => LeftOut.Add(path);
    }

    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly Asks _asks = new();
    private readonly BlockingCollection<Action> _window = new();
    private readonly FolderPairRow _row = new("pair");

    public FolderAskListTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        Bind(_row);
    }

    public void Dispose() => CultureInfo.CurrentUICulture = _culture;

    private void Bind(FolderPairRow row)
    {
        (row.Asks.Source, row.Asks.Post) = (_asks, _window.Add);
        row.Asks.Resume();
    }

    private FolderAskList List => _row.Asks;

    /// <summary>Does what the window would, until nothing more comes.</summary>
    private void Settle(FolderAskList? list = null)
    {
        // A busy machine may take its time; what is held back on purpose ends the wait too
        while (_window.TryTake(out var act, (list ?? List).IsIdle ? 50 : 3_000)) act();
    }

    private static ScannedVideo Video(string path, params string[] captions) => new("/f/" + path, 5, 0, "video/mp4",
        captions.Select(l => new CaptionFile(l, $"/f/{path}.{l}.vtt")).ToList(), null, null, null, new ImportMetadata { FallbackTitle = Path.GetFileNameWithoutExtension(path) }, []);

    private static FolderFile Title(string path, FolderSuggestion? suggestion = null) =>
        new() { Path = path, Size = 5, State = FolderFileState.New, Ask = new() { Title = true, Seen = "seen" }, Suggestion = suggestion };

    private static FolderFile Caption(string path, params string[] names) =>
        new() { Path = path, Size = 5, State = FolderFileState.Queued, Ask = new() { Captions = names.Select(n => new CaptionMark(n, 9, 9)).ToList(), Seen = "seen" } };

    private static FolderFile[] Titles(int count) => Enumerable.Range(100, count).Select(n => Title($"{n}.mp4")).ToArray();

    private void Show(IReadOnlyList<FolderFile> files, bool open = true, FolderPairRow? row = null)
    {
        var pair = new FolderPair { Id = "pair", ChannelId = "ch_seerah", Folder = "/f", FirstCheckDone = true };
        var view = new FolderPairView(pair, FolderProblem.None, FolderWork.None, false, null, null, files.Count, 0, 0, 0, files.Count, 0, false, true) { Asked = files.Count };
        (row ?? _row).Show(new FolderSnapshot(view, [], [], null, [], false) { Asked = open ? files : null });
        Settle(row?.Asks);
    }

    // ---------------------------------------------------------------- What costs

    [Fact]
    public void Closed_it_says_how_many_wait_and_reads_and_asks_nothing()
    {
        Show(Titles(14), open: false);
        Assert.Equal((true, true, false, "Need a title or a caption language: 14", "Show the videos"), (List.IsShown, List.HasAny, List.IsOpen, List.Title, List.ToggleText));
        Assert.Empty(List.Rows);
        Assert.Empty(_asks.Reads);
        Assert.Empty(_asks.Requests);
    }

    [Fact]
    public void Of_2000_only_the_rows_shown_are_read_and_get_a_title_and_each_once()
    {
        var files = Titles(2_000);
        Show(files);
        Assert.Equal(10, List.Rows.Count);
        Assert.Equal((10, 10, "Show more (1,990)"), (_asks.Reads.Count, _asks.Requests.Count, List.More));
        Show(files);
        Assert.Equal(10, _asks.Requests.Count);
        List.ShowMore();
        Settle();
        Assert.Equal((60, 60, 60), (List.Rows.Count, _asks.Reads.Count, _asks.Requests.Count));
        Assert.Equal(60, _asks.Requests.Distinct().Count());
        Assert.Equal(60, _asks.Remembered.Count(r => r.Title is not null));
    }

    [Fact]
    public void A_title_that_was_paid_for_before_is_shown_and_not_asked_for_again_nor_is_a_refusal()
    {
        Show([Title("1.mp4", new("seen", "زكاة الذهب", "Zakah on Gold")), Title("2.mp4", new("seen", null, null, "captions_no_speech")), Title("3.mp4", new("earlier", "زكاة", "Zakah"))]);
        Assert.Equal(["3"], _asks.Requests);
        Assert.Equal("Zakah on Gold", List.Rows[0].Video.SuggestedTitleEn);
        Assert.Equal((true, Loc.Get("ImportTitle_NoSpeech")), (List.Rows[1].Video.TypesTitle, List.Rows[1].Video.TitleStatus));
    }

    [Fact]
    public void Without_captions_or_speech_nothing_is_asked_and_a_title_can_be_typed()
    {
        _asks.Video = path => path == "1.mp4" ? Video(path) : Video(path, "ar");
        _asks.Excerpt = _ => "";
        Show([Title("1.mp4"), Title("2.mp4")]);
        Assert.Empty(_asks.Requests);
        Assert.Equal([Loc.Get("ImportTitle_NoCaptions"), Loc.Get("ImportTitle_NoSpeech")], List.Rows.Select(r => r.Video.TitleStatus));
        Assert.All(List.Rows, r => Assert.Equal((true, false, "Type a title in one language or in both."), (r.Video.ShowTitleFields, r.CanSend, r.Video.TitleHint.Replace('\u00A0', ' '))));
        Assert.Equal([("2.mp4", null, "captions_no_speech")], _asks.Remembered);
    }

    [Theory]
    [InlineData("daily_limit", 429, "No more titles can be suggested today.")]
    [InlineData("budget_spent", 503, "No more titles can be suggested today.")]
    [InlineData("translation_paused", 503, "Title suggestions are paused.")]
    public void A_limit_stops_the_rest_is_said_once_and_is_over_when_the_list_is_opened_again(string code, int status, string said)
    {
        _asks.Suggest = _ => Task.FromException<TitleSuggestion>(new ImportApiException(status, code, "fixture"));
        Show(Titles(40));
        Assert.InRange(_asks.Requests.Count, 1, 2);
        Assert.StartsWith(said, List.StoppedText.Replace('\u00A0', ' '));
        Assert.Empty(_asks.Remembered);
        Assert.All(List.Rows, r => Assert.Equal((true, false), (r.Video.TypesTitle, r.Video.HasTitleStatus)));
        var before = _asks.Requests.Count;
        List.ShowMore();
        Settle();
        Assert.Equal(before, _asks.Requests.Count);

        _asks.Suggest = new Asks().Suggest;
        Show(Titles(40), open: false);
        Show(Titles(40));
        Assert.Equal(("", 10), (List.StoppedText, List.Rows.Count(r => r.Video.HasTitleSuggestion)));
    }

    [Fact]
    public void A_failure_has_a_retry_and_is_not_remembered()
    {
        _asks.Suggest = _ => Task.FromException<TitleSuggestion>(new InvalidOperationException());
        Show([Title("1.mp4")]);
        var row = List.Rows[0];
        Assert.Equal((true, true), (row.Video.TitleFailed, row.Video.TypesTitle));
        Assert.Empty(_asks.Remembered);
        _asks.Suggest = new Asks().Suggest;
        row.Video.SuggestedTitleAr = "عنوان كتبته";
        row.Video.RetryTitleCommand.Execute(null);
        Settle();
        // What was typed stays; only the empty field is filled
        Assert.Equal((true, false, "عنوان كتبته", "When Zakah Becomes Due"), (row.Video.HasTitleSuggestion, row.Video.TitleFailed, row.Video.SuggestedTitleAr, row.Video.SuggestedTitleEn));
    }

    [Fact]
    public void Once_a_limit_is_reached_the_next_in_line_is_not_sent()
    {
        _asks.Suggest = _ => Task.FromException<TitleSuggestion>(new ImportApiException(429, "daily_limit", "fixture"));
        // Time enough for the next one to be sent, if it could
        List.TurnGiven = () => Thread.Sleep(50);
        Show(Titles(10));
        Assert.InRange(_asks.Requests.Count, 1, 2);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void A_request_that_failed_is_sent_once_and_again_only_by_a_person_or_much_later()
    {
        var clock = new Clock();
        List.Time = clock;
        _asks.Suggest = _ => Task.FromException<TitleSuggestion>(new ImportApiException(502, "suggestion_failed", "fixture"));
        for (var n = 0; n < 4; n++)
        {
            Show([Title("1.mp4")], open: false);
            Show([Title("1.mp4")]);
            Assert.Equal((1, true, true), (_asks.Requests.Count, List.Rows[0].Video.TitleFailed, List.Rows[0].Video.TypesTitle));
        }
        // Nor by the page in another language
        var page = new FolderPairRow("pair");
        Bind(page);
        page.Asks.Time = clock;
        page.Asks.TakeChoices(List);
        Show([Title("1.mp4")], row: page);
        Assert.Equal((1, true), (_asks.Requests.Count, page.Asks.Rows[0].Video.TitleFailed));

        List.Rows[0].Video.RetryTitleCommand.Execute(null);
        Settle();
        Assert.Equal((2, true), (_asks.Requests.Count, List.Rows[0].Video.TitleFailed));
        clock.Now += TimeSpan.FromHours(2);
        _asks.Suggest = new Asks().Suggest;
        Show([Title("1.mp4")], open: false);
        Show([Title("1.mp4")]);
        Assert.Equal((3, true), (_asks.Requests.Count, List.Rows[0].Video.HasTitleSuggestion));
    }

    [Fact]
    public void A_request_that_never_reached_the_site_is_sent_again_with_the_next_opening()
    {
        _asks.Suggest = _ => Task.FromException<TitleSuggestion>(new ImportApiException(0, "network", "fixture") );
        // Without the waits between its tries
        BulkImportViewModel.RetryWait = _ => TimeSpan.Zero;
        try { Show([Title("1.mp4")]); }
        finally { BulkImportViewModel.RetryWait = null; }
        Assert.True(List.Rows[0].Video.TitleFailed);
        _asks.Suggest = new Asks().Suggest;
        Show([Title("1.mp4")], open: false);
        Show([Title("1.mp4")]);
        Assert.True(List.Rows[0].Video.HasTitleSuggestion);
    }

    [Fact]
    public void A_title_that_comes_after_the_page_was_left_is_kept_and_the_others_wait_for_the_page()
    {
        var gate = new TaskCompletionSource<TitleSuggestion>();
        _asks.Suggest = _ => gate.Task;
        Show(Titles(5));
        Assert.Equal(2, _asks.Requests.Count);
        List.Pause();
        gate.SetResult(new("زكاة الذهب", "Zakah on Gold"));
        Settle();
        Assert.Equal((2, 2, 2), (_asks.Requests.Count, _asks.Remembered.Count, List.Rows.Count(r => r.Video.HasTitleSuggestion)));
        List.Resume();
        Settle();
        Assert.Equal((5, 5), (_asks.Requests.Count, List.Rows.Count(r => r.Video.HasTitleSuggestion)));
    }

    [Fact]
    public void Nothing_is_sent_once_the_page_was_left_even_when_its_turn_had_come()
    {
        _asks.Excerpt = name =>
        {
            List.Pause();
            return name;
        };
        Show([Title("1.mp4")]);
        Assert.Empty(_asks.Requests);
        _asks.Excerpt = name => name;
        List.Resume();
        Settle();
        Assert.Equal((1, true), (_asks.Requests.Count, List.Rows[0].Video.HasTitleSuggestion));
    }

    // ---------------------------------------------------------------- The answers

    [Fact]
    public async Task A_suggested_title_can_be_changed_even_to_one_language_and_goes_with_the_tags()
    {
        Show([Title("1.mp4"), Title("2.mp4")]);
        var row = List.Rows[0];
        Assert.Equal(("Upload with this title", "Upload as it is", "Leave out", true), (row.SendText, row.AsItIsText, row.LeaveText, row.CanSend));
        Assert.False(row.Video.ShowTitleButton);
        row.Video.SuggestedTitleEn = "1234";
        Assert.False(row.CanSend);
        Assert.Contains("isn’t a title", row.Video.TitleHint.Replace('\u00A0', ' '));
        row.Video.SuggestedTitleEn = "";
        row.Video.SuggestedTitleAr = " زكاة الفطر ";
        row.Video.EditedTags = ["zakah"];
        Assert.Equal((true, ""), (row.CanSend, row.Video.TitleHint));
        await List.SendAsync(row);
        var (path, answer) = Assert.Single(Assert.Single(_asks.Answers));
        Assert.Equal(("1.mp4", false, "زكاة الفطر", null), (path, answer.AsItIs, answer.TitleAr, answer.TitleEn));
        Assert.Equal(["zakah"], answer.Tags);
        Assert.Equal(["2.mp4"], List.Rows.Select(r => r.File.Path));
    }

    [Fact]
    public async Task As_it_is_and_left_out_are_answers_too_and_the_last_one_says_so()
    {
        Show([Title("1.mp4"), Title("2.mp4")]);
        await List.SendAsItIsAsync(List.Rows[0]);
        await List.LeaveOutAsync(List.Rows[0]);
        Assert.True(_asks.Answers.Single()["1.mp4"].AsItIs);
        Assert.Equal(["2.mp4"], _asks.LeftOut);
        Show([]);
        Assert.Equal((true, false, "Nothing waits for a title or a caption language", "Ready to upload: 1"), (List.IsShown, List.HasAny, List.Title, List.Body));
        List.Pause();
        Assert.False(List.IsShown);
    }

    [Fact]
    public async Task An_answer_that_could_not_be_saved_leaves_the_video_in_the_list_with_what_was_typed()
    {
        Show([Title("1.mp4")]);
        List.Rows[0].Video.SuggestedTitleEn = "Zakah al-Fitr";
        _asks.Refuses = true;
        await List.SendAsync(List.Rows[0]);
        Settle();
        Assert.Equal("Zakah al-Fitr", Assert.Single(List.Rows).Video.SuggestedTitleEn);
        Assert.Single(_asks.Requests);
    }

    [Fact]
    public async Task All_suggested_titles_are_used_at_once_and_all_can_go_as_they_are()
    {
        _asks.Video = path => path == "3.mp4" ? Video(path) : Video(path, "ar");
        Show([Title("1.mp4"), Title("2.mp4"), Title("3.mp4"), Title("4.mp4")]);
        Assert.Equal((true, "Use the 3 suggested titles and upload", true), (List.CanUseAll, List.UseAll, List.CanUploadAll));
        await List.UseSuggestedAsync();
        Assert.Equal(["1.mp4", "2.mp4", "4.mp4"], _asks.Answers.Single().Keys.Order());
        Assert.Equal((false, false, 1), (List.CanUseAll, List.CanUploadAll, List.Rows.Count));

        Show(Titles(14));
        var request = ChannelFoldersViewModel.UploadAllRequest(List);
        Assert.Equal((false, "Videos: 14"), (request.Danger, request.Lines[0]));
        await List.UploadAllAsync(List.TitleKeys);
        Assert.Equal((14, 0), (_asks.Answers[^1].Count, List.Rows.Count));
        Assert.All(_asks.Answers[^1].Values, a => Assert.Equal((true, null, (5L, 0L)), (a.AsItIs, a.TitleEn, a.For)));
    }

    [Fact]
    public async Task All_as_they_are_keeps_what_was_typed_and_chosen_and_takes_only_the_videos_that_were_counted()
    {
        _asks.Video = path => path.StartsWith('2') ? Video(path, "ar") : Video(path) with { UnlabelledCaptionPaths = ["/f/" + Path.ChangeExtension(path, ".srt")] };
        static FolderFile Both(string path)
        {
            var file = Title(path);
            file.Ask = file.Ask! with { Captions = [new CaptionMark(".srt", 9, 9)] };
            return file;
        }
        Show([Both("1.mp4"), Title("2.mp4"), Title("21.mp4"), Title("3.mp4")]);
        List.Rows[0].Video.SuggestedTitleEn = " Zakah al-Fitr ";
        List.Rows[0].Video.LanguageChoices[0].Language = "ar";
        List.Rows[2].Video.SuggestedTitleEn = "Zakah on Gold";
        List.Rows[3].Video.SuggestedTitleEn = "1234";
        List.Rows[3].Video.EditedTags = ["zakah"];
        var asked = List.TitleKeys;
        // One more comes while the dialog is open
        Show([Both("1.mp4"), Title("2.mp4"), Title("21.mp4"), Title("3.mp4"), Title("4.mp4")]);
        await List.UploadAllAsync(asked);
        var said = Assert.Single(_asks.Answers);
        Assert.Equal(["1.mp4", "2.mp4", "21.mp4", "3.mp4"], said.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((false, "Zakah al-Fitr", "ar"), (said["1.mp4"].AsItIs, said["1.mp4"].TitleEn, said["1.mp4"].Captions!.Single().Language));
        // Suggested and not touched is not typed
        Assert.True(said["2.mp4"].AsItIs);
        Assert.Equal((false, "Zakah on Gold", "شروط وجوب الزكاة"), (said["21.mp4"].AsItIs, said["21.mp4"].TitleEn, said["21.mp4"].TitleAr));
        Assert.Equal((true, "zakah"), (said["3.mp4"].AsItIs, said["3.mp4"].Tags!.Single()));
        Assert.Equal("4.mp4", Assert.Single(List.Rows).File.Path);
    }

    [Fact]
    public async Task A_second_answer_for_the_same_row_does_nothing()
    {
        Show([Title("1.mp4"), Title("2.mp4")]);
        var row = List.Rows[0];
        await List.SendAsync(row);
        await List.SendAsItIsAsync(row);
        await List.LeaveOutAsync(row);
        Assert.Single(_asks.Answers);
        Assert.Empty(_asks.LeftOut);
    }

    [Fact]
    public void Videos_that_wait_come_before_those_with_only_a_caption_file()
    {
        Show([Caption("a.mp4", ".srt"), Title("b.mp4"), Caption("c.mp4", ".srt"), Title("d.mp4")]);
        Assert.Equal(["b.mp4", "d.mp4", "a.mp4", "c.mp4"], List.Rows.Select(r => r.File.Path));
    }

    [Fact]
    public async Task A_caption_file_waits_alone_and_takes_only_a_language_the_video_does_not_have()
    {
        _asks.Video = path => Video(path, "en") with
        {
            UnlabelledCaptionPaths = ["/f/talk.srt", "/f/talk-old.srt"],
            Notes = [new ScanNote(ScanNoteCode.CaptionLanguageUnknown, "talk.srt")],
        };
        // The other file was answered about before
        Show([Title("1.mp4"), Caption("talk.mp4", ".srt")]);
        var row = List.Rows[1];
        Assert.Equal(("Add captions", "Leave this file out", false, true, false), (row.SendText, row.LeaveText, row.CanSend, row.HasNote, row.Video.HasNotes));
        var choice = Assert.Single(row.Video.LanguageChoices);
        Assert.Equal(("talk.srt", "Choose a language"), (choice.FileName, choice.Options[0]));
        choice.Language = "en";
        Assert.False(row.CanSend);
        Assert.Contains("can’t be added as English", choice.Taken.Replace('\u00A0', ' '));
        choice.Language = "ar";
        Assert.True(row.CanSend);
        await List.SendAsync(row);
        Assert.Equal(new CaptionAnswer(new CaptionMark(".srt", 9, 9), "ar"), Assert.Single(_asks.Answers.Single()["talk.mp4"].Captions!));

        Show([Caption("talk.mp4", ".srt", "-old.srt")]);
        await List.LeaveOutAsync(List.Rows[0]);
        Assert.Equal([null, null], _asks.Answers[1]["talk.mp4"].Captions!.Select(c => c.Language));
        Assert.Empty(_asks.LeftOut);
    }

    [Fact]
    public void A_video_that_cannot_be_read_just_now_can_be_answered_about()
    {
        _asks.Video = _ => throw new IOException("away");
        Show([Title("Series/0142.mp4"), Caption("talk.mp4", ".srt")]);
        Assert.Equal(["0142", "talk"], List.Rows.Select(r => r.Video.Title));
        Assert.Equal("Series/0142.mp4", List.Rows[0].Video.FileName);
        Assert.True(List.Rows[0].Video.TypesTitle);
        Assert.Equal("talk.srt", Assert.Single(List.Rows[1].Video.LanguageChoices).FileName);
    }

    // ---------------------------------------------------------------- What stays

    [Fact]
    public void What_was_typed_stays_when_the_list_is_hidden_and_in_the_page_of_another_language()
    {
        _asks.Video = path => Video(path);
        var files = Titles(12);
        Show(files);
        List.Rows[1].Video.SuggestedTitleEn = "Zakah al-Fitr";
        Show(files, open: false);
        Show(files);
        Assert.Equal("Zakah al-Fitr", List.Rows[1].Video.SuggestedTitleEn);

        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        var page = new FolderPairRow("pair");
        Bind(page);
        page.Asks.TakeChoices(List);
        Show(files, row: page);
        Assert.Equal(("Zakah al-Fitr", "لا توجد ترجمة نصية لهذا المرئي بعد.", "ارفعه بهذا العنوان"), (page.Asks.Rows[1].Video.SuggestedTitleEn, page.Asks.Rows[1].Video.TitleStatus, page.Asks.Rows[1].SendText));
        Assert.True(page.Asks.Rows[1].CanSend);
    }

    [Fact]
    public void A_row_stays_while_its_file_is_the_same_and_is_a_new_one_when_it_changed()
    {
        Show([Title("1.mp4"), Title("2.mp4")]);
        var (first, second) = (List.Rows[0], List.Rows[1]);
        var changed = Title("2.mp4");
        changed.Size = 6;
        Show([Title("1.mp4"), changed]);
        Assert.Same(first, List.Rows[0]);
        Assert.NotSame(second, List.Rows[1]);
    }
}
