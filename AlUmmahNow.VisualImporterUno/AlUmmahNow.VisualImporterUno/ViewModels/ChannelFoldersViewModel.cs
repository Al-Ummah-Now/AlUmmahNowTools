using System.Collections.ObjectModel;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>A file of a pair that could not be uploaded, as the queue has it.</summary>
public sealed record FailedVideo(string QueueId, string Name, string Reason, bool CanRetry)
{
    /// <summary>Which of the Retry buttons it is, for who does not see the row.</summary>
    public string RetryName => Loc.Format("Folders_RetryName", Name);
}

/// <summary>Everything the page shows of one pair, read away from the window's thread.</summary>
/// <param name="Decide">Waits for a person's answer</param>
/// <param name="Listed">The files of the last result, once its list is open</param>
/// <param name="InQueue">The queue has files of it, finished ones too</param>
internal sealed record FolderSnapshot(FolderPairView View, IReadOnlyList<FolderFile> Decide, IReadOnlyList<FolderFile> LeftOut, IReadOnlyList<FolderFile>? Listed, IReadOnlyList<FailedVideo> Failed, bool InQueue)
{
    /// <summary>Not uploaded until their info files can be read</summary>
    public IReadOnlyList<FolderFile> Held { get; init; } = [];
    /// <summary>A person left caption files of these out; once the list of files is open</summary>
    public IReadOnlyList<FolderFile> LeftCaptions { get; init; } = [];
    /// <summary>Wait for a title or a caption language, once their list is open</summary>
    public IReadOnlyList<FolderFile>? Asked { get; init; }
}

/// <summary>
/// The Channel folders page (wiki TOOLS-FOLDERS): folders whose videos go to a channel by themselves, how each stands, and what
/// waits for a person.
/// </summary>
public sealed partial class ChannelFoldersViewModel : ObservableObject, IKeptPage
{
    private readonly ImportWorkspace _workspace;
    private readonly Follower<IReadOnlyList<FolderSnapshot>> _follower;
    private readonly IFolderAsks _asks;
    private readonly Action<Action> _post;
    private bool _attached;

    public ChannelFoldersViewModel() : this(ImportWorkspace.Current, App.Current?.MainWindow?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread())
    {
    }

    /// <param name="post">Tests: the window's thread</param>
    internal ChannelFoldersViewModel(ImportWorkspace workspace, DispatcherQueue? dispatcher, IFolderAsks? asks = null, Action<Action>? post = null)
    {
        _workspace = workspace;
        _asks = asks ?? (workspace.IsDemo ? new DemoAsks() : new FolderAsks(workspace));
        _post = post ?? (dispatcher is null ? act => act() : act => dispatcher.TryEnqueue(() => act()));
        _follower = new(Take, snapshots => { if (_attached || dispatcher is null) ShowSnapshots(snapshots); }, dispatcher is null && post is null ? null : _post);
        ShowSnapshots(Take());
        ReadBefore();
    }

    public ObservableCollection<FolderPairRow> Rows { get; } = new();

    /// <summary>Folders set up in the app's earlier folder watching.</summary>
    public ObservableCollection<WatchedBeforeRow> Before { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmpty))]
    private bool _hasRows;

    [ObservableProperty]
    private bool _hasBefore;

    /// <summary>The app's own file of pairs could not be read.</summary>
    public bool NotOpened => !_workspace.IsDemo && _workspace.Folders is null && _workspace.FoldersNotOpened;
    public bool CanAdd => !NotOpened;
    public bool ShowEmpty => !HasRows && !NotOpened;

    /// <summary>When the checks happen: while the app is open, or also behind its tray icon where it starts with the computer.</summary>
    public string When => Loc.KeepLastWords(Loc.Get(ImportWorkspace.StaysOpen ? "Folders_WhileTray" : "Folders_WhileOpen"));

    // ---------------------------------------------------------------- Following the engine

    public void Attach()
    {
        if (_attached) return;
        _attached = true;
        if (_workspace.Folders is { } folders) folders.Changed += OnChanged;
        _workspace.Queue.Changed += OnChanged;
        foreach (var list in Lists) list.Resume();
        Refresh();
    }

    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        if (_workspace.Folders is { } folders) folders.Changed -= OnChanged;
        _workspace.Queue.Changed -= OnChanged;
        foreach (var list in Lists) list.Pause();
    }

    void IKeptPage.ComeBack() => ReadBefore();

    void IKeptPage.TakeChoices(object before)
    {
        if (before is not ChannelFoldersViewModel old) return;
        string[] open;
        lock (old._open) open = [.. old._open];
        lock (_open) _open.UnionWith(open);
        string[] asks;
        lock (old._openAsks) asks = [.. old._openAsks];
        lock (_openAsks) _openAsks.UnionWith(asks);
        foreach (var row in Rows)
            if (old.Rows.FirstOrDefault(r => r.Id == row.Id) is { } was)
            {
                row.Asks.TakeChoices(was.Asks);
                row.Fixes.TakeChoices(was.Fixes);
                if (row.Fixes.Check is { } check) check.Changed = Refresh;
            }
    }

    private void OnChanged(string? id) => Refresh();

    public void Refresh() => _follower.Changed();

    private readonly HashSet<string> _open = new(StringComparer.Ordinal);
    private readonly HashSet<string> _openAsks = new(StringComparer.Ordinal);

    private IReadOnlyList<FolderSnapshot> Take()
    {
        HashSet<string> open, asks;
        lock (_open) open = _open.ToHashSet(StringComparer.Ordinal);
        lock (_openAsks) asks = _openAsks.ToHashSet(StringComparer.Ordinal);
        if (_workspace.IsDemo) return DemoFolders.Snapshots(open, asks);
        if (_workspace.Folders is not { } folders) return [];
        var queued = _workspace.Queue.Items.Where(i => i.PairId is not null).ToLookup(i => i.PairId!);
        return folders.Pairs().Select(view => new FolderSnapshot(view,
            view.ToDecide == 0 ? [] : folders.Files(view.Pair.Id, f => f.NeedsDecision),
            view.LeftOut == 0 || !open.Contains(view.Pair.Id) ? [] : folders.Files(view.Pair.Id, f => !f.Gone && f.State == FolderFileState.LeftOut),
            open.Contains(view.Pair.Id) ? folders.Files(view.Pair.Id, f => f.Found != FolderFound.None || f.SideFound || f.InfoFound) : null,
            queued[view.Pair.Id].Where(i => i.Phase == ItemPhase.Failed).Select(FailedOf).ToList(), queued.Contains(view.Pair.Id)) { Held = view.Held == 0 ? [] : folders.Files(view.Pair.Id, f => f.IsHeld), LeftCaptions = open.Contains(view.Pair.Id) ? folders.Files(view.Pair.Id, f => f.HasLeftCaptions) : [], Asked = asks.Contains(view.Pair.Id) ? folders.Files(view.Pair.Id, f => f.IsAsked) : null }).ToList();
    }

    internal static FailedVideo FailedOf(QueueItem item) =>
        new(item.Id, item.Video.FileName, item.CurrentStep is { } step ? Loc.KeepLastWords(BulkImportViewModel.RowErrorReason(step)) : "", item.CanRetry);

    private void ShowSnapshots(IReadOnlyList<FolderSnapshot> snapshots)
    {
        for (var i = 0; i < snapshots.Count; i++)
        {
            var at = Rows.ToList().FindIndex(r => r.Id == snapshots[i].View.Pair.Id);
            if (at < 0) Rows.Insert(i, NewRow(snapshots[i].View.Pair.Id));
            else if (at != i) Rows.Move(at, i);
            Rows[i].Show(snapshots[i]);
        }
        while (Rows.Count > snapshots.Count)
        {
            // Nothing more is asked about a folder that was removed
            var gone = Rows[^1];
            gone.Asks.Pause();
            gone.Fixes.Show((TitleCheck?)null);
            Rows.RemoveAt(Rows.Count - 1);
        }
        HasRows = Rows.Count > 0;
        CanCheckAll = snapshots.Any(s => !s.View.Pair.Paused);
    }

    private IEnumerable<FolderAskList> Lists => Rows.SelectMany(r => new[] { r.Asks, r.Fixes });

    private FolderPairRow NewRow(string id)
    {
        var row = new FolderPairRow(id);
        row.Asks.Source = _asks;
        foreach (var list in new[] { row.Asks, row.Fixes })
        {
            (list.Post, list.Changed) = (_post, Refresh);
            if (_attached) list.Resume();
        }
        return row;
    }

    [ObservableProperty]
    private bool _canCheckAll;

    // ---------------------------------------------------------------- What a person does

    [RelayCommand]
    private Task CheckAllAsync() => Task.Run(() => _workspace.Folders?.CheckNow());

    public Task FullRecheckAllAsync() => Task.Run(() => _workspace.Folders?.FullRecheck());

    public Task CheckAsync(FolderPairRow row) => Task.Run(() => _workspace.Folders?.CheckNow(row.Id));

    public Task FullRecheckAsync(FolderPairRow row) => Task.Run(() => _workspace.Folders?.FullRecheck(row.Id));

    public Task PauseAsync(FolderPairRow row) => _workspace.Folders is { } folders ? Task.Run(() => folders.PauseAsync(row.Id)) : Task.CompletedTask;

    public Task ResumeAsync(FolderPairRow row) => Task.Run(() => _workspace.Folders?.Resume(row.Id));

    public Task RetryAsync(FailedVideo video) => Task.Run(() => _workspace.Queue.Retry(video.QueueId));

    public Task RetryAllAsync(FolderPairRow row)
    {
        var ids = row.FailedIds.ToArray();
        return Task.Run(() => _workspace.Queue.RetryMany(ids));
    }

    public void ToggleFiles(FolderPairRow row)
    {
        lock (_open)
            if (!_open.Remove(row.Id)) _open.Add(row.Id);
        if (_workspace.IsDemo) ShowSnapshots(Take());
        else Refresh();
    }

    public void ToggleAsks(FolderPairRow row)
    {
        lock (_openAsks)
            if (!_openAsks.Remove(row.Id)) _openAsks.Add(row.Id);
        if (_workspace.IsDemo) ShowSnapshots(Take());
        else Refresh();
    }

    /// <summary>Tests: what the check of titles asks</summary>
    internal ITitleSite? Titles { get; set; }

    /// <summary>Looks for videos of this folder that are on the channel under a number. Only ever asked for, never by itself.</summary>
    public Task CheckTitlesAsync(FolderPairRow row)
    {
        if (!row.CanCheckTitles) return Task.CompletedTask;
        var check = new TitleCheck(Titles ?? (_workspace.IsDemo ? new DemoTitleSite() : new TitleSite(_workspace.Api, _workspace.Folders)), row.Pair, Refresh);
        row.Fixes.Show(check);
        return Task.Run(check.RunAsync);
    }

    public void CloseTitles(FolderPairRow row) => row.Fixes.Show((TitleCheck?)null);

    /// <summary>The tags of a video that waits for its title, as it will go to the queue.</summary>
    internal TagsEditor EditTags(FolderPairRow row, ReviewRow video) => new(video.Title,
        new TagFieldViewModel(_workspace.Api, row.Pair.ChannelId, VideoTagText.Of(video.VideoShown)), video.Tags, null,
        (tags, _) =>
        {
            video.EditedTags = tags;
            return Task.CompletedTask;
        });

    /// <summary>Said before every video that waits goes up under a number.</summary>
    internal static ConfirmRequest UploadAllRequest(FolderAskList asks) =>
        new(Loc.Get("Folders_AskAllTitle"), [Loc.Format("Folders_AskAllCount", asks.Titles), Loc.Get("Folders_AskAllTitles"), Loc.Get("Folders_AskAllPublic")], Loc.Get("Folders_AskAllConfirm"), Danger: false);

    public Task DecideAsync(FolderPairRow row, IReadOnlyCollection<string> paths, bool upload) => Task.Run(() => _workspace.Folders?.Decide(row.Id, paths, upload));

    public Task AskCaptionsAgainAsync(FolderPairRow row, IReadOnlyCollection<string> paths) => Task.Run(() => _workspace.Folders?.AskCaptionsAgain(row.Id, paths));

    /// <summary>How many of its files are in the queue and not up yet, for the dialog that removes it.</summary>
    public int InQueue(FolderPairRow row) => _workspace.IsDemo ? DemoFolders.InQueue : _workspace.Folders?.InQueue(row.Id) ?? 0;

    public Task RemoveAsync(FolderPairRow row, bool finishQueue) => _workspace.Folders is { } folders ? Task.Run(() => folders.RemoveAsync(row.Id, finishQueue)) : Task.CompletedTask;

    public FolderPairForm NewForm(FolderPairRow? row = null, WatchedBefore? before = null) => new(_workspace, row?.Pair, before);

    // ---------------------------------------------------------------- Folders of the earlier watching

    public void ReadBefore()
    {
        var found = _workspace.IsDemo ? DemoFolders.Before : _workspace.Folders?.Offered(_workspace.EarlierFolders) ?? [];
        Before.Clear();
        foreach (var watched in found) Before.Add(new WatchedBeforeRow(watched));
        HasBefore = Before.Count > 0;
    }

    public void Dismiss(WatchedBeforeRow row)
    {
        _workspace.Folders?.Dismiss(row.Watched);
        Before.Remove(row);
        HasBefore = Before.Count > 0;
    }
}

public sealed record WatchedBeforeRow(WatchedBefore Watched)
{
    public string Folder => Watched.Folder;
    // A Latin name on a line of its own: Arabic and Latin on one line change places
    public string Channel => Loc.IsArabic ? Loc.WithDetail(Loc.Format("Folders_BeforeChannel", "").TrimEnd(), Watched.ChannelName) : Loc.Format("Folders_BeforeChannel", Watched.ChannelName);
    public bool HasChannel => Watched.ChannelName.Length > 0;
}

/// <summary>A file that waits for an answer, was left out, or is listed under a result.</summary>
public sealed record FolderFileRow(FolderPairRow Row, string Path, string Detail, string Yes, string No)
{
    /// <summary>Its answer is about its caption files, not about the video</summary>
    public bool AsksAgain { get; init; }
    public bool HasDetail => Detail.Length > 0;
    public bool HasYes => Yes.Length > 0;
    public bool HasNo => No.Length > 0;
    public string YesName => Loc.Format("Folders_ChoiceName", Yes, Path);
    public string NoName => Loc.Format("Folders_ChoiceName", No, Path);
}

/// <summary>Files of a pair that belong together: some at first, more on request.</summary>
public sealed partial class FolderFileGroup : ObservableObject
{
    private readonly IReadOnlyList<FolderFile> _all;
    private readonly string _choice;
    private int _shown;

    public FolderFileGroup(FolderPairRow row, string title, string body, IReadOnlyList<FolderFile> files, string choice = "", int shown = 5, bool canLeave = true)
    {
        (Row, Title, Body, _all, _choice, CanLeave) = (row, title, body, files, choice, canLeave);
        ShowMore(shown);
    }

    public FolderPairRow Row { get; }
    public string Title { get; }
    public string Body { get; }
    public bool HasBody => Body.Length > 0;
    public bool CanLeave { get; }
    public ObservableCollection<FolderFileRow> Files { get; } = new();
    public string YesAll => _choice.Length > 0 ? Loc.Get($"Folders_{_choice}YesAll") : "";
    public string NoAll => Loc.Get(_choice == "Unclear" ? "Folders_UnclearNoAll" : "Folders_NoAll");
    /// <summary>One file has its own two buttons, which say the same</summary>
    public bool HasAll => _choice.Length > 0 && _all.Count > 1;
    public bool HasNoAll => HasAll && CanLeave;
    public bool AsksAgain => _choice == LeftCaption;
    internal const string LeftCaption = "LeftCaption";
    public IReadOnlyList<string> Paths => _all.Select(f => f.Path).ToList();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMore))]
    private string _more = "";

    public bool HasMore => More.Length > 0;

    public void ShowMore(int count = 50)
    {
        foreach (var file in _all.Skip(_shown).Take(count))
            Files.Add(new FolderFileRow(Row, file.Path, string.Join("\n", new[]
                {
                    file.LikeName is not null && file.Seconds is > 0 and { } seconds ? Loc.Commas(new[] { Loc.Bytes(file.Size), Loc.Duration(TimeSpan.FromSeconds(seconds)) }) : Loc.Bytes(file.Size),
                    AsksAgain ? string.Join("\n", file.LeftCaptions) : "",
                    Like(file),
                    file.MayBe != Likeness.None ? Loc.Get("Folders_MayBe_" + file.MayBe) : "",
                    file.Reason is { } why ? Loc.Get("Folders_Reason_" + why) : "",
                    file.IsMatched ? Loc.Get("Folders_Matched_" + file.Matched) : "",
                }.Where(l => l.Length > 0)),
                // Recognized by little: a person may know better
                !AsksAgain && file.IsMatched && file.Matched is not MatchedBy.Edges ? Loc.Get("Folders_MatchedYes") : _choice.Length > 0 ? Loc.Get($"Folders_{_choice}Yes") : "", _choice.Length > 0 && CanLeave ? Loc.Get($"Folders_{_choice}No") : "") { AsksAgain = AsksAgain });
        _shown = Files.Count;
        More = _all.Count > _shown ? Loc.Format("Folders_ShowMore", _all.Count - _shown) : "";
    }

    /// <summary>The channel's video that a file is, or may be, on lines of its own: a title can be in the other script.</summary>
    private static string Like(FolderFile file)
    {
        if (file.LikeName is not { Length: > 0 } name) return "";
        var line = file.MayBe == Likeness.None ? "Folders_Like" : "Folders_LikePerhaps";
        return (file.LikeSeconds is { } seconds ? Loc.Format(line + "Length", Loc.Duration(TimeSpan.FromSeconds(seconds))) : Loc.Get(line)) + "\n" + name;
    }

    /// <summary>The same files with the same facts: the list on the page stays, and with it where a keyboard is.</summary>
    internal bool Same(FolderFileGroup other) => Title == other.Title && _choice == other._choice && CanLeave == other.CanLeave
        && _all.Select(Facts).SequenceEqual(other._all.Select(Facts));

    private static (string, long, string?, MatchedBy, Likeness, string?, string) Facts(FolderFile f) => (f.Path, f.Size, f.Reason, f.Matched, f.MayBe, f.LikeName, string.Join("\n", f.LeftCaptions));
}

/// <summary>One pair on the page.</summary>
public sealed partial class FolderPairRow(string id) : ObservableObject
{
    /// <summary>So many failed files are named here; the queue has them all.</summary>
    private const int FailedShown = 3;

    public string Id { get; } = id;
    /// <summary>What waits for a title or a caption language</summary>
    public FolderAskList Asks => _asks ??= new FolderAskList(this);
    private FolderAskList? _asks;
    /// <summary>Videos on the channel whose title is only a number, once a person asked for them</summary>
    public FolderAskList Fixes => _fixes ??= new FolderAskList(this, fixes: true);
    private FolderAskList? _fixes;
    public FolderPair Pair { get; private set; } = new();
    internal IReadOnlyList<string> FailedIds { get; private set; } = [];

    [ObservableProperty] private string _channel = "";
    [ObservableProperty] private string _owner = "";
    [ObservableProperty] private string _folder = "";
    [ObservableProperty] private string _state = "";
    /// <summary>Under the state while a check reads: how long it takes, and that it uploads nothing.</summary>
    [ObservableProperty] private string _checkNote = "";
    [ObservableProperty] private string _lastCheck = "";
    [ObservableProperty] private string _nextCheck = "";
    [ObservableProperty] private bool _hasNextCheck;

    // The state at a glance: tick, spinner, clock, warning (goes on by itself), stop (needs a person), pause
    [ObservableProperty] private bool _isOk;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isWaiting;
    [ObservableProperty] private bool _isWarning;
    [ObservableProperty] private bool _isStopped;
    [ObservableProperty] private bool _isPaused;

    [ObservableProperty] private bool _showProgress;
    [ObservableProperty] private bool _progressUnknown;
    [ObservableProperty] private double _progress;

    [ObservableProperty] private string _onChannel = "";
    [ObservableProperty] private string _waiting = "";
    [ObservableProperty] private string _failed = "";
    [ObservableProperty] private string _toDecide = "";
    [ObservableProperty] private bool _anyFailed;
    [ObservableProperty] private bool _anyToDecide;
    [ObservableProperty] private bool _noneToDecide;

    /// <summary>False before the first check has compared the folder with the channel: 0 would say something that nobody knows yet.</summary>
    [ObservableProperty] private bool _countsKnown;
    /// <summary>The few files the channel may have, while that is found out; empty: none.</summary>
    [ObservableProperty] private string _comparing = "";
    /// <summary>Stands where the numbers will be.</summary>
    [ObservableProperty] private string _countsText = "";

    [ObservableProperty] private bool _canPause;
    [ObservableProperty] private bool _canResume;
    [ObservableProperty] private bool _canCheck;
    internal bool CanCheckTitles { get; private set; }
    [ObservableProperty] private bool _canShowQueue;

    /// <summary>The one thing to do about a pair that stopped, or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFix))]
    private string _fix = "";
    public bool HasFix => Fix.Length > 0;
    public bool FixIsChannel { get; private set; }

    [ObservableProperty] private string _failedTitle = "";
    [ObservableProperty] private bool _canRetryAll;
    [ObservableProperty] private bool _hasMoreFailed;
    public ObservableCollection<FailedVideo> FailedVideos { get; } = new();

    public ObservableCollection<FolderFileGroup> Decisions { get; } = new();
    [ObservableProperty] private bool _hasDecisions;

    public ObservableCollection<FolderFileGroup> Held { get; } = new();
    [ObservableProperty] private bool _hasHeld;

    [ObservableProperty] private string _resultTitle = "";
    [ObservableProperty] private string _result = "";
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private string _filesText = "";
    [ObservableProperty] private bool _hasFiles;
    [ObservableProperty] private bool _showFiles;
    public ObservableCollection<FolderFileGroup> Groups { get; } = new();

    public string MoreName => Loc.Format("Folders_MoreFor", Channel);
    public bool SpinnerMoves => BulkImportViewModel.SpinnersMove;

    internal void Show(FolderSnapshot shown)
    {
        var view = shown.View;
        Pair = view.Pair;
        Channel = view.Pair.Channel?.LocalizedName ?? "";
        OnPropertyChanged(nameof(MoreName));
        Owner = view.Pair.Channel?.OwnerEmail ?? "";
        Folder = view.Pair.Folder;
        State = FolderWords.State(view);
        CheckNote = FolderWords.CheckNote(view);
        var stopped = view.Problem != FolderProblem.None && !FolderPairs.Heals(view.Problem);
        IsPaused = view.Pair.Paused;
        IsStopped = !IsPaused && stopped;
        IsWarning = !IsPaused && !IsStopped && (view.Problem != FolderProblem.None || !view.IsChecking && !view.Uploading && view.Failed > 0);
        // One whose check waits for another folder's does nothing yet
        var working = view.IsChecking && view.Work != FolderWork.Queued;
        IsBusy = !IsPaused && !IsStopped && !IsWarning && (working || view.Uploading);
        IsWaiting = !IsPaused && !IsStopped && !IsWarning && !IsBusy && (view.Waiting > 0 || view.IsChecking || !view.Started);
        IsOk = !IsPaused && !IsStopped && !IsWarning && !IsBusy && !IsWaiting;
        ShowProgress = working && !IsPaused;
        ProgressUnknown = view.Progress?.Part is null;
        Progress = 100 * (view.Progress?.Part ?? 0);
        LastCheck = view.Pair.LastCheckAt is { } last ? Loc.Format("Folders_LastCheck", Loc.When(last.LocalDateTime)) : Loc.Get("Folders_LastCheckNever");
        NextCheck = FolderWords.Next(view);
        HasNextCheck = NextCheck.Length > 0;
        (OnChannel, Waiting, Failed, ToDecide) = (Loc.Number(view.Uploaded), Loc.Number(view.Waiting), Loc.Number(view.Failed), Loc.Number(view.ToDecide));
        CountsKnown = view.CountsKnown;
        CountsText = FolderWords.NoCounts(view);
        Comparing = view.Comparing > 0 && CountsKnown ? Loc.Format("Folders_Comparing", view.Comparing) : "";
        (AnyFailed, AnyToDecide, NoneToDecide) = (view.Failed > 0, CountsKnown && view.ToDecide > 0, CountsKnown && view.ToDecide == 0);
        (CanResume, CanPause) = (IsPaused, !IsPaused);
        CanCheck = !IsPaused && !view.IsChecking && !IsStopped;
        CanShowQueue = shown.InQueue;
        FixIsChannel = view.Problem == FolderProblem.ChannelGone;
        OnPropertyChanged(nameof(FixIsChannel));
        Fix = !IsStopped ? "" : Loc.Get(FixIsChannel ? "Folders_FixChannel" : "Folders_FixCheck");

        FailedIds = shown.Failed.Where(f => f.CanRetry).Select(f => f.QueueId).ToList();
        FailedTitle = Loc.Format("Folders_FailedTitle", shown.Failed.Count);
        CanRetryAll = FailedIds.Count > 1;
        HasMoreFailed = shown.Failed.Count > FailedShown;
        var failed = shown.Failed.Take(FailedShown).ToList();
        if (!failed.SequenceEqual(FailedVideos))
        {
            FailedVideos.Clear();
            foreach (var video in failed) FailedVideos.Add(video);
        }

        Replace(Decisions, new[] { (FolderFileState.Unclear, "Unclear"), (FolderFileState.Deleted, "Deleted"), (FolderFileState.Changed, "Changed"), (FolderFileState.TakenOut, "TakenOut"), (FolderFileState.TakenOut, "Replaced") }
            .Select(kind => (Kind: kind.Item2, Files: shown.Decide.Where(f => f.State == kind.Item1 && f.Replaced == (kind.Item2 == "Replaced")).ToList()))
            .Where(g => g.Files.Count > 0)
            .Select(g => new FolderFileGroup(this, Loc.Format($"Folders_{g.Kind}Title", g.Files.Count), Loc.Get($"Folders_{g.Kind}Body"), g.Files, g.Kind)).ToList());
        HasDecisions = Decisions.Count > 0;
        Replace(Held, shown.Held.Count == 0 ? [] : [new FolderFileGroup(this, Loc.Format("Folders_HeldTitle", shown.Held.Count), Loc.Get("Folders_HeldBody"), shown.Held)]);
        HasHeld = Held.Count > 0;

        Asks.Show(CountsKnown ? view.Asked : 0, shown.Asked);
        // It is about the videos of the channel, and of the folder, that the pair had
        if (Fixes.Check is { } other && !other.IsFor(Pair)) Fixes.Show((TitleCheck?)null);
        Fixes.Show(Fixes.Check);
        CanCheckTitles = CountsKnown && view.Uploaded > 0 && Fixes.Check is not { IsRunning: true };

        var result = view.Pair.Result;
        HasResult = result is not null;
        ResultTitle = result is null ? "" : Loc.Format(result.First ? "Folders_ResultFirst" : "Folders_ResultFull", Loc.When(result.At.LocalDateTime));
        Result = result is null ? "" : FolderWords.Result(result);
        ShowFiles = shown.Listed is not null;
        HasFiles = HasResult && (view.Files > 0 || ShowFiles);
        FilesText = Loc.Get(ShowFiles ? "Folders_HideFiles" : "Folders_ShowFiles");
        Replace(Groups, shown.Listed is { } listed ? FolderWords.Groups(this, listed, shown.LeftOut, shown.LeftCaptions) : []);
    }

    private static void Replace(ObservableCollection<FolderFileGroup> shown, IReadOnlyList<FolderFileGroup> now)
    {
        if (shown.Count == now.Count && shown.Zip(now).All(pair => pair.First.Same(pair.Second))) return;
        shown.Clear();
        foreach (var group in now) shown.Add(group);
    }
}

/// <summary>What a pair's facts are called.</summary>
internal static class FolderWords
{
    public static string State(FolderPairView view)
    {
        if (view.Pair.Paused) return Loc.Get("Folders_StatePaused");
        if (view.Problem != FolderProblem.None) return Loc.KeepLastWords(Loc.Get("Folders_Problem_" + view.Problem));
        if (view.IsChecking) return Work(view);
        if (view.Uploading) return Loc.Get("Folders_StateUploading");
        if (!view.Started || !view.CountsKnown) return Loc.Get("Folders_StateNotStarted");
        if (view.Waiting > 0) return Loc.Get("Folders_StateWaiting");
        if (view.Failed > 0) return Loc.Get("Folders_StateFailed");
        return Loc.Get(view.ToDecide > 0 ? "Folders_StateDecide" : "Folders_StateUpToDate");
    }

    private static string Work(FolderPairView view)
    {
        var kind = Loc.Get(!view.WorkIsFull ? "Folders_KindRegular" : IsFirst(view) ? "Folders_KindFirst" : "Folders_KindFull");
        // The figures come from the kind of progress, so a size is never written as a number of videos, nor the other way round
        return (view.Work, view.Progress) switch
        {
            (FolderWork.Queued, _) => Loc.Format("Folders_WorkQueued", kind),
            (FolderWork.Listing, FolderProgress.Found { Files: > 0 } found) => Loc.Format("Folders_WorkListing", kind, found.Files),
            (FolderWork.Listing, _) => Loc.Format("Folders_WorkListingStart", kind),
            (FolderWork.ReadingChannel, FolderProgress.Found { Files: > 0 } found) => Loc.Format("Folders_WorkReadingChannelCount", kind, found.Files),
            (FolderWork.Settling, FolderProgress.Counted settled) => Loc.Format("Folders_WorkSettling", kind, settled.Done, settled.Total),
            (FolderWork.Settling, _) => Loc.Format("Folders_WorkSettlingStart", kind),
            (FolderWork.ReadingChannel, _) => Loc.Format("Folders_WorkReadingChannel", kind),
            (FolderWork.Comparing, FolderProgress.Reading reading) => Reading("Folders_WorkComparing", reading),
            (FolderWork.Comparing, _) => Loc.Format("Folders_WorkComparingStart", kind),
            (FolderWork.Rereading, FolderProgress.Reading reading) => Reading("Folders_WorkRereading", reading),
            (FolderWork.Rereading, _) => Loc.Format("Folders_WorkRereadingStart", kind),
            (FolderWork.Dates, FolderProgress.Counted dates) => Loc.Format("Folders_WorkDates", kind, dates.Done, dates.Total),
            (FolderWork.Dates, _) => Loc.Format("Folders_WorkDatesStart", kind),
            _ => Loc.Format("Folders_WorkAdding", kind),
        };

        string Reading(string key, FolderProgress.Reading r) => Loc.KeepLastWords(Loc.Format(key, kind, r.Video, r.Videos, Size(r.Done), Size(r.Total)));
        // A number and its unit stay on one line
        static string Size(DataSize size) => Loc.Bytes(size.Bytes).Replace(' ', '\u00A0');
    }

    private static bool IsFirst(FolderPairView view) => !view.Pair.FirstCheckDone || view.Pair.FirstCheckOpen;

    /// <summary>
    /// What a person wonders about while a check reads for long: whether it uploads already, and when it ends. Nothing goes up until
    /// the channel's list is here; from then on what is new does, beside the check.
    /// </summary>
    public static string CheckNote(FolderPairView view)
    {
        if (view.Pair.Paused || view.Problem != FolderProblem.None) return "";
        var reads = view.Work is FolderWork.Comparing or FolderWork.Rereading;
        if (!reads && !(view.WorkIsFull && view.Work is FolderWork.Listing or FolderWork.ReadingChannel)) return "";
        var note = Loc.KeepLastWords(Loc.Get(view.WorkIsFull && !view.Pair.FirstCheckDone ? "Folders_NoteFirst" : view.WorkIsFull && view.Pair.ReadWhole ? "Folders_NoteWhole" : "Folders_NoteReads"));
        return reads && view.Progress is FolderProgress.Reading { Left: { } left } ? Loc.Format("Folders_TimeLeft", TimeLeft(left)) + "\n" + note : note;
    }

    /// <summary>As exact as an estimate is: minutes, from ten on in fives, and from an hour and a half on whole hours.</summary>
    private static string TimeLeft(TimeSpan left)
    {
        var minutes = left.TotalMinutes;
        var text = minutes >= 90 ? Loc.Format("Widget_Hours", (long)Math.Round(minutes / 60))
            : Loc.Format("Widget_Minutes", minutes >= 10 ? 5 * (long)Math.Round(minutes / 5) : (long)Math.Max(1, Math.Ceiling(minutes)));
        return text.Replace(' ', '\u00A0');
    }

    /// <summary>In place of counts that are not known yet, or empty.</summary>
    public static string NoCounts(FolderPairView view) => view.CountsKnown ? ""
        : Loc.Get(view.Pair.Paused || view.Problem != FolderProblem.None ? "Folders_CountsLater" : "Folders_CountsChecking");

    public static string Next(FolderPairView view) => view switch
    {
        { Pair.Paused: true } => Loc.Get("Folders_NextCheckPaused"),
        { IsChecking: true } or { NextCheckAt: null } => "",
        { NextCheckAt: { } at } when at == DateTimeOffset.MinValue => Loc.Get("Folders_NextCheckNow"),
        { NextCheckAt: { } at } => Loc.Format("Folders_NextCheck", Loc.When(at.LocalDateTime)),
    };

    /// <summary>How the folder and the channel compare, and a line for each other thing that was found.</summary>
    public static string Result(FolderResult result)
    {
        var lines = result.OnChannel is { } channel
            ? new List<string> { Loc.KeepLastWords(Loc.Format("Folders_ResultChannel", channel, result.There.Files, result.InFolder, Sized(result.New))) }
            // Written down by an earlier version of the app
            : [Line("New", result.New), Line("There", result.There)];
        if (result.ByLength.Files > 0) lines.Add(Line("ByLength", result.ByLength));
        if (result.Comparing > 0) lines.Add(Loc.Format("Folders_ResultComparing", result.Comparing));
        if (result.Unclear.Files > 0) lines.Add(Line("Unclear", result.Unclear));
        if (result.Unusable.Files > 0) lines.Add(Line("Unusable", result.Unusable));
        if (result.Deleted.Files > 0) lines.Add(Line("Deleted", result.Deleted));
        if (result.Changed.Files > 0) lines.Add(Line("Changed", result.Changed));
        if (result.SideFiles.Files > 0) lines.Add(Loc.KeepLastWords(Loc.Format("Folders_ResultSide", result.SideFiles.Files)));
        if (result.InfoFiles.Files > 0) lines.Add(Loc.KeepLastWords(Loc.Format("Folders_ResultInfo", result.InfoFiles.Files)));
        if (result.Dates > 0) lines.Add(Loc.KeepLastWords(Loc.Format("Folders_ResultDates", result.Dates)));
        if (result.DatesKept > 0) lines.Add(Loc.KeepLastWords(Loc.Format("Folders_ResultDatesKept", result.DatesKept)));
        if (result.DatesFailed > 0) lines.Add(Loc.KeepLastWords(Loc.Format("Folders_ResultDatesFailed", result.DatesFailed)));
        return string.Join("\n", lines);

        static string Line(string what, FolderCount count) => Loc.Format("Folders_Result" + what, Sized(count));
        static string Sized(FolderCount count) => count.Files == 0 ? Loc.Number(0) : Loc.Format("Folders_ResultWithSize", Loc.Number(count.Files), Loc.Bytes(count.Bytes).Replace(' ', '\u00A0'));
    }

    public static IReadOnlyList<FolderFileGroup> Groups(FolderPairRow row, IReadOnlyList<FolderFile> listed, IReadOnlyList<FolderFile> leftOut, IReadOnlyList<FolderFile> leftCaptions)
    {
        var groups = new List<FolderFileGroup>();
        void Add(string key, IReadOnlyList<FolderFile> files, string body = "", string choice = "")
        {
            if (files.Count > 0) groups.Add(new FolderFileGroup(row, Loc.Format(key, files.Count), body, files, choice, shown: 10, canLeave: false));
        }
        // First: these are the ones a person may want to look over
        Add("Folders_GroupByLength", listed.Where(f => f.Found == FolderFound.There && f.Matched == MatchedBy.NameLength).ToList(), Loc.Get("Folders_ByLengthBody"));
        Add("Folders_ResultNew", listed.Where(f => f.Found == FolderFound.New).ToList());
        Add("Folders_ResultUnusable", listed.Where(f => f.Found == FolderFound.Unusable).ToList());
        Add("Folders_GroupSide", listed.Where(f => f.SideFound).ToList());
        Add("Folders_GroupInfo", listed.Where(f => f.InfoFound).ToList());
        // There is a way back from every answer
        Add("Folders_LeftOutTitle", leftOut, Loc.Get("Folders_LeftOutBody"), "TakenOut");
        Add("Folders_LeftCaptionTitle", leftCaptions, Loc.Get("Folders_LeftCaptionBody"), FolderFileGroup.LeftCaption);
        Add("Folders_ResultThere", listed.Where(f => f.Found == FolderFound.There && f.Matched != MatchedBy.NameLength).ToList());
        return groups;
    }
}
