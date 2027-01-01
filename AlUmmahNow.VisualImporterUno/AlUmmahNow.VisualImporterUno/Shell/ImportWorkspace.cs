using System.Net;
using System.Reflection;
using System.Text;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.ViewModels;
using AlUmmahNow.ToolsCore.Transcription;
using LogLevel = AlUmmahNow.ToolsCore.Import.LogLevel;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// The bulk import of the open brand's signed-in environment (wiki TOOLS-ADMIN TA-11): its admin-api client, its work queue
/// (one file per brand and environment, so a QA queue never uploads to production, nor one brand's to another) and the reporter that sends the app's errors to
/// the Errors page. Made again when the brand or the environment changes.
/// </summary>
public sealed class ImportWorkspace : IDisposable
{
    private static ImportWorkspace? _current;
    private static readonly object Gate = new();
    private static bool _watching;
    private volatile bool _disposed;

    /// <param name="server">Tests: admin-api</param>
    /// <param name="folders">Tests: the file of the channel folders</param>
    internal ImportWorkspace(ShellState shell, ImportQueue? queue = null, HttpMessageHandler? server = null, string? folders = null)
    {
        Environment = shell.Session.Environment;
        IsDemo = shell.Demo is not null;
        EarlierFolders = Path.Combine(shell.EarlierFoldersDirectory, "filescan.db");
        var work = WorkFolders.For(Environment.BrandId);
        // The brand's, also while this workspace ends after another brand has opened
        var chosen = shell.BrandPreferences;
        // The token of the session this workspace was made for, and none once the app has moved to another session:
        // a queue must never send one environment's token to another environment's APIs
        var session = Session = shell.Session;
        Pages = new KeptPages(session, () => shell.Preferences.Language);
        Func<bool> isActive = () => !_disposed && ReferenceEquals(ShellState.Current.Session, session);
        Func<CancellationToken, Task<string?>> token = ct =>
            isActive() ? session.AccessTokenAsync(ct) : Task.FromResult<string?>(null);
        var adminHandler = server ?? (IsDemo ? new DemoImportServer() : null);
        // The server's error messages come in the app's language (admin-api's error envelope reads X-App-Locale)
        Api = CreateApiClient(Environment, session, isActive, adminHandler, () => shell.Preferences.Language);
        // A YouTube source's Takeout files go up through the record's own upload (wiki TOOLS-ADMIN TA-9/TA-13)
        Takeout = new AlUmmahNow.ToolsCore.Social.TakeoutUploader(Api, new TusClient(), Environment.VideosApi, token);
        Reporter = new ErrorReporter(Api.ReportErrorsAsync, Release, () => shell.Preferences.Language);
        // Hardware encoders only once "Use hardware encoding (experimental)" is on (owner 2026-12-18: off by default)
        var media = new FfmpegMediaTools(LocateFfmpegAsync, hardware: () => chosen.HardwareEncoding);
        Media = media;
        Transcriber = IsDemo ? new DemoTranscriber() : new CoreTranscriber(CoreTranscriber.DefaultModelsDirectory);
        var steps = new IImportStep[]
        {
            new HashStep(media: Media),
            new EncodeStep(Api, Environment.VideosApi, Media, new CoreRenditionPackager(), work.Renditions, "Al Ummah Now Tools " + Release, ReportEncodeFailure),
            new UploadStep(Api, new TusClient(), Environment.VideosApi, token, media: Media),
            new AttachStep(Api, media: Media),
            new ExistingSidecarStep(Api, ImportStepKind.ExistingThumbnail, media: Media),
            new ExistingSidecarStep(Api, ImportStepKind.ExistingDate),
            new ExistingSidecarStep(Api, ImportStepKind.ExistingCaption),
            new DubStep(Api, media),
            new TranscribeStep(Api, Transcriber, Media, new QuranIndexSource(Api), work.Transcripts, ReportTranscribeFailure),
            new CheckStep(Api),
            new TranslateStep(Api),
        };
#if UPDATE_TEST
        if (UpdateTestStep.On) steps[0] = new UpdateTestStep();
#endif
        var path = IsDemo
            ? Path.Combine(Path.GetTempPath(), "aun-tools-demo-" + Guid.NewGuid().ToString("N"), "queue.json")
            : ImportQueue.DefaultPath(Environment);
        WorkFiles.Skipped = text => Serilog.Log.Warning("[Import] {Text}", text);
        Queue = queue ?? new ImportQueue(path, DemoImport.BulkRetry && IsDemo ? [new DemoRetryStep()] : steps, new ServerFailureSink(Api, Reporter, () => chosen.SendDiagnosticLogs, Release), work: IsDemo ? null : work) { LookAtFile = AlUmmahNow.ToolsCore.Import.Sources.SourceAccess.Default.LookAsync };
        if (folders is not null || (queue is null && !IsDemo && AppInstance.OwnsQueue)) Folders = OpenFolders(folders ?? FolderPairs.DefaultPath(Environment), chosen);
        if (folders is null && Folders is { } pairs) SayWhatNeedsSomebody(pairs);
        if (queue is not null) return;
        if (IsDemo)
        {
            if (DemoImport.BulkRetry)
            {
                Queue.Add(DemoImport.BulkRetryItems(Environment));
                Queue.Start();
                return;
            }
            if (DemoQueue.On)
            {
                DemoQueue.Fill(Queue);
                return;
            }
            if (DemoImport.LongQueueScene)
            {
                Queue.Add(DemoImport.LongQueue());
                return;
            }
            if (DemoImport.DubQueueScene)
            {
                Queue.Add(DemoImport.DubQueue());
                return;
            }
            // Screenshots show a queue in every state; nothing runs and nothing is sent
            if (DemoImport.State is not ("fixture-review" or "title-suggestions") && DemoImport.Fixture is { } fixture)
            {
                var videos = FolderScanner.Scan(fixture, true, "en").Videos;
                Queue.Add(videos.Select((video, index) => QueueItem.For(video, "fixture", DemoImport.ChannelId, DemoImport.Now.AddMilliseconds(index))));
                return;
            }
            var items = DemoImport.QueueItems(Environment).ToList();
            DemoFolders.Mark(items);
            Queue.Add(items);
            if (DemoFolders.Scene == "paused") Queue.HoldPair(DemoFolders.QueuePairs[0].Id, PairHold.New);
            if (DemoImport.State is "upload-conflict" or "log-attempts")
                DemoImport.SettleUploadConflict(Queue.Items.Single());
            else
            {
                DemoImport.Settle(Queue);
                DemoImport.SettleState(Queue);
            }
        }
        else if (AppInstance.OwnsQueue)
        {
            // Whatever the app was closed in the middle of, the switch on the page holds for the whole queue
            if (!chosen.EncodeHere) Queue.SetServerEncodes(true);
            Follow();
        }
#if UPDATE_TEST
        if (UpdateTestStep.On)
        {
            Queue.Add([UpdateTestStep.Item()]);
            Queue.Start();
        }
#endif
    }

    internal static ImportApiClient CreateApiClient(
        ToolsEnvironment environment,
        ToolsSession session,
        Func<bool> isActive,
        HttpMessageHandler? handler = null,
        Func<string?>? appLocale = null)
    {
        Func<CancellationToken, Task<string?>> token = ct =>
            isActive() ? session.AccessTokenAsync(ct) : Task.FromResult<string?>(null);
        Func<CancellationToken, Task<string?>> refreshToken = ct =>
            isActive() ? session.RefreshAccessTokenAsync(ct) : Task.FromResult<string?>(null);
        return new ImportApiClient(environment.AdminApi, token, handler, refreshToken) { AppLocale = appLocale };
    }

    public ToolsEnvironment Environment { get; }

    /// <summary>The session the workspace belongs to; a new session gets a new workspace.</summary>
    private ToolsSession Session { get; }
    /// <summary>What was chosen on the pages, while other pages are open</summary>
    internal KeptPages Pages { get; }

    public bool IsDemo { get; }
    public ImportApiClient Api { get; }

    /// <summary>Sends a matched Takeout file to its record's upload.</summary>
    public AlUmmahNow.ToolsCore.Social.TakeoutUploader Takeout { get; }
    public ImportQueue Queue { get; }

    /// <summary>The folders whose videos go to a channel by themselves; null in the demo, and when their file could not be opened.</summary>
    public FolderPairs? Folders { get; }

    /// <summary>The channel folders whose files the queue may have.</summary>
    internal IReadOnlyList<FolderPair> QueueFolders => IsDemo ? DemoFolders.QueuePairs : Folders?.Chosen ?? [];

    /// <summary>A folder has one pause, here and on the Channel folders page.</summary>
    internal async Task PauseFolderAsync(string id, bool pause)
    {
        if (IsDemo) DemoQueue.PauseFolder(Queue, id, pause);
        else if (pause && Folders is { } folders) await folders.PauseAsync(id).ConfigureAwait(false);
        else Folders?.Resume(id);
    }

    internal ChannelNames ChannelNames { get; } = new();

    /// <summary>Files an older app added have only their channel's id: the names are asked of the server.</summary>
    internal async Task AskChannelNamesAsync(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            try
            {
                if (await Api.GetChannelNameAndHandleAsync(id) is { } channel) ChannelNames.Learn(id, channel.Name, channel.Handle);
            }
            catch (Exception ex) when (ex is ImportApiException or ArgumentException)
            {
                // Asked again at the next visit. One that is gone says nothing about the others; without an answer they have none either
                if (ex is ImportApiException { Status: 0 or 401 or >= 500 }) break;
            }
        }
    }

    public bool FoldersNotOpened { get; private set; }

    /// <summary>The app starts with the computer and goes on behind its tray icon, and so do the folders' checks (Windows, with desktop widgets on).</summary>
    public static bool StaysOpen => OperatingSystem.IsWindows() && Widgets.WidgetService.Current is { KeepsRunning: true } && Widgets.StartWithWindows.On;

    /// <summary>The database of the app's earlier folder watching. Only ever read.</summary>
    public string EarlierFolders { get; }

    private FolderPairs? OpenFolders(string path, BrandPreferences chosen)
    {
        try
        {
            return new FolderPairs(path, Queue, Api)
            {
                Settings = () => (!chosen.EncodeHere, Transcribes() ? chosen.SpeechModel ?? CoreTranscriber.DefaultModel : null),
                Failed = error => Reporter.Report("caught", error, "A channel folder's check stopped: " + ImportQueue.Describe(error), "/folders", files: Folders?.Pairs().Select(p => p.Pair.Folder)),
            };
        }
        catch (Exception ex)
        {
            // The rest of the app works without them, and the page says so
            Serilog.Log.Error(ex, "[Folders] The file of the channel folders could not be opened");
            Reporter.Report("caught", ex, "The channel folders could not be opened: " + ImportQueue.Describe(ex), "/folders", files: [path]);
            FoldersNotOpened = true;
            return null;
        }
    }

    private readonly FolderAlerts _alerts = new();
    private Follower<IReadOnlyList<FolderPairView>>? _alerting;

    /// <summary>Says when a folder needs a person, unless its page is what is on screen.</summary>
    private void SayWhatNeedsSomebody(FolderPairs folders)
    {
        _alerting = new(folders.Pairs, pairs =>
        {
            var news = _alerts.News(pairs);
            if (_disposed || news.Count == 0 || Views.ChannelFoldersPage.IsOpen) return;
            var notifications = App.GetService<Services.INotificationService>();
            foreach (var message in news) _ = notifications.ShowWarningAsync(Loc.Get("Folders_NeedsYouTitle"), message);
        }, show => show());
        folders.Changed += _ => _alerting.Changed();
    }

    private bool Transcribes()
    {
        try { return Transcriber.Available; }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[Folders] The transcriber could not be asked");
            return false;
        }
    }
    public ErrorReporter Reporter { get; }

    /// <summary>ffprobe and ffmpeg for encoding on this computer (TA-12)</summary>
    public IMediaTools Media { get; }

    /// <summary>Speech to text on this computer (TA-13): aun-core's whisper.cpp, GPU when there is one</summary>
    public ITranscriber Transcriber { get; }

    /// <summary>
    /// What stops encoding here, or null when it can: <c>ffmpeg_missing</c>, or <c>no_encoder</c> when this ffmpeg has
    /// no H.264 encoder. The page says so, and the server encodes those files.
    /// </summary>
    public async Task<string?> EncodeProblemAsync(CancellationToken ct = default)
    {
        if (IsDemo) return System.Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_ENCODE") is { Length: > 0 } demo ? demo : null;
        try
        {
            return await Media.PickEncoderAsync(ct).ConfigureAwait(false) is null ? "no_encoder" : null;
        }
        catch (LocalEncodeException ex)
        {
            return ex.Code;
        }
    }

    /// <summary>The paths saved on the Video tools page, else the ones the app found on this computer.</summary>
    private static Task<(string Ffmpeg, string Ffprobe)?> LocateFfmpegAsync(CancellationToken ct) => FfmpegPaths.LocateAsync(
        AlUmmahNow.ToolsCore.SettingsFile.Default,
        async token =>
        {
            var manager = App.GetService<AlUmmahNow.Data.Services.IFFmpegManagerService>();
            if (manager.FFmpegPath is null || manager.FFprobePath is null) await manager.AutoDetectFFmpegAsync().WaitAsync(token).ConfigureAwait(false);
            return manager.FFmpegPath is { } found && manager.FFprobePath is { } probe ? (found, probe) : null;
        },
        ex => Serilog.Log.Warning(ex, "[Import] The saved ffmpeg paths could not be read"),
        ct);

    /// <summary>A local encode that failed goes to the Errors page; the file itself carries on, encoded by the server.</summary>
    private void ReportEncodeFailure(Exception error, QueueItem item) =>
        Reporter.Report("caught", error, "Import Encode on this computer failed; the server encodes the file: " + ImportQueue.Describe(error), "/import/encode", EncodeStep.FailureExtra(error, item), files: AlUmmahNow.ToolsCore.LocalPaths.Of(item.Video));

    /// <summary>A local transcription that failed goes to the Errors page; the file itself carries on without a transcript.</summary>
    private void ReportTranscribeFailure(Exception error, QueueItem item) =>
        Reporter.Report("caught", error, "Import Transcribe on this computer failed; the file is imported without a transcript: " + ImportQueue.Describe(error), "/import/transcribe", new Dictionary<string, object?>
        {
            ["step"] = nameof(ImportStepKind.Transcribe),
            ["code"] = error switch { TranscribeException t => t.Code, LocalEncodeException l => l.Code, ImportApiException a => a.Code, _ => "disk" },
            ["itemId"] = item.ServerItemId,
            ["videoId"] = item.VideoId,
            ["model"] = item.SpeechModel,
            ["device"] = Transcriber.Device is { } d ? d.Backend : null,
        }, files: AlUmmahNow.ToolsCore.LocalPaths.Of(item.Video));

    /// <summary>The app's version, sent with each error report</summary>
    public static string Release { get; } =
        typeof(ImportWorkspace).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "dev";

    /// <summary>The workspace of the session's environment, made on first use.</summary>
    public static ImportWorkspace Current
    {
        get
        {
            lock (Gate)
            {
                var shell = ShellState.Current;
                if (!_watching)
                {
                    // Stop the old environment's queue as soon as the environment changes, not when the page is next opened
                    shell.Changed += (_, _) =>
                    {
                        DropIfStale();
                        // The folders are checked and the queue goes on whatever page is open
                        if (shell.Demo is null && AppInstance.OwnsQueue) _ = Current;
                        IfStarted?.Follow();
                    };
                    _watching = true;
                }
                if (_current is not null && ReferenceEquals(_current.Session, shell.Session)) return _current;
                _current?.Dispose();
                _current = new ImportWorkspace(shell);
                return _current;
            }
        }
    }

    private static void DropIfStale()
    {
        lock (Gate)
        {
            if (_current is null || ReferenceEquals(_current.Session, ShellState.Current.Session)) return;
            _current.Dispose();
            _current = null;
        }
    }

    /// <summary>The workspace if one was made, for reporting from places that must never make one.</summary>
    public static ImportWorkspace? IfStarted
    {
        get { lock (Gate) return _current; }
    }

    public void Dispose()
    {
        _disposed = true;
        Pages.Dispose();
        // Before the queue: a check adds to it
        Folders?.Dispose();
        Queue.Dispose();
        _ = Reporter.FlushAsync().ContinueWith(_ => Reporter.Dispose(), TaskScheduler.Default);
    }

    /// <summary>Files being imported now (running, queued, waiting to try again), for the quit question (Tools #78).</summary>
    public static int ActiveFiles => IfStarted is { } workspace && (workspace.IsDemo || workspace.Queue.IsStarted) ? QuitGuard.ActiveFiles(workspace.Queue.Items) : 0;

    /// <summary>Uploads that began and have not finished, for the question before signing out.</summary>
    public static int UnfinishedUploads => ActiveFiles > 0 && IfStarted is { } workspace ? workspace.Queue.Items.Count(i => !i.Paused && i.UploadUnfinished) : 0;

    private Task _following = Task.CompletedTask;

    /// <summary>The queue runs while a staff account is signed in, for that account, and stops when nobody is (or it is not staff).</summary>
    private void Follow()
    {
        if (IsDemo || !AppInstance.OwnsQueue) return;
#if UPDATE_TEST
        // Runs signed out
        if (UpdateTestStep.On) return;
#endif
        lock (Gate) _following = _following.ContinueWith(_ => FollowAsync(), TaskScheduler.Default).Unwrap();
    }

    private async Task FollowAsync()
    {
        try
        {
            switch (QueueSessions.For(Session.State, Session.Account?.UserId))
            {
                case QueueSession.Run:
                    lock (Gate)
                    {
                        if (!_disposed && Session.Account?.UserId is { } account)
                        {
                            Queue.StartFor(account);
                            Folders?.Start();
                        }
                    }
                    break;
                case QueueSession.Stop when !_disposed:
                    await StopWorkAsync().ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[Import] The queue could not follow the sign-in");
        }
    }

    /// <summary>After <see cref="HoldAsync"/>: whoever still is signed in goes on.</summary>
    public static void Resume() => IfStarted?.Follow();

    /// <summary>Before signing out or leaving the environment: running steps stop and the queue is saved, while its account still may.</summary>
    public static async Task HoldAsync()
    {
        if (IfStarted is { IsDemo: false } workspace) await workspace.StopWorkAsync().ConfigureAwait(false);
    }

    private async Task StopWorkAsync()
    {
        if (Folders is { } folders) await folders.StopAsync().ConfigureAwait(false);
        await Queue.StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the queue for good: running steps stop (ffmpeg and the other child processes with them), the queue is saved so
    /// every file carries on from where it was at the next start, and the error reports waiting are sent (a few seconds at most).
    /// </summary>
    /// <returns>Nothing of it runs any more</returns>
    public static async Task<bool> StopForQuitAsync()
    {
        ImportWorkspace? workspace;
        lock (Gate)
        {
            workspace = _current;
            if (workspace is not null) workspace._disposed = true;
        }
        if (workspace is null) return true;
        var ended = workspace.Folders is not { } folders || await folders.StopAsync(EndLimits.Folders).ConfigureAwait(false);
        ended &= await workspace.Queue.StopAsync(EndLimits.Queue).ConfigureAwait(false);
        try { await workspace.Reporter.FlushAsync().WaitAsync(EndLimits.Reports).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        workspace.Reporter.Dispose();
        return ended;
    }
}

/// <summary>The import's demo data for screenshots (<c>TOOLS_DEMO=1</c>; <c>TOOLS_DEMO_IMPORT=empty</c> for a fresh page, 
/// <c>paused</c> for the queue after Pause all, <c>resumed</c> with one file resumed after it, <c>paused-new</c> after Pause new uploads, <c>remove-all</c> for its dialog,
/// <c>share-waiting</c>, <c>share-failed</c> and <c>damaged</c> for a file on a network share, in the fourth row, <c>encode-again</c> for an encode that began again, <c>content</c> for files that are not sent, <c>content-changed</c> once the first two were copied again).</summary>
internal sealed class DemoRetryStep : IImportStep
{
    public ImportStepKind Kind => ImportStepKind.Upload;

    public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        context.Progress(0.42);
        await Task.Delay(TimeSpan.FromSeconds(8), ct);
        return StepResult.Done;
    }
}

internal static class DemoImport
{
    public static bool Empty => System.Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT") == "empty";

    /// <summary>A folder of 230 on its way: most are up, and four of them stopped, far apart.</summary>
    public static bool LongQueueScene => State == "queue-long";

    public static IEnumerable<QueueItem> LongQueue()
    {
        var stopped = new Dictionary<int, (ImportStepKind Kind, string Code, string Text)>
        {
            [22] = (ImportStepKind.Upload, "server_unreachable", "The server could not be reached"),
            [76] = (ImportStepKind.Hash, "file_changed", "The file changed after it was scanned"),
            [117] = (ImportStepKind.Upload, "server_unreachable", "The server could not be reached"),
            [138] = (ImportStepKind.Upload, "server_unreachable", "The server could not be reached"),
        };
        const int running = 142;
        var index = 0;
        foreach (var video in LongScan().Videos)
        {
            var item = QueueItem.For(video, "batch_long", ChannelId, Now.AddHours(-9).AddMilliseconds(index));
            if (stopped.TryGetValue(index, out var stop))
            {
                foreach (var step in item.Steps.Where(step => step.Kind < stop.Kind)) step.Status = StepStatus.Done;
                var at = item.Steps.First(step => step.Kind == stop.Kind);
                (at.Status, at.Attempts, at.Retryable, at.LastErrorCode, at.LastError) = (StepStatus.Failed, 3, true, stop.Code, stop.Text);
            }
            else if (index < running)
            {
                foreach (var step in item.Steps) step.Status = StepStatus.Done;
            }
            else if (index == running)
            {
                foreach (var step in item.Steps.Where(step => step.Kind < ImportStepKind.Upload)) step.Status = StepStatus.Done;
                item.Steps.First(step => step.Kind == ImportStepKind.Upload).Status = StepStatus.Running;
                typeof(QueueItem).GetProperty(nameof(QueueItem.Progress))!.SetValue(item, 0.64);
            }
            index++;
            yield return item;
        }
    }

    public static bool DubQueueScene => State is "dub-progress" or "dub-refused" or "dub-existing";

    public static bool BulkRetry => State is "bulk-retry" or "bulk-retry-selected" or "bulk-retry-running";

    public static IEnumerable<QueueItem> BulkRetryItems(ToolsEnvironment environment)
    {
        var rows = QueueItems(environment).ToArray();
        for (var index = 0; index < rows.Length; index++)
        {
            var item = rows[index];
            foreach (var step in item.Steps) step.Status = StepStatus.Skipped;
            if (index is >= 4 and <= 7)
            {
                var upload = item.Steps.Single(step => step.Kind == ImportStepKind.Upload);
                upload.Status = StepStatus.Failed;
                upload.Attempts = 2;
                upload.Retryable = false;
                upload.LastErrorCode = index == 5 ? "not_video" : "server_unreachable";
                upload.LastError = index == 5 ? "The file cannot be read as a video" : "The server could not be reached";
            }
        }
        return rows;
    }

    public static string State => System.Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT") ?? "";

    public static string? Fixture => System.Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_FIXTURE") is { Length: > 0 } path ? path : null;

    public const string ChannelId = "ch_demo_fiqh";

    /// <summary>The demo's "now": 2:20 PM today in the device's zone, so every frame (en and ar) shows the same times.</summary>
    public static readonly DateTimeOffset Now = new(DateTime.Today.AddHours(14).AddMinutes(20), TimeZoneInfo.Local.GetUtcOffset(DateTime.Today.AddHours(14)));

    public static readonly ImportChannel[] Channels =
    {
        new(ChannelId, "Shaykh Ahmad al-Azhari", "azhari", "ahmad.azhari@mail.alummahnow.net", new Dictionary<string, string> { ["en"] = "Shaykh Ahmad al-Azhari", ["ar"] = "الشيخ أحمد الأزهري" }),
        new("ch_demo_seerah", "Seerah Circle", "seerahcircle", "seerah.circle@mail.alummahnow.net", new Dictionary<string, string> { ["en"] = "Seerah Circle", ["ar"] = "حلقة السيرة" }),
        new("ch_demo_quran", "Quran Recitations Archive", "recitations", "archive@mail.alummahnow.net", new Dictionary<string, string> { ["en"] = "Quran Recitations Archive", ["ar"] = "أرشيف تلاوات القرآن" }),
    };

    /// <summary>The demo files' tags, in both languages, one of them nearly as long as a tag can be.</summary>
    public static readonly string[] Tags = { "Fasting", "فقه", "Lessons on worship for the whole family at home" };

    /// <summary>A pasted list: spaces to trim, a hash tag, and a tag that is too long.</summary>
    public const string PastedTags = "   Hadith  ,  Good    character ، #صلاة_الفجر ، What to do when a fast is missed because of travel or illness";

    /// <param name="captions">Languages named in the caption files' names; "en?" is an English file named without one, its language read from its text.</param>
    internal static ScannedVideo Video(string folder, string name, long size, string? titleAr, string[] captions, bool chapters, bool thumbnail, ScanNote[]? notes = null) =>
        new(
            Path.Combine(folder, name),
            size,
            0,
            "video/mp4",
            captions.Select(l => l.EndsWith('?')
                ? new CaptionFile(l.TrimEnd('?'), Path.Combine(folder, Path.GetFileNameWithoutExtension(name) + ".srt")) { Detected = true }
                : new CaptionFile(l, Path.Combine(folder, Path.GetFileNameWithoutExtension(name) + "." + l + ".srt"))).ToArray(),
            chapters ? Path.Combine(folder, Path.GetFileNameWithoutExtension(name) + ".chapters.txt") : null,
            thumbnail ? Path.Combine(folder, Path.GetFileNameWithoutExtension(name) + ".jpg") : null,
            null,
            new ImportMetadata
            {
                FallbackTitle = Path.GetFileNameWithoutExtension(name),
                TitleEn = Titles.TryGetValue(name, out var t) ? t : null,
                TitleAr = titleAr,
                Tags = Tags,
            },
            notes ?? Array.Empty<ScanNote>());

    private static readonly Dictionary<string, string> Titles = new()
    {
        ["fiqh-of-fasting-01.mp4"] = "The Fiqh of Fasting, lesson 1: intention",
        ["fiqh-of-fasting-02.mp4"] = "The Fiqh of Fasting, lesson 2: what breaks the fast",
        ["fiqh-of-fasting-03.mp4"] = "The Fiqh of Fasting, lesson 3: travellers and the sick",
        ["fiqh-of-fasting-04.mp4"] = "The Fiqh of Fasting, lesson 4: making up missed days",
        ["fiqh-of-fasting-05.mp4"] = "The Fiqh of Fasting, lesson 5: i’tikaf",
        ["fiqh-of-fasting-06.mp4"] = "The Fiqh of Fasting, lesson 6: zakat al-fitr",
        ["fiqh-of-fasting-07.mp4"] = "The Fiqh of Fasting, lesson 7: Eid",
        ["fiqh-of-fasting-08.mp4"] = "The Fiqh of Fasting, lesson 8: the night prayer",
        ["fiqh-of-fasting-09.mp4"] = "The Fiqh of Fasting, lesson 9: Laylat al-Qadr",
        ["fiqh-of-fasting-14.mp4"] = "The Fiqh of Fasting, lesson 14: the verses of fasting",
        ["fiqh-of-fasting-15.mp4"] = "The Fiqh of Fasting, lesson 15: review",
        ["fiqh-of-fasting-10.mp4"] = "The Fiqh of Fasting, lesson 10: voluntary fasts",
        ["fiqh-of-fasting-11.mp4"] = "The Fiqh of Fasting, lesson 11: questions and answers",
        ["fiqh-of-fasting-12.mp4"] = "The Fiqh of Fasting, lesson 12: the ransom",
        ["fiqh-of-fasting-13.mp4"] = "The Fiqh of Fasting, lesson 13: closing",
    };

    public const string Folder = "/Volumes/Media/Lessons/Fiqh of Fasting";

    /// <summary>230 lessons, for frames of a long list.</summary>
    private static ScanResult LongScan() => new(Enumerable.Range(1, 230).Select(n =>
    {
        const string folder = "/Volumes/Media/Lessons/Gardens of the Righteous";
        var name = $"gardens-lesson-{n:000}.mp4";
        var arabic = "شرح رياض الصالحين، الدرس " + Loc.ToArabicDigits(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var video = Video(folder, name, 640_000_000 + n * 1_370_000L, arabic, n % 3 == 0 ? new[] { "ar" } : new[] { "ar", "en" }, n % 2 == 0, false);
        return video with { Metadata = video.Metadata with { TitleEn = $"Gardens of the Righteous, lesson {n}" } };
    }).ToArray(), Array.Empty<ScanNote>());

    private static readonly Dictionary<string, TitleSuggestion> Suggestions = new()
    {
        ["video 12.mp4"] = new("شروط وجوب الزكاة", "When Zakah Becomes Due"),
        ["video 13.mp4"] = new("زكاة الذهب والفضة", "Zakah on Gold and Silver"),
        ["20260114.mp4"] = new("لمن تُدفع الزكاة", "Who May Receive Zakah"),
        ["IMG_2041.mp4"] = new("أسئلة عن زكاة التجارة", "Questions About Zakah on Trade"),
    };

    public static TitleSuggestion SuggestedTitle(ScannedVideo video) =>
        Suggestions.GetValueOrDefault(video.FileName) ?? new("شرح كتاب الزكاة", "Explanation of the Book of Zakah");

    private static ScanResult UntitledScan() => new(Suggestions.Keys
        .Select((name, n) => Video("/Volumes/Media/Lessons/Zakah", name, 412_000_000 + n * 96_000_000L, null, new[] { "ar" }, false, false))
        .Append(Video(Folder, "fiqh-of-fasting-08.mp4", 1_288_490_189, "فقه الصيام، الدرس الثامن: قيام الليل", new[] { "ar", "en" }, true, true))
        .ToArray(), Array.Empty<ScanNote>());

    public static ScanResult Scan() => State switch
    {
        "review-long" => LongScan(),
        "title-suggestions" => UntitledScan(),
        "unread" => new(
        [
            Video(Folder, "fiqh-of-fasting-08.mp4", 1_288_490_189, "فقه الصيام، الدرس الثامن: قيام الليل", ["ar", "en"], true, true, [new(ScanNoteCode.MetadataUnreadable, "fiqh-of-fasting-08.json")]) with { Unread = "info_unreadable" },
            Video(Folder, "fiqh-of-fasting-09.mp4", 1_181_116_006, "فقه الصيام، الدرس التاسع: ليلة القدر", ["ar", "en"], true, true, [new(ScanNoteCode.ValueUnclear, "31/02/2027")]) with { Unread = "value_unclear" },
            Video(Folder, "fiqh-of-fasting-10.mp4", 1_395_864_371, "فقه الصيام، الدرس العاشر: صيام التطوع", ["ar"], true, true),
        ], []),
        _ => FastingScan(),
    };

    private static ScanResult FastingScan() => new(new[]
    {
        Video(Folder, "fiqh-of-fasting-08.mp4", 1_288_490_189, "فقه الصيام، الدرس الثامن: قيام الليل", new[] { "ar", "en" }, true, true),
        Video(Folder, "fiqh-of-fasting-09.mp4", 1_181_116_006, "فقه الصيام، الدرس التاسع: ليلة القدر", new[] { "ar", "en" }, true, true),
        // A caption file named without a language: English, read from its text
        Video(Folder, "fiqh-of-fasting-10.mp4", 1_395_864_371, "فقه الصيام، الدرس العاشر: صيام التطوع", new[] { "ar", "en?" }, true, true),
        // One whose text did not tell: the person chooses its language
        Video(Folder, "fiqh-of-fasting-11.mp4", 966_367_641, "فقه الصيام، الدرس الحادي عشر: أسئلة وأجوبة", Array.Empty<string>(), false, false, new[] { new ScanNote(ScanNoteCode.CaptionLanguageUnknown, "fiqh-of-fasting-11.srt") }) with
        {
            UnlabelledCaptionPaths = new[] { Path.Combine(Folder, "fiqh-of-fasting-11.srt") },
        },
    }, Array.Empty<ScanNote>())
    {
        Unfinished = State is "unfinished" or "unfinished-open"
            ? new[]
            {
                Video(Folder, "fiqh-of-fasting-12.temp.webm", 785_386_291, null, Array.Empty<string>(), false, false),
                Video(Folder, "fiqh-of-fasting-13.f137.mp4", 412_090_368, null, Array.Empty<string>(), false, false),
                Video(Folder, "fiqh-of-fasting-14.mp4.part", 96_468_992, null, Array.Empty<string>(), false, false),
            }
            : Array.Empty<ScannedVideo>(),
    };

    public static IEnumerable<QueueItem> DubQueue()
    {
        const string folder = "/Samples";
        QueueItem Row(string fileName, string english, string arabic, params string[] languages)
        {
            var video = Video(folder, fileName, 21_400_000, arabic, [], false, false) with
            {
                Metadata = new ImportMetadata { TitleEn = english, TitleAr = arabic },
                Dubs = languages.Select(language => new DubFile(language,
                    Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(fileName)}.{language}.m4a"))).ToArray(),
            };
            var item = QueueItem.For(video, "dub_fixture", ChannelId, Now);
            item.ServerItemId = "import_sample";
            foreach (var step in item.Steps) step.Status = StepStatus.Skipped;
            return item;
        }

        if (State == "dub-progress")
        {
            var original = Row("sample-01.mp4", "Sample lesson", "درس تجريبي", "en-US");
            original.Steps.Single(step => step.Kind == ImportStepKind.Upload).Status = StepStatus.Running;
            original.Steps.Single(step => step.Kind == ImportStepKind.Dub).Status = StepStatus.Pending;
            typeof(QueueItem).GetProperty(nameof(QueueItem.Progress))!.SetValue(original, 0.64);
            yield return original;

            var uploading = Row("sample-02.mp4", "Practice session", "جلسة تدريبية", "ar", "en-US", "pt-BR");
            var dubs = uploading.Steps.Where(step => step.Kind == ImportStepKind.Dub).ToArray();
            dubs[0].Status = StepStatus.Done;
            dubs[1].Status = StepStatus.Running;
            dubs[2].Status = StepStatus.Pending;
            typeof(QueueItem).GetProperty(nameof(QueueItem.Progress))!.SetValue(uploading, 0.42);
            yield return uploading;
            yield break;
        }

        var example = Row("sample-03.mp4", "Sample discussion", "نقاش تجريبي", "en-US");
        var dub = example.Steps.Single(step => step.Kind == ImportStepKind.Dub);
        if (State == "dub-refused")
        {
            dub.Status = StepStatus.Failed;
            dub.Attempts = 3;
            dub.LastErrorCode = "dub_language_unsupported";
            dub.Retryable = true;
        }
        else
        {
            example.AlreadyImported = true;
            dub.Status = StepStatus.Done;
        }
        yield return example;
    }

    public static IEnumerable<QueueItem> QueueItems(ToolsEnvironment environment)
    {
        if (Empty) yield break;
        var start = Now.AddMinutes(-42);
        var folder = "/Volumes/Media/Lessons/Fiqh of Fasting";
        var files = new[]
        {
            Video(folder, "fiqh-of-fasting-01.mp4", 1_288_490_189, "فقه الصيام، الدرس الأول: النية", new[] { "ar", "en" }, true, true),
            Video(folder, "fiqh-of-fasting-02.mp4", 1_181_116_006, "فقه الصيام، الدرس الثاني: المفطرات", new[] { "ar", "en" }, true, true),
            Video(folder, "fiqh-of-fasting-03.mp4", 1_395_864_371, "فقه الصيام، الدرس الثالث: المسافر والمريض", new[] { "ar" }, true, true),
            Video(folder, "fiqh-of-fasting-04.mp4", 1_073_741_824, "فقه الصيام، الدرس الرابع: قضاء الأيام", new[] { "ar" }, false, true),
            Video(folder, "fiqh-of-fasting-05.mp4", 966_367_641, "فقه الصيام، الدرس الخامس: الاعتكاف", Array.Empty<string>(), false, false),
            Video(folder, "fiqh-of-fasting-06.mp4", 1_234_567_890, "فقه الصيام، الدرس السادس: زكاة الفطر", new[] { "ar" }, false, true),
            Video(folder, "fiqh-of-fasting-07.mp4", 1_098_765_432, "فقه الصيام، الدرس السابع: العيد", new[] { "ar" }, false, true),
            Video(folder, "fiqh-of-fasting-12.mp4", 1_152_921_504, "فقه الصيام، الدرس الثاني عشر: الفدية", new[] { "ar" }, false, true),
            Video(folder, "fiqh-of-fasting-13.mp4", 1_020_054_732, "فقه الصيام، الدرس الثالث عشر: خاتمة", Array.Empty<string>(), false, false),
            // Transcribed on this computer (TA-13): no caption files of their own
            Video(folder, "fiqh-of-fasting-14.mp4", 1_110_183_936, "فقه الصيام، الدرس الرابع عشر: تفسير آيات الصيام", Array.Empty<string>(), false, true),
            Video(folder, "fiqh-of-fasting-15.mp4", 1_046_478_848, "فقه الصيام، الدرس الخامس عشر: مراجعة", Array.Empty<string>(), false, true),
        };
        if (State is "upload-conflict" or "log-attempts")
        {
            yield return QueueItem.For(files[3], "batch_demo", ChannelId, start.AddDays(-1), serverEncodes: true);
            yield break;
        }
        for (var i = 0; i < files.Length; i++)
        {
            // The ninth file's batch was added with "Let the server encode"; the last two were transcribed here
            yield return QueueItem.For(files[i], "batch_demo", ChannelId, start.AddSeconds(i), serverEncodes: i == 8, transcribe: i >= 9 ? new TranscribeChoice(null, CoreTranscriber.DefaultModel) : null, translate: i >= 9);
        }
    }

    public static void SettleUploadConflict(QueueItem item)
    {
        const string code = "upload_offset_conflict";
        const string reason = "The server could not confirm where the upload stopped. Try again to resume.";
        var upload = item.Steps.Single(step => step.Kind == ImportStepKind.Upload);
        foreach (var step in item.Steps.Where(step => step.Kind < ImportStepKind.Upload)) step.Status = StepStatus.Done;
        upload.Status = StepStatus.Failed;
        upload.Attempts = 3;
        upload.LastError = reason;
        upload.LastErrorCode = code;
        upload.Retryable = true;
        item.Log[0] = item.Log[0] with { At = item.CreatedAt };
        item.Log.Add(new LogLine(item.CreatedAt.AddMinutes(1), LogLevel.Info, "Upload started", "started", ["Upload"]));
        if (State == "log-attempts")
        {
            var uploadStart = Now.AddMinutes(-18);
            var previous = uploadStart.AddDays(-1);
            item.Log.AddRange([
                new LogLine(previous, LogLevel.Warning, reason, "attempt_failed", ["Upload", "1", code, "20", reason]),
                new LogLine(previous.AddSeconds(20), LogLevel.Info, "Attempt 2", "attempt", ["Upload", "2"]),
                new LogLine(previous.AddMinutes(1), LogLevel.Warning, reason, "attempt_failed", ["Upload", "2", code, "40", reason]),
                new LogLine(uploadStart, LogLevel.Info, "Attempt 3", "attempt", ["Upload", "3"]),
                new LogLine(uploadStart.AddMinutes(1), LogLevel.Info, "Upload reopened", "upload_reopened", ["v5Tg9KdQ2m"]),
                new LogLine(uploadStart.AddMinutes(2), LogLevel.Info, "Checking sent bytes", "sent_check", ["209715200"]),
                new LogLine(uploadStart.AddMinutes(3), LogLevel.Info, "The share is responding again", "share_back", ["209715200"]),
                new LogLine(uploadStart.AddMinutes(4), LogLevel.Info, "Checking the prefix again", "hash_resumed", ["104857600"]),
                new LogLine(uploadStart.AddMinutes(6), LogLevel.Warning, "Session ended", "session_ended"),
                new LogLine(uploadStart.AddMinutes(7), LogLevel.Info, "Upload reopened", "upload_reopened", ["v5Tg9KdQ2m"]),
                new LogLine(uploadStart.AddMinutes(8), LogLevel.Info, "Checking sent bytes", "sent_check", ["314572800"]),
                new LogLine(uploadStart.AddMinutes(9), LogLevel.Info, "The share is responding again", "share_back", ["314572800"]),
                new LogLine(uploadStart.AddMinutes(10), LogLevel.Info, "Checking the prefix again", "hash_resumed", ["262144000"]),
                new LogLine(uploadStart.AddMinutes(12), LogLevel.Warning, "Session ended", "session_ended"),
                new LogLine(uploadStart.AddMinutes(13), LogLevel.Info, "Upload reopened", "upload_reopened", ["v5Tg9KdQ2m"]),
                new LogLine(uploadStart.AddMinutes(14), LogLevel.Info, "Checking sent bytes", "sent_check", ["419430400"]),
            ]);
        }
        item.Log.Add(new LogLine(Now, LogLevel.Error, reason, "failed", ["Upload", "3", code, "ERR-7K2M-Q9XD", reason]));
    }

    /// <summary>What <c>TOOLS_DEMO_IMPORT</c> asks for beyond the settled queue.</summary>
    public static void SettleState(ImportQueue queue)
    {
        var items = queue.Items;
        if (items.Count < 9) return;
        if (State is "paused" or "resumed") queue.PauseAll();
        // Pause new uploads: the two that run go on, the files that have not started wait
        if (State == "paused-new") queue.PauseNew();
        // Queued: it goes on as queued, beside the others, all paused
        if (State == "resumed") queue.Resume(items[8].Id);
        if (State is "content" or "content-changed") SettleContent(items);
        if (State == "thumbnail-shape") SettleThumbnails(items);
        if (State == "date-kept") SettleDates(items);
        // The first file had a tag that was too long
        if (State == "tag-shortened")
        {
            const string written = "What to do when a fast is missed because of travel or illness";
            items[0].Log.Add(new LogLine(items[0].CreatedAt.AddMinutes(1), LogLevel.Warning, "A tag was shortened", "tag_shortened", new[] { written, TagRules.Shorten(written) }));
        }
        // The first two were copied again: another file, by size and time, is in their places
        if (State == "content-changed")
        {
            foreach (var copied in items.Take(2))
            {
                typeof(QueueItem).GetProperty("OnDisk", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(copied, new AlUmmahNow.ToolsCore.Import.Sources.SourceStat(copied.Video.Size + 1, 1));
            }
        }
        if (State is "copying" or "space-waiting")
        {
            // The fifth, which is being encoded
            typeof(QueueItem).GetProperty(nameof(QueueItem.Progress))!.SetValue(items[4], 0.41);
            if (State == "copying") typeof(QueueItem).GetProperty(nameof(QueueItem.Copying))!.SetValue(items[4], true);
            else typeof(QueueItem).GetProperty(nameof(QueueItem.Wait))!.SetValue(items[4], StepWait.Space);
        }
        if (State is not ("share-waiting" or "share-failed" or "damaged")) return;

        // The fourth file (or TOOLS_DEMO_IMPORT_ROW), on a share: checked as far as 41%
        var item = items[int.TryParse(System.Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_ROW"), out var row) && row < items.Count ? row : 3];
        item.Verdict = null;
        foreach (var s in item.Steps)
        {
            s.Status = StepStatus.Pending;
            s.Attempts = 0;
            s.NextAttemptAt = null;
            s.LastError = s.LastErrorCode = null;
        }
        item.Log.RemoveRange(1, item.Log.Count - 1);
        item.VideoId = null;
        var step = item.Steps.First(s => s.Kind == ImportStepKind.Hash);
        step.Attempts = 1;
        const string offset = "440401920";
        const string text = "An unexpected network error occurred";
        var path = @"\\nas\media\Lessons\Fiqh of Fasting\" + item.Video.FileName;
        var at = Now.AddMinutes(-8);
        item.Log.AddRange(new[]
        {
            new LogLine(at, LogLevel.Info, "Hash: started", "started", new[] { "Hash" }),
            new LogLine(at, LogLevel.Info, "Reading through the network path", "share_path", new[] { path }),
            new LogLine(at.AddMinutes(2), LogLevel.Warning, "Reading failed", "read_failed", new[] { "share_lost", "Windows", "59", text, offset, path }),
        });
        if (State == "share-waiting")
        {
            step.Status = StepStatus.Running;
            typeof(QueueItem).GetProperty(nameof(QueueItem.Progress))!.SetValue(item, 0.41);
            typeof(QueueItem).GetProperty(nameof(QueueItem.Wait))!.SetValue(item, StepWait.Share);
            return;
        }
        step.Status = StepStatus.Failed;
        step.LastErrorCode = State == "damaged" ? "share_damaged" : "share_lost";
        step.LastError = text;
        step.ReadError = new ReadError("Windows", 59, text, 440401920);
        item.Log.Add(new LogLine(at.AddMinutes(7), LogLevel.Error, "Hash: failed", "failed", new[] { "Hash", "1", step.LastErrorCode, "ERR-7K2M-Q9XD", text, "Windows", "59", text, offset }));
    }

    /// <summary>
    /// The first four files: a picture an older app sent with its bars, one of another shape, one sent without its bars (all three
    /// already on the channel), and a new upload whose picture has another shape.
    /// </summary>
    private static void SettleThumbnails(IReadOnlyList<QueueItem> items)
    {
        string?[] outcomes = ["refused_shape", "other_shape", "added", "other_shape"];
        for (var i = 0; i < outcomes.Length; i++)
        {
            var item = items[i];
            var existing = i < 3;
            foreach (var step in item.Steps) (step.Status, step.WaitingOnServer, step.NextAttemptAt, step.LastError, step.LastErrorCode) = (StepStatus.Done, false, null, null, null);
            item.Verdict = null;
            item.ServerItemId = "import_sample";
            item.AlreadyImported = existing;
            item.Steps.First(s => s.Kind == (existing ? ImportStepKind.ExistingThumbnail : ImportStepKind.Attach)).SidecarOutcome = outcomes[i];
            if (existing) item.Steps.First(s => s.Kind == ImportStepKind.ExistingCaption).SidecarOutcome = "added";
            item.Log.RemoveRange(1, item.Log.Count - 1);
            var at = Now.AddMinutes(-8);
            var key = existing ? "ExistingThumbnail" : "Attach";
            item.Log.Add(new LogLine(at, LogLevel.Info, "Started", "started", [key]));
            if (outcomes[i] == "added")
            {
                item.Log.Add(new LogLine(at, LogLevel.Info, "Bars removed", "thumbnail_bars_cut"));
                item.Log.Add(new LogLine(at, LogLevel.Info, "Sending", "sidecar_sending_thumbnail", ["41984"]));
            }
            item.Log.Add(new LogLine(at, outcomes[i] == "added" ? LogLevel.Info : LogLevel.Warning, "Outcome", "sidecar_thumbnail_outcome", [outcomes[i]!]));
            item.Log.Add(new LogLine(at, LogLevel.Info, "Done", "done", [key]));
        }
    }

    /// <summary>The first three files were on the channel already: one kept its date, one also other captions, and one got its original date.</summary>
    private static void SettleDates(IReadOnlyList<QueueItem> items)
    {
        for (var i = 0; i < 3; i++)
        {
            var item = items[i];
            var date = i < 2 ? "kept" : "added";
            foreach (var step in item.Steps) (step.Status, step.WaitingOnServer, step.NextAttemptAt, step.LastError, step.LastErrorCode) = (StepStatus.Done, false, null, null, null);
            (item.Verdict, item.ServerItemId, item.AlreadyImported) = (null, "import_sample", true);
            item.Steps.RemoveAll(s => s.Kind == ImportStepKind.ExistingCaption);
            item.Steps.AddRange(item.Video.Captions.Select(c => new StepState { Kind = ImportStepKind.ExistingCaption, CaptionLanguage = c.Language, Status = StepStatus.Done }));
            item.Steps.First(s => s.Kind == ImportStepKind.ExistingDate).SidecarOutcome = date;
            if (i == 1) item.Steps.First(s => s.Kind == ImportStepKind.ExistingCaption).SidecarOutcome = "differs";
            item.Log.RemoveRange(1, item.Log.Count - 1);
            var at = Now.AddMinutes(-8);
            item.Log.Add(new LogLine(at, LogLevel.Info, "Started", "started", ["ExistingDate"]));
            item.Log.Add(new LogLine(at, LogLevel.Info, "Outcome", "sidecar_date_outcome", [date]));
            item.Log.Add(new LogLine(at, LogLevel.Info, "Done", "done", ["ExistingDate"]));
        }
    }

    /// <summary>The first four files: sound alone, no readable video, not what was checked, and the stopped upload still on the server.</summary>
    private static void SettleContent(IReadOnlyList<QueueItem> items)
    {
        var codes = new[] { (ImportStepKind.Hash, "no_video", "No video track found; not sent to the server"), (ImportStepKind.Hash, "not_video", "The file cannot be read as a video"), (ImportStepKind.Upload, "content_changed", "What was read to be sent is not what was checked before"), (ImportStepKind.Upload, "upload_left", "The server still has the upload that was given up") };
        for (var i = 0; i < codes.Length; i++)
        {
            var (kind, code, text) = codes[i];
            var item = items[i];
            item.Verdict = null;
            item.VideoId = null;
            foreach (var s in item.Steps)
            {
                s.Status = s.Kind < kind ? StepStatus.Done : StepStatus.Pending;
                s.Attempts = 0;
                s.NextAttemptAt = null;
                s.WaitingOnServer = false;
                s.LastError = s.LastErrorCode = null;
            }
            item.Log.RemoveRange(1, item.Log.Count - 1);
            var step = item.Steps.First(s => s.Kind == kind);
            step.Attempts = 1;
            var at = Now.AddMinutes(-8);
            item.Log.Add(new LogLine(at, LogLevel.Info, $"{kind}: started", "started", new[] { kind.ToString() }));
            if (code == "no_video")
            {
                item.NoVideo = true;
                foreach (var pending in item.Steps.Where(s => s.Status == StepStatus.Pending)) pending.Status = StepStatus.Skipped;
                item.Log.Add(new LogLine(at.AddMinutes(1), LogLevel.Info, text, code));
                continue;
            }
            step.LastErrorCode = code;
            step.LastError = text;
            if (kind == ImportStepKind.Upload) item.Log.Add(new LogLine(at.AddSeconds(2), LogLevel.Info, "Checked again", "sent_check", new[] { "440401920" }));
            if (code == "upload_left")
            {
                step.NextAttemptAt = Now.AddSeconds(40);
                item.Log.Add(new LogLine(at.AddMinutes(1), LogLevel.Warning, $"{kind}: attempt 1 failed", "attempt_failed", new[] { kind.ToString(), "1", code, "40", text }));
                continue;
            }
            step.Status = StepStatus.Failed;
            item.Log.Add(new LogLine(at.AddMinutes(1), LogLevel.Error, $"{kind}: failed", "failed", new[] { kind.ToString(), "1", code, code is "not_video" or "content_changed" ? "" : "ERR-7K2M-Q9XD", text }));
        }
    }

    /// <summary>
    /// Puts the demo files in the states the screenshots show: served as encoded here, encoded again by the server, the
    /// server processing, waiting to retry (its log), encoding here, uploading, failed, paused, and waiting with the
    /// server encoding.
    /// </summary>
    public static void Settle(ImportQueue queue)
    {
        var items = queue.Items;
        if (items.Count == 0) return;
        // "Added to the queue" at the moment each file was added, before everything after it in its log
        foreach (var item in items)
        {
            for (var i = 0; i < item.Log.Count; i++) if (item.Log[i].Code == "added") item.Log[i] = item.Log[i] with { At = item.CreatedAt };
        }
        StepState S(QueueItem item, ImportStepKind kind) => item.Steps.First(s => s.Kind == kind);
        // Every step before the given one done, that one in the given state, the rest pending
        void At(QueueItem item, ImportStepKind? kind, StepStatus status = StepStatus.Pending)
        {
            foreach (var step in item.Steps)
            {
                step.Status = kind is null || step.Kind < kind ? StepStatus.Done : step.Kind == kind ? status : StepStatus.Pending;
            }
        }
        void Progress(QueueItem item, double value) => typeof(QueueItem).GetProperty(nameof(QueueItem.Progress))!.SetValue(item, value);

        At(items[0], null);
        items[0].VideoId = "v8Kq2LmT4x";
        items[0].Verdict = new RenditionVerdict(true, null, null);
        At(items[1], null);
        items[1].VideoId = "v3Hn7PwR1c";
        items[1].Verdict = new RenditionVerdict(false, "keyframes", "720p");
        At(items[2], ImportStepKind.Check);
        items[2].VideoId = "v6Jd4NcY8b";
        S(items[2], ImportStepKind.Check).WaitingOnServer = true;
        S(items[2], ImportStepKind.Check).Attempts = 3;
        S(items[2], ImportStepKind.Check).NextAttemptAt = Now.AddSeconds(20);

        At(items[3], ImportStepKind.Upload);
        var upload = S(items[3], ImportStepKind.Upload);
        upload.Attempts = 2;
        upload.NextAttemptAt = Now.AddSeconds(40);
        upload.LastError = "The videos API could not be reached";
        upload.LastErrorCode = "videos_unreachable";
        var at = Now.AddMinutes(-26);
        items[3].Log.AddRange(new[]
        {
            new LogLine(at, LogLevel.Info, "Hash: started", "started", new[] { "Hash" }),
            new LogLine(at.AddSeconds(9), LogLevel.Info, "SHA-256", "sha", new[] { "9f2c4e81b7a05d3c6e1f48a2d9b07c5e3a61f8d24b9e07c1a5d36f2e8b40c917" }),
            new LogLine(at.AddSeconds(9), LogLevel.Info, "Hash: done", "done", new[] { "Hash" }),
            new LogLine(at.AddSeconds(10), LogLevel.Info, "Encode: started", "started", new[] { "Encode" }),
            new LogLine(at.AddSeconds(11), LogLevel.Info, "Upload opened", "upload_opened", new[] { "v5Tg9KdQ2m" }),
            new LogLine(at.AddSeconds(12), LogLevel.Info, "Encoding", "encode_plan", new[] { "h264_videotoolbox", "360p, 720p, 1080p" }),
            new LogLine(at.AddMinutes(19), LogLevel.Info, "Encoded", "encoded", new[] { "3", "734003200", items[3].Video.Size.ToString(System.Globalization.CultureInfo.InvariantCulture) }),
            new LogLine(at.AddMinutes(19), LogLevel.Info, "Encode: done", "done", new[] { "Encode" }),
            new LogLine(at.AddMinutes(19).AddSeconds(1), LogLevel.Info, "Upload: started", "started", new[] { "Upload" }),
            new LogLine(at.AddMinutes(19).AddSeconds(2), LogLevel.Info, "Sending the renditions", "renditions_staged", new[] { "8", "734003200" }),
            new LogLine(at.AddMinutes(24), LogLevel.Warning, "Upload: attempt 1 failed", "attempt_failed", new[] { "Upload", "1", "videos_unreachable", "20", "The videos API could not be reached" }),
            new LogLine(at.AddMinutes(24).AddSeconds(20), LogLevel.Info, "Upload: attempt 2", "attempt", new[] { "Upload", "2" }),
            new LogLine(at.AddMinutes(25), LogLevel.Warning, "Upload: attempt 2 failed", "attempt_failed", new[] { "Upload", "2", "videos_unreachable", "40", "The videos API could not be reached" }),
        });

        At(items[4], ImportStepKind.Encode, StepStatus.Running);
        S(items[4], ImportStepKind.Encode).Attempts = 1;
        Progress(items[4], 0.38);
        if (State == "encode-again") items[4].EncodeRestarted = "settings";
        At(items[5], ImportStepKind.Upload, StepStatus.Running);
        S(items[5], ImportStepKind.Upload).Attempts = 1;
        Progress(items[5], 0.64);
        At(items[6], ImportStepKind.Hash, StepStatus.Failed);
        S(items[6], ImportStepKind.Hash).Attempts = 1;
        S(items[6], ImportStepKind.Hash).LastError = "The file changed after it was scanned. Scan the folder again";
        S(items[6], ImportStepKind.Hash).LastErrorCode = "file_changed";
        At(items[7], ImportStepKind.Encode);
        items[7].Paused = true;
        At(items[8], ImportStepKind.Hash);
        if (items.Count < 11) return;

        // Transcribing on this computer, and a transcript sent whose draft the server is still writing (TA-13)
        At(items[9], ImportStepKind.Transcribe, StepStatus.Running);
        items[9].VideoId = "v2Wm8FsK6d";
        S(items[9], ImportStepKind.Transcribe).Attempts = 1;
        Progress(items[9], 0.52);
        At(items[10], ImportStepKind.Translate);
        items[10].VideoId = "v9Pc3ZbN5h";
        items[10].Verdict = new RenditionVerdict(true, null, null);
        S(items[10], ImportStepKind.Translate).WaitingOnServer = true;
        S(items[10], ImportStepKind.Translate).NextAttemptAt = Now.AddSeconds(30);
        items[10].Transcript = new TranscriptState { Language = "ar", Segments = 412, QuranSpans = 3, Model = CoreTranscriber.DefaultModel, Device = DemoTranscriber.DeviceName, Sent = true, SentAt = Now.AddMinutes(-4) };
        var t = Now.AddMinutes(-31);
        items[10].Log.AddRange(new[]
        {
            new LogLine(t, LogLevel.Info, "Transcribe: started", "started", new[] { "Transcribe" }),
            new LogLine(t.AddSeconds(1), LogLevel.Info, "Downloading the speech model", "model_download", new[] { CoreTranscriber.DefaultModel }),
            new LogLine(t.AddMinutes(27), LogLevel.Info, "Transcribed", "transcribed", new[] { "ar", "412", "3", DemoTranscriber.DeviceName, CoreTranscriber.DefaultModel }),
            new LogLine(t.AddMinutes(27), LogLevel.Info, "The transcript is with the server", "transcript_sent", new[] { "ar", "3", "cv_01JGCAPT10NSV3RS10N0000003" }),
            new LogLine(t.AddMinutes(27), LogLevel.Info, "Transcribe: done", "done", new[] { "Transcribe" }),
        });

        // A finished file whose video had captions already: a new version of each, named in its log (AUN-940)
        items[0].Transcript = new TranscriptState { Language = "ar", Segments = 268, QuranSpans = 2, Model = CoreTranscriber.DefaultModel, Device = DemoTranscriber.DeviceName, Sent = true, SentAt = items[0].CreatedAt.AddMinutes(3), VersionId = "cv_01JGCAPT10NSV3RS10N0000001" };
        var made = items[0].CreatedAt.AddMinutes(1);
        items[0].Log.AddRange(new[]
        {
            new LogLine(made, LogLevel.Info, "Transcribe: started", "started", new[] { "Transcribe" }),
            new LogLine(made.AddMinutes(2), LogLevel.Info, "Transcribed", "transcribed", new[] { "ar", "268", "2", DemoTranscriber.DeviceName, CoreTranscriber.DefaultModel }),
            new LogLine(made.AddMinutes(2), LogLevel.Info, "The transcript is with the server", "transcript_sent", new[] { "ar", "4", "cv_01JGCAPT10NSV3RS10N0000001" }),
            new LogLine(made.AddMinutes(2), LogLevel.Info, "Transcribe: done", "done", new[] { "Transcribe" }),
            new LogLine(made.AddMinutes(3), LogLevel.Info, "Translate: started", "started", new[] { "Translate" }),
            new LogLine(made.AddMinutes(3), LogLevel.Info, "Translation requested", "translation_requested", new[] { "en", "2", "cv_01JGCAPT10NSV3RS10N0000002" }),
            new LogLine(made.AddMinutes(3), LogLevel.Info, "Translate: done", "done", new[] { "Translate" }),
        });
    }
}

/// <summary>
/// Transcription for screenshots: a fixed device so every frame (en and ar) shows the same one, nothing run.
/// <c>TOOLS_DEMO_IMPORT_TRANSCRIBE</c>: <c>unavailable</c> (a build without it), <c>cpu</c> (no GPU), <c>installed</c> (the model is here).
/// </summary>
internal sealed class DemoTranscriber : ITranscriber
{
    public const string DeviceName = "Apple M2 Pro (Metal)";
    private static string Mode => System.Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_TRANSCRIBE") ?? "";

    public bool Available => Mode != "unavailable";
    public SpeechDevice? Device => !Available ? null : Mode == "cpu" ? new SpeechDevice(false, "CPU", "Apple M2 Pro") : new SpeechDevice(true, "Metal", "Apple M2 Pro");
    // aun-core's catalog sizes, pinned
    public IReadOnlyList<SpeechModel> Models => !Available ? [] :
    [
        new("large-v3-turbo", 1_624_555_275), new("large-v3-turbo-q5_0", 574_041_195), new("medium-q5_0", 539_212_467),
        new("small-q5_1", 190_085_487), new("base-q5_1", 59_707_625),
    ];
    public string? InstalledPath(string modelId) => Mode == "installed" ? "/models/" + modelId + ".bin" : null;
    public Task<string> DownloadAsync(string modelId, IProgress<double> progress, CancellationToken ct) => Task.FromException<string>(new TranscribeException("unavailable", "Demo"));
    public Task<string> TranscribeAsync(string modelPath, string mediaPath, string? language, IProgress<double> progress, CancellationToken ct) => Task.FromException<string>(new TranscribeException("unavailable", "Demo"));
}

/// <summary>admin-api for screenshots: the channel list, new channels, batches, field translation and social sources; nothing sent anywhere.</summary>
internal sealed class DemoImportServer : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (DemoSocial.IsMissing(request.RequestUri))
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("404 Not Found", Encoding.UTF8, "text/plain") };
        // Social sources and their sync jobs (TA-13)
        if (DemoSocial.Answer(request) is { } social)
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(social, Encoding.UTF8, "application/json") };
        string body;
        if (path == "/api/content/channels")
        {
            // As the server: by name or handle, after a while (TOOLS_DEMO_CHANNELS_MS)
            if (int.TryParse(Environment.GetEnvironmentVariable("TOOLS_DEMO_CHANNELS_MS"), out var wait)) await Task.Delay(wait, cancellationToken);
            var q = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["q"] ?? "";
            var found = DemoImport.Channels.Where(c => new[] { c.Name, c.Handle }.Concat(c.NameLocalized?.Values ?? []).Any(t => t?.Contains(q, StringComparison.OrdinalIgnoreCase) == true));
            body = "{\"success\":true,\"result\":{\"items\":[" + string.Join(",", found.Select(c =>
            {
                var locJson = c.NameLocalized is null ? "" : ",\"nameLocalized\":" + System.Text.Json.JsonSerializer.Serialize(c.NameLocalized);
                return $"{{\"id\":\"{c.Id}\",\"name\":\"{c.Name}\",\"handle\":\"{c.Handle}\",\"ownerEmail\":\"{c.OwnerEmail}\"{locJson}}}";
            })) + "],\"total\":3,\"page\":1,\"pageSize\":20,\"indexComplete\":true}}";
        }
        else if (path == "/api/content/users/search")
        {
            if (DemoOwners.SearchFailure() is { } failed) return failed;
            if (int.TryParse(Environment.GetEnvironmentVariable("TOOLS_DEMO_CHANNELS_MS"), out var wait)) await Task.Delay(wait, cancellationToken);
            body = DemoOwners.Found(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["q"] ?? "");
        }
        else if (path == "/api/admin/import/channels" && DemoOwners.CreateFailure() is { } refused)
        {
            return refused;
        }
        else if (path == "/api/admin/import/channels")
        {
            body = "{\"success\":true,\"result\":{\"channel\":{\"id\":\"ch_demo_new\",\"name\":\"Fiqh Academy\",\"nameLocalized\":{\"en\":\"Fiqh Academy\",\"ar\":\"أكاديمية الفقه\"},\"handle\":\"fiqhacademy\"}}}";
        }
        else if (path == "/api/admin/import/batches")
        {
            // Frames of the button while it adds (TOOLS_DEMO_BATCH_MS)
            if (int.TryParse(Environment.GetEnvironmentVariable("TOOLS_DEMO_BATCH_MS"), out var wait)) await Task.Delay(wait, cancellationToken);
            body = "{\"success\":true,\"result\":{\"batch\":{\"id\":\"batch_demo_2\",\"channelId\":\"" + DemoImport.ChannelId + "\",\"name\":null}}}";
        }
        else if (path == "/api/admin/import/diagnostics")
        {
            body = "{\"success\":true,\"result\":{\"ref\":\"ERR-DEMO-DIAG\",\"sizeBytes\":256,\"storedBytes\":180,\"entryCount\":5}}";
        }
        else if (DemoTags.Answers(path))
        {
            if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_DIALOG") == "tags-error" && request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"success\":false,\"code\":\"busy\",\"error\":\"The videos service timed out\"}", Encoding.UTF8, "application/json") };
            body = DemoTags.Answer(path, request.RequestUri.Query, request.Method, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
        }
        else if (path == "/api/translate/fields")
        {
            var reqText = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            var toAr = reqText.Contains("\"to\":\"ar\"", StringComparison.OrdinalIgnoreCase);
            var translated = toAr ? "أكاديمية الفقه" : "Fiqh Academy";
            body = "{\"success\":true,\"result\":{\"items\":[{\"text\":\"" + translated + "\",\"cached\":false}],\"provider\":\"workers-ai\",\"machineTranslation\":true}}";
        }
        else
        {
            body = "{\"success\":true,\"result\":{}}";
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
