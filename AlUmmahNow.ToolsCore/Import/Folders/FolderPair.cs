using System.Text.Json.Serialization;

namespace AlUmmahNow.ToolsCore.Import.Folders;

/// <summary>A folder on this computer whose videos go to a channel by themselves (wiki TOOLS-FOLDERS).</summary>
public sealed record FolderPair
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ChannelId { get; init; } = "";
    /// <summary>The channel as it was chosen, for showing it without asking the server.</summary>
    public ImportChannel? Channel { get; init; }
    public string Folder { get; init; } = "";
    public bool Subfolders { get; init; } = true;
    /// <summary>The import page's choices for the videos.</summary>
    public FolderChoices Choices { get; init; } = new();
    /// <summary>A video whose title is only a number, a date or a video's ID waits for a person; off for folders that are numbered on purpose</summary>
    public bool AskTitles { get; init; } = true;
    public bool Paused { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    /// <summary>The folder was compared with the channel's list once: only then does anything go up.</summary>
    public bool FirstCheckDone { get; init; }
    /// <summary>A full recheck was asked for and has not ended (the app may have closed in between).</summary>
    public bool FullCheckWanted { get; init; }
    /// <summary>That check reads every video whole that may be on the channel: a person asked for it</summary>
    public bool ReadWhole { get; init; }
    /// <summary>Of the first check, files the channel may have are still being compared</summary>
    public bool FirstCheckOpen { get; init; }
    /// <summary>What the check that has not ended read whole until now, so it goes on counting after a restart</summary>
    public FolderCount? ReadSoFar { get; init; }
    /// <summary>The server's batch its files are added to; null: none for this channel yet</summary>
    public string? BatchId { get; init; }
    public DateTimeOffset? LastCheckAt { get; init; }
    /// <summary>What the first check or the last full recheck found.</summary>
    public FolderResult? Result { get; init; }
}

public sealed record FolderChoices(bool Transcribe = false, string? SpokenLanguage = null, bool Translate = false);

public sealed record FolderCount(int Files, long Bytes)
{
    public static readonly FolderCount None = new(0, 0);
}

/// <param name="First">The pair's first check; false: a full recheck</param>
public sealed record FolderResult(DateTimeOffset At, bool First, FolderCount New, FolderCount There, FolderCount Unusable,
    FolderCount Deleted, FolderCount Changed, FolderCount SideFiles, FolderCount InfoFiles)
{
    /// <summary>Videos that were on the channel already and got their original date sent since, and those that could not</summary>
    public int Dates { get; init; }
    public int DatesFailed { get; init; }
    /// <summary>Those the site was sent one for and that kept the date they had there</summary>
    public int DatesKept { get; init; }
    /// <summary>Videos the channel had; null: the site could not say</summary>
    public int? OnChannel { get; init; }
    /// <summary>Videos in the folder, without what can't be used</summary>
    public int InFolder { get; init; }
    /// <summary>Those the channel may have, for a person to say</summary>
    public FolderCount Unclear { get; init; } = FolderCount.None;
    /// <summary>Of those that are there: known by their name and length alone</summary>
    public FolderCount ByLength { get; init; } = FolderCount.None;
    /// <summary>Those that are still being compared</summary>
    public int Comparing { get; init; }
}

/// <summary>What a full check found a file to be.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FolderFound { None, New, There, Unusable, Deleted, Changed, Unclear }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FolderFileState
{
    /// <summary>Seen, and it may still be on its way: it waits until its size and date stand still</summary>
    Arriving,
    /// <summary>Complete and not on the channel as far as is known: it goes to the queue</summary>
    New,
    /// <summary>Written down before the queue gets it, so a crash in between can be told</summary>
    Queueing,
    Queued,
    OnChannel,
    /// <summary>On the channel, and the file here is another one since: it waits to stand still and is then compared</summary>
    Changing,
    Unusable,
    /// <summary>For a person: its video was deleted from the channel</summary>
    Deleted,
    /// <summary>For a person: the file was changed after it was uploaded</summary>
    Changed,
    /// <summary>For a person: somebody took it out of the queue before it was uploaded</summary>
    TakenOut,
    /// <summary>A person said to leave it</summary>
    LeftOut,
    /// <summary>For a person: a video of the channel looks like it, and nothing can tell for sure</summary>
    Unclear,
}

/// <summary>How a file is known to be on the channel when it was not read whole for it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MatchedBy
{
    /// <summary>By all of its content (or it is not known to be there)</summary>
    None,
    /// <summary>The same size and file name</summary>
    Name,
    /// <summary>The same size, first and last MiB</summary>
    Edges,
    /// <summary>The same size and duration</summary>
    Duration,
    /// <summary>The same name and length, where the site does not know the size</summary>
    NameLength,
    /// <summary>A person said that it is this video</summary>
    Person,
}

/// <summary>Why a file may be a video of the channel, so that it does not go up before a person said so.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum Likeness
{
    None,
    /// <summary>The same size, and one of the two does not say how long it is</summary>
    Size,
    /// <summary>The same length under another name; the size of the channel's video is not known (nor for those below)</summary>
    Length,
    /// <summary>The same name, and nearly the same length</summary>
    NearLength,
    /// <summary>The same name and length, and more than one video or file has them</summary>
    Several,
    /// <summary>A similar name, and the site does not know how long that video is</summary>
    NoLength,
    /// <summary>The file does not say how long it is</summary>
    FileNoLength,
}

/// <summary>The captions and thumbnail of a video that is on the channel: a full check asks for them to be sent, and queueing them answers it.</summary>
public enum SideSend
{
    None,
    Wanted,
    /// <summary>Written down, and being added to the queue</summary>
    Queueing,
}

/// <summary>What the app knows about one file of a pair.</summary>
public sealed class FolderFile
{
    /// <summary>Below the pair's folder, with <c>/</c></summary>
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public long ModifiedMs { get; set; }
    public FolderFileState State { get; set; }
    /// <summary>The SHA-256 at this size and date; for <see cref="FolderFileState.Changing"/> and Changed the one that was uploaded</summary>
    /// <remarks>Only ever of a file that was read whole: one that was recognised another way has <see cref="Matched"/></remarks>
    public string? Sha256 { get; set; }
    public MatchedBy Matched { get; set; }
    /// <summary>The size it was recognised with</summary>
    public long MatchedSize { get; set; }
    /// <summary>The channel may have it, and that is being found out: it does not go up meanwhile</summary>
    public bool InDoubt { get; set; }
    /// <summary>It was compared with everything the channel has, as it is now, or a person decided: only then does it go up</summary>
    public bool Checked { get; set; }
    /// <summary>A person said to upload it although it looks like a video of the channel</summary>
    public bool UploadAnyway { get; set; }
    /// <summary>How long the video is, by its file; 0: it does not say; null: not read</summary>
    public double? Seconds { get; set; }
    /// <summary>For <see cref="FolderFileState.Unclear"/>: why</summary>
    public Likeness MayBe { get; set; }
    /// <summary>What the channel's video that it is, or may be, is called there, and how long that is</summary>
    public string? LikeName { get; set; }
    public double? LikeSeconds { get; set; }
    /// <summary>The hash of its first and last MiB, to recognise it under another name</summary>
    public string? Edges { get; set; }
    public string? QueueId { get; set; }
    public string? ItemId { get; set; }
    public string? VideoId { get; set; }
    /// <summary>The captions, thumbnail and dubs next to it when they were last sent</summary>
    public string? Side { get; set; }
    /// <summary>These, its info files and the folder's table as last seen: while they change, a video that waits is not taken yet</summary>
    public string? SideSeen { get; set; }
    /// <summary>The info files next to it when it was uploaded</summary>
    public string? Info { get; set; }
    /// <summary>The info files whose original date is settled with the channel (sent, or they have none), and that date</summary>
    public string? DateInfo { get; set; }
    public string? DateSent { get; set; }
    /// <summary>A full check found an original date to send; it stays until that was done or refused</summary>
    public bool DateWanted { get; set; }
    /// <summary>How often the site failed on that date</summary>
    public int DateTries { get; set; }
    /// <summary>
    /// Unusable: type, empty, unfinished, no_video, not_video or file_denied. New: why it is held back (<see cref="ScannedVideo.Unread"/>);
    /// every check tries again
    /// </summary>
    public string? Reason { get; set; }
    /// <summary>It has looked the same since (Unix ms)</summary>
    public long Since { get; set; }
    /// <summary>No longer in the folder; what became of it is remembered</summary>
    public bool Gone { get; set; }
    /// <summary>A person said to upload it although its video was deleted</summary>
    public bool AllowDeleted { get; set; }
    /// <summary>What it was left out from</summary>
    public FolderFileState? LeftFrom { get; set; }
    /// <summary>Left out instead of a title, and its date is another since: whether its content is too is looked at once it stands still</summary>
    public bool LeftAgain { get; set; }
    /// <summary><see cref="FolderFileState.TakenOut"/>, and not from the queue: it was left out, and another file is in its place now</summary>
    public bool Replaced { get; set; }
    /// <summary>The same for as long as the app runs, also when the file is renamed or changed</summary>
    [JsonIgnore] public long Number { get; } = Interlocked.Increment(ref _numbers);
    private static long _numbers;
    /// <summary>How often the file changed under the queue</summary>
    public int Tries { get; set; }
    public FolderFound Found { get; set; }
    /// <summary>What is to be done, once; <see cref="SideFound"/> only says what the last full check found</summary>
    public SideSend SideSend { get; set; }
    /// <summary>The last full check found other side files, or other info files, than before: for the page, until the next full check</summary>
    public bool SideFound { get; set; }
    public bool InfoFound { get; set; }
    /// <summary>What a person is asked about it, what they said, and the title that was suggested</summary>
    public FolderAsk? Ask { get; set; }
    public FolderAnswer? Answer { get; set; }
    public FolderSuggestion? Suggestion { get; set; }

    /// <summary>
    /// What its info files say is not known: uploaded without it, a video with a date to come would be public at once
    /// </summary>
    [JsonIgnore] public bool IsHeld => !Gone && State == FolderFileState.New && Reason is not null;

    [JsonIgnore] public bool NeedsDecision => !Gone && State is (FolderFileState.Deleted or FolderFileState.Changed or FolderFileState.TakenOut or FolderFileState.Unclear);

    /// <summary>It is ready, and goes up once a person gave it a title or said that it has one.</summary>
    [JsonIgnore] public bool AsksTitle => !Gone && !InDoubt && State == FolderFileState.New && Reason is null && Ask is { Title: true };

    /// <summary>Caption files of it wait for their language. The video itself does not, unless its title is asked for too.</summary>
    [JsonIgnore] public bool AsksCaptions => !Gone && Ask?.Captions is { Count: > 0 } && (AsksTitle || State is FolderFileState.Queueing or FolderFileState.Queued || State == FolderFileState.OnChannel && ItemId is not null);

    [JsonIgnore] public bool IsAsked => AsksTitle || AsksCaptions;

    /// <summary>A language was chosen for a caption file after the video had left without it.</summary>
    [JsonIgnore] internal bool OwesCaptions => Answer?.Captions?.Any(c => c is { Language: not null, Sent: false }) == true;

    /// <summary>Something else lies next to it than when it was asked about: the question is asked anew, if it still stands.</summary>
    [JsonIgnore] internal bool AskIsOld => Ask is not null && Ask.Seen != SideSeen;

    /// <summary>A person left caption files of it out. They can be asked about again.</summary>
    [JsonIgnore] public bool HasLeftCaptions => !Gone && LeftCaptions.Any() && (State is FolderFileState.Queueing or FolderFileState.Queued || State == FolderFileState.OnChannel && ItemId is not null);

    /// <summary>The names of these, next to the video.</summary>
    [JsonIgnore] public IEnumerable<string> LeftCaptions => (Answer?.Captions ?? []).Where(c => c.Language is null).Select(c => c.File.FileOf(System.IO.Path.GetFileName(Path)));

    /// <summary>It waits for the comparison, not for its upload.</summary>
    [JsonIgnore] public bool IsCompared => !Gone && InDoubt && State is (FolderFileState.Arriving or FolderFileState.New);

    /// <summary>On the channel as far as it could be told without reading all of it.</summary>
    [JsonIgnore] public bool IsMatched => !Gone && State == FolderFileState.OnChannel && Matched != MatchedBy.None;

    internal FolderFile Copy() => (FolderFile)MemberwiseClone();
}

/// <summary>Why a pair is not going on by itself; <see cref="FolderPairs"/> says which of them heal without a person.</summary>
public enum FolderProblem
{
    None,
    /// <summary>The folder is not there (its drive is)</summary>
    FolderMissing,
    DriveGone,
    ShareAway,
    FolderDenied,
    /// <summary>It had files and answers with none: looked at once more before that is believed</summary>
    FolderEmpty,
    SignedOut,
    ChannelGone,
    NoPermission,
    /// <summary>The site cannot list every video of a channel, or which were deleted: a video could go up twice</summary>
    ServerOld,
    /// <summary>The site could not read some of the channel's videos just now, and any file could be one of them</summary>
    ListIncomplete,
    SiteUnreachable,
    Unexpected,
}

public enum FolderWork
{
    None,
    /// <summary>Waits for its turn: two folders are read at once</summary>
    Queued,
    Listing,
    ReadingChannel,
    /// <summary>Files the channel may have are compared by what little says it</summary>
    Settling,
    /// <summary>Files are read whole, to see whether the channel has them</summary>
    Comparing,
    /// <summary>Files that changed after they were uploaded are read whole, to see whether their content did</summary>
    Rereading,
    Adding,
    /// <summary>Original dates of videos that are on the channel already</summary>
    Dates,
}

/// <summary>A pair as the page shows it.</summary>
/// <param name="Waiting">Arriving, new and in the queue, without the failed ones</param>
/// <param name="Work">What a check does now</param>
/// <param name="Progress">How far that is; null: not known</param>
public sealed record FolderPairView(FolderPair Pair, FolderProblem Problem, FolderWork Work, bool WorkIsFull, FolderProgress? Progress,
    DateTimeOffset? NextCheckAt, int Files, int Uploaded, int Waiting, int Failed, int ToDecide, int LeftOut, bool Uploading, bool Started)
{
    /// <summary>Of the waiting ones: held back, as their info files cannot be read</summary>
    public int Held { get; init; }
    /// <summary>Among those to decide: videos that wait for a title, and those with a caption file that waits for its language</summary>
    public int Asked { get; init; }
    /// <summary>Among these: the videos that wait for a title (<see cref="FolderFile.Number"/>)</summary>
    public IReadOnlyList<long> AskedTitles { get; init; } = [];
    /// <summary>The channel may have these; not among the waiting ones</summary>
    public int Comparing { get; init; }
    public bool IsChecking => Work != FolderWork.None;
    /// <summary>Until the channel's list is here, nobody knows what is there, new or to decide</summary>
    public bool CountsKnown => Pair.FirstCheckDone;
}
