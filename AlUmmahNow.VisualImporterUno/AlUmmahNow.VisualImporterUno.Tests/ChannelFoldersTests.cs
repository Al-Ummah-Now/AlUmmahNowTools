using System.Globalization;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.ToolsCore.Tenancy;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>What the app shows of channel folders and does with them; the checks themselves are ToolsCore's FolderPairsTests.</summary>
[Collection("CultureSensitive")]
public sealed class ChannelFoldersTests : IDisposable
{
    private static readonly ImportChannel Seerah = new("ch_seerah", "Seerah Lessons", "seerah", "amina@example.com", new Dictionary<string, string> { ["ar"] = "دروس السيرة" });
    private static readonly ImportChannel Fiqh = new("ch_fiqh", "Everyday Fiqh", "fiqh", "yusuf@example.com");

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("aun-channel-folders-");
    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly string? _earlier = Environment.GetEnvironmentVariable("TOOLS_SCANNER_DATA_DIR");
    private readonly ShellState _shell;
    private readonly ImportWorkspace _workspace;

    private sealed class SignedOut : IAuthBackend
    {
        public string BeginLogin(string redirectUri) => throw new NotSupportedException();
        public Task<ToolsAccount> CompleteLoginAsync(string redirect) => throw new NotSupportedException();
        public ToolsAccount? Active() => null;
        public Task<string?> AccessTokenAsync() => Task.FromResult<string?>(null);
        public Task SignOutAsync(string userId) => Task.CompletedTask;
        public void Dispose() { }
    }

    public ChannelFoldersTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        Environment.SetEnvironmentVariable("TOOLS_SCANNER_DATA_DIR", _root.FullName);
        _shell = new ShellState(Path.Combine(_root.FullName, "preferences.json"), null, [ToolsBrands.Default], _ => new SignedOut());
        _workspace = new ImportWorkspace(_shell, new ImportQueue(Path.Combine(_root.FullName, "queue.json"), []), folders: Path.Combine(_root.FullName, "folders.db"));
    }

    public void Dispose()
    {
        _workspace.Dispose();
        Environment.SetEnvironmentVariable("TOOLS_SCANNER_DATA_DIR", _earlier);
        CultureInfo.CurrentUICulture = _culture;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }

    private FolderPairs Folders => _workspace.Folders!;
    private string Folder(params string[] names) => Directory.CreateDirectory(Path.Combine([_root.FullName, .. names])).FullName;
    private FolderPair Add(ImportChannel channel, string folder) => Folders.Add(channel, folder, true, new FolderChoices(Translate: true));

    private async Task<FolderPairForm> FormAsync(string folder, FolderPair? pair = null, ImportChannel? channel = null)
    {
        var form = new FolderPairForm(_workspace, pair) { Folder = folder };
        if (channel is not null) form.Channel = channel;
        await form.Checking;
        return form;
    }

    private static FolderPair Pair(string id = "p1", bool paused = false, FolderResult? result = null) => new()
    {
        Id = id, ChannelId = Seerah.Id, Channel = Seerah, Folder = "/Volumes/Media/" + id, Paused = paused, FirstCheckDone = true, Result = result,
        LastCheckAt = DateTimeOffset.Now.AddMinutes(-5),
    };

    private static FolderPairView View(FolderPair? pair = null, FolderProblem problem = FolderProblem.None, FolderWork work = FolderWork.None, bool full = false,
        FolderProgress? progress = null, int uploaded = 0, int waiting = 0, int failed = 0, int decide = 0, bool uploading = false, bool started = true) =>
        new(pair ?? Pair(), problem, work, full, progress, null, uploaded + waiting + failed + decide, uploaded, waiting, failed, decide, 0, uploading, started);

    private static FolderPairRow Row(FolderPairView view, IReadOnlyList<FolderFile>? decide = null, IReadOnlyList<FailedVideo>? failed = null)
    {
        var row = new FolderPairRow(view.Pair.Id);
        row.Show(new FolderSnapshot(view, decide ?? [], [], null, failed ?? [], failed is not null));
        return row;
    }

    // ---------------------------------------------------------------- The dialog

    [Fact]
    public async Task A_folder_needs_a_channel_and_to_be_there()
    {
        var form = await FormAsync("");
        Assert.Equal((true, true, false, ""), (form.Subfolders, form.Translate, form.CanSave, form.FolderError));
        form.Channel = Seerah;
        Assert.False(form.CanSave);
        form.Folder = Path.Combine(_root.FullName, "nowhere");
        await form.Checking;
        Assert.False(form.CanSave);
        Assert.NotEqual("", form.FolderError);
        form.Folder = $" \"{Folder("Lessons")}\" ";
        Assert.False(form.CanSave, "not before the folder was looked at");
        await form.Checking;
        Assert.Equal((true, ""), (form.CanSave, form.FolderError));
        Assert.Equal("@seerah\namina@example.com", form.ChannelSummary);
    }

    [Fact]
    public async Task A_new_folder_asks_about_titles_and_one_can_be_told_not_to()
    {
        var form = await FormAsync(Folder("Lessons"), channel: Seerah);
        Assert.True(form.AskTitles);
        form.AskTitles = false;
        Assert.True(await form.SaveAsync());
        var pair = Assert.Single(Folders.Pairs()).Pair;
        Assert.False(pair.AskTitles);
        var edit = await FormAsync(pair.Folder, pair);
        Assert.False(edit.AskTitles);
        edit.AskTitles = true;
        Assert.True(await edit.SaveAsync());
        Assert.True(Assert.Single(Folders.Pairs()).Pair.AskTitles);
    }

    [Fact]
    public async Task A_folder_that_is_or_holds_another_one_is_refused_with_the_reason()
    {
        var lessons = Folder("Media", "Lessons");
        var pair = Add(Seerah, lessons);

        var same = await FormAsync(lessons, channel: Fiqh);
        Assert.False(same.CanSave);
        Assert.Contains("already set up for", same.FolderError);
        Assert.Contains("Seerah Lessons", same.FolderError);
        var inside = await FormAsync(Folder("Media", "Lessons", "2026"), channel: Fiqh);
        Assert.False(inside.CanSave);
        Assert.Contains("inside one that is already set up", inside.FolderError);
        Assert.Contains(lessons, inside.FolderError);
        var around = await FormAsync(Folder("Media"), channel: Fiqh);
        Assert.False(around.CanSave);
        Assert.Contains("A folder inside this one", around.FolderError);
        Assert.False(await around.SaveAsync());
        Assert.Single(Folders.Pairs());

        // Beside it is fine, and so is the pair's own
        Assert.True((await FormAsync(Folder("Media", "Lessons 2"), channel: Seerah)).CanSave);
        Assert.True((await FormAsync(lessons, pair)).CanSave);
    }

    [Fact]
    public async Task Another_folder_added_meanwhile_is_seen_when_it_is_saved()
    {
        var lessons = Folder("Lessons");
        var form = await FormAsync(lessons, channel: Fiqh);
        Assert.True(form.CanSave);
        Add(Seerah, lessons);
        Assert.False(await form.SaveAsync());
        Assert.NotEqual("", form.FolderError);
        Assert.Single(Folders.Pairs());
    }

    [Fact]
    public async Task What_is_chosen_is_saved_and_shown_again()
    {
        var form = await FormAsync(Folder("Lessons"), channel: Seerah);
        (form.Subfolders, form.Translate) = (false, false);
        Assert.True(await form.SaveAsync());
        var pair = Folders.Pairs().Single().Pair;
        Assert.Equal((Seerah.Id, false, false), (pair.ChannelId, pair.Subfolders, pair.Choices.Translate));

        var edit = await FormAsync(pair.Folder, pair);
        Assert.Equal((true, false, false, false), (edit.IsEdit, edit.Subfolders, edit.Translate, edit.OtherChannel));
        edit.Channel = Fiqh;
        Assert.True(edit.OtherChannel);
        Assert.True(await edit.SaveAsync());
        Assert.Equal(Fiqh.Id, Folders.Pairs().Single().Pair.ChannelId);
    }

    [Fact]
    public async Task The_folder_of_a_pair_can_be_away_while_the_pair_is_changed()
    {
        var folder = Folder("Drive");
        var pair = Add(Seerah, folder);
        Directory.Delete(folder);
        var form = await FormAsync(folder, pair);
        form.Translate = false;
        Assert.True(await form.SaveAsync());
        Assert.False(Folders.Pairs().Single().Pair.Choices.Translate);
    }

    // ---------------------------------------------------------------- The page

    [Fact]
    public async Task The_page_follows_the_folders()
    {
        using var _ = _workspace;
        var page = new ChannelFoldersViewModel(_workspace, null);
        Assert.Equal((true, false, false), (page.ShowEmpty, page.HasRows, page.CanCheckAll));
        page.Attach();
        var pair = Add(Seerah, Folder("Lessons"));
        var row = Assert.Single(page.Rows);
        Assert.Equal(("Seerah Lessons", pair.Folder, false), (row.Channel, row.Folder, page.ShowEmpty));
        await page.PauseAsync(row);
        Assert.Same(row, Assert.Single(page.Rows));
        Assert.Equal((true, true, false, "Paused", false), (row.IsPaused, row.CanResume, row.CanPause, row.State, page.CanCheckAll));
        await page.ResumeAsync(row);
        Assert.False(row.IsPaused);
        Assert.False(row.CanShowQueue);
        await page.RemoveAsync(row, finishQueue: false);
        Assert.Empty(page.Rows);
        Assert.True(page.ShowEmpty);
        page.Detach();
    }

    [Theory]
    [InlineData(FolderProblem.DriveGone, false)]
    [InlineData(FolderProblem.ShareAway, false)]
    [InlineData(FolderProblem.FolderEmpty, false)]
    [InlineData(FolderProblem.ChannelGone, true)]
    [InlineData(FolderProblem.NoPermission, true)]
    [InlineData(FolderProblem.ServerOld, false)]
    [InlineData(FolderProblem.ListIncomplete, false)]
    public void A_folder_that_stopped_says_why_and_offers_one_thing_to_do(FolderProblem problem, bool stops)
    {
        var row = Row(View(problem: problem, uploaded: 4));
        Assert.Equal((stops, !stops, false, stops), (row.IsStopped, row.IsWarning, row.IsOk, row.HasFix));
        Assert.DoesNotContain("Folders_", row.State + row.Fix);
        if (stops) Assert.Equal(problem == FolderProblem.ChannelGone ? "Choose another channel" : "Check again", row.Fix);
        // Paused by a person: that is what it says, and nothing asks for them
        var paused = Row(View(Pair(paused: true), problem));
        Assert.Equal((true, false, false, "Paused"), (paused.IsPaused, paused.IsStopped, paused.IsWarning, paused.State));
    }

    [Fact]
    public void Every_problem_has_words_in_both_languages()
    {
        foreach (var language in new[] { "en", "ar" })
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            foreach (var problem in Enum.GetValues<FolderProblem>().Where(p => p != FolderProblem.None))
                Assert.DoesNotContain("Folders_", Row(View(problem: problem)).State);
            foreach (var work in Enum.GetValues<FolderWork>().Where(w => w != FolderWork.None))
                foreach (var progress in new FolderProgress?[] { null, new FolderProgress.Found(3), new FolderProgress.Counted(3, 9), new FolderProgress.Reading(3, 9, new(5_000), new(9_000), TimeSpan.FromHours(3)) })
                foreach (var full in new[] { true, false })
                {
                    var row = Row(View(work: work, full: full, progress: progress));
                    Assert.DoesNotContain("Folders_", row.State + row.CheckNote);
                }
        }
    }

    [Fact]
    public void A_result_says_what_became_of_original_dates()
    {
        var none = FolderCount.None;
        var result = new FolderResult(DateTimeOffset.UtcNow, true, none, new(1_026, 9), none, none, none, none, none);
        Assert.DoesNotContain("original date", Row(View(Pair(result: result))).Result);
        result = result with { Dates = 1_019, DatesKept = 5, DatesFailed = 2 };
        // The last words of a line stay together
        string[] Lines() => Row(View(Pair(result: result))).Result.Replace('\u00A0', ' ').Split('\n')[^3..];
        Assert.Equal(["Videos already on the channel whose original date was sent: 1,019", "Videos that kept the date they already had on the channel: 5", "Original dates that couldn’t be sent: 2. A full recheck tries them again."], Lines());
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        Assert.Contains("١٠١٩", Lines()[0]);
        Assert.Contains("٥", Lines()[1]);
        Assert.Contains("٢", Lines()[2]);
    }

    [Fact]
    public void A_check_shows_how_far_it_is()
    {
        var row = Row(View(work: FolderWork.Dates, full: true, progress: new FolderProgress.Counted(1_240, 2_480)));
        Assert.Equal((true, true, false, 50d), (row.IsBusy, row.ShowProgress, row.ProgressUnknown, row.Progress));
        Assert.Equal(("Full recheck: sending original dates, 1,240 of 2,480", ""), (row.State, row.CheckNote));
        Assert.False(row.CanCheck);
        // Its turn has not come: no bar that moves
        var next = Row(View(work: FolderWork.Queued, full: true));
        Assert.Equal((false, true, false), (next.IsBusy, next.IsWaiting, next.ShowProgress));
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        row = Row(View(work: FolderWork.Dates, full: true, progress: new FolderProgress.Counted(1_240, 2_480)));
        Assert.Contains("١٢٤٠ من ٢٤٨٠", row.State);
        Assert.Equal("دروس السيرة", row.Channel);
    }

    /// <summary>A long check said "… of 151,089,901,082", which nobody could tell was a size.</summary>
    [Fact]
    public void A_check_that_reads_files_says_which_video_and_how_much()
    {
        // The numbers are known, and a few files are still compared
        var first = Pair() with { FirstCheckOpen = true };
        var reading = new FolderProgress.Reading(12, 340, new(62_001_440_000), new(151_089_901_082));
        static (string State, string Note) Said(FolderPairView view)
        {
            var row = Row(view);
            return (row.State.Replace('\u00A0', ' '), row.CheckNote.Replace('\u00A0', ' '));
        }

        Assert.Equal(("First check: reading video 12 of 340 to see if the channel has it, 57.7 GB of 140.7 GB",
            "This check only reads your files. New videos upload at the same time."), Said(View(first, work: FolderWork.Comparing, full: true, progress: reading)));
        Assert.Equal(41, Row(View(first, work: FolderWork.Comparing, full: true, progress: reading)).Progress, 0);
        Assert.Contains("57.7\u00A0GB", Row(View(first, work: FolderWork.Comparing, full: true, progress: reading)).State);
        Assert.Equal(("Full recheck: reading video 12 of 340 to see if the channel has it, 57.7 GB of 140.7 GB", "This check only reads your files. New videos upload at the same time."),
            Said(View(work: FolderWork.Comparing, full: true, progress: reading)));
        Assert.StartsWith("Check: reading video 12 of 340 to see if it changed since it was uploaded, 57.7 GB of", Said(View(work: FolderWork.Rereading, progress: reading)).State);

        string Left(double minutes) => Said(View(first, work: FolderWork.Comparing, full: true, progress: reading with { Left = TimeSpan.FromMinutes(minutes) })).Note.Split('\n')[0];
        Assert.Equal(["About 1 minute left", "About 8 minutes left", "About 25 minutes left", "About 90 minutes left", "About 2 hours left", "About 13 hours left"],
            new[] { 0.2, 7.3, 24, 89, 95, 780 }.Select(Left));

        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        var arabic = Said(View(first, work: FolderWork.Comparing, full: true, progress: reading));
        Assert.Equal(("الفحص الأول: يُقرأ المرئي ١٢ من ٣٤٠ لمعرفة هل هو على القناة، ٥٧٫٧ غيغابايت من ١٤٠٫٧ غيغابايت", "هذا الفحص يقرأ ملفاتك فقط، وتُرفع المرئيات الجديدة في أثنائه."), arabic);
        Assert.Equal(["بقي نحو دقيقة", "بقي نحو ٨ دقائق", "بقي نحو ٢٥ دقيقة", "بقي نحو ساعتين"], new[] { 0.2, 7.3, 24, 120 }.Select(Left));
        foreach (var work in new[] { FolderWork.Comparing, FolderWork.Rereading })
        {
            var (state, note) = Said(View(work: work, full: true, progress: reading with { Left = TimeSpan.FromMinutes(24) }));
            Assert.DoesNotMatch("[A-Za-z0-9]", state + note);
        }
    }

    /// <summary>"0 on the channel" stood there for hours while the first check was still finding that out.</summary>
    [Fact]
    public void Counts_are_not_zero_before_the_first_check_knows_them()
    {
        var first = Pair() with { FirstCheckDone = false };
        var row = Row(View(first, work: FolderWork.ReadingChannel, full: true, waiting: 340, progress: new FolderProgress.Found(300)));
        Assert.Equal(("First check: getting the channel’s videos, 300 so far", "Nothing uploads from this folder until the channel’s videos are known."), (row.State, row.CheckNote.Replace('\u00A0', ' ')));
        Assert.Equal((false, "Comparing with the channel’s videos", false, false), (row.CountsKnown, row.CountsText, row.AnyToDecide, row.NoneToDecide));
        Assert.Equal("Comparing with the channel’s videos", Row(View(first, work: FolderWork.Queued, full: true)).CountsText);
        Assert.Equal("Not checked yet", Row(View(first with { Paused = true })).CountsText);
        Assert.Equal("Not checked yet", Row(View(first, FolderProblem.DriveGone)).CountsText);
        row = Row(View(uploaded: 1_171, decide: 1));
        Assert.Equal((true, "", "1,171", true, false), (row.CountsKnown, row.CountsText, row.OnChannel, row.AnyToDecide, row.NoneToDecide));
        // A later full recheck keeps what is known
        Assert.True(Row(View(work: FolderWork.Comparing, full: true)).CountsKnown);

        using var _ = _workspace;
        var dashboard = new DashboardViewModel(_workspace, null);
        dashboard.Show(new([View(first, work: FolderWork.Listing, full: true, waiting: 340)], []));
        Assert.Equal(("", "", "Comparing with the channel’s videos"), (dashboard.Uploaded, dashboard.Waiting, dashboard.CountsText));
        dashboard.Show(new([View(first, work: FolderWork.Listing, full: true, waiting: 340), View(Pair("p2"), uploaded: 212, waiting: 3)], []));
        Assert.Equal(("212", "3", ""), (dashboard.Uploaded, dashboard.Waiting, dashboard.CountsText));
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        Assert.Equal("تُقارن بمرئيات القناة", Row(View(first, work: FolderWork.ReadingChannel, full: true)).CountsText);
    }

    /// <summary>The numbers come from the channel's list at once; the few files in doubt are a small number of their own.</summary>
    [Fact]
    public void The_counts_and_the_channels_total_show_while_a_few_files_are_still_compared()
    {
        static FolderCount Of(int files) => new(files, files * 1_000_000_000L);
        var result = new FolderResult(DateTimeOffset.UtcNow, true, Of(39), Of(298), FolderCount.None, FolderCount.None, FolderCount.None, FolderCount.None, FolderCount.None) { OnChannel = 512, InFolder = 340, Comparing = 3 };
        var view = View(Pair(result: result) with { FirstCheckOpen = true, FullCheckWanted = true }, work: FolderWork.Settling, full: true, progress: new FolderProgress.Counted(1, 4), uploaded: 298, waiting: 39) with { Comparing = 3 };
        static string[] Lines(FolderPairRow row) => row.Result.Replace('\u00A0', ' ').Split('\n');
        var row = Row(view);
        Assert.Equal((true, "298", "39", "Being compared with the channel’s videos: 3"), (row.CountsKnown, row.OnChannel, row.Waiting, row.Comparing));
        Assert.Equal("First check: comparing files here with the channel’s videos, 1\u00A0of\u00A04", row.State);
        Assert.Equal(["The channel has 512 videos. 298 of the 340 in this folder are already there. 39 (36.3 GB) to upload.", "Being compared with the channel’s videos: 3"], Lines(row));
        Assert.Equal("Of those already there, matched only by name and length: 12 (11.2 GB)", Lines(Row(View(Pair(result: result with { ByLength = Of(12) }))))[1]);
        Assert.StartsWith("The channel has 1 video. ", Lines(Row(View(Pair(result: result with { OnChannel = 1 }))))[0]);
        Assert.Equal("", Row(View(Pair(result: result with { Comparing = 0 }))).Comparing);
        Assert.StartsWith("This check reads every video the channel may have", Row(View(Pair() with { ReadWhole = true }, work: FolderWork.Comparing, full: true)).CheckNote);

        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        row = Row(view);
        Assert.Equal(["مرئيات القناة: ٥١٢. في هذا المجلد ٣٤٠، منها على القناة ٢٩٨. للرفع: ٣٩ (٣٦٫٣ غيغابايت).", "قيد المقارنة بمرئيات القناة: ٣"], Lines(row));
        Assert.DoesNotMatch("[A-Za-z0-9]", row.State + row.CheckNote + row.Comparing + row.Result);
    }

    [Fact]
    public void A_file_says_how_it_was_recognised_and_can_be_uploaded_anyway()
    {
        FolderFile File(string path, MatchedBy how, FolderFileState state = FolderFileState.OnChannel) => new() { Path = path, Size = 5_000_000, State = state, Matched = how, Found = state == FolderFileState.OnChannel ? FolderFound.There : FolderFound.Unclear };
        var row = Row(View());
        var there = Assert.Single(FolderWords.Groups(row, [File("a.mp4", MatchedBy.Name), File("b.mp4", MatchedBy.Edges), File("c.mp4", MatchedBy.Duration), File("d.mp4", MatchedBy.None)], [], []));
        Assert.Equal(["Upload anyway", "", "Upload anyway", ""], there.Files.Select(f => f.Yes));
        Assert.Equal(["Recognized by its size and file name", "Recognized by its size, beginning and end", "Recognized by its size and duration", "4.8 MB"], there.Files.Select(f => f.Detail.Split('\n')[^1]));
        Assert.Equal((false, false), (there.HasAll, there.Files[0].HasNo));

        row = Row(View(decide: 2), [File("x.mp4", MatchedBy.None, FolderFileState.Unclear), File("y.mp4", MatchedBy.None, FolderFileState.Unclear)]);
        var unclear = Assert.Single(row.Decisions);
        Assert.Equal(("Perhaps already on the channel: 2", "Upload all", "All already there", true), (unclear.Title, unclear.YesAll, unclear.NoAll, unclear.HasNoAll));
        Assert.Equal(("Upload", "Already there"), (unclear.Files[0].Yes, unclear.Files[0].No));
    }

    [Theory]
    [InlineData("en", "Matched by name and length: 1", "Upload anyway", "On the channel, 10 min 0 s long:", "Perhaps this one on the channel, 10 min 0 s long:", "Same length, another name.")]
    [InlineData("ar", "عُرفت من الاسم والمدة: ١", "ارفعه مع ذلك", "على القناة، ومدته ١٠ د ٠ ث:", "لعله هذا المرئي على القناة، ومدته ١٠ د ٠ ث:", "المدة نفسها والاسم مختلف.")]
    public void A_file_is_shown_beside_the_video_it_is_or_may_be(string language, string title, string yes, string there, string perhaps, string why)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        FolderFile File(FolderFileState state, FolderFound found, MatchedBy how, Likeness may) =>
            new() { Path = "a.mp4", Size = 5_000_000, State = state, Found = found, Matched = how, MayBe = may, Seconds = 600, LikeName = "Patience", LikeSeconds = 600 };
        var group = Assert.Single(FolderWords.Groups(Row(View()), [File(FolderFileState.OnChannel, FolderFound.There, MatchedBy.NameLength, Likeness.None)], [], []));
        Assert.Equal((title, yes), (group.Title, group.Files[0].Yes));
        Assert.Equal([there, "Patience"], group.Files[0].Detail.Split('\n')[1..3]);
        var unclear = Assert.Single(Row(View(decide: 1), [File(FolderFileState.Unclear, FolderFound.Unclear, MatchedBy.None, Likeness.Length)]).Decisions);
        Assert.Equal([perhaps, "Patience", why], unclear.Files[0].Detail.Split('\n')[1..]);
    }

    [Fact]
    public void Each_way_a_file_is_recognised_or_held_has_its_words()
    {
        foreach (var language in new[] { "en", "ar" })
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            foreach (var why in Enum.GetValues<Likeness>().Where(w => w != Likeness.None)) Assert.DoesNotContain("Folders_", Loc.Get("Folders_MayBe_" + why));
            foreach (var how in Enum.GetValues<MatchedBy>().Where(w => w != MatchedBy.None)) Assert.DoesNotContain("Folders_", Loc.Get("Folders_Matched_" + how));
        }
    }

    /// <summary>Another channel starts again from the first check, so the old counts go too.</summary>
    [Fact]
    public async Task Another_channel_makes_the_counts_unknown_again()
    {
        var pair = Add(Seerah, Folder("Lessons"));
        await Folders.EditAsync(pair.Id, Fiqh, pair.Folder, true, pair.Choices);
        Assert.False(Folders.Pairs().Single().CountsKnown);
    }

    /// <summary>The same from the check itself: two files of the sizes the channel has, read by the real check.</summary>
    [Theory]
    [InlineData("en", "reading video 2 of 2", "38.1 MB of 95.4 MB", "40,000,000|100,000,000")]
    [InlineData("ar", "يُقرأ المرئي ٢ من ٢", "٣٨٫١ ميغابايت من ٩٥٫٤ ميغابايت", "٤٠٠٠٠٠٠٠|١٠٠٠٠٠٠٠٠")]
    public async Task The_first_check_never_shows_a_raw_size(string language, string video, string size, string raw)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        var culture = CultureInfo.CurrentUICulture;
        var folder = Folder("Lessons");
        foreach (var (name, length) in new[] { ("a.mp4", 40_000_000), ("b.mp4", 60_000_000) })
        {
            using var file = File.Create(Path.Combine(folder, name));
            file.SetLength(length);
        }
        var source = new AlUmmahNow.ToolsCore.Import.Sources.SourceAccess(new AlUmmahNow.ToolsCore.Import.Sources.UnixNetworkPaths(), new AlUmmahNow.ToolsCore.Import.Sources.SourceFileSystem(), TimeProvider.System, (_, _) => Task.CompletedTask);
        using var queue = new ImportQueue(Path.Combine(_root.FullName, "own-queue.json"), []);
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("token"), new SameSizes());
        using var pairs = new FolderPairs(Path.Combine(_root.FullName, "own-folders.db"), queue, api, source);
        var said = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pairs.Changed += _ =>
        {
            CultureInfo.CurrentUICulture = culture;
            if (pairs.Pairs() is not [var view]) return;
            said.Enqueue(FolderWords.State(view).Replace('\u00A0', ' '));
            if (view.Pair is { FirstCheckDone: true, FirstCheckOpen: false }) done.TrySetResult();
        };
        pairs.Start();
        pairs.Add(Seerah, folder, true, new FolderChoices());
        await done.Task.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Contains(said, s => s.Contains(video) && s.Contains(size));
        foreach (var number in raw.Split('|')) Assert.DoesNotContain(said, s => s.Contains(number));
    }

    /// <summary>A channel with other videos of the same two sizes, so the folder's files are read to tell them apart.</summary>
    private sealed class SameSizes : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var result = request.RequestUri!.AbsolutePath.EndsWith("/batches", StringComparison.Ordinal)
                ? "{\"batch\":{\"id\":\"batch-1\",\"channelId\":\"ch_seerah\",\"name\":\"x\"}}"
                : (request.RequestUri.AbsolutePath.EndsWith("/videos", StringComparison.Ordinal) ? "{\"videos\":[" : "{\"files\":[") + string.Join(",", new[] { ("a", 40_000_000), ("b", 60_000_000) }.Select(f => request.RequestUri.AbsolutePath.EndsWith("/videos", StringComparison.Ordinal)
                    ? $"{{\"videoId\":\"v{f.Item1}\",\"video\":\"there\",\"fileSize\":{f.Item2},\"fileName\":\"other {f.Item1}.mp4\"}}" :
                    $"{{\"sha256\":\"{new string(f.Item1[0], 64)}\",\"fileName\":\"other {f.Item1}.mp4\",\"fileSize\":{f.Item2},\"itemId\":\"i{f.Item1}\",\"videoId\":\"v{f.Item1}\",\"video\":\"there\"}}")) + "],\"next\":null}";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"success\":true,\"result\":" + result + "}", System.Text.Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public void Deleted_and_changed_videos_are_asked_about_and_the_failed_ones_can_be_tried_again()
    {
        FolderFile File(string path, FolderFileState state) => new() { Path = path, Size = 5_000_000, State = state };
        var row = Row(View(decide: 3, failed: 5), [File("a.mp4", FolderFileState.Deleted), File("b.mp4", FolderFileState.Deleted), File("c.mp4", FolderFileState.Changed)],
            Enumerable.Range(1, 5).Select(n => new FailedVideo("q" + n, n + ".mp4", "Why", CanRetry: n != 2)).ToList());
        Assert.Equal(["Deleted on the site: 2", "Changed since they were uploaded: 1"], row.Decisions.Select(g => g.Title));
        Assert.Equal((true, "Upload all again", false), (row.Decisions[0].HasAll, row.Decisions[0].YesAll, row.Decisions[1].HasAll));
        Assert.Equal(["a.mp4", "b.mp4"], row.Decisions[0].Paths);
        Assert.Equal("Upload again: a.mp4", row.Decisions[0].Files[0].YesName);
        Assert.Equal((3, true, true), (row.FailedVideos.Count, row.HasMoreFailed, row.CanRetryAll));
        Assert.Equal(["q1", "q3", "q4", "q5"], row.FailedIds);
        Assert.Equal("Try again now: 1.mp4", row.FailedVideos[0].RetryName);

        // The same again: the lists stay, and with them where a keyboard is
        var group = row.Decisions[0];
        row.Show(new FolderSnapshot(View(decide: 3, uploaded: 9), [File("a.mp4", FolderFileState.Deleted), File("b.mp4", FolderFileState.Deleted), File("c.mp4", FolderFileState.Changed)], [], null, [], true));
        Assert.Same(group, row.Decisions[0]);
        Assert.Empty(row.FailedVideos);
    }

    [Theory]
    [InlineData(4, 4, 4)]
    [InlineData(3, 4, 2)]
    [InlineData(2, 4, 2)]
    [InlineData(3, 3, 3)]
    [InlineData(2, 3, 2)]
    public void Four_figures_are_one_row_or_two_of_two(int fit, int tiles, int columns) => Assert.Equal(columns, TileGrid.Unorphaned(fit, tiles));

    /// <summary>A text whose key says no property stays the English of the page (three captions of the dashboard did).</summary>
    [Fact]
    public void Every_named_text_of_a_page_is_in_both_languages()
    {
        var app = Path.Combine(Path.GetDirectoryName(Here())!, "..", "AlUmmahNow.VisualImporterUno");
        var pages = new[] { "Views", "Shell" }.SelectMany(folder => Directory.GetFiles(Path.Combine(app, folder), "*.xaml")).ToList();
        Assert.NotEmpty(pages);
        foreach (var language in new[] { "en", "ar" })
        {
            var keys = System.Xml.Linq.XDocument.Load(Path.Combine(app, "Strings", language, "Resources.resw")).Descendants("data").Select(d => (string)d.Attribute("name")!)
                .Where(name => name.Contains('.')).Select(name => name.Split('.')[0]).ToHashSet();
            Assert.Empty(pages.SelectMany(page => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(page), "x:Uid=\"([^\"]+)\"").Select(m => m.Groups[1].Value))
                .Distinct().Where(uid => !keys.Contains(uid)).Select(uid => language + " " + uid));
        }

        static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
    }

    // ---------------------------------------------------------------- Dashboard and notifications

    [Fact]
    public void The_dashboard_counts_what_works_and_lists_what_needs_somebody()
    {
        using var _ = _workspace;
        var dashboard = new DashboardViewModel(_workspace, null);
        Assert.Equal(("–", "–", "–", "0", true), (dashboard.Working, dashboard.Uploaded, dashboard.Waiting, dashboard.NeedsYou, dashboard.HasNoProblems));

        dashboard.Show(new([
            View(Pair("p1"), uploaded: 1_000, waiting: 7),
            View(Pair("p2"), FolderProblem.DriveGone, uploaded: 200),
            View(Pair("p3"), FolderProblem.NoPermission),
            View(Pair("p4", paused: true), FolderProblem.ChannelGone),
            View(Pair("p5"), failed: 2, decide: 3),
        ], [new("ch1", "Seerah Lessons", 3), new("ch2", "Fiqh Circles", 1)]));
        Assert.Equal(("2", "2 of 5 working", "1,200", "7"), (dashboard.Working, dashboard.WorkingCaption, dashboard.Uploaded, dashboard.Waiting));
        // Two failed, three to decide, one stopped and four added by hand; a drive that is away comes back by itself
        Assert.Equal("10", dashboard.NeedsYou);
        Assert.Equal(["p2", "p3", "p5", null, null], dashboard.Problems.Select(p => p.PairId));
        Assert.Equal([true, false, false, false, false], dashboard.Problems.Select(p => p.GoesOn));
        Assert.Equal("Couldn’t be uploaded: 2\nFor you to decide: 3", dashboard.Problems[2].Text);
        Assert.Equal(("ch1", "Seerah Lessons", "Added by hand\nCouldn’t be uploaded: 3"), (dashboard.Problems[3].ChannelId, dashboard.Problems[3].Title, dashboard.Problems[3].Text));
    }

    [Fact]
    public void A_folder_that_needs_somebody_is_said_once()
    {
        var alerts = new FolderAlerts();
        // What waited already when the app opened is on the pages; a folder that stopped is said
        Assert.Contains("can’t add videos", Assert.Single(alerts.News([View(Pair("p1"), failed: 2, decide: 1), View(Pair("p2"), FolderProblem.NoPermission)])));
        Assert.Empty(alerts.News([View(Pair("p1"), failed: 3, decide: 1), View(Pair("p2"), FolderProblem.NoPermission)]));
        // Away for a while is no news
        Assert.Empty(alerts.News([View(Pair("p1"), FolderProblem.DriveGone), View(Pair("p2"))]));
        Assert.Equal("Seerah Lessons\n/Volumes/Media/p1\nCouldn’t be uploaded: 1", Assert.Single(alerts.News([View(Pair("p1"), failed: 1), View(Pair("p2"))])));
        // Each video that waits for a title does not go up; a caption file nobody answered about does not hide that
        FolderPairView[] Waits(int decide, params long[] titles) => [View(Pair("p1"), failed: 1, decide: decide) with { AskedTitles = titles }, View(Pair("p2"))];
        Assert.Single(alerts.News(Waits(1)));
        Assert.Equal("Seerah Lessons\n/Volumes/Media/p1\nFor you to decide: 2", Assert.Single(alerts.News(Waits(2, 7))));
        Assert.Empty(alerts.News(Waits(2, 7)));
        Assert.Single(alerts.News(Waits(4, 7, 8, 9)));
        // One changes, and is not counted until it stands still: no news, also when it is the only one
        Assert.Empty(alerts.News(Waits(3, 7, 9)));
        Assert.Empty(alerts.News(Waits(4, 7, 8, 9)));
        Assert.Empty(alerts.News(Waits(0)));
        Assert.Empty(alerts.News(Waits(1, 8)));
        // As many as before, and another one
        Assert.Single(alerts.News(Waits(1, 10)));
        // Paused: nobody waits for it
        Assert.Empty(alerts.News([View(Pair("p1"), failed: 1), View(Pair("p2", paused: true), FolderProblem.ChannelGone)]));
    }

    [Fact]
    public void A_file_that_took_the_place_of_one_that_was_left_out_has_a_group_of_its_own()
    {
        static FolderFile File(string path, bool replaced) => new() { Path = path, Size = 5, State = FolderFileState.TakenOut, Replaced = replaced };
        var row = Row(View(decide: 2), [File("a.mp4", false), File("b.mp4", true)]);
        Assert.Equal([("Taken out of the queue: 1", "a.mp4"), ("Left out, and changed since: 1", "b.mp4")], row.Decisions.Select(g => (g.Title, g.Files.Single().Path)));
        Assert.Equal(("Upload", "Leave out"), (row.Decisions[1].Files[0].Yes, row.Decisions[1].Files[0].No));
    }

    [Theory]
    [InlineData("en", "Caption files left out: 2", "Ask again", "Ask about all again")]
    [InlineData("ar", "ملفات ترجمة تُركت: ٢", "اسأل من جديد", "اسأل عن الكل من جديد")]
    public void Caption_files_that_were_left_out_are_listed_beside_the_videos_that_were_with_a_way_back(string language, string title, string again, string all)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        static FolderFile File(string path, string? said, MatchedBy matched = MatchedBy.None) => new()
        {
            Path = path, Size = 5, State = FolderFileState.OnChannel, ItemId = "item", Matched = matched,
            Answer = new() { Captions = [new CaptionAnswer(new CaptionMark(".srt", 9, 9), said)] },
        };
        var (left, chosen) = (File("Zakah/gold.mp4", null, MatchedBy.Name), File("b.mp4", "ar"));
        Assert.Equal((true, false), (left.HasLeftCaptions, chosen.HasLeftCaptions));
        var group = Assert.Single(FolderWords.Groups(Row(View()), [], [], [left, File("c.mp4", null)]));
        Assert.Equal((title, all, true, false, true), (group.Title, group.YesAll, group.HasAll, group.HasNoAll, group.AsksAgain));
        // About its caption file, although the video was recognized by little
        Assert.Equal(("Zakah/gold.mp4", again, true, "gold.srt"), (group.Files[0].Path, group.Files[0].Yes, group.Files[0].AsksAgain, group.Files[0].Detail.Split('\n')[1]));
    }

    // ---------------------------------------------------------------- The queue, of one folder

    [Fact]
    public async Task The_queue_shows_and_acts_on_one_folders_videos()
    {
        var (first, second) = (Add(Seerah, Folder("Lessons")), Add(Fiqh, Folder("Circles")));
        _workspace.Queue.Add([Item("hand"), Item("first-1", first.Id), Item("first-2", first.Id), Item("second", second.Id), Item("hand-done", null, StepStatus.Done), Item("first-done", first.Id, StepStatus.Done)]);
        using var view = new QueueViewModel(_shell, _workspace, dispatcher: null);
        string[] Shown() => [.. view.QueueRows.Select(row => row.Id)];
        Assert.Equal([null, "", first.Id, second.Id], view.QueueSources.Select(s => s.PairId));
        Assert.Equal((true, true, 6), (view.HasQueueSources, view.ShowsEverything, Shown().Length));

        view.ShowFrom(first.Id);
        Assert.Equal(["first-1", "first-2", "first-done"], Shown());
        Assert.False(view.ShowsEverything);
        view.QueueFilter = QueueGroup.InProgress;
        Assert.Equal(["first-1", "first-2"], Shown());
        await view.PauseAllCommand.ExecuteAsync(null);
        Assert.Equal(["first-1", "first-2"], _workspace.Queue.Items.Where(i => i.Phase == ItemPhase.Paused).Select(i => i.Id));
        view.QueueFilter = QueueGroup.All;
        await view.ClearFinishedCommand.ExecuteAsync(null);
        Assert.Null(_workspace.Queue.Find("first-done"));
        view.ShowFrom("");
        Assert.Equal(["hand", "hand-done"], Shown());
        // A folder that is not there any more: everything again
        view.ShowFrom(second.Id);
        await Folders.RemoveAsync(second.Id, finishQueue: true);
        view.ShowFrom("gone");
        Assert.True(view.ShowsEverything);
    }

    [Theory]
    [InlineData("en", "Not uploaded yet: 3", "Its info file can’t be read", "The folder’s info table can’t be read", "The date or visibility in its info file can’t be understood")]
    [InlineData("ar", "لم تُرفع بعد: ٣", "تعذّرت قراءة ملف بياناته", "تعذّرت قراءة جدول بيانات المجلد", "تعذّر فهم التاريخ أو الظهور في ملف بياناته")]
    public void Videos_that_wait_for_their_info_file_are_listed_with_the_reason(string language, string title, string info, string table, string unclear)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        static string Plain(string text) => text.Replace('\u00A0', ' ');
        var files = new[] { ("a.mp4", "info_unreadable"), ("b.mp4", "table_unreadable"), ("c.mp4", "value_unclear") }
            .Select(f => new FolderFile { Path = f.Item1, Size = 5, State = FolderFileState.New, Reason = f.Item2 }).ToArray();
        var row = new FolderPairRow("pair");
        var snapshot = new FolderSnapshot(View(uploaded: 9, waiting: 3) with { Held = 3 }, [], [], null, [], false) { Held = files };
        row.Show(snapshot);
        Assert.True(row.HasHeld);
        var group = Assert.Single(row.Held);
        Assert.Equal((title, true, false), (Plain(group.Title), group.HasBody, group.HasAll));
        Assert.Equal([info, table, unclear], group.Files.Select(f => Plain(f.Detail.Split('\n')[^1])));
        Assert.All(group.Files, f => Assert.False(f.HasYes || f.HasNo));

        row.Show(snapshot with { Held = [] });
        Assert.False(row.HasHeld);
    }

    private QueueItem Item(string name, string? pair = null, StepStatus status = StepStatus.Pending) => new()
    {
        Id = name,
        PairId = pair,
        Video = new ScannedVideo(Path.Combine(_root.FullName, name + ".mp4"), 16, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = name }, []),
        Steps = [new StepState { Kind = ImportStepKind.Hash, Status = status }],
    };

    private sealed class SlowTitles : ITitleSite
    {
        public int Looks;
        public readonly TaskCompletionSource Go = new();
        public IReadOnlyList<FolderFile> OnChannel(string pair) => [new() { Path = "1.mp4", State = FolderFileState.OnChannel, Sha256 = "a" }, new() { Path = "2.mp4", State = FolderFileState.OnChannel, Sha256 = "b" }];
        public IReadOnlyDictionary<string, ScannedVideo> Read(string pair, IReadOnlyCollection<string> paths, CancellationToken ct) => paths.ToDictionary(p => p, p =>
            new ScannedVideo("/f/" + p, 5, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = Path.GetFileNameWithoutExtension(p) }, []));
        public async Task<ExistingPlaceholderTitle?> FindAsync(string channel, string sha256, CancellationToken ct)
        {
            Interlocked.Increment(ref Looks);
            await Go.Task;
            return Found ? new("item-" + sha256, "video-" + sha256, "1", "snapshot") : null;
        }
        public bool Found;
        public int Suggested;
        public Task<TitleSuggestion> SuggestAsync(string excerpt, string video, string channel)
        {
            Interlocked.Increment(ref Suggested);
            return Task.FromResult(new TitleSuggestion("زكاة الذهب", "Zakah on Gold"));
        }
        public Task UpdateAsync(ExistingPlaceholderTitle target, TitleSuggestion title) => throw new NotSupportedException();
    }

    [Fact]
    public async Task One_check_of_titles_runs_at_a_time_and_ends_with_its_folder()
    {
        var site = new SlowTitles();
        var page = new ChannelFoldersViewModel(_workspace, null) { Titles = site };
        var row = new FolderPairRow("p1");
        row.Show(new FolderSnapshot(View(uploaded: 2), [], [], null, [], false));
        var run = page.CheckTitlesAsync(row);
        row.Show(new FolderSnapshot(View(uploaded: 2), [], [], null, [], false));
        Assert.False(row.CanCheckTitles);
        var check = row.Fixes.Check;
        // Not waited for: one that did start would wait for the site
        _ = page.CheckTitlesAsync(row);
        Assert.Same(check, row.Fixes.Check);
        page.CloseTitles(row);
        site.Go.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(site.Looks, 0, 1);
    }

    [Fact]
    public async Task Nothing_more_is_asked_about_a_folder_that_was_removed()
    {
        var pair = Add(Seerah, Folder("Lessons"));
        var site = new SlowTitles();
        var page = new ChannelFoldersViewModel(_workspace, null) { Titles = site };
        page.Attach();
        var row = Assert.Single(page.Rows);
        row.Fixes.Show(new TitleCheck(site, row.Pair, () => { }));
        var run = row.Fixes.Check!.RunAsync();
        Assert.Equal(1, site.Looks);
        await Folders.RemoveAsync(pair.Id, finishQueue: false);
        page.Refresh();
        for (var i = 0; i < 100 && page.Rows.Count > 0; i++) await Task.Delay(20);
        Assert.Empty(page.Rows);
        site.Go.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, site.Looks);
        page.Detach();
    }

    /// <summary>The window's thread: what is posted runs here, and only while it is waited for.</summary>
    private sealed class Window
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _posted = new();
        public int Thread { get; private set; } = -1;
        public void Post(Action act) => _posted.Add(act);
        public void Until(Func<bool> done)
        {
            Thread = Environment.CurrentManagedThreadId;
            for (var left = DateTime.UtcNow.AddSeconds(10); !done() && DateTime.UtcNow < left;)
                if (_posted.TryTake(out var act, 20)) act();
            Thread = -1;
            Assert.True(done());
        }
        /// <summary>Nothing more comes for longer than a page waits before it reads again.</summary>
        public void Quiet()
        {
            Thread = Environment.CurrentManagedThreadId;
            while (_posted.TryTake(out var act, 800)) act();
            Thread = -1;
        }
    }

    [Fact]
    public async Task A_folder_that_is_added_while_the_page_is_open_has_its_titles_checked_and_suggested()
    {
        var (window, site) = (new Window(), new SlowTitles { Found = true });
        var page = new ChannelFoldersViewModel(_workspace, null, post: window.Post);
        page.Attach();
        Add(Seerah, Folder("Lessons"));
        window.Until(() => page.Rows.Count == 1);
        var list = page.Rows[0].Fixes;
        var elsewhere = 0;
        list.Rows.CollectionChanged += (_, _) => { if (Environment.CurrentManagedThreadId != window.Thread) elsewhere++; };
        var check = new TitleCheck(site, page.Rows[0].Pair, page.Refresh);
        list.Show(check);
        site.Go.SetResult();
        var run = Task.Run(check.RunAsync);
        window.Until(() => list.Rows.Count(r => r.CanSend) == 2);
        Assert.Equal((2, 0), (site.Suggested, elsewhere));
        await run;
        page.Detach();
    }

    [Fact]
    public async Task The_page_in_another_language_goes_on_with_a_check_of_titles()
    {
        Add(Seerah, Folder("Lessons"));
        var (window, site) = (new Window(), new SlowTitles { Found = true });
        var page = new ChannelFoldersViewModel(_workspace, null, post: window.Post);
        page.Attach();
        var check = new TitleCheck(site, Assert.Single(page.Rows).Pair, page.Refresh);
        page.Rows[0].Fixes.Show(check);
        var run = Task.Run(check.RunAsync);
        window.Until(() => site.Looks == 1);

        var next = new ChannelFoldersViewModel(_workspace, null, post: window.Post);
        ((IKeptPage)next).TakeChoices(page);
        next.Attach();
        page.Detach();
        // From here on only the check tells the new page of anything
        window.Quiet();
        site.Go.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        var list = Assert.Single(next.Rows).Fixes;
        Assert.Same(check, list.Check);
        window.Until(() => list.Rows.Count(r => r.CanSend) == 2);
        Assert.Equal((2, 2), (site.Looks, site.Suggested));
        next.Detach();
    }
}
