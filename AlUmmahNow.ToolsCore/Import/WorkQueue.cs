using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AlUmmahNow.ToolsCore.Import.Sources;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>The steps a file goes through, in order. Later stories add theirs (suggest).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ImportStepKind
{
    Hash,
    /// <summary>The server's HLS ladder encoded on this computer (TA-12), unless the server encodes</summary>
    Encode,
    Upload,
    Attach,
    /// <summary>Speech to text on this computer, sent as the caption draft (TA-13); after the upload, so it never holds it up</summary>
    Transcribe,
    /// <summary>Waits for the server's verdict on the renditions: used, or encoded again and why</summary>
    Check,
    /// <summary>Asks the server to translate the transcript into the other site language (TA-13, TA-20)</summary>
    Translate,
    ExistingThumbnail,
    /// <summary>When a video the channel already has was first published elsewhere</summary>
    ExistingDate,
    ExistingCaption,
    Dub,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StepStatus
{
    Pending,
    Running,
    Done,
    /// <summary>Nothing to do (no sidecars; the file was already in the channel)</summary>
    Skipped,
    /// <summary>Gave up after its attempts, or a failure that retrying cannot fix: waits for Retry</summary>
    Failed,
}

public sealed class StepState
{
    public string? DubLanguage { get; set; }
    public string? CaptionLanguage { get; set; }
    public string? SidecarOutcome { get; set; }
    public ImportStepKind Kind { get; set; }
    public StepStatus Status { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    /// <summary>The failure in English, as the server or the system put it (for the log and support)</summary>
    public string? LastError { get; set; }
    /// <summary>What kind of failure it was, for the app's words (<see cref="ImportQueue.ErrorCode"/>)</summary>
    public string? LastErrorCode { get; set; }
    /// <summary>A failed read: the system's number and text and the offset, for the app's words</summary>
    public ReadError? ReadError { get; set; }
    /// <summary>The sidecar's size and modified time when it was refused as unreadable: Retry waits until the file changes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceStat? FailedFile { get; set; }
    /// <summary>The caption file itself was refused: trying again helps only once it has changed.</summary>
    [JsonIgnore]
    internal bool NeedsOtherCaption => this is { Kind: ImportStepKind.ExistingCaption, Status: StepStatus.Failed, LastErrorCode: "invalid_caption", FailedFile: not null }
        && !ExistingSidecarStep.IsLegacyCueLengthError(LastError);
    /// <summary>The changed caption file, once there is one (not saved)</summary>
    [JsonIgnore] internal SourceStat? OtherCaption { get; set; }
    /// <summary>The step is waiting on the server's own work (its transcode), not on a retry</summary>
    public bool WaitingOnServer { get; set; }
    /// <summary>The next server poll was requested by the user and should report its outcome.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RecheckRequested { get; set; }
    /// <summary>
    /// The step gave up on a failure that trying again may fix (the network, a busy server), so it can be paused and
    /// resumed. Null in queues saved by older apps: <see cref="CanTryAgain"/> then reads the failure's code.
    /// </summary>
    public bool? Retryable { get; set; }

    [JsonIgnore]
    public bool CanTryAgain => Retryable ?? LastErrorCode switch
    {
        "admin_unreachable" or "videos_unreachable" or "upload_gone" or "file_read" or "renditions_incomplete" => true,
        // Either kind: one that retrying cannot fix gave up at once
        "server" or "upload_refused" or "unexpected" => Attempts > 1,
        _ => false,
    };
}

/// <summary>What the system said about a failed read ("Windows", 59, "An unexpected network error occurred") and where it stopped.</summary>
public sealed record ReadError(string System, int? Number, string Text, long? Offset)
{
    internal static ReadError? Of(Exception error) => error switch
    {
        SourceReadException r => new ReadError(r.Failure.SystemName, r.Failure.Number, r.Failure.Text, r.Offset),
        StepFailedException => null,
        IOException or UnauthorizedAccessException when ReadFailure.Of(error) is { Number: not null } f => new ReadError(f.SystemName, f.Number, f.Text, null),
        _ => null,
    };

    /// <summary>As a log line's arguments, after the line's own.</summary>
    internal string[] Args => [System, Number?.ToString(CultureInfo.InvariantCulture) ?? "", Text, Offset?.ToString(CultureInfo.InvariantCulture) ?? ""];
}

/// <summary>What a running step is waiting for.</summary>
public enum StepWait
{
    None,
    /// <summary>The network share stopped answering</summary>
    Share,
    /// <summary>The file comes down from cloud storage first</summary>
    Cloud,
    /// <summary>The disk's free space is another encode's</summary>
    Space,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LogLevel
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// A line of a file's log: the English text (copied for support), and a code with its arguments so the app can show
/// the line in its own language. An argument naming a step is the step's <see cref="ImportStepKind"/> name.
/// </summary>
public sealed record LogLine(DateTimeOffset At, LogLevel Level, string Text, string? Code = null, string[]? Args = null);

/// <summary>How a file stands, for the queue's table.</summary>
public enum ItemPhase
{
    Waiting,
    Running,
    /// <summary>A step failed and is tried again at <see cref="QueueItem.NextAttemptAt"/></summary>
    RetryWaiting,
    /// <summary>The server is working on the file (its transcode); the app looks again at <see cref="QueueItem.NextAttemptAt"/></summary>
    ServerWorking,
    Paused,
    Failed,
    Done,
    NoVideo,
    /// <summary>Not started yet, and Pause new uploads is on: it starts once uploads are resumed</summary>
    Held,
}

/// <summary>One file in the queue: what it is, where each step stands, what the server gave it and its log.</summary>
public sealed class QueueItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string BatchId { get; set; } = "";
    public string ChannelId { get; set; } = "";
    /// <summary>That channel as it was when the file was added, for its name; null: an older app or a channel folder added the file</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImportChannel? Channel { get; set; }
    /// <summary>The channel folder that added the file by itself; null: a person did, on the import page</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PairId { get; set; }
    /// <summary>A video that was deleted from the channel is not made again: the file fails as <c>video_deleted</c></summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RefuseDeleted { get; set; }
    public ScannedVideo Video { get; set; } = null!;
    public bool Paused { get; set; }
    public bool NoVideo { get; set; }
    public List<StepState> Steps { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>How often a person changed the file's tags here; 0 leaves them as its files have them.</summary>
    public int TagsRevision { get; set; }
    /// <summary>The <see cref="TagsRevision"/> its video has</summary>
    public int TagsSent { get; set; }

    public ExistingPlaceholderTitle? AcceptedTitleTarget { get; set; }
    public string? Sha256 { get; set; }
    public string? FingerprintHash { get; set; }
    public string? ServerItemId { get; set; }
    public string? VideoId { get; set; }
    public string? TusSessionId { get; set; }
    public string? UploadUrl { get; set; }
    public long UploadOffset { get; set; }
    public bool UploadCreatePending { get; set; }
    /// <summary>A PATCH may have reached the server without an answer. Recheck its offset before resending.</summary>
    public bool UploadPatchPending { get; set; }
    public bool RestartedLostUpload { get; set; }
    public long ChunkSize { get; set; }
    /// <summary>The file has a video in it (or what would tell is not on this computer)</summary>
    public bool VideoChecked { get; set; }
    /// <summary>ffprobe was asked too (since 2026.11.25.5; a file checked before is asked about once more)</summary>
    public bool VideoProbed { get; set; }
    /// <summary>How much was sent, and that much's SHA-256: an upload that goes on later goes on from the same bytes</summary>
    public long SentTo { get; set; }
    public string? SentSha256 { get; set; }
    /// <summary>What was sent is not what was checked: the server's copy goes, and the upload starts from nothing</summary>
    public bool StartOver { get; set; }
    /// <summary>The server would not give up this upload of the file: it is never gone on with</summary>
    public string? LeftUploadUrl { get; set; }
    public Dictionary<string, string?> AttachJobs { get; set; } = new();
    public string? AttachJobId { get; set; }
    /// <summary>The channel already had this file: nothing was uploaded</summary>
    public bool AlreadyImported { get; set; }
    /// <summary>
    /// What is wanted: the server encodes the file (the page's "Encode on this computer" off, or the file's row), or this computer
    /// does. It can change until the upload is open on the server; what was made for the other choice is given up by the encode step.
    /// </summary>
    public bool ServerEncodes { get; set; }
    /// <summary>The choice the running encode step was started for (not saved); the queue sets it</summary>
    [JsonIgnore] internal bool? EncodeRun { get; set; }

    /// <summary>
    /// Why its encode began again from the start, while that encode is not done: source, encoder, encoder_failed, damaged,
    /// settings, not_kept or unusable. Null: it did not.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EncodeRestarted { get; set; }
    /// <summary>Its upload was opened on the server, or its renditions were: who encodes it is settled</summary>
    public bool UploadOpened { get; set; }
    /// <summary>The renditions encoded here, waiting to be sent (deleted once the server has them)</summary>
    public RenditionSet? Renditions { get; set; }
    /// <summary>The server's verdict on the renditions, once its transcode has run</summary>
    public RenditionVerdict? Verdict { get; set; }
    /// <summary>"Transcribe on this computer" was chosen for the file's batch (TA-13)</summary>
    public bool Transcribes { get; set; }
    /// <summary>The batch's spoken language (ISO 639-1), or null to detect it per file</summary>
    public string? SpokenLanguage { get; set; }
    /// <summary>The speech model the batch chose (aun-core catalog id)</summary>
    public string? SpeechModel { get; set; }
    /// <summary>The transcript made here, waiting to be sent or sent</summary>
    public TranscriptState? Transcript { get; set; }
    /// <summary>"Ask the server to translate the captions" was chosen for the file's batch (TA-13, TA-20)</summary>
    public bool Translates { get; set; }
    /// <summary>Languages asked for (or given up on) from the file's own caption files, which the server reads published</summary>
    public List<string> CaptionTranslations { get; set; } = new();
    /// <summary>When the first translation of the file's own captions was asked for (the day's wait counts from it)</summary>
    public DateTimeOffset? TranslateSince { get; set; }
    /// <summary>The one translation request of this file: sent again after a lost answer, it makes no second version (AUN-940)</summary>
    public string? TranslateRequestId { get; set; }
    public List<LogLine> Log { get; set; } = new();
    public int EarlierLogAttempts { get; set; }

    /// <summary>Progress of the running step, 0–1 (not saved)</summary>
    [JsonIgnore] public double Progress { get; internal set; }

    /// <summary>What the running step is waiting for (not saved)</summary>
    [JsonIgnore] public StepWait Wait { get; internal set; }

    /// <summary>The running step copies the file here first; its progress is the copy's (not saved)</summary>
    [JsonIgnore] public bool Copying { get; internal set; }

    /// <summary>The hash so far, kept over a failed attempt and a pause (not saved: a restart hashes from the start)</summary>
    [JsonIgnore] internal HashSoFar? Hashing { get; set; }

    /// <summary>The hash of what is being sent (not saved: after a restart what was sent is read again)</summary>
    [JsonIgnore] internal SentSoFar? Sending { get; set; }

    [JsonIgnore]
    public StepState? CurrentStep
    {
        get
        {
            if (!AlreadyImported) return Steps.FirstOrDefault(s => s.Status is StepStatus.Pending or StepStatus.Running or StepStatus.Failed);
            // Each is asked once: one that the queue starts meanwhile would be neither waiting nor running, and the file read done
            var steps = Steps.Select(s => (Step: s, s.Status)).ToList();
            IEnumerable<StepState> In(StepStatus status) => steps.Where(s => s.Status == status).Select(s => s.Step);
            return In(StepStatus.Running).FirstOrDefault()
                ?? In(StepStatus.Pending).OrderBy(s => s.NextAttemptAt).FirstOrDefault()
                // One that can be tried again comes before a caption that waits for another file: that one must not keep Retry from it
                ?? In(StepStatus.Failed).OrderBy(s => s.NeedsOtherCaption && s.OtherCaption is null).FirstOrDefault();
        }
    }
    [JsonIgnore] public DateTimeOffset? NextAttemptAt => CurrentStep?.NextAttemptAt;

    [JsonIgnore]
    public ItemPhase Phase
    {
        get
        {
            var step = CurrentStep;
            if (NoVideo || step is { Status: StepStatus.Failed, LastErrorCode: "no_video" }) return ItemPhase.NoVideo;
            if (step is null) return ItemPhase.Done;
            // A failure that trying again cannot fix stays in sight, paused or not
            if (step.Status == StepStatus.Failed && !step.CanTryAgain) return ItemPhase.Failed;
            // Paused at once, also while a running step is still stopping: nothing of the file starts until Resume
            if (Paused) return ItemPhase.Paused;
            if (Held) return ItemPhase.Held;
            if (step.Status == StepStatus.Failed) return ItemPhase.Failed;
            if (step.Status == StepStatus.Running) return ItemPhase.Running;
            if (step.WaitingOnServer) return ItemPhase.ServerWorking;
            return step.NextAttemptAt is not null ? ItemPhase.RetryWaiting : ItemPhase.Waiting;
        }
    }

    /// <summary>Its encode here is still to come or running: the row offers to leave it to the server.</summary>
    [JsonIgnore] public bool CanLeaveToServer => !ServerEncodes && EncodeOpen && Phase != ItemPhase.Failed && EncodeStep is { Status: StepStatus.Pending or StepStatus.Running };

    [JsonIgnore] internal StepState? EncodeStep => Steps.FirstOrDefault(s => s.Kind == ImportStepKind.Encode);

    /// <summary>
    /// Who encodes the file can still change: its upload has not begun (one that was opened and is paused or tried again has), and
    /// the file is not refused for good.
    /// </summary>
    [JsonIgnore]
    internal bool EncodeOpen => !AlreadyImported && !UploadOpened && Phase != ItemPhase.NoVideo
        && Steps.FirstOrDefault(s => s.Kind == ImportStepKind.Upload) is { Status: StepStatus.Pending }
        && CurrentStep is not { Status: StepStatus.Failed, CanTryAgain: false };

    /// <summary>
    /// The choice, under the queue's lock. Encoded here already it goes with the upload; given up or not needed here, the server
    /// encodes it anyway.
    /// </summary>
    /// <returns>False: nothing to change</returns>
    internal bool Choose(bool server)
    {
        if (ServerEncodes == server || !EncodeOpen || EncodeStep is not { } encode) return false;
        if (server && encode.Status is StepStatus.Done or StepStatus.Skipped) return false;
        ServerEncodes = server;
        return true;
    }

    /// <summary>What the row offers: exactly one of Pause and Resume for a file that is neither done nor failed.</summary>
    [JsonIgnore] public bool CanPause => Phase is ItemPhase.Waiting or ItemPhase.Held or ItemPhase.Running or ItemPhase.RetryWaiting or ItemPhase.ServerWorking;
    [JsonIgnore] public bool CanRecheck => Phase == ItemPhase.ServerWorking;
    [JsonIgnore] public bool CanResume => Phase == ItemPhase.Paused;
    [JsonIgnore]
    public bool CanRetry => !RetrySourceUnrecorded && (Phase == ItemPhase.RetryWaiting
        || (Phase == ItemPhase.NoVideo && OnDisk is not null)
        || (Phase == ItemPhase.Failed && (!NeedsOtherFile || OnDisk is not null || CurrentStep is { NeedsOtherCaption: true, OtherCaption: not null })));

    // The queue snapshot has no other path to the original video. A recorded path may become available again.
    [JsonIgnore]
    public bool RetrySourceUnrecorded => Video is { } video && string.IsNullOrWhiteSpace(video.Path)
        && (Phase == ItemPhase.NoVideo || (!AlreadyImported &&
            CurrentStep?.Kind is ImportStepKind.Hash or ImportStepKind.Encode or ImportStepKind.Upload));

    /// <summary>Its picture has another shape than the video and was not used. The video is on the channel all the same.</summary>
    [JsonIgnore]
    public bool ThumbnailLeftOut => Steps.Any(s => s.SidecarOutcome is ThumbnailBars.OtherShape or ThumbnailBars.RefusedShape);

    /// <summary>The picture can be sent once more by itself.</summary>
    [JsonIgnore]
    public bool CanResendThumbnail => ThumbnailToResend is not null;

    /// <summary>An older app sent it as it was, with its bars.</summary>
    [JsonIgnore]
    public bool ThumbnailNotTriedCut => ThumbnailToResend is { SidecarOutcome: ThumbnailBars.RefusedShape };

    /// <summary>
    /// Done, with nothing left to do from its row. A picture an older app sent with its bars can only be sent again from there, so
    /// such a row stays until that was tried once.
    /// </summary>
    [JsonIgnore]
    public bool Clearable => Phase == ItemPhase.Done && !ThumbnailNotTriedCut;

    /// <summary>The original date of a video on the channel, not sent yet: it waits or failed.</summary>
    [JsonIgnore]
    internal StepState? DateToSend => AlreadyImported ? Steps.Find(s => s is { Kind: ImportStepKind.ExistingDate, Status: StepStatus.Pending or StepStatus.Failed }) : null;

    [JsonIgnore]
    internal StepState? ThumbnailToResend => AlreadyImported && ServerItemId is not null && Video.ThumbnailPath is not null
        ? Steps.FirstOrDefault(s => s is { Kind: ImportStepKind.ExistingThumbnail, Status: StepStatus.Done, SidecarOutcome: ThumbnailBars.OtherShape or ThumbnailBars.RefusedShape })
        : null;

    /// <summary>
    /// Saved by an app that called the whole file failed because its picture has another shape: the video is on the channel, so the
    /// file reads so, and its picture is noted.
    /// </summary>
    internal bool NoteRefusedThumbnail()
    {
        if (Steps.FirstOrDefault(s => s is { Kind: ImportStepKind.ExistingThumbnail, Status: StepStatus.Failed } && s.LastError?.Contains("thumbnail_shape", StringComparison.Ordinal) == true) is not { } step) return false;
        step.Status = StepStatus.Done;
        step.SidecarOutcome = ThumbnailBars.RefusedShape;
        (step.LastError, step.LastErrorCode, step.ReadError, step.Retryable, step.NextAttemptAt) = (null, null, null, null, null);
        return true;
    }

    [JsonIgnore] public bool IsFailedRetryCandidate => Phase is ItemPhase.Failed or ItemPhase.RetryWaiting;

    /// <summary>The file itself is what is wrong: trying again helps only once there is another one in its place.</summary>
    [JsonIgnore]
    public bool NeedsOtherFile => Phase == ItemPhase.NoVideo
        || CurrentStep is { Status: StepStatus.Failed, LastErrorCode: "not_video" }
        || CurrentStep is { NeedsOtherCaption: true };

    /// <summary>The other video file in its place, once there is one (not saved)</summary>
    [JsonIgnore] internal Sources.SourceStat? OnDisk { get; set; }

    /// <summary>
    /// Pause all takes it: not done, not paused, and not failed for good. Wider than <see cref="CanPause"/>: the row of a file
    /// that gave up on something trying again may fix offers Retry, and Pause all still holds it.
    /// </summary>
    [JsonIgnore] public bool Pausable => !Paused && Phase is not (ItemPhase.Done or ItemPhase.NoVideo) && CurrentStep is not { Status: StepStatus.Failed, CanTryAgain: false };

    /// <summary>An upload or post-upload step of it was started once (saved: a step stopped by a pause or the app's end does not count as an attempt).</summary>
    public bool Began { get; set; }

    /// <summary>
    /// Its actual upload (or post-upload work) has begun, finished, or failed: Pause new uploads lets it finish.
    /// Checking (Hash) and encoding (Encode) have not started uploading yet, so Pause new uploads holds and stops them.
    /// </summary>
    [JsonIgnore]
    public bool Started => Began || HasStartedUpload;

    [JsonIgnore]
    internal bool HasStartedUpload => UploadOpened
        || Steps.Any(s => s.Kind is not (ImportStepKind.Hash or ImportStepKind.Encode)
            && (s.Attempts > 0 || s.Status is StepStatus.Running or StepStatus.Done or StepStatus.Failed));

    /// <summary>
    /// The pause of new uploads it waits for, of the whole queue, its channel or what was added by hand, when the queue last looked at
    /// it (not saved: the queue's own pauses are). Only counts while it has not started.
    /// </summary>
    [JsonIgnore] public QueueHold? HeldBy { get; internal set; }

    [JsonIgnore] internal bool HeldNew => HeldBy is not null;

    /// <summary>What its channel folder holds (not saved: the folder says so again at the next start).</summary>
    [JsonIgnore] internal PairHold PairHold { get; set; }

    /// <summary>It does not start (or go on) until uploads or its channel folder are resumed.</summary>
    [JsonIgnore]
    internal bool Held => ((HeldNew || PairHold == PairHold.New) && !Started)
        || (PairHold == PairHold.All && CurrentStep is { Status: not StepStatus.Failed, Kind: not (ImportStepKind.Check or ImportStepKind.Translate) });

    /// <summary>It waits for its channel folder, not for Resume new uploads.</summary>
    [JsonIgnore] public bool HeldByFolder => PairHold != PairHold.None && Phase == ItemPhase.Held;

    /// <summary>Its upload began and did not finish: removing the file stops it.</summary>
    [JsonIgnore]
    public bool UploadUnfinished => !AlreadyImported && Phase != ItemPhase.NoVideo && Steps.FirstOrDefault(s => s.Kind == ImportStepKind.Upload) is { Status: not (StepStatus.Done or StepStatus.Skipped) } upload
        && (upload.Status == StepStatus.Running || UploadUrl is not null);

    public static QueueItem For(ScannedVideo video, string batchId, string channelId, DateTimeOffset now, bool serverEncodes = false, TranscribeChoice? transcribe = null, bool translate = false) => new()
    {
        BatchId = batchId,
        ChannelId = channelId,
        Video = video,
        CreatedAt = now,
        ServerEncodes = serverEncodes,
        Transcribes = transcribe is not null,
        SpokenLanguage = transcribe?.Language,
        SpeechModel = transcribe?.Model,
        Translates = translate,
        Steps = Enum.GetValues<ImportStepKind>().Where(k => k != ImportStepKind.Dub).Select(k => new StepState
        {
            Kind = k,
            Status = k is ImportStepKind.ExistingThumbnail or ImportStepKind.ExistingDate or ImportStepKind.ExistingCaption ? StepStatus.Skipped : StepStatus.Pending,
        }).Concat(video.Dubs.Select(dub => new StepState { Kind = ImportStepKind.Dub, DubLanguage = dub.Language })).ToList(),
    };

    internal void AttachToExisting()
    {
        // What is still to be sent comes first, and then the rest is skipped: in between, the file would read done
        bool IsToSend(StepState step) => step.Kind switch
        {
            ImportStepKind.ExistingThumbnail => Video.ThumbnailPath is not null,
            ImportStepKind.ExistingDate => Video.Metadata.HasOriginalDate,
            ImportStepKind.ExistingCaption => Video.Captions.Count > 0,
            _ => false,
        };
        if (Video.Captions.Count > 0)
        {
            Steps = Steps.Where(s => s.Kind is not (ImportStepKind.ExistingCaption or ImportStepKind.Dub))
                .Concat(Video.Captions.Select(c => new StepState { Kind = ImportStepKind.ExistingCaption, CaptionLanguage = c.Language }))
                .Concat(Steps.Where(s => s.Kind == ImportStepKind.Dub)).ToList();
        }
        foreach (var step in Steps.Where(IsToSend)) step.Status = StepStatus.Pending;
        foreach (var step in Steps.Where(s => s.Status == StepStatus.Pending && s.Kind != ImportStepKind.Dub && !IsToSend(s))) step.Status = StepStatus.Skipped;
    }

    /// <summary>
    /// A file saved by an older app has fewer steps: the missing ones are put in their places, as nothing to do
    /// (the file was queued before they existed), so its saved steps keep their meaning.
    /// </summary>
    internal void AddMissingSteps()
    {
        var kinds = Enum.GetValues<ImportStepKind>().Where(kind => kind != ImportStepKind.Dub);
        var saved = Steps.ToLookup(step => step.Kind);
        Steps = kinds.SelectMany(kind => saved.Contains(kind)
            ? saved[kind]
            : new[] { new StepState { Kind = kind, Status = StepStatus.Skipped } })
            .Concat(saved[ImportStepKind.Dub]).ToList();
    }
}

/// <summary>How much of a channel folder's files the queue holds back.</summary>
public enum PairHold
{
    None,
    /// <summary>What has not started uploading (the folder is paused)</summary>
    New,
    /// <summary>Every step that needs the file or the channel (the folder or the channel cannot be reached)</summary>
    All,
}

/// <summary>A batch's transcription choice: the spoken language (null: detect it per file) and the speech model.</summary>
public sealed record TranscribeChoice(string? Language, string Model);

/// <summary>A step's outcome when it did not throw.</summary>
public enum StepResult
{
    Done,
    /// <summary>Nothing to do for this step</summary>
    Skipped,
    /// <summary>Done, and the steps after it have nothing to do either (the file was already imported)</summary>
    SkipRest,
    AlreadyUploaded,
    /// <summary>
    /// Not finished: the server is still working. The step runs again after the delay the step asked for
    /// (<see cref="IStepContext.Later"/>), without counting an attempt and without holding a slot meanwhile.
    /// </summary>
    Later,
    /// <summary>The source has no video track. Skip it locally.</summary>
    NoVideo,
}

/// <summary>A failure a step knows the nature of. Anything else is classified by <see cref="ImportQueue.IsRetryable"/>.</summary>
public sealed class StepFailedException : Exception
{
    public StepFailedException(string code, string message, bool retryable, Exception? inner = null) : base(message, inner)
    {
        Code = code;
        Retryable = retryable;
    }

    /// <summary>file_missing, file_link, file_changed, file_writing, not_hashed, not_uploaded, no_video, not_video, content_changed or upload_left</summary>
    public string Code { get; }
    public bool Retryable { get; }

    /// <summary>
    /// What the app was asked to find out about a file, told to the admin on its row: not a fault of the app's, so the Errors page
    /// gets no report and the log no reference to one.
    /// </summary>
    public bool IsAnswer => Code is "no_video" or "not_video" or "content_changed" or "file_changed" or "file_writing" or "file_missing" or "file_link" or "invalid_caption";

    /// <summary>Also a file that went while it was read (only the file itself: the app's own work missing is the app's failure).</summary>
    public static bool Answers(Exception error) => error is StepFailedException { IsAnswer: true } or Sources.SourceReadException { Failure.Code: "file_missing" };
}

/// <summary>What a running step may do besides its work.</summary>
public interface IStepContext
{
    /// <param name="code">What happened, for the app's words; <paramref name="text"/> is the English line.</param>
    void Log(LogLevel level, string code, string text, params string[] args);
    void Progress(double fraction);
    /// <summary>Writes the queue to disk now (after a change a restart must not lose, such as an upload offset).</summary>
    void Save();
    /// <summary>With <see cref="StepResult.Later"/>: when to run the step again.</summary>
    void Later(TimeSpan delay);
    /// <summary>The step waits for something before it can go on.</summary>
    void Waiting(StepWait wait) { }
    /// <summary>The encode begins again from the start, and why (<see cref="QueueItem.EncodeRestarted"/>).</summary>
    void Restarted(string why) { }
    /// <summary>The step copies the file here first: its progress is the copy's.</summary>
    void Copying(bool copying) { }
}

public interface IImportStep
{
    ImportStepKind Kind { get; }
    Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct);
}

/// <summary>Told when a file's step has failed for good, with the reference shown in its log (empty: <see cref="StepFailedException.IsAnswer"/>).</summary>
public interface IImportFailureSink
{
    Task ItemFailedAsync(QueueItem item, StepState step, Exception error, string reference, CancellationToken ct);
    Task ItemFailedAsync(QueueItem item, StepState step, Exception error, string reference, IReadOnlyList<LogLine>? logSnapshot, CancellationToken ct) =>
        ItemFailedAsync(item, step, error, reference, ct);
}

/// <summary>How many of each step run at once, and how often a step is tried before it fails.</summary>
public sealed class QueueSettings
{
    public const int MaxUploads = 5;

    public Dictionary<ImportStepKind, int> Parallel { get; set; } = new()
    {
        [ImportStepKind.Hash] = 2,
        [ImportStepKind.Encode] = 1,
        [ImportStepKind.Upload] = 3,
        [ImportStepKind.Attach] = 2,
        [ImportStepKind.Transcribe] = 1,
        [ImportStepKind.Check] = 8,
        [ImportStepKind.Translate] = 4,
    };

    /// <summary>An encode uses the whole processor (or its one hardware encoder): at most this many at once.</summary>
    public const int MaxEncodes = 4;

    public int MaxAttempts { get; set; } = 6;

    public int ParallelFor(ImportStepKind kind)
    {
        var fallback = kind switch { ImportStepKind.Check => 8, ImportStepKind.Translate => 4, _ => 1 };
        // One transcription at a time: whisper takes the whole GPU (or every processor core)
        var max = kind switch { ImportStepKind.Upload => MaxUploads, ImportStepKind.Encode => MaxEncodes, ImportStepKind.Transcribe => 1, ImportStepKind.Check => 16, _ => 8 };
        return Math.Clamp(Parallel.TryGetValue(kind, out var n) ? n : fallback, 1, max);
    }
}

/// <summary>
/// The app's one local work queue (TA-11). Every file goes through its steps here; each step's state, the file's
/// server ids and upload offset, and its log are saved to disk after every change, so the queue picks up after a
/// restart where it stopped. A failed step is tried again with backoff; after <see cref="QueueSettings.MaxAttempts"/>
/// (or at once, when retrying cannot help) it waits as Failed for Retry, and the failure is reported.
/// </summary>
public sealed partial class ImportQueue : IDisposable
{
    public const int MaxLogLines = 128;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    private readonly object _gate = new();
    private readonly QueueStore _store;
    private readonly Dictionary<ImportStepKind, IImportStep> _steps;
    private readonly IImportFailureSink? _sink;
    private readonly TimeProvider _time;
    private readonly Func<int, TimeSpan> _backoff;
    private readonly List<QueueItem> _items = new();
    private readonly Dictionary<string, (QueueItem Item, long Sequence)> _byId = new();
    private readonly QueueSchedule _schedule = new();
    private readonly Dictionary<ImportStepKind, int> _busy = new();
    private long _sequence;
    private readonly HashSet<QueueItem> _dirty = new();
    private readonly HashSet<string> _removed = new();
    private readonly Dictionary<string, List<LogLine>> _archive = new();
    private bool _headerDirty;
    private readonly Dictionary<string, CancellationTokenSource> _running = new();
    private readonly HashSet<(string Channel, string Sha256)> _runningUploads = new();
    private readonly List<Task> _stepTasks = new();
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });
    private CancellationTokenSource? _loop;
    private Task? _loopTask;
    private QueueSettings _settings = new();
    private bool _allPaused;
    private bool _newPaused;
    private readonly WorkFolders _work;
    /// <summary>Only where it was told which folders are its own</summary>
    private readonly bool _sweeps;
    private readonly object _cleanGate = new();
    private Task _cleaning = Task.CompletedTask;
    private bool _stopped;

    public ImportQueue(string path, IEnumerable<IImportStep> steps, IImportFailureSink? sink = null, TimeProvider? time = null, Func<int, TimeSpan>? backoff = null, WorkFolders? work = null)
    {
        _work = work ?? WorkFolders.Default;
        _sweeps = work is not null;
        _store = new QueueStore(path + ".db");
        _steps = steps.ToDictionary(s => s.Kind);
        _sink = sink;
        _time = time ?? TimeProvider.System;
        _backoff = backoff ?? DefaultBackoff;
        Load(path);
    }

    /// <summary>Something changed; the item's id, or null for the whole queue.</summary>
    public event Action<string?>? Changed;

    public static string DefaultPath(ToolsEnvironment environment) =>
        Tenancy.ToolsBrand.PathFor(environment.BrandId, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlUmmahNowTools", "queue-" + environment.Kind.ToString().ToLowerInvariant() + ".json"));

    public IReadOnlyList<QueueItem> Items
    {
        get { lock (_gate) return _items.ToList(); }
    }

    public int Count
    {
        get { lock (_gate) return _items.Count; }
    }

    public bool HasRunningSteps
    {
        get { lock (_gate) return _running.Count > 0; }
    }

    /// <summary>
    /// A running step works on a file. One that only asks the server how far it is (every file the server works on, now and then)
    /// does not count: it is cut short without loss, and with many such files one of them is nearly always asking.
    /// </summary>
    public bool HasRunningWork
    {
        get
        {
            lock (_gate)
                return _running.Keys.Any(id => !_byId.TryGetValue(id, out var entry) || entry.Item.CurrentStep is not { } step
                    || !(step.Kind == ImportStepKind.Check || (step.Kind == ImportStepKind.Translate && step.WaitingOnServer)));
        }
    }

    public QueueItem? Find(string id)
    {
        lock (_gate) return _byId.TryGetValue(id, out var entry) ? entry.Item : null;
    }

    private bool Contains(QueueItem item) => _byId.TryGetValue(item.Id, out var entry) && ReferenceEquals(entry.Item, item);

    private void AddEntry(QueueItem item)
    {
        _items.Add(item);
        _byId.Add(item.Id, (item, ++_sequence));
    }

    private void Forget(QueueItem item)
    {
        _byId.Remove(item.Id);
        _schedule.Remove(item.Id);
        _dirty.Remove(item);
        _archive.Remove(item.Id);
        _removed.Add(item.Id);
        item.Log.Clear();
        item.EarlierLogAttempts = 0;
    }

    /// <summary>
    /// Pause all was pressed and something is still paused by it: files added meanwhile come in paused too. Resume all
    /// ends it, and so does resuming, finishing or removing the last paused file.
    /// </summary>
    public bool AllPaused
    {
        get { lock (_gate) return HeldLocked; }
    }

    /// <summary>Pause all has something to pause.</summary>
    public bool CanPauseAll
    {
        get { lock (_gate) return _items.Any(i => i.Pausable); }
    }

    /// <summary>Resume all has something to resume.</summary>
    public bool CanResumeAll
    {
        get { lock (_gate) return _items.Any(i => i.CanResume); }
    }

    /// <summary>
    /// Pause new uploads is on: no file that has not started starts (it reads <see cref="ItemPhase.Held"/>), and files added
    /// meanwhile wait too. Files that started go on to their end. Kept over a restart, until <see cref="ResumeNew"/>.
    /// </summary>
    public bool NewPaused
    {
        get { lock (_gate) return _newPaused; }
    }

    /// <summary>Turns Pause new uploads on: what runs keeps running and finishes; nothing new starts.</summary>
    public void PauseNew() => SetNewPaused(true);

    /// <summary>Turns Pause new uploads off: the files that waited start in their order in the queue.</summary>
    public void ResumeNew() => SetNewPaused(false);

    private void SetNewPaused(bool on)
    {
        lock (_gate)
        {
            if (_newPaused == on) return;
            _newPaused = on;
            _headerDirty = true;
            foreach (var item in _items)
            {
                LookAtHolds(item);
                // Stop any running Hash or Encode right away: only files that already started uploading keep running
                if (item.HeldNew && _running.TryGetValue(item.Id, out var cts)) Cancel(cts);
                _schedule.Update(item, _byId[item.Id].Sequence, _running.ContainsKey(item.Id));
            }
            SaveLocked();
        }
        Notify(null);
        if (!on) Wake();
    }

    private readonly Dictionary<string, PairHold> _pairHolds = new();

    /// <summary>
    /// Holds the files of a channel folder, or lets them go on. A held file keeps its step, its offset and its tries; one that is
    /// running stops when it is held.
    /// </summary>
    public void HoldPair(string pairId, PairHold hold)
    {
        lock (_gate)
        {
            if (_pairHolds.GetValueOrDefault(pairId) == hold) return;
            if (hold == PairHold.None) _pairHolds.Remove(pairId);
            else _pairHolds[pairId] = hold;
            foreach (var item in _items.Where(i => i.PairId == pairId))
            {
                item.PairHold = hold;
                if (item.Held && _running.TryGetValue(item.Id, out var cts)) Cancel(cts);
                _schedule.Update(item, _byId[item.Id].Sequence, _running.ContainsKey(item.Id));
            }
        }
        Notify(null);
        if (hold != PairHold.All) Wake();
    }

    /// <summary>
    /// Asked about a failure of a channel folder's file before it counts: true when the folder or the channel is what is wrong. The
    /// step then waits as if it had not run (whoever answers holds the folder).
    /// </summary>
    public Func<QueueItem, Exception, Task<bool>>? IsPairFailure { get; set; }

    /// <summary>
    /// The publish date that the info files of a channel folder's video say now, asked for right before it is sent: they may have been
    /// put right since the video was queued. Not known: the item's own stays.
    /// </summary>
    internal Func<QueueItem, CancellationToken, (bool Known, string? Date)>? DateNow { get; set; }

    /// <summary>The file was renamed or moved: it goes on from there. What it had sent holds, as its content is the same.</summary>
    /// <returns>False: it is not in the queue, or it is done</returns>
    public bool Relocate(string id, ScannedVideo video)
    {
        var moved = false;
        Update(id, item =>
        {
            if (item.CurrentStep is not { } step || item.Phase == ItemPhase.NoVideo) return false;
            // A person's tags stay
            if (item.TagsRevision > 0) video = video with { Metadata = video.Metadata with { Tags = item.Video.Metadata.Tags } };
            item.Video = video;
            AppendLog(item, LogLevel.Info, "moved", $"The file is now {video.FileName}", video.FileName);
            if (_running.TryGetValue(item.Id, out var cts)) Cancel(cts);
            else if (step.Status == StepStatus.Failed) Again(item, step);
            return moved = true;
        });
        return moved;
    }

    /// <summary>A person said what language its caption files are in, and they still go with the upload.</summary>
    /// <returns>False: what goes with it was sent or is being sent, so the files have to be sent on their own</returns>
    internal bool ChooseCaptions(string id, Func<ScannedVideo, ScannedVideo> choose)
    {
        var chosen = false;
        Update(id, item =>
        {
            if (item.AlreadyImported || item.Steps.Find(s => s.Kind == ImportStepKind.Attach) is not { Status: StepStatus.Pending, Attempts: 0 }) return false;
            chosen = true;
            var video = choose(item.Video);
            if (video == item.Video) return false;
            item.Video = video;
            return true;
        });
        return chosen;
    }

    private bool HeldLocked => _allPaused && _items.Any(i => i.Phase == ItemPhase.Paused);

    public QueueSettings Settings
    {
        get { lock (_gate) return _settings; }
    }

    /// <summary>10 s, 20 s, 40 s … at most 15 minutes, ±20%.</summary>
    public static TimeSpan DefaultBackoff(int attempt)
    {
        var seconds = Math.Min(900, 10 * Math.Pow(2, Math.Max(0, attempt - 1)));
        return TimeSpan.FromSeconds(seconds * (0.8 + Random.Shared.NextDouble() * 0.4));
    }

    /// <summary>Worth trying again: the network, a busy or failing server, a file that is still being written.</summary>
    public static bool IsRetryable(Exception error) => error switch
    {
        StepFailedException f => f.Retryable,
        ImportApiException a => a.IsRetryable,
        TusException t => t.IsRetryable,
        TusGoneException => true,
        AlreadyImportedException => false,
        FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException => false,
        IOException io => ReadFailure.Of(io).Retryable,
        HttpRequestException => true,
        TimeoutException => true,
        _ => false,
    };

    public void SetParallel(ImportStepKind kind, int count)
    {
        lock (_gate)
        {
            _settings.Parallel[kind] = count;
            _settings.Parallel[kind] = _settings.ParallelFor(kind);
            _headerDirty = true;
            SaveLocked();
        }
        Notify(null);
        Wake();
    }

    public void Add(IEnumerable<QueueItem> items)
    {
        lock (_gate)
        {
            var held = HeldLocked;
            foreach (var item in items)
            {
                if (_byId.ContainsKey(item.Id) || _running.ContainsKey(item.Id)) continue;
                item.Log.Clear();
                item.EarlierLogAttempts = 0;
                AppendLog(item, LogLevel.Info, "added", $"Added: {item.Video.FileName}", item.Video.FileName);
                // Nothing starts while all is paused
                if (held && item.Pausable && PausesLater(item.ChannelId, item.PairId)) PauseLocked(item);
                LookAtHolds(item);
                item.PairHold = HoldOf(item);
                AddEntry(item);
            }
            SaveLocked();
        }
        Notify(null);
        Wake();
    }

    private PairHold HoldOf(QueueItem item) => item.PairId is { } pair ? _pairHolds.GetValueOrDefault(pair) : PairHold.None;

    /// <summary>Pauses the file: a running step stops (an upload keeps its offset) and nothing starts until Resume.</summary>
    private IEnumerable<QueueItem> Of(IReadOnlySet<string>? only) => only is null ? _items : _items.Where(i => only.Contains(i.Id));

    public void Pause(string id) => Update(id, item =>
    {
        if (!item.Pausable) return false;
        PauseLocked(item);
        return true;
    });

    /// <summary>The file goes on from its step (an upload from its offset). Only this file: the others paused by Pause all stay paused.</summary>
    public void Resume(string id) => Update(id, item => ResumeLocked(item));

    public void Recheck(string id) => Update(id, RecheckLocked);

    /// <summary>
    /// A person's tags for the file. They go up with it; for a video that is open on the server already, the upload step sends
    /// them before it ends.
    /// </summary>
    /// <param name="sent">The video has them already</param>
    public void SetTags(string id, IReadOnlyList<string> tags, bool sent = false) => Update(id, item =>
    {
        if (item.Video.Metadata.Tags.SequenceEqual(tags) && !sent) return false;
        item.Video = item.Video with { Metadata = item.Video.Metadata with { Tags = tags } };
        item.TagsRevision++;
        if (sent) item.TagsSent = item.TagsRevision;
        return true;
    });

    /// <param name="only">These files alone; null: every file</param>
    public int RecheckAll(IReadOnlySet<string>? only = null)
    {
        var changed = 0;
        lock (_gate)
        {
            foreach (var item in Of(only))
            {
                if (RecheckLocked(item)) changed++;
            }
            if (changed == 0) return 0;
            SaveLocked();
        }
        Notify(null);
        Wake();
        return changed;
    }

    private bool RecheckLocked(QueueItem item)
    {
        if (!item.CanRecheck) return false;
        var step = item.CurrentStep!;
        if (step.RecheckRequested) return false;
        step.NextAttemptAt = null;
        step.RecheckRequested = true;
        AppendLog(item, LogLevel.Info, "recheck", $"{step.Kind}: checking the server again", step.Kind.ToString());
        return true;
    }

    /// <summary>
    /// Pauses every file that is not finished: queued, running (its step and child processes stop), waiting to try again,
    /// waiting for the server, or given up on something trying again may fix. Each then reads Paused and keeps its step,
    /// its offset and the time of its next try. A failure that trying again cannot fix stays failed. Kept over a restart.
    /// </summary>
    /// <param name="only">These files alone, as if each was paused by its row; null: every file</param>
    /// <param name="of">Whose files these are: with the whole queue paused, theirs that are added later are paused too again</param>
    public void PauseAll(IReadOnlySet<string>? only = null, QueueHold of = default)
    {
        lock (_gate)
        {
            var pausable = Of(only).Where(i => i.Pausable).ToList();
            if (pausable.Count == 0 && (only is not null || (_allPaused && _later.Count == 0) || _items.All(i => i.Phase != ItemPhase.Paused))) return;
            foreach (var item in pausable) PauseLocked(item);
            if (only is null) _allPaused = _headerDirty = true;
            SetLaterLocked(only is null ? QueueHold.Everything : of, paused: true);
            SaveLocked();
        }
        Notify(null);
    }

    /// <summary>Every paused file goes on from its own step.</summary>
    /// <param name="only">These files alone, as if each was resumed by its row; null: every file</param>
    /// <param name="of">Whose files these are: theirs that are added later go on too, though the rest of the queue stays paused</param>
    public void ResumeAll(IReadOnlySet<string>? only = null, QueueHold of = default)
    {
        lock (_gate)
        {
            var resumed = false;
            foreach (var item in Of(only)) resumed |= ResumeLocked(item);
            if (!resumed && (only is not null || !_allPaused)) return;
            if (only is null)
            {
                _allPaused = false;
                _headerDirty = true;
            }
            else if (of != QueueHold.Everything) SetLaterLocked(of, paused: false);
            SaveLocked();
        }
        Notify(null);
        Wake();
    }

    /// <summary>
    /// The server encodes the files that are not uploaded yet, or this computer does (one file, or every one). An encode that is
    /// running stops, deletes what it made and the file goes on with its upload.
    /// </summary>
    /// <returns>How many files it changed</returns>
    public int SetServerEncodes(bool server, string? id = null)
    {
        var changed = 0;
        lock (_gate)
        {
            foreach (var item in _items.Where(i => id is null || i.Id == id))
            {
                if (!item.Choose(server)) continue;
                changed++;
                _dirty.Add(item);
                // The step itself says when it leaves the file to the server
                if (!server) AppendLog(item, LogLevel.Info, "encode_here_chosen", "Encode on this computer was chosen");
                var encode = item.EncodeStep!;
                if (encode.Status == StepStatus.Running)
                {
                    // Started for the other choice, or already stopping: whichever way it ends, the choice then decides (RunStepAsync)
                    if (_running.TryGetValue(item.Id, out var cts)) Cancel(cts);
                }
                else
                {
                    // In front of the upload again, as nothing to do or to be encoded
                    encode.Status = StepStatus.Pending;
                    encode.Attempts = 0;
                    (encode.LastError, encode.LastErrorCode, encode.ReadError, encode.Retryable, encode.NextAttemptAt) = (null, null, null, null, null);
                    encode.WaitingOnServer = false;
                }
            }
            if (changed > 0) SaveLocked();
        }
        if (changed == 0) return 0;
        Notify(id);
        Wake();
        return changed;
    }

    private void PauseLocked(QueueItem item)
    {
        item.Paused = true;
        AppendLog(item, LogLevel.Info, "paused", "Paused");
        if (_running.TryGetValue(item.Id, out var cts)) Cancel(cts);
    }

    private bool ResumeLocked(QueueItem item)
    {
        if (item.Phase != ItemPhase.Paused) return false;
        item.Paused = false;
        AppendLog(item, LogLevel.Info, "resumed", "Resumed");
        // It had given up: Resume is another go at it
        if (item.CurrentStep is { Status: StepStatus.Failed, CanTryAgain: true } step) Again(item, step);
        return true;
    }

    /// <summary>The step starts from its first attempt.</summary>
    private void Again(QueueItem item, StepState step)
    {
        step.Status = StepStatus.Pending;
        step.Attempts = 0;
        step.NextAttemptAt = null;
        step.LastError = null;
        step.LastErrorCode = null;
        step.ReadError = null;
        step.FailedFile = null;
        step.OtherCaption = null;
        step.Retryable = null;
        step.WaitingOnServer = false;
        AppendLog(item, LogLevel.Info, "retry", $"Retry: {StepLogText(step)}", StepLogKey(step));
    }

    internal static string StepLogKey(StepState step) =>
        step.DubLanguage is { } dub ? $"{step.Kind}:{dub}"
        : step.Kind == ImportStepKind.ExistingCaption && !string.IsNullOrWhiteSpace(step.CaptionLanguage)
            ? $"{step.Kind}:{step.CaptionLanguage}"
            : step.Kind.ToString();

    private static string StepLogText(StepState step) =>
        step.Kind == ImportStepKind.ExistingCaption && !string.IsNullOrWhiteSpace(step.CaptionLanguage)
            ? $"{step.Kind} ({step.CaptionLanguage})"
            : step.Kind.ToString();

    /// <summary>Off this thread: what a step does when it is cancelled must not run under the queue's lock.</summary>
    private static void Cancel(CancellationTokenSource cts) =>
        _ = cts.CancelAsync().ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>A failed (or waiting-to-retry) step starts again now, with its attempts counted from zero.</summary>
    public void Retry(string id) => Update(id, RetryLocked);

    /// <summary>Try the selected files, or all failed files when no selection is supplied. Persist once before waking the workers.</summary>
    public (int Queued, int Skipped) RetryMany(IReadOnlyCollection<string>? selection)
    {
        var queued = 0;
        int total;
        lock (_gate)
        {
            var items = selection is null
                ? _items.Where(item => item.IsFailedRetryCandidate).ToArray()
                : selection.Distinct().Select(Find).OfType<QueueItem>().ToArray();
            total = selection?.Count ?? items.Length;
            foreach (var item in items)
            {
                if (RetryLocked(item)) queued++;
            }
            if (queued > 0) SaveLocked();
        }
        if (queued > 0)
        {
            Notify(null);
            Wake();
        }
        return (queued, total - queued);
    }

    /// <summary>
    /// Sends pictures that were not used once more, and nothing else of their files: the given ones, or every one an older app sent
    /// with its bars.
    /// </summary>
    public int ResendThumbnails(IReadOnlyCollection<string>? selection)
    {
        var queued = 0;
        lock (_gate)
        {
            foreach (var item in selection is null ? _items.Where(i => i.ThumbnailNotTriedCut).ToArray() : selection.Distinct().Select(Find).OfType<QueueItem>().ToArray())
            {
                if (_running.ContainsKey(item.Id) || item.ThumbnailToResend is not { } step) continue;
                step.SidecarOutcome = null;
                item.Paused = false;
                Again(item, step);
                queued++;
            }
            if (queued > 0) SaveLocked();
        }
        if (queued > 0)
        {
            Notify(null);
            Wake();
        }
        return queued;
    }

    private bool RetryLocked(QueueItem item)
    {
        if (!item.CanRetry || _running.ContainsKey(item.Id)) return false;
        var step = item.CurrentStep;
        if (item.NeedsOtherFile && step is not { NeedsOtherCaption: true })
        {
            if (item.OnDisk is not { } other) return false;
            TakeOther(item, other);
            step = item.CurrentStep;
        }
        if (step is null) return false;
        item.Paused = false;
        if (step.Kind == ImportStepKind.Upload) item.RestartedLostUpload = false;
        Again(item, step);
        foreach (var other in item.Steps.Where(s => s != step && StartsWith(item, s)).ToArray()) Again(item, other);
        return true;
    }

    /// <summary>
    /// A retry of the file also starts this step again: it failed or waits for its next try, and needs no other step. The thumbnail,
    /// the original date, the captions and the dubs of a video that is on the channel each stand alone, and so does a dub of any video. Every other step
    /// waits for the one before it.
    /// </summary>
    private static bool StartsWith(QueueItem item, StepState step) =>
        (step.Kind == ImportStepKind.Dub || item.AlreadyImported && step.Kind is ImportStepKind.ExistingThumbnail or ImportStepKind.ExistingDate or ImportStepKind.ExistingCaption)
        && (step.Status == StepStatus.Failed && (!step.NeedsOtherCaption || step.OtherCaption is not null)
            || step.Status == StepStatus.Pending && step.NextAttemptAt is not null && !step.WaitingOnServer);

    /// <summary>Another file in the same place: nothing that was found out about the one before holds.</summary>
    private static void TakeOther(QueueItem item, Sources.SourceStat other)
    {
        var noVideo = item.Phase == ItemPhase.NoVideo;
        item.NoVideo = false;
        item.Video = item.Video with { Size = other.Length, LastModifiedMs = other.ModifiedMs };
        item.OnDisk = null;
        item.Hashing?.Dispose();
        item.Hashing = null;
        item.Sending?.Dispose();
        item.Sending = null;
        (item.Sha256, item.FingerprintHash, item.VideoChecked, item.VideoProbed) = (null, null, false, false);
        (item.ServerItemId, item.VideoId, item.TusSessionId, item.UploadUrl, item.UploadOffset) = (null, null, null, null, 0);
        item.UploadCreatePending = item.RestartedLostUpload = false;
        (item.SentTo, item.SentSha256, item.StartOver, item.LeftUploadUrl, item.Renditions, item.UploadOpened) = (0, null, false, null, null, false);
        foreach (var step in item.Steps.Where(s => noVideo || s.Kind <= ImportStepKind.Upload))
        {
            step.Status = StepStatus.Pending;
            step.Attempts = 0;
            step.WaitingOnServer = false;
            (step.LastError, step.LastErrorCode, step.ReadError, step.Retryable, step.NextAttemptAt) = (null, null, null, null, null);
        }
    }

    /// <summary>What is on the disk at a path now; null when that cannot be told.</summary>
    public Func<string, CancellationToken, Task<Sources.SourceStat?>>? LookAtFile { get; init; }

    private static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(15);
    private DateTimeOffset _nextLook;
    private Task _looking = Task.CompletedTask;

    /// <summary>The files of the item that wait for another one in their place: refused captions, and the video (no step).</summary>
    private static IEnumerable<(StepState? Caption, string Path, long Length, long ModifiedMs)> WatchedFiles(QueueItem item)
    {
        if (item.AlreadyImported)
        {
            foreach (var step in item.Steps.Where(s => s.NeedsOtherCaption))
            {
                if (item.Video?.Captions?.FirstOrDefault(c => c.Language == step.CaptionLanguage) is { } caption)
                    yield return (step, caption.Path, step.FailedFile!.Length, step.FailedFile.ModifiedMs);
            }
        }
        if (item.Video is { Path.Length: > 0 } video && (item.Phase == ItemPhase.NoVideo || item.CurrentStep is { Status: StepStatus.Failed, LastErrorCode: "not_video" }))
            yield return (null, video.Path, video.Size, video.LastModifiedMs);
    }

    /// <summary>Now and then, for the files that wait for another one in their place.</summary>
    private void LookAtFiles(CancellationToken ct)
    {
        if (LookAtFile is not { } look || !_looking.IsCompleted || _time.GetUtcNow() < _nextLook) return;
        List<(QueueItem Item, (StepState? Caption, string Path, long Length, long ModifiedMs) File)> waiting;
        lock (_gate) waiting = _items.SelectMany(i => WatchedFiles(i).Select(f => (i, f))).ToList();
        if (waiting.Count == 0) return;
        _nextLook = _time.GetUtcNow() + LookEvery;
        _looking = Task.Run(async () =>
        {
            foreach (var (item, watched) in waiting)
            {
                try
                {
                    var found = await look(watched.Path, ct).ConfigureAwait(false);
                    var changed = false;
                    lock (_gate)
                    {
                        if (!WatchedFiles(item).Contains(watched)) continue;
                        var other = found is { IsLink: false } && (found.Length != watched.Length || found.ModifiedMs != watched.ModifiedMs) ? found : null;
                        changed = (other is null) != ((watched.Caption is { } step ? step.OtherCaption : item.OnDisk) is null);
                        if (watched.Caption is { } caption) caption.OtherCaption = other;
                        else item.OnDisk = other;
                    }
                    if (changed) Notify(item.Id);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Not there, or not to be read: nothing to try again with
                }
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Takes the file out of the queue, stopping its running step, and deletes what was made for it here and not sent
    /// yet. Nothing on the server is deleted, and the person's own files are not touched.
    /// </summary>
    public void Remove(string id) => RemoveWhere(i => i.Id == id);

    /// <summary>The same for every file, in one go; answers how many left the queue.</summary>
    public int RemoveAll() => RemoveWhere(_ => true);

    /// <summary>The same for these files.</summary>
    public int RemoveAll(IReadOnlyCollection<string> ids)
    {
        var which = ids.ToHashSet();
        return RemoveWhere(i => which.Contains(i.Id));
    }

    private int RemoveWhere(Func<QueueItem, bool> which)
    {
        var idle = new List<QueueItem>();
        int removed;
        lock (_gate)
        {
            var items = _items.Where(which).ToHashSet();
            removed = items.Count;
            if (removed == 0) return 0;
            // Out of the queue first, so nothing of them starts while the running ones stop
            _items.RemoveAll(items.Contains);
            foreach (var item in items)
            {
                Forget(item);
                // A running step lets go of its files first (RunStepAsync)
                if (_running.TryGetValue(item.Id, out var cts)) Cancel(cts);
                else idle.Add(item);
            }
            SaveLocked();
        }
        Notify(null);
        DeleteWork(idle);
        return removed;
    }

    /// <summary>
    /// The renditions and the transcript made here for files that left the queue: only the app's own work
    /// (<see cref="WorkFiles"/>), whatever the saved queue says.
    /// </summary>
    private void DeleteWork(IReadOnlyCollection<QueueItem> items)
    {
        if (items.Count == 0) return;
        void Delete()
        {
            foreach (var item in items)
            {
                // What an encode that never ended left has no renditions: its own folder all the same
                WorkFiles.DeleteFolder(item.Renditions?.Directory ?? Path.Combine(_work.Renditions, item.Id), _work.Renditions, item.Id);
                WorkFiles.DeleteFile(item.Transcript?.Path, _work.Transcripts, item.Id, ".json");
            }
        }
        // Thousands of segments: not on the app's own thread
        lock (_cleanGate) _cleaning = _cleaning.ContinueWith(_ => Delete(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>Removes the files that are done.</summary>
    /// <param name="only">These alone; null: all of them</param>
    public int ClearDone(IReadOnlySet<string>? only = null)
    {
        List<QueueItem> done;
        lock (_gate)
        {
            done = _items.Where(i => i.Clearable && only?.Contains(i.Id) != false).ToList();
            _items.RemoveAll(i => i.Clearable && only?.Contains(i.Id) != false);
            foreach (var item in done) Forget(item);
            if (done.Count > 0) SaveLocked();
        }
        if (done.Count > 0) Notify(null);
        // Already deleted when the server had them, unless another app held a file then
        DeleteWork(done);
        return done.Count;
    }

    /// <summary>The file's log lines, oldest first.</summary>
    public IReadOnlyList<LogLine> LogLines(string id)
    {
        lock (_gate) return Find(id) is { } item ? HistoryLocked(item) : [];
    }

    /// <summary>A snapshot for a specific entry, if it is still in the queue.</summary>
    public IReadOnlyList<LogLine> LogLines(QueueItem item)
    {
        lock (_gate) return Contains(item) ? HistoryLocked(item) : [];
    }

    /// <summary>The file's log as English text, oldest first, for support.</summary>
    public string LogText(string id) =>
        string.Join(Environment.NewLine, LogLines(id).Select(l => $"{l.At:yyyy-MM-dd HH:mm:ss}Z  {l.Level,-7}  {l.Text}"));

    public (IReadOnlyList<LogLine> Lines, int EarlierAttempts) RecentLog(string id)
    {
        lock (_gate) return Find(id) is { } item ? (item.Log.ToArray(), item.EarlierLogAttempts) : ([], 0);
    }

    private List<LogLine> HistoryLocked(QueueItem item)
    {
        var lines = _store.ReadArchive(item.Id);
        if (_archive.TryGetValue(item.Id, out var pending)) lines.AddRange(pending);
        lines.AddRange(item.Log);
        return lines;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_loop is not null) return;
            SaveLocked();
            _stopped = false;
            _loop = new CancellationTokenSource();
            var ct = _loop.Token;
            _loopTask = Task.Run(() => LoopAsync(ct));
        }
    }

    private string? _account;

    /// <summary>It runs (steps start by themselves).</summary>
    public bool IsStarted
    {
        get { lock (_gate) return _loop is not null; }
    }

    /// <summary>
    /// Runs the queue for the account that is signed in. What another account put in it is paused first: it goes on when someone
    /// says so. Stopped with <see cref="StopAsync"/> when nobody is signed in, every file carries on from where it was.
    /// </summary>
    public void StartFor(string account)
    {
        lock (_gate)
        {
            if (_account is not null && _account != account)
            {
                foreach (var item in _items.Where(i => i.Pausable)) PauseLocked(item);
                _allPaused = true;
                _later.Clear();
            }
            if (_account != account)
            {
                _account = account;
                _headerDirty = true;
                SaveLocked();
            }
        }
        Notify(null);
        Start();
    }

    /// <summary>
    /// How long <see cref="StopAsync"/> waits in all: for running steps to stop (a step kills its ffmpeg when it is cancelled) and
    /// for what is being deleted to be deleted. One part of the app's end (<see cref="EndLimits"/>).
    /// </summary>
    public static readonly TimeSpan StepStopGrace = TimeSpan.FromSeconds(6);

    /// <summary>
    /// Stops the loop and every running step, waits (up to <see cref="StepStopGrace"/>) until each has stopped, so its child
    /// processes are gone and its step is back to waiting, then saves the queue. A step that is still running when the wait
    /// ends is saved as running; the next start runs it again, as after a crash.
    /// </summary>
    /// <returns>Everything has ended; false: something still runs (the wait ended first)</returns>
    public async Task<bool> StopAsync(TimeSpan? grace = null)
    {
        Task? loop;
        CancellationTokenSource? stopping;
        lock (_gate)
        {
            // Nothing starts from here on, so what is awaited below is all there will be
            _stopped = true;
            stopping = _loop;
            foreach (var cts in _running.Values.ToList()) Cancel(cts);
            loop = _loopTask;
            _loop = null;
            _loopTask = null;
        }
        // Not under the lock: what waits on it may need it
        stopping?.Cancel();
        // One grace for all of it: the loop ending, and every step (one a Pump started a moment ago included) ending
        var settled = Task.Run(async () =>
        {
            if (loop is not null)
            {
                try { await loop.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                finally { stopping?.Dispose(); }
            }
            while (true)
            {
                Task[] steps;
                lock (_gate)
                {
                    _stepTasks.RemoveAll(t => t.IsCompleted);
                    steps = _stepTasks.ToArray();
                }
                if (steps.Length == 0) break;
                try { await Task.WhenAll(steps).ConfigureAwait(false); }
                catch (Exception) { /* a step's own failure was handled by the step */ }
            }
            // What is being deleted (a removed file's renditions) is deleted whole, within the same grace; a step that was
            // stopping may have queued some just now, so this comes after them
            Task cleaning;
            lock (_cleanGate) cleaning = _cleaning;
            await cleaning.ConfigureAwait(false);
        });
        var ended = true;
        try { await settled.WaitAsync(grace ?? StepStopGrace).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { ended = false; }
        lock (_gate) SaveLocked();
        return ended;
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        lock (_gate) _store.Dispose();
    }

    private static ImportStepKind ParallelKind(ImportStepKind kind) =>
        kind is ImportStepKind.ExistingThumbnail or ImportStepKind.ExistingDate or ImportStepKind.ExistingCaption ? ImportStepKind.Attach : kind;

    private static (string Channel, string Sha256)? UploadKey(QueueItem item, ImportStepKind kind) =>
        kind is ImportStepKind.Encode or ImportStepKind.Upload && item.Sha256 is { } sha ? (item.ChannelId, sha) : null;

    /// <summary>Starts every step that may run now; answers how many started (the loop calls it, and so can tests).</summary>
    internal int Pump()
    {
        var started = new List<(QueueItem Item, StepState Step, CancellationTokenSource Cts, (string, string)? UploadKey)>();
        lock (_gate)
        {
            if (_stopped) return 0;
            _schedule.MakeReady(_time.GetUtcNow());
            while (_schedule.Next(_steps.Keys, (item, kind) =>
            {
                var parallel = ParallelKind(kind);
                return _busy.GetValueOrDefault(parallel) < _settings.ParallelFor(parallel)
                    && (UploadKey(item, kind) is not { } key || !_runningUploads.Contains(key));
            }) is { } item)
            {
                var step = item.CurrentStep!;
                var uploadKey = UploadKey(item, step.Kind);
                if (uploadKey is { } key) _runningUploads.Add(key);
                var parallel = ParallelKind(step.Kind);
                _busy[parallel] = _busy.GetValueOrDefault(parallel) + 1;
                step.Status = StepStatus.Running;
                step.Attempts++;
                // Only actual upload (and post-upload) work counts as started for Pause new uploads; Hash and Encode are held/stopped
                if (step.Kind is not (ImportStepKind.Hash or ImportStepKind.Encode))
                    item.Began = true;
                step.NextAttemptAt = null;
                item.Progress = 0;
                if (step.Kind == ImportStepKind.Encode) item.EncodeRun = item.ServerEncodes;
                if (!step.WaitingOnServer)
                {
                    if (step.Attempts == 1) AppendLog(item, LogLevel.Info, "started", $"{StepLogText(step)}: started", StepLogKey(step));
                    else AppendLog(item, LogLevel.Info, "attempt", $"{StepLogText(step)}: attempt {step.Attempts}", StepLogKey(step), step.Attempts.ToString(CultureInfo.InvariantCulture));
                }

                var cts = new CancellationTokenSource();
                _running[item.Id] = cts;
                _dirty.Add(item);
                started.Add((item, step, cts, uploadKey));
            }
            if (started.Count > 0)
            {
                SaveLocked();
                _stepTasks.RemoveAll(t => t.IsCompleted);
                // Register the work under the lock so shutdown always waits for it.
                foreach (var (item, step, cts, uploadKey) in started)
                    _stepTasks.Add(Task.Run(() => RunStepAsync(item, step, cts, uploadKey)));
            }
        }
        foreach (var (item, _, _, _) in started) Notify(item.Id);
        return started.Count;
    }

    private bool _swept;

    /// <summary>Once, before anything runs: what an encode left that the app's end (or a crash) cut short.</summary>
    private void Sweep()
    {
        if (!_sweeps || _swept) return;
        _swept = true;
        HashSet<string> unfinished, goOn;
        lock (_gate)
        {
            var items = _items.Where(i => i.Renditions is null && !_running.ContainsKey(i.Id)).ToList();
            unfinished = items.Select(i => i.Id).ToHashSet();
            goOn = items.Where(i => !i.ServerEncodes && i.EncodeStep is { Status: StepStatus.Pending or StepStatus.Running or StepStatus.Failed }).Select(i => i.Id).ToHashSet();
        }
        WorkFiles.Sweep(_work.Renditions, unfinished, goOn);
    }

    private void Wake() => _wake.Writer.TryWrite(0);

    private async Task LoopAsync(CancellationToken ct)
    {
        Sweep();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var tick = timer.WaitForNextTickAsync(ct).AsTask();
        var signal = _wake.Reader.WaitToReadAsync(ct).AsTask();
        while (!ct.IsCancellationRequested)
        {
            Pump();
            LookAtFiles(ct);
            if (await Task.WhenAny(tick, signal).ConfigureAwait(false) == signal)
            {
                _wake.Reader.TryRead(out _);
                signal = _wake.Reader.WaitToReadAsync(ct).AsTask();
            }
            else
            {
                await tick.ConfigureAwait(false);
                tick = timer.WaitForNextTickAsync(ct).AsTask();
            }
        }
    }

    private async Task RunStepAsync(QueueItem item, StepState step, CancellationTokenSource cts, (string, string)? uploadKey)
    {
        var context = new Context(this, item);
        Exception? failure = null;
        StepResult result = StepResult.Done;
        try
        {
            // An attach whose first part the server has already sends no date any more
            if (item.PairId is not null && DateNow is { } now && (step.Kind == ImportStepKind.ExistingDate || step.Kind == ImportStepKind.Attach && item.AttachJobs.Count == 0)
                && now(item, cts.Token) is { Known: true } read && read.Date != item.Video.Metadata.PublishAt)
            {
                lock (_gate) item.Video = item.Video with { Metadata = item.Video.Metadata with { PublishAt = read.Date } };
            }
            result = await _steps[step.Kind].RunAsync(item, context, cts.Token).ConfigureAwait(false);
        }
        catch (StepFailedException ex) when (ex.Code == "no_video")
        {
            result = StepResult.NoVideo;
        }
        catch (Exception stopped) when (cts.IsCancellationRequested && (_stopped || !Refused(step, stopped)))
        {
            // Whatever it stopped with: a request or a file cut short by the stop is no failure of the file's
            lock (_gate)
            {
                // Paused, stopped or removed: the attempt does not count, and the step waits to run again
                step.Status = StepStatus.Pending;
                step.Attempts = Math.Max(0, step.Attempts - 1);
                if (Contains(item)) AppendLog(item, LogLevel.Info, "stopped", $"{StepLogText(step)}: stopped", StepLogKey(step));
                Finish(item);
            }
            Notify(item.Id);
            Wake();
            return;
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        if (failure is not null && item.PairId is not null && IsPairFailure is { } ask && await AskAsync().ConfigureAwait(false))
        {
            lock (_gate)
            {
                step.Status = StepStatus.Pending;
                step.Attempts = Math.Max(0, step.Attempts - 1);
                // Should nobody hold it after all, it does not run again at once
                step.NextAttemptAt = _time.GetUtcNow() + TimeSpan.FromSeconds(30);
                if (Contains(item)) AppendLog(item, LogLevel.Info, "stopped", $"{StepLogText(step)}: stopped", StepLogKey(step));
                Finish(item);
            }
            Notify(item.Id);
            Wake();
            return;
        }

        string? reference = null;
        IReadOnlyList<LogLine>? logSnapshot = null;
        lock (_gate)
        {
            if (!Contains(item))
            {
                // The file was removed while this attempt ended. There is no longer a log or failure to report.
                Finish(item);
                // Nothing of it runs any more: whoever follows the queue is told, as for any other step that ends (not under the lock)
                _ = Task.Run(() => Notify(item.Id));
                Wake();
                return;
            }
            var reportServerWorking = !step.WaitingOnServer || step.RecheckRequested;
            step.WaitingOnServer = failure is null && result == StepResult.Later;
            step.RecheckRequested = false;
            if (failure is null && result == StepResult.NoVideo)
            {
                SkipNoVideo(item, step);
                AppendLog(item, LogLevel.Info, "no_video", NoVideoMessage);
            }
            else if (failure is null && step.Kind == ImportStepKind.Encode && result is not (StepResult.SkipRest or StepResult.AlreadyUploaded) && item.EncodeRun != item.ServerEncodes)
            {
                // Who encodes it was changed as this ended: it runs again for that, and gives up what this run made
                step.Status = StepStatus.Pending;
                step.Attempts = Math.Max(0, step.Attempts - 1);
                AppendLog(item, LogLevel.Info, "stopped", $"{StepLogText(step)}: stopped", StepLogKey(step));
            }
            else if (failure is null && result == StepResult.Later)
            {
                // The server is still at it: look again later; the attempt does not count and no slot is held
                step.Status = StepStatus.Pending;
                step.Attempts = Math.Max(0, step.Attempts - 1);
                step.NextAttemptAt = _time.GetUtcNow() + (context.LaterDelay ?? TimeSpan.FromSeconds(30));
                if (reportServerWorking) AppendLog(item, LogLevel.Info, "server_working", $"{StepLogText(step)}: the server is working on the file; the app looks again now and then", StepLogKey(step));
            }
            else if (failure is null)
            {
                step.Status = result == StepResult.Skipped ? StepStatus.Skipped : StepStatus.Done;
                step.LastError = null;
                step.LastErrorCode = null;
                step.ReadError = null;
                step.Retryable = null;
                item.Progress = 1;
                if (result == StepResult.Skipped) AppendLog(item, LogLevel.Info, "skipped", $"{StepLogText(step)}: nothing to do", StepLogKey(step));
                else AppendLog(item, LogLevel.Info, "done", $"{StepLogText(step)}: done", StepLogKey(step));
                if (result == StepResult.SkipRest)
                {
                    foreach (var later in item.Steps.Where(s => s.Status == StepStatus.Pending)) later.Status = StepStatus.Skipped;
                }
                if (result == StepResult.AlreadyUploaded) item.AttachToExisting();
                if (item.CurrentStep is null)
                {
                    item.Paused = false;
                    AppendLog(item, LogLevel.Info, "finished", "Finished");
                }
            }
            else
            {
                var message = Describe(failure);
                var code = ErrorCode(failure);
                step.LastError = message;
                step.LastErrorCode = code;
                step.Retryable = IsRetryable(failure);
                step.ReadError = ReadError.Of(failure);
                var read = step.ReadError?.Args ?? [];
                var attempts = step.Attempts.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (IsRetryable(failure) && step.Attempts < _settings.MaxAttempts)
                {
                    var wait = _backoff(step.Attempts);
                    var serverWait = (failure as ImportApiException)?.RetryAfter ?? (failure as TusException)?.RetryAfter;
                    if (serverWait > wait) wait = serverWait.Value;
                    step.Status = StepStatus.Pending;
                    step.NextAttemptAt = _time.GetUtcNow() + wait;
                    var seconds = Math.Ceiling(wait.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    AppendLog(item, LogLevel.Warning, "attempt_failed", $"{StepLogText(step)}: attempt {step.Attempts} failed: {message}. Next try in {seconds} s", [StepLogKey(step), attempts, code, seconds, message, .. read]);
                }
                else
                {
                    step.Status = StepStatus.Failed;
                    // Failed for good just as it was paused: it reads Failed, and Resume all has nothing to do with it
                    if (!step.CanTryAgain) item.Paused = false;
                    reference = step.Kind != ImportStepKind.Dub && StepFailedException.Answers(failure) ? "" : ErrorReport.NewRef();
                    AppendLog(item, LogLevel.Error, "failed", $"{StepLogText(step)}: failed after {step.Attempts} attempt(s): {message}" + (reference.Length > 0 ? $" (reference {reference})" : ""), [StepLogKey(step), attempts, code, reference, message, .. read]);
                    logSnapshot = HistoryLocked(item);
                }
            }
            Finish(item);
        }
        Notify(item.Id);
        Wake();

        if (reference is not null && _sink is not null)
        {
            try
            {
                await _sink.ItemFailedAsync(item, step, failure!, reference, logSnapshot, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (Contains(item))
                        AppendLog(item, LogLevel.Warning, "report_failed", $"The failure could not be reported to the server: {Describe(ex)}", ErrorCode(ex), Describe(ex));
                }
            }
        }

        async Task<bool> AskAsync()
        {
            try { return await ask(item, failure).ConfigureAwait(false); }
            catch (Exception) { return false; }
        }

        void Finish(QueueItem i)
        {
            if (step.Kind == ImportStepKind.Encode)
            {
                i.EncodeRun = null;
                if (step.Status is StepStatus.Done or StepStatus.Skipped) i.EncodeRestarted = null;
            }
            // Paused, failed or tried again: an upload that was opened never goes back to the encode
            if (step.Kind == ImportStepKind.Upload && (i.UploadUrl is not null || i.Renditions is { Sent: true } or { StagingId: not null })) i.UploadOpened = true;
            // Not let go of: it has no timer and no handle, and its cancellation may still be running
            _running.Remove(i.Id);
            _busy[ParallelKind(step.Kind)]--;
            if (uploadKey is { } key) _runningUploads.Remove(key);
            i.Wait = StepWait.None;
            i.Copying = false;
            LookAtHolds(i);
            i.PairHold = HoldOf(i);
            // Removed while it ran: its files are free now
            if (!Contains(i)) DeleteWork(new[] { i });
            else _dirty.Add(i);
            SaveLocked();
        }
    }

    private const string NoVideoMessage = "No video track found; not sent to the server";

    private static void SkipNoVideo(QueueItem item, StepState step)
    {
        item.Paused = false;
        item.Progress = 0;
        step.Status = StepStatus.Skipped;
        step.WaitingOnServer = false;
        (step.LastError, step.LastErrorCode, step.ReadError, step.Retryable, step.NextAttemptAt) = (null, null, null, null, null);
        foreach (var later in item.Steps.Where(s => s.Status == StepStatus.Pending)) later.Status = StepStatus.Skipped;
        item.NoVideo = true;
    }

    /// <summary>The encode found that the file cannot be read as video: that holds, however it is being stopped.</summary>
    private static bool Refused(StepState step, Exception error) => step.Kind == ImportStepKind.Encode && error is StepFailedException { Code: "not_video" };

    /// <summary>
    /// The kind of failure, for the app's words: the step's own code, admin_unreachable, videos_unreachable, server_unreachable,
    /// signed_out, already_imported, upload_gone, video_removed, upload_refused, file_missing, file_denied, server (admin-api's own words
    /// follow), one of <see cref="ReadFailure"/>'s for a file that could not be read, or unexpected.
    /// </summary>
    public static string ErrorCode(Exception error) => error switch
    {
        StepFailedException f => f.Code,
        ImportApiException { Status: 0 } => "admin_unreachable",
        ImportApiException { Status: 401 } => "signed_out",
        ImportApiException { IsVideoGone: true } => "video_removed",
        ImportApiException => "server",
        TusException { Status: 0 } => "videos_unreachable",
        TusException { Code: "upload_completed" } => "upload_already_complete",
        TusException { Code: "offset_mismatch" } or TusException { Status: 409, Code: not null } => "upload_offset_conflict",
        TusException => "upload_refused",
        TusGoneException => "upload_gone",
        HttpRequestException { StatusCode: null } => "server_unreachable",
        AlreadyImportedException => "already_imported",
        FileNotFoundException or DirectoryNotFoundException => "file_missing",
        UnauthorizedAccessException => "file_denied",
        IOException io => ReadFailure.Of(io).Code,
        _ => "unexpected",
    };

    /// <summary>The failure in English, without any path on this computer (it goes into the server's reports).</summary>
    public static string Describe(Exception error) => error switch
    {
        SourceReadException r => r.Message,
        IOException or UnauthorizedAccessException => ReadFailure.Of(error).Message,
        ImportApiException a when a.Status == 0 => "The admin API could not be reached",
        ImportApiException a => $"{a.Message} ({a.Status} {a.Code})",
        TusException t when t.Status == 0 => "The videos API could not be reached",
        AlreadyImportedException => "This file is already in this channel",
        _ => error.Message,
    };

    private void Update(string id, Func<QueueItem, bool> change)
    {
        bool changed;
        lock (_gate)
        {
            var item = Find(id);
            changed = item is not null && change(item);
            if (changed)
            {
                _dirty.Add(item!);
                SaveLocked();
            }
        }
        if (changed)
        {
            Notify(id);
            Wake();
        }
    }

    private void Notify(string? id) => Changed?.Invoke(id);

    private void AppendLog(QueueItem item, LogLevel level, string code, string text, params string[] args)
    {
        item.Log.Add(new LogLine(_time.GetUtcNow(), level, text, code, args.Length == 0 ? null : args));
        ArchiveEarlierLog(item);
        _dirty.Add(item);
    }

    private void ArchiveEarlierLog(QueueItem item)
    {
        var (start, earlier) = LogAttempts.Current(item.Log);
        var count = Math.Max(start, item.Log.Count - MaxLogLines);
        if (count == 0) return;
        if (!_archive.TryGetValue(item.Id, out var pending)) _archive[item.Id] = pending = [];
        pending.AddRange(item.Log.Take(count));
        item.Log.RemoveRange(0, count);
        item.EarlierLogAttempts += earlier;
    }

    private const int VideoProbeVersion = 1;

    private sealed record Saved(QueueSettings Settings, List<QueueItem> Items, bool AllPaused = false, string? Account = null, int VideoProbeVersion = 0);

    private void Load(string legacyPath)
    {
        if (_store.ReadHeader() is { } header)
        {
            (_settings, _allPaused, _account, _newPaused) = (header.Settings, header.AllPaused, header.Account, header.NewPaused);
            _holds.AddRange(header.Holds ?? []);
            _later.AddRange(header.Later ?? []);
            foreach (var item in _store.ReadItems()) Restore(item, header.VideoProbeVersion, migrate: false);
            return;
        }
        _headerDirty = true;
        if (!File.Exists(legacyPath)) return;
        try
        {
            using var stream = File.OpenRead(legacyPath);
            if (JsonSerializer.Deserialize<Saved>(stream, Json) is not { } saved) return;
            (_settings, _allPaused, _account) = (saved.Settings ?? new QueueSettings(), saved.AllPaused, saved.Account);
            foreach (var item in saved.Items ?? []) Restore(item, saved.VideoProbeVersion, migrate: true);
            SaveLocked();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // Keep the legacy queue available for recovery if its contents could not be read.
            File.Copy(legacyPath, legacyPath + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), overwrite: true);
        }

        void Restore(QueueItem item, int probeVersion, bool migrate)
        {
            if (migrate)
            {
                // An older caller could add the same object again with its previous log still attached.
                var lastAdded = item.Log.FindLastIndex(line => line.Code == "added");
                if (lastAdded > item.Log.FindIndex(line => line.Code == "added")) item.Log.RemoveRange(0, lastAdded);
            }
            // A step that was running when the app closed starts again (an upload from its saved offset)
            foreach (var step in item.Steps.Where(s => s.Status == StepStatus.Running))
            {
                step.Status = StepStatus.Pending;
                // The app closed while the paused step was stopping or while polling the server: that was no attempt
                if (item.Paused || step.WaitingOnServer) step.Attempts = Math.Max(0, step.Attempts - 1);
            }
            item.AddMissingSteps();
            if (item.NoteRefusedThumbnail())
            {
                AppendLog(item, LogLevel.Warning, "sidecar_thumbnail_outcome", ThumbnailBars.LeftOutText, ThumbnailBars.RefusedShape);
                migrate = true;
            }
            // Older queues also saved these flags for checks that did not get an answer.
            if (probeVersion < VideoProbeVersion) item.VideoChecked = item.VideoProbed = false;
            if (item.CurrentStep is { Status: StepStatus.Failed, LastErrorCode: "no_video" } noVideo)
            {
                SkipNoVideo(item, noVideo);
                var at = item.Log.FindLastIndex(line => line.Code == "failed" && line.Args is { Length: > 2 } args && args[2] == "no_video");
                var (code, message) = item.ServerItemId is null
                    ? ("no_video", NoVideoMessage)
                    : ("no_video_found", "No video track found");
                if (at >= 0) item.Log[at] = new LogLine(item.Log[at].At, LogLevel.Info, message, code);
                else AppendLog(item, LogLevel.Info, code, message);
            }
            // Saved by a version that did not note it, or the app ended in the middle of the upload
            if (item.UploadUrl is not null && item.EncodeStep is { Status: StepStatus.Done or StepStatus.Skipped }) item.UploadOpened = true;
            // Older versions set Began on Hash and Encode, so files that had not started uploading were never held by Pause new uploads.
            var hadUploadStart = item.Log.Any(l => l.Code is "started" or "attempt"
                && l.Args is { Length: > 0 } a
                && a[0] != nameof(ImportStepKind.Hash)
                && a[0] != nameof(ImportStepKind.Encode));
            if (item.Began && !item.HasStartedUpload && !hadUploadStart)
            {
                item.Began = false;
                migrate = true;
            }
            if (item.Phase != ItemPhase.Paused) item.Paused = false;
            LookAtHolds(item);
            item.PairHold = HoldOf(item);
            ArchiveEarlierLog(item);
            AddEntry(item);
            _schedule.Update(item, _sequence, running: false);
            if (migrate || _archive.ContainsKey(item.Id)) _dirty.Add(item);
        }
    }

    private void SaveLocked()
    {
        var held = HeldLocked;
        if (_allPaused != held) _headerDirty = true;
        _allPaused = held;
        if (!held) _later.Clear();
        if (!_headerDirty && _dirty.Count == 0 && _removed.Count == 0) return;
        var header = _headerDirty ? new QueueStore.Header(_settings, _allPaused, _account, VideoProbeVersion, _newPaused, _holds.Count == 0 ? null : _holds, _later.Count == 0 ? null : _later) : null;
        _store.Save(header, _dirty, _removed, _archive);
        foreach (var item in _dirty)
            _schedule.Update(item, _byId[item.Id].Sequence, _running.ContainsKey(item.Id));
        _dirty.Clear();
        _removed.Clear();
        _archive.Clear();
        _headerDirty = false;
    }

    private sealed class Context : IStepContext
    {
        private readonly ImportQueue _queue;
        private readonly QueueItem _item;
        private double _lastProgress = -1;

        public Context(ImportQueue queue, QueueItem item)
        {
            _queue = queue;
            _item = item;
        }

        public void Log(LogLevel level, string code, string text, params string[] args)
        {
            lock (_queue._gate)
            {
                if (!_queue.Contains(_item)) return;
                _queue.AppendLog(_item, level, code, text, args);
                if (_queue._archive.TryGetValue(_item.Id, out var pending) && pending.Count >= MaxLogLines) Save();
            }
            _queue.Notify(_item.Id);
        }

        public void Progress(double fraction)
        {
            _item.Progress = Math.Clamp(fraction, 0, 1);
            // The table needs a step now and then, not every buffer
            if (Math.Abs(_item.Progress - _lastProgress) < 0.005 && _item.Progress < 1) return;
            _lastProgress = _item.Progress;
            _queue.Notify(_item.Id);
        }

        public void Save()
        {
            lock (_queue._gate)
            {
                if (!_queue.Contains(_item)) return;
                _queue._dirty.Add(_item);
                _queue.SaveLocked();
            }
        }

        public void Restarted(string why)
        {
            _item.EncodeRestarted = why;
            _queue.Notify(_item.Id);
        }

        public void Waiting(StepWait wait)
        {
            if (_item.Wait == wait) return;
            _item.Wait = wait;
            _queue.Notify(_item.Id);
        }

        public void Copying(bool copying)
        {
            _item.Copying = copying;
            _queue.Notify(_item.Id);
        }

        public TimeSpan? LaterDelay { get; private set; }

        public void Later(TimeSpan delay) => LaterDelay = delay;
    }
}
