using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.ViewModels;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// Made-up channel folders for the demo (<c>TOOLS_DEMO_FOLDERS=list|empty|first|counted|settled|matched|incomplete|whole|recheck|result|dates|held|decide|asks|asks-none|asks-caption|asks-limit|asks-done|failed|away|stopped|paused|many|before</c>):
/// no folder is read and nothing is uploaded.
/// </summary>
internal static class DemoFolders
{
    private const long Mb = 1024 * 1024;

    public static string Scene => Environment.GetEnvironmentVariable("TOOLS_DEMO_FOLDERS") ?? "";

    private static DateTimeOffset Now => DemoImport.Now;

    public const string NewFolder = "/Volumes/Media/Circles/Seerah evenings 2026";
    public const string FolderInside = "/Volumes/Media/Lessons/Fiqh of Fasting";

    /// <summary>How many of the first pair's files are in the queue, for the dialog that removes it.</summary>
    public const int InQueue = 12;

    private static FolderPair Pair(string id, int channel, string folder, FolderResult? result = null, int minutesAgo = 9) => new()
    {
        Id = id,
        ChannelId = DemoImport.Channels[channel].Id,
        Channel = DemoImport.Channels[channel],
        Folder = folder,
        Choices = new(Transcribe: true, Translate: true),
        CreatedAt = Now.AddDays(-20),
        FirstCheckDone = true,
        LastCheckAt = Now.AddMinutes(-minutesAgo),
        Result = result,
    };

    private static FolderPairView View(FolderPair pair, int uploaded = 0, int waiting = 0, int failed = 0, int decide = 0, int leftOut = 0, bool uploading = false,
        FolderProblem problem = FolderProblem.None, FolderWork work = FolderWork.None, bool full = false, FolderProgress? progress = null, bool started = true) =>
        new(pair, problem, work, full, progress, work == FolderWork.None && (problem == FolderProblem.None || FolderPairs.Heals(problem)) ? Now.AddMinutes(6) : null, uploaded + waiting + failed + decide + leftOut,
            uploaded, waiting, failed, decide, leftOut, uploading, started);

    private static FolderPair Lessons(FolderResult? result = null) => Pair("pair_lessons", 0, "/Volumes/Media/Lessons", result);
    private static FolderPair Circles(FolderResult? result = null) => Pair("pair_circles", 1, "/Volumes/Media/Circles/Ready to publish", result, 4);
    private static FolderPair Recitations(FolderResult? result = null) => Pair("pair_recitations", 2, "/Volumes/Archive/Recitations", result, 51);

    private static FolderCount Count(int files, long mb) => new(files, mb * Mb);

    private static readonly FolderResult FirstResult = new(Now.AddMinutes(-34), true, Count(148, 214_300), Count(1_026, 1_502_000), Count(3, 910), FolderCount.None, FolderCount.None, FolderCount.None, FolderCount.None) { Dates = 1_019 };
    /// <summary>340 files against a channel of 512 videos: the list alone says it for all but three</summary>
    private static readonly FolderResult CountedResult = new(Now, true, Count(39, 59_400), Count(298, 436_000), FolderCount.None, FolderCount.None, FolderCount.None, FolderCount.None, FolderCount.None) { OnChannel = 512, InFolder = 340, Comparing = 3 };
    private static readonly FolderResult SettledResult = new(Now.AddMinutes(-7), true, Count(37, 56_300), Count(298, 436_000), FolderCount.None, FolderCount.None, FolderCount.None, FolderCount.None, FolderCount.None) { OnChannel = 512, InFolder = 340, Unclear = Count(5, 5_935), ByLength = Count(12, 16_840) };
    private static readonly FolderResult FullResult = new(Now.AddMinutes(-12), false, Count(2, 3_120), Count(1_171, 1_713_000), Count(3, 910), Count(2, 2_460), Count(1, 1_310), Count(4, 0), Count(2, 0)) { Dates = 12, DatesKept = 3, DatesFailed = 2 };

    private static FolderFile File(string path, int mb, FolderFileState state, FolderFound found = FolderFound.None, string? reason = null, bool side = false, bool info = false) =>
        new() { Path = path, Size = mb * Mb, State = state, Found = found, Reason = reason, SideFound = side, InfoFound = info };

    private static readonly FolderFile[] Decide =
    [
        File("Fiqh of Zakat/Zakat on gold and silver.mp4", 1_240, FolderFileState.Deleted, FolderFound.Deleted),
        File("Fiqh of Zakat/Who may receive zakat.mp4", 1_220, FolderFileState.Deleted, FolderFound.Deleted),
        File("Fiqh of Fasting/Intention and its time.mp4", 1_310, FolderFileState.Changed, FolderFound.Changed),
        File("Questions/Combining prayers while travelling.mp4", 640, FolderFileState.TakenOut),
        Replaced("Questions/Zakat on savings.mp4", 705),
    ];

    private static FolderFile Replaced(string path, int mb)
    {
        var file = File(path, mb, FolderFileState.TakenOut);
        file.Replaced = true;
        return file;
    }

    private static readonly FolderFile[] Unclear =
    [
        Like(File("Fiqh of Zakat/Zakat on trade goods.mp4", 1_270, FolderFileState.Unclear, FolderFound.Unclear), "Trade and its zakat", 2_531, Likeness.Length),
        Like(File("Questions/Friday questions.mp4", 1_340, FolderFileState.Unclear, FolderFound.Unclear), "Friday questions", 1_804, Likeness.Several),
        Like(File("Questions/Making up missed prayers.mp4", 1_340, FolderFileState.Unclear, FolderFound.Unclear), "Making up missed prayers", 2_102, Likeness.NearLength, 2_105),
        Like(File("Seerah/أحكام الهجرة.mp4", 1_105, FolderFileState.Unclear, FolderFound.Unclear), "أحكام الهجرة النبوية", null, Likeness.NoLength),
        Silent("Recordings/Evening circle.avi", 880),
    ];

    private static FolderFile Silent(string path, int mb)
    {
        var file = File(path, mb, FolderFileState.Unclear, FolderFound.Unclear);
        (file.MayBe, file.Seconds) = (Likeness.FileNoLength, 0);
        return file;
    }

    private static FolderFile Like(FolderFile file, string name, int? seconds, Likeness why = Likeness.None, int? here = null)
    {
        (file.LikeName, file.LikeSeconds, file.MayBe, file.Seconds) = (name, seconds, why, here ?? seconds ?? 1_640);
        return file;
    }

    private static FolderFile Matched(string path, int mb, MatchedBy how)
    {
        var file = File(path, mb, FolderFileState.OnChannel, FolderFound.There);
        (file.Matched, file.MatchedSize) = (how, file.Size);
        return file;
    }

    private static readonly FolderFile[] Recognized =
    [
        File("Fiqh of Prayer/Prostration of forgetfulness.mp4", 1_580, FolderFileState.Queued, FolderFound.New),
        Like(Matched("Fiqh of Prayer/The night prayer.mp4", 1_410, MatchedBy.NameLength), "The Night Prayer", 2_406),
        Like(Matched("Seerah/غزوة_بدر (1).mp4", 1_390, MatchedBy.NameLength), "غزوة بدر", 2_318),
        Matched("Fiqh of Fasting/What breaks the fast.mp4", 1_180, MatchedBy.Duration),
        Matched("Fiqh of Fasting/Making up missed days.mp4", 990, MatchedBy.Name),
        Matched("Fiqh of Fasting/The pre-dawn meal.mp4", 1_015, MatchedBy.Edges),
        File("Fiqh of Purification/Lesson 01.mp4", 913, FolderFileState.OnChannel, FolderFound.There),
    ];

    private static readonly FolderFile[] Held =
    [
        File("Seerah/The night journey.mp4", 1_420, FolderFileState.New, reason: "info_unreadable"),
        File("Questions/The treaty of Hudaybiyyah.mp4", 1_365, FolderFileState.New, reason: "table_unreadable"),
        File("Seerah/The farewell sermon.mp4", 1_510, FolderFileState.New, reason: "value_unclear"),
    ];

    private static readonly FolderFile[] Listed =
    [
        File("Fiqh of Prayer/Prostration of forgetfulness.mp4", 1_580, FolderFileState.Queued, FolderFound.New),
        File("Fiqh of Prayer/Praying while sitting.mp4", 1_540, FolderFileState.Queued, FolderFound.New),
        File("Questions/Friday questions, week 3.mp4", 0, FolderFileState.Unusable, FolderFound.Unusable, "empty"),
        File("Questions/Friday questions, week 4.mp4.crdownload", 310, FolderFileState.Unusable, FolderFound.Unusable, "unfinished"),
        File("Recordings/Opening words.mp4", 600, FolderFileState.Unusable, FolderFound.Unusable, "no_video"),
        File("Fiqh of Fasting/What breaks the fast.mp4", 1_180, FolderFileState.OnChannel, FolderFound.There, side: true),
        File("Fiqh of Fasting/Making up missed days.mp4", 990, FolderFileState.OnChannel, FolderFound.There, info: true),
        .. Enumerable.Range(1, 24).Select(n => File($"Fiqh of Purification/Lesson {n:00}.mp4", 900 + 13 * n, FolderFileState.OnChannel, FolderFound.There)),
    ];

    private static FailedVideo Failed(string name, string code, bool retry = true) =>
        new("failed_" + name, name, Loc.KeepLastWords(BulkImportViewModel.RowErrorReason(new StepState { Kind = ImportStepKind.Upload, Status = StepStatus.Failed, LastErrorCode = code })), retry);

    private static readonly FailedVideo[] FailedVideos =
    [
        Failed("The night prayer in congregation.mp4", "server_unreachable"),
        Failed("Etiquette of the mosque.mp4", "not_video"),
        Failed("Lessons from Surah Al-Hujurat.mp4", "file_denied"),
        Failed("Visiting the sick.mp4", "server_unreachable"),
        Failed("Rights of the neighbour.mp4", "server_unreachable"),
    ];

    // ---------------------------------------------------------------- What waits for a title or a caption language

    private const string AskFolder = "/Volumes/Media/Circles/Ready to publish";
    /// <summary>The files a person answered about in the demo.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Answered = new();

    private static readonly Dictionary<string, TitleSuggestion> Titles = new()
    {
        ["0142"] = new("شروط وجوب الزكاة", "When Zakah Becomes Due"),
        ["0143"] = new("زكاة الذهب والفضة", "Zakah on Gold and Silver"),
        ["0144"] = new("لمن تُدفع الزكاة", "Who May Receive Zakah"),
    };

    private static FolderFile AsksTitle(string path, int mb) =>
        new() { Path = path, Size = mb * Mb, State = FolderFileState.New, Ask = new() { Title = true, Seen = "" } };

    private static readonly FolderFile Untold = new()
    {
        Path = "Fiqh of Fasting/fiqh-of-fasting-11.mp4", Size = 922 * Mb, State = FolderFileState.Queued,
        Ask = new() { Captions = [new CaptionMark(".srt", 41_200, 0)], Languages = ["en"], Seen = "" },
    };

    private static IReadOnlyList<FolderFile> Asked => (Scene switch
    {
        "asks-caption" => [Untold],
        "asks-none" => [AsksTitle("Questions/20260114.mp4", 640), AsksTitle("Questions/20260121.mp4", 655), Untold],
        "asks-done" => [],
        "asks-limit" => Enumerable.Range(151, 14).Select(n => AsksTitle($"Fiqh of Zakah/0{n}.mp4", 980 + n)).ToArray(),
        "asks" => Enumerable.Range(142, 13).Select(n => AsksTitle($"Fiqh of Zakah/0{n}.mp4", 1_100 - 7 * (n - 142))).Append(Untold).ToArray(),
        _ => Array.Empty<FolderFile>(),
    }).Where(f => !Answered.ContainsKey(f.Path)).ToList();

    internal static IReadOnlyList<string> WaitForTitle => Asked.Where(f => f.AsksTitle).Select(f => f.Path).ToList();

    internal static ScannedVideo AskedVideo(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var at = AskFolder + "/" + path;
        ScannedVideo Video(ImportMetadata metadata, params string[] captions) => new(at, 0, 0, "video/mp4", captions.Select(l => new CaptionFile(l, at + "." + l + ".vtt")).ToList(), null, null, null, metadata, []);
        return path == Untold.Path
            ? Video(new ImportMetadata { TitleAr = "فقه الصيام، الدرس الحادي عشر: أسئلة وأجوبة", TitleEn = "The Fiqh of Fasting, lesson 11: questions and answers" }, "en") with { UnlabelledCaptionPaths = [AskFolder + "/Fiqh of Fasting/fiqh-of-fasting-11.srt"] }
            : Video(new ImportMetadata { FallbackTitle = name }, Scene == "asks-none" ? [] : ["ar"]);
    }

    internal static TitleSuggestion SuggestedTitle(string excerpt) => Scene == "asks-limit" ? throw new ImportApiException(429, "daily_limit", "")
        : Titles.GetValueOrDefault(excerpt) ?? new("شرح كتاب الزكاة", "Explanation of the Book of Zakah");

    public static IReadOnlyList<FolderSnapshot> Snapshots(ISet<string> open, ISet<string>? asks = null)
    {
        var asked = Asked;
        FolderPairView[] views = Scene switch
        {
            "empty" => [],
            "first" =>
            [
                View(Lessons() with { FirstCheckDone = false, LastCheckAt = null }, work: FolderWork.ReadingChannel, full: true, progress: new FolderProgress.Found(300)),
                View(Circles() with { FirstCheckDone = false, LastCheckAt = null }, work: FolderWork.Queued, full: true),
            ],
            "counted" => [View(Lessons(CountedResult) with { FirstCheckOpen = true, FullCheckWanted = true, LastCheckAt = Now }, uploaded: 298, waiting: 39, uploading: true, work: FolderWork.Settling, full: true, progress: new FolderProgress.Counted(1, 4)) with { Comparing = 3 },
                View(Circles(), uploaded: 212)],
            "settled" => [View(Lessons(SettledResult), uploaded: 309, waiting: 26, decide: 5, uploading: true)],
            // All of them answered: what the list shows first
            "matched" => [View(Lessons(SettledResult with { There = Count(303, 441_935), Unclear = FolderCount.None }), uploaded: 314, waiting: 26, uploading: true)],
            "incomplete" => [View(Circles(), uploaded: 212, problem: FolderProblem.ListIncomplete), View(Lessons(), uploaded: 1_174, problem: FolderProblem.ServerOld)],
            "whole" => [View(Lessons(CountedResult with { First = false, Comparing = 0, New = FolderCount.None, There = Count(340, 498_000) }) with { ReadWhole = true, FullCheckWanted = true }, uploaded: 340, work: FolderWork.Comparing, full: true,
                progress: new FolderProgress.Reading(140, 340, new(62_001_440_000), new(151_089_901_082), TimeSpan.FromMinutes(24)))],
            "recheck" => [View(Lessons(FirstResult), uploaded: 1_171, waiting: 3, work: FolderWork.Listing, full: true, progress: new FolderProgress.Found(860)), View(Circles(), uploaded: 212)],
            "result" => [View(Lessons(FirstResult), uploaded: 1_026, waiting: 148, uploading: true), View(Circles(), uploaded: 212)],
            "dates" => [View(Lessons(FullResult with { Deleted = FolderCount.None, Changed = FolderCount.None }), uploaded: 1_171, waiting: 2, uploading: true), View(Circles(), uploaded: 212)],
            "held" => [View(Circles(), uploaded: 212, waiting: 3) with { Held = 3 }, View(Lessons(), uploaded: 1_174)],
            "decide" => [View(Lessons(FullResult), uploaded: 1_171, waiting: 2, decide: 5, leftOut: 1, uploading: true), View(Circles(), uploaded: 212)],
            "asks" or "asks-none" or "asks-caption" or "asks-limit" or "asks-done" =>
                [View(Circles(), uploaded: 212, waiting: 7 + Answered.Count, decide: asked.Count, uploading: true) with { Asked = asked.Count }, View(Lessons(), uploaded: 1_174)],
            "failed" => [View(Circles(), uploaded: 207, failed: 5), View(Lessons(), uploaded: 1_174)],
            "away" => [View(Recitations(), uploaded: 640, waiting: 8, problem: FolderProblem.DriveGone), View(Lessons(), uploaded: 1_174, problem: FolderProblem.ShareAway), View(Circles(), uploaded: 212, problem: FolderProblem.FolderEmpty)],
            "stopped" => [View(Circles(), uploaded: 212, waiting: 6, problem: FolderProblem.ChannelGone), View(Recitations(), uploaded: 640, waiting: 8, problem: FolderProblem.NoPermission), View(Lessons(), uploaded: 1_174, problem: FolderProblem.ServerOld)],
            "paused" => [View(Lessons() with { Paused = true }, uploaded: 1_171, waiting: 3), View(Circles(), uploaded: 212)],
            "many" => Enumerable.Range(0, 9).Select(n => n switch
            {
                1 => View(Pair("pair_1", 1, "/Volumes/Community Media Archive/Weekly circles and evening gatherings/Edited and ready to publish/With captions in Arabic and English/2026"), uploaded: 86, waiting: 4, uploading: true),
                4 => View(Pair("pair_4", 1, @"\\media-store\recordings\Friday sermons"), uploaded: 311, problem: FolderProblem.ShareAway),
                6 => View(Pair("pair_6", 0, "/Volumes/Media/Questions and answers") with { Paused = true }, uploaded: 77),
                _ => View(Pair("pair_" + n, n % 3, $"/Volumes/Media/Series {n + 1}"), uploaded: 40 + 31 * n),
            }).ToArray(),
            "before" => [View(Circles(), uploaded: 212)],
            _ => [View(Lessons(), uploaded: 1_174), View(Circles(), uploaded: 212, waiting: 7, uploading: true), View(Recitations(), uploaded: 640, problem: FolderProblem.DriveGone)],
        };
        return views.Select(view => new FolderSnapshot(view,
            view.ToDecide == view.Asked ? [] : Scene == "settled" ? Unclear : Decide,
            view.LeftOut > 0 && open.Contains(view.Pair.Id) ? [File("Questions/Rehearsal.mp4", 210, FolderFileState.LeftOut)] : [],
            open.Contains(view.Pair.Id) ? Scene is "settled" or "matched" ? Recognized : Listed : null,
            view.Failed > 0 ? FailedVideos : [],
            view.Waiting + view.Failed > view.Held) { Held = view.Held > 0 ? Held : [], LeftCaptions = view.LeftOut > 0 && open.Contains(view.Pair.Id) ? LeftCaptions : [], Asked = asks?.Contains(view.Pair.Id) == true ? view.Asked > 0 ? asked : [] : null }).ToList();
    }

    private static IReadOnlyList<FolderFile> LeftCaptions
    {
        get
        {
            var file = File("Fiqh of Zakah/Zakah on gold.mp4", 640, FolderFileState.OnChannel);
            (file.ItemId, file.Answer) = ("item", new FolderAnswer { Captions = [new CaptionAnswer(new CaptionMark(".srt", 1, 1), null)] });
            return [file];
        }
    }

    /// <summary>For the filter of the queue; none unless a scene is asked for.</summary>
    internal static IReadOnlyList<FolderPair> AllPairs => [Lessons(), Circles(), Recitations()];

    public static IReadOnlyList<FolderPair> QueuePairs => DemoQueue.On ? DemoQueue.Pairs : Scene is "" or "empty" ? [] : [Lessons(), Circles(), Recitations()];

    /// <summary>Every second file of the demo's queue is the first folder's, and the ones that wait are held with it when it is paused.</summary>
    public static void Mark(IReadOnlyList<QueueItem> items)
    {
        if (QueuePairs.Count == 0) return;
        for (var i = 0; i < items.Count; i += 2) items[i].PairId = QueuePairs[0].Id;
    }

    public static IReadOnlyList<WatchedBefore> Before => Scene != "before" ? [] :
        [new("/Volumes/Media/Friday sermons", "Friday Khutbah", true), new("/Volumes/Archive/Youth circle", "حلقة الشباب", false)];

    /// <summary>The folder of the first pair has the one that is chosen in it.</summary>
    public static (FolderPair Pair, FolderOverlap How)? Overlapping(string folder, string? except)
    {
        foreach (var pair in new[] { Lessons(), Circles(), Recitations() })
            if (pair.Id != except && FolderPaths.Compare(folder, pair.Folder) is var how and not FolderOverlap.None) return (pair, how);
        return null;
    }
}

/// <summary>The demo's answers: a title for every file with captions, and what is answered leaves the list.</summary>
internal sealed class DemoAsks : IFolderAsks
{
    public IReadOnlyDictionary<string, ScannedVideo> Read(string pair, IReadOnlyCollection<string> paths) => paths.ToDictionary(path => path, DemoFolders.AskedVideo);
    public Task<string> ExcerptAsync(ScannedVideo video, CancellationToken ct) => Task.FromResult(Path.GetFileNameWithoutExtension(video.Path));
    public Task<TitleSuggestion> SuggestAsync(string excerpt, string path, string channel) => Task.FromResult(DemoFolders.SuggestedTitle(excerpt));
    public void Remember(string pair, string path, string seen, TitleSuggestion? title, string? refused) { }
    public Task AnswerAsync(string pair, IReadOnlyDictionary<string, FolderAnswer> answers)
    {
        foreach (var path in answers.Keys) DemoFolders.Answered[path] = true;
        return Task.CompletedTask;
    }
    public void LeaveOut(string pair, string path) => DemoFolders.Answered[path] = true;
}

/// <summary>Three videos of the demo's folder are on the channel under a number, and two were not read whole.</summary>
internal sealed class DemoTitleSite : ITitleSite
{
    public IReadOnlyList<FolderFile> OnChannel(string pair) => Enumerable.Range(142, 5)
        .Select(n => new FolderFile { Path = $"Fiqh of Zakah/0{n}.mp4", Size = (1_100L - 7 * (n - 142)) * 1024 * 1024, State = FolderFileState.OnChannel, Sha256 = n < 145 ? $"hash{n}" : null }).ToList();
    // Without captions: no file of the demo is there to take a title from, so the suggestions are from those on the site
    public IReadOnlyDictionary<string, ScannedVideo> Read(string pair, IReadOnlyCollection<string> paths, CancellationToken ct) =>
        paths.ToDictionary(path => path, path => DemoFolders.AskedVideo(path) with { Captions = [] });
    public Task<ExistingPlaceholderTitle?> FindAsync(string channel, string sha256, CancellationToken ct) =>
        Task.FromResult<ExistingPlaceholderTitle?>(new("item_" + sha256, "video_" + sha256, sha256[4..], "snapshot"));
    public Task<TitleSuggestion> SuggestAsync(string excerpt, string video, string channel) => video.EndsWith("144", StringComparison.Ordinal)
        ? Task.FromException<TitleSuggestion>(new ImportApiException(409, "captions_unavailable", "")) : Task.FromResult(DemoFolders.SuggestedTitle("0" + video[^3..]));
    public Task UpdateAsync(ExistingPlaceholderTitle target, TitleSuggestion title) => Task.CompletedTask;
}
