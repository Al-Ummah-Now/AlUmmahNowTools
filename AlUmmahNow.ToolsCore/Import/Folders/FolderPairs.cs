using System.Text;
using System.Text.Json;
using AlUmmahNow.ToolsCore.Import.Sources;

namespace AlUmmahNow.ToolsCore.Import.Folders;

/// <summary>
/// Folders that fill a channel by themselves (wiki TOOLS-FOLDERS). Each pair's folder is compared with its channel once; then
/// what is new in it goes to the import queue, found by watching the folder and by a regular check. It runs with the queue:
/// started for the signed-in account, stopped with it. Nothing in the person's folders is ever changed.
/// </summary>
public sealed partial class FolderPairs : IDisposable
{
    /// <summary>A file is complete when nothing about it changed for this long.</summary>
    public static readonly TimeSpan StandsStill = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan RegularEvery = TimeSpan.FromMinutes(15);
    /// <summary>Where the system does not tell what changed</summary>
    public static readonly TimeSpan NetworkEvery = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LookForFolderEvery = TimeSpan.FromSeconds(30);
    private const int FoldersAtOnce = 2;
    private const int AddAtOnce = 200;
    private const int FileTries = 3;

    private readonly object _gate = new();
    private readonly FolderStore _store;
    private readonly ImportQueue _queue;
    private readonly ImportApiClient _api;
    private readonly SourceAccess _source;
    private readonly TimeProvider _time;
    private readonly List<Live> _live = new();
    private readonly SemaphoreSlim _checks = new(FoldersAtOnce);
    private readonly SemaphoreSlim _hashes = new(1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly HashSet<string> _changedItems = new();
    private bool _allChanged = true;
    private CancellationTokenSource? _run;
    private Task _loop = Task.CompletedTask;
    /// <summary>The site told, since this start, that it knows deleted videos</summary>
    private bool _siteKnown;

    private sealed class Live(FolderPair pair)
    {
        public FolderPair Pair = pair;
        public readonly Dictionary<string, FolderFile> Files = new(StringComparer.Ordinal);
        public readonly Dictionary<string, FolderFile> ByQueue = new();
        public FolderProblem Problem;
        public DateTimeOffset NextLook;
        public DateTimeOffset? NextCheck;
        public bool Wanted = true;
        /// <summary>The folder said that something changed</summary>
        public bool Stirred;
        public bool FoundEmpty;
        public TimeSpan Took;
        public bool Network;
        public FolderWork Work;
        public bool WorkIsFull;
        public FolderProgress? Progress;
        public long ProgressAt;
        /// <summary>The file a check was reading when it was stopped, as far as it came; kept while the app is open</summary>
        public (string Path, HashSoFar State)? HalfRead;
        /// <summary>Changed files that were read by a check which was stopped before it had read them all</summary>
        public (int Files, long Bytes) Reread;
        /// <summary>What the channel has, while a full check still compares; null: the next full check asks for it</summary>
        public ChannelIndex? Channel;
        /// <summary>The channel's list as it was asked for last, and when: many files that come one after the other share it</summary>
        public (ChannelIndex Index, DateTimeOffset At)? Listed;
        /// <summary>Files that an earlier version of the app put in the queue without comparing them wait until that was done</summary>
        public bool QueuedUnchecked;
        /// <summary>So many files were in doubt when that list came</summary>
        public int Doubts;
        /// <summary>Hashes the site has not got yet</summary>
        public readonly Queue<(string ItemId, string Sha256, string Edges)> ToTell = new();

        public void ForgetChannel()
        {
            Channel = null;
            Listed = null;
        }

        public void ForgetHalfRead()
        {
            HalfRead?.State.Dispose();
            HalfRead = null;
        }
        public Task Running = Task.CompletedTask;
        public CancellationTokenSource? Cancel;
        public FileSystemWatcher? Watcher;
        public bool Removed;
        /// <summary>It is being changed: no check starts</summary>
        public bool Halted;
    }

    public FolderPairs(string path, ImportQueue queue, ImportApiClient api, SourceAccess? source = null, TimeProvider? time = null)
    {
        _store = new FolderStore(path);
        _queue = queue;
        _api = api;
        _source = source ?? SourceAccess.Default;
        _time = time ?? TimeProvider.System;
        foreach (var pair in _store.Pairs())
        {
            var live = new Live(pair);
            foreach (var file in _store.Files(pair.Id))
            {
                live.Files[file.Path] = file;
                if (file.QueueId is { } id) live.ByQueue[id] = file;
                live.QueuedUnchecked |= file is { State: FolderFileState.Queued, Checked: false };
            }
            _live.Add(live);
            Hold(live);
        }
        _queue.IsPairFailure = IsPairFailureAsync;
        _queue.DateNow = DateNow;
        _queue.Changed += QueueChanged;
        Recover();
    }

    /// <summary>Next to the queue's file.</summary>
    public static string DefaultPath(ToolsEnvironment environment) =>
        Path.Combine(Path.GetDirectoryName(ImportQueue.DefaultPath(environment))!, "folders-" + environment.Kind.ToString().ToLowerInvariant() + ".db");

    /// <summary>Whether this computer encodes, and the speech model: one setting for the whole app, read when a file is added.</summary>
    public Func<(bool ServerEncodes, string? SpeechModel)> Settings { get; init; } = () => (true, null);

    /// <summary>A failure nobody foresaw, for the app's reports.</summary>
    public Action<Exception>? Failed { get; init; }

    /// <summary>A pair changed; its id, or null for the list.</summary>
    public event Action<string?>? Changed;

    /// <summary>Tests: the app ends right here</summary>
    internal Action? BeforeAdding { get; set; }
    internal Action? AfterAdding { get; set; }

    /// <summary>Tests: a file is read whole</summary>
    internal Action<string>? Hashing { get; set; }

    // ---------------------------------------------------------------- What the page shows

    /// <summary>The folders alone, without counting their files.</summary>
    public IReadOnlyList<FolderPair> Chosen
    {
        get { lock (_gate) return _live.Select(live => live.Pair).ToList(); }
    }

    public IReadOnlyList<FolderPairView> Pairs()
    {
        var queue = _queue.Items.Where(i => i.PairId is not null && i.Phase != ItemPhase.Done).ToLookup(i => i.PairId!);
        lock (_gate) return _live.Select(live => View(live, queue[live.Pair.Id])).ToList();
    }

    private FolderPairView View(Live live, IEnumerable<QueueItem> queue)
    {
        int files = 0, uploaded = 0, waiting = 0, held = 0, comparing = 0, asked = 0, decide = 0, left = 0, failed = 0;
        var uploading = false;
        var failedIds = new HashSet<string>();
        var titles = new List<long>();
        foreach (var item in queue)
        {
            if (item.Phase == ItemPhase.Failed && failedIds.Add(item.Id)) failed++;
            uploading |= item.Phase == ItemPhase.Running;
        }
        foreach (var file in live.Files.Values)
        {
            // What is on the channel stays counted when the file is no longer here
            if (file.State is FolderFileState.OnChannel or FolderFileState.Changing) uploaded++;
            if (file.Gone) continue;
            files++;
            if (file.IsHeld) held++;
            if (file.IsAsked) asked++;
            if (file.AsksTitle) titles.Add(file.Number);
            if (file.IsCompared) comparing++;
            else if (file.AsksTitle) continue;
            else if (file.State is FolderFileState.Arriving or FolderFileState.New or FolderFileState.Queueing
                || (file.State == FolderFileState.Queued && !failedIds.Contains(file.QueueId ?? ""))) waiting++;
            else if (file.NeedsDecision) decide++;
            else if (file.State == FolderFileState.LeftOut) left++;
        }
        // A reading that stands still has no known end
        var progress = live.Progress is FolderProgress.Reading { Left: not null } reading && _time.GetElapsedTime(live.ProgressAt) > ReadingSpeed.Slice ? reading with { Left = null } : live.Progress;
        return new FolderPairView(live.Pair, live.Problem, live.Work, live.WorkIsFull, progress, NextOf(live), files, uploaded, waiting, failed, decide + asked, left, uploading, _run is not null) { Held = held, Comparing = comparing, Asked = asked, AskedTitles = titles };
    }

    /// <summary>The pair's files a filter wants, by path.</summary>
    public IReadOnlyList<FolderFile> Files(string pairId, Func<FolderFile, bool> which)
    {
        lock (_gate) return Find(pairId) is { } live ? live.Files.Values.Where(which).OrderBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase).Select(f => f.Copy()).ToList() : [];
    }

    /// <summary>The pair whose folder shares files with this one, and how.</summary>
    public (FolderPair Pair, FolderOverlap How)? Overlapping(string folder, string? except = null)
    {
        List<FolderPair> pairs;
        lock (_gate) pairs = _live.Where(l => l.Pair.Id != except).Select(l => l.Pair).ToList();
        foreach (var pair in pairs)
            if (FolderPaths.Compare(folder, pair.Folder, _source) is var how and not FolderOverlap.None) return (pair, how);
        return null;
    }

    private Live? Find(string? id) => _live.Find(l => l.Pair.Id == id);

    // ---------------------------------------------------------------- What a person does

    public FolderPair Add(ImportChannel channel, string folder, bool subfolders, FolderChoices choices, bool askTitles = true)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Overlapping(folder) is not null) throw new InvalidOperationException("The folder shares files with another pair's");
        var pair = new FolderPair { ChannelId = channel.Id, Channel = channel, Folder = folder, Subfolders = subfolders, Choices = choices, AskTitles = askTitles, CreatedAt = _time.GetUtcNow() };
        lock (_gate)
        {
            var live = new Live(pair);
            _live.Add(live);
            _store.SavePair(pair);
            Hold(live);
        }
        Tell(null);
        return pair;
    }

    /// <summary>
    /// Another channel starts the pair again from its first check. Another folder, or other choices, keep what is known about the
    /// files. What waits in the queue leaves it and comes back by the new rules; what is on a channel stays there.
    /// </summary>
    public async Task EditAsync(string id, ImportChannel channel, string folder, bool subfolders, FolderChoices choices, bool? askTitles = null)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Overlapping(folder, id) is not null) throw new InvalidOperationException("The folder shares files with another pair's");
        if (await StopCheckAsync(id).ConfigureAwait(false) is not { } live) return;
        lock (_gate)
        {
            live.Halted = false;
            var before = live.Pair;
            var otherChannel = before.ChannelId != channel.Id;
            var otherFolder = before.Folder != folder;
            live.Pair = before with
            {
                ChannelId = channel.Id, Channel = channel, Folder = folder, Subfolders = subfolders, Choices = choices, AskTitles = askTitles ?? before.AskTitles,
                BatchId = otherChannel ? null : before.BatchId,
                FirstCheckDone = before.FirstCheckDone && !otherChannel,
                FullCheckWanted = before.FullCheckWanted || otherFolder,
                ReadWhole = before.ReadWhole && !otherChannel,
                FirstCheckOpen = before.FirstCheckOpen && !otherChannel,
                ReadSoFar = otherChannel || otherFolder ? null : before.ReadSoFar,
                Result = otherChannel ? null : before.Result,
            };
            _store.SavePair(live.Pair);
            if (otherChannel || otherFolder)
            {
                live.ForgetChannel();
                live.ForgetHalfRead();
                live.Reread = default;
            }
            if (otherChannel || otherFolder || before.Choices != choices || before.Subfolders != subfolders)
            {
                var changed = new List<FolderFile>();
                var removed = new List<string>();
                TakeBack(live, changed, onlyWaiting: !otherChannel && !otherFolder);
                if (otherChannel)
                {
                    foreach (var file in live.Files.Values.ToList())
                    {
                        if (file.Gone) { live.Files.Remove(file.Path); removed.Add(file.Path); continue; }
                        if (file.QueueId is { } queued) Unlink(live, file, queued);
                        if (file.State != FolderFileState.Unusable) Restart(file, _time.GetUtcNow());
                        (file.ItemId, file.VideoId, file.Side, file.SideSend, file.Info, file.AllowDeleted, file.Found, file.LeftFrom) = (null, null, null, SideSend.None, null, false, FolderFound.None, null);
                        (file.Matched, file.MatchedSize, file.InDoubt, file.Checked, file.UploadAnyway) = (MatchedBy.None, 0, false, false, false);
                        (file.DateInfo, file.DateSent, file.DateWanted, file.DateTries) = (null, null, false, 0);
                        changed.Add(file);
                    }
                }
                _store.SaveFiles(live.Pair.Id, changed, removed);
            }
            live.Wanted = true;
            Clear(live);
        }
        Tell(id);
    }

    public async Task PauseAsync(string id)
    {
        // Its check can go on where it was: what it had found is kept
        if (await StopCheckAsync(id).ConfigureAwait(false) is not { } live) return;
        lock (_gate)
        {
            live.Halted = false;
            live.Pair = live.Pair with { Paused = true };
            _store.SavePair(live.Pair);
            Unwatch(live);
            Hold(live);
        }
        Tell(id);
    }

    public void Resume(string id) => Change(id, live =>
    {
        live.Pair = live.Pair with { Paused = false };
        _store.SavePair(live.Pair);
        // It may have been long: what the channel has is asked again
        live.ForgetChannel();
        live.Wanted = true;
        Clear(live);
    });

    /// <summary>Also tries again what had stopped the pair.</summary>
    public void CheckNow(string? id = null) => Each(id, live =>
    {
        live.Wanted = true;
        Clear(live);
    });

    public void FullRecheck(string? id = null) => Each(id, live =>
    {
        live.Pair = live.Pair with { FullCheckWanted = true, ReadWhole = true, FirstCheckOpen = false, ReadSoFar = null };
        _store.SavePair(live.Pair);
        live.ForgetChannel();
        live.Wanted = true;
        Clear(live);
    });

    /// <summary>The pair's files in the queue that are not finished.</summary>
    public int InQueue(string id) => _queue.Items.Count(i => i.PairId == id && i.Phase is not (ItemPhase.Done or ItemPhase.NoVideo));

    /// <param name="finishQueue">What is in the queue already is still uploaded; else it leaves the queue. Videos on the channel stay either way.</param>
    public async Task RemoveAsync(string id, bool finishQueue)
    {
        if (await StopCheckAsync(id).ConfigureAwait(false) is not { } live) return;
        lock (_gate)
        {
            live.Removed = true;
            live.ForgetHalfRead();
            Unwatch(live);
            _live.Remove(live);
            _store.RemovePair(id);
        }
        if (!finishQueue) _queue.RemoveAll(_queue.Items.Where(i => i.PairId == id && i.Phase != ItemPhase.Done).Select(i => i.Id).ToList());
        _queue.HoldPair(id, PairHold.None);
        Tell(null);
    }

    /// <summary>A person's answer for files that wait for one (or were left out before).</summary>
    /// <param name="upload">Upload it (again, or as a new video); false: leave it out</param>
    public void Decide(string id, IReadOnlyCollection<string> paths, bool upload) => Change(id, live =>
    {
        var changed = new List<FolderFile>();
        foreach (var path in paths)
        {
            if (!live.Files.TryGetValue(path, out var file) || file.Gone || !(file.NeedsDecision || file.State == FolderFileState.LeftOut || file.AsksTitle && !upload || upload && file.IsMatched)) continue;
            var from = file.State == FolderFileState.LeftOut ? file.LeftFrom ?? FolderFileState.TakenOut : file.State;
            if (upload)
            {
                // What is missing is asked again, by what lies next to the video now
                if (file.AskIsOld) file.Ask = null;
                // The file of today: a changed one has another content than the one that was uploaded
                if (from == FolderFileState.Changed) Forget(file);
                if (from is FolderFileState.Unclear or FolderFileState.OnChannel)
                {
                    // It looks like a video of the channel, and the person knows that it is another one
                    FoundNow(live, file, FolderFound.New);
                    (file.MayBe, file.LikeName, file.LikeSeconds) = (Likeness.None, null, null);
                    (file.UploadAnyway, file.Matched, file.MatchedSize, file.InDoubt) = (true, MatchedBy.None, 0, false);
                    if (file.QueueId is { } side)
                    {
                        Unlink(live, file, side);
                        _queue.RemoveAll([side]);
                    }
                    (file.DateInfo, file.DateSent, file.DateWanted, file.SideSend) = (null, null, false, SideSend.None);
                }
                // It may have waited for long, and be on the channel from elsewhere by now. About the others a person was asked with the channel's list at hand
                (file.AllowDeleted, file.Checked) = (from == FolderFileState.Deleted, from is not (FolderFileState.New or FolderFileState.TakenOut));
                (file.LeftAgain, file.Replaced) = (false, false);
                (file.State, file.LeftFrom, file.ItemId, file.VideoId, file.Side, file.Info, file.Tries) = (FolderFileState.New, null, null, null, null, null, 0);
            }
            else if (from == FolderFileState.Unclear && file is { State: FolderFileState.Unclear, VideoId: not null })
            {
                (file.State, file.Matched, file.MatchedSize, file.MayBe) = (FolderFileState.OnChannel, MatchedBy.Person, file.Size, Likeness.None);
                FoundNow(live, file, FolderFound.There);
            }
            else if (file.State != FolderFileState.LeftOut)
            {
                (file.State, file.LeftFrom, file.Replaced) = (FolderFileState.LeftOut, file.Replaced ? FolderFileState.New : from, false);
                // What it holds is looked at soon, so that another file in its place is told
                live.Wanted |= file.LeftFrom == FolderFileState.New;
            }
            changed.Add(file);
        }
        _store.SaveFiles(live.Pair.Id, changed, []);
        _store.SavePair(live.Pair);
        if (upload) live.Wanted = true;
    });

    /// <summary>What a check found a file to be, corrected by a person: the numbers of its result follow.</summary>
    private static void FoundNow(Live live, FolderFile file, FolderFound now)
    {
        if (file.Found == now || file.Found is not (FolderFound.Unclear or FolderFound.There)) return;
        if (live.Pair.Result is { } result)
        {
            FolderCount With(FolderCount count, FolderFound what) => what == now ? new(count.Files + 1, count.Bytes + file.Size)
                : what == file.Found ? new(Math.Max(0, count.Files - 1), Math.Max(0, count.Bytes - file.Size)) : count;
            live.Pair = live.Pair with
            {
                Result = result with
                {
                    New = With(result.New, FolderFound.New), There = With(result.There, FolderFound.There), Unclear = With(result.Unclear, FolderFound.Unclear),
                    ByLength = file.Matched == MatchedBy.NameLength ? With(result.ByLength, file.Found) : result.ByLength,
                },
            };
        }
        file.Found = now;
    }

    private void Change(string id, Action<Live> change) => Each(id, change);

    private void Each(string? id, Action<Live> change)
    {
        lock (_gate)
            foreach (var live in _live.Where(l => id is null ? !l.Pair.Paused : l.Pair.Id == id).ToList())
            {
                change(live);
                Hold(live);
            }
        Tell(id);
    }

    // ---------------------------------------------------------------- Running

    /// <summary>With the queue, for the account that is signed in.</summary>
    public void Start()
    {
        CancellationToken ct;
        lock (_gate)
        {
            if (_run is not null) return;
            _run = new CancellationTokenSource();
            ct = _run.Token;
            _siteKnown = false;
            foreach (var live in _live)
            {
                live.Wanted = true;
                live.ForgetChannel();
                Clear(live);
                Hold(live);
            }
        }
        if (Ticks) _loop = Task.Run(() => LoopAsync(ct));
        Tell(null);
    }

    /// <summary>Tests turn it off and call <see cref="TickAsync"/>.</summary>
    internal bool Ticks { get; init; } = true;

    /// <summary>Checks stop where they are; what they found is kept.</summary>
    public async Task<bool> StopAsync(TimeSpan? grace = null)
    {
        CancellationTokenSource? run;
        List<Task> tasks;
        lock (_gate)
        {
            (run, _run) = (_run, null);
            tasks = _live.Select(l => l.Running).Append(_loop).ToList();
            foreach (var live in _live)
            {
                live.Cancel?.Cancel();
                Unwatch(live);
            }
        }
        run?.Cancel();
        var ended = true;
        try { await Task.WhenAll(tasks).WaitAsync(grace ?? ImportQueue.StepStopGrace).ConfigureAwait(false); }
        catch (TimeoutException) { ended = false; }
        catch (Exception) { /* each told its own */ }
        SyncQueue();
        Tell(null);
        return ended;
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAsync().GetAwaiter().GetResult();
        _queue.Changed -= QueueChanged;
        lock (_gate)
        {
            foreach (var live in _live) live.ForgetHalfRead();
            _store.Dispose();
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Tick();
                await _wake.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                // Many files end at once: one look for all of them
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Failed?.Invoke(ex);
                await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private void Tell(string? id)
    {
        Changed?.Invoke(id);
        Wake();
    }

    /// <summary>Tests: what is due now runs to its end.</summary>
    internal async Task TickAsync()
    {
        Tick();
        List<Task> running;
        lock (_gate) running = _live.Select(l => l.Running).ToList();
        await Task.WhenAll(running).ConfigureAwait(false);
        SyncQueue();
    }

    private void Tick()
    {
        SyncQueue();
        lock (_gate)
        {
            if (_run is not { } run) return;
            var now = _time.GetUtcNow();
            foreach (var live in _live)
            {
                if (live.Pair.Paused || live.Halted || !live.Running.IsCompleted) continue;
                if (live.Problem != FolderProblem.None ? !Heals(live.Problem) || now < live.NextLook : NextOf(live) is { } next && now < next) continue;
                var cancel = live.Cancel = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                live.Work = FolderWork.Queued;
                live.WorkIsFull = !live.Pair.FirstCheckDone || live.Pair.FullCheckWanted;
                live.Progress = null;
                live.Running = Task.Run(() => RunAsync(live, cancel.Token));
            }
        }
    }

    /// <summary>These end without a person: the pair looks again by itself.</summary>
    public static bool Heals(FolderProblem problem) => problem is not (FolderProblem.ChannelGone or FolderProblem.NoPermission or FolderProblem.None);

    private DateTimeOffset? NextOf(Live live)
    {
        if (live.Pair.Paused) return null;
        if (live.Problem != FolderProblem.None) return Heals(live.Problem) ? live.NextLook : null;
        if (live.Wanted || live.NextCheck is not { } next) return DateTimeOffset.MinValue;
        var last = live.Pair.LastCheckAt ?? DateTimeOffset.MinValue;
        if (live.Stirred)
        {
            var soon = last + Longer(TimeSpan.FromSeconds(10), live.Took * 10);
            if (soon < next) next = soon;
        }
        long? since = null;
        foreach (var file in live.Files.Values)
            if (!file.Gone && !file.InDoubt && file.State is FolderFileState.Arriving or FolderFileState.Changing && (since is null || file.Since < since)) since = file.Since;
        if (since is { } from)
        {
            var still = DateTimeOffset.FromUnixTimeMilliseconds(from) + StandsStill;
            var early = last + live.Took * 2;
            if (still < early) still = early;
            if (still < next) next = still;
        }
        return next;
    }

    private static TimeSpan Longer(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private async Task RunAsync(Live live, CancellationToken ct)
    {
        var problem = FolderProblem.None;
        try
        {
            await _checks.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await KnowSiteAsync(live.Pair.ChannelId, ct).ConfigureAwait(false);
                await CheckAsync(live, ct).ConfigureAwait(false);
            }
            finally { _checks.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            problem = await ProblemOfAsync(live.Pair, ex, ct).ConfigureAwait(false) ?? FolderProblem.Unexpected;
            if (problem == FolderProblem.Unexpected) Failed?.Invoke(ex);
        }
        finally
        {
            lock (_gate)
            {
                live.Work = FolderWork.None;
                if (!live.Removed)
                {
                    if (problem == FolderProblem.None) Clear(live);
                    else Stop(live, problem);
                }
            }
            Tell(live.Pair.Id);
        }
    }

    /// <summary>Stops the pair's check and waits for its end.</summary>
    private async Task<Live?> StopCheckAsync(string id)
    {
        Live? live;
        Task running;
        lock (_gate)
        {
            live = Find(id);
            if (live is null) return null;
            live.Halted = true;
            live.Cancel?.Cancel();
            running = live.Running;
        }
        try { await running.ConfigureAwait(false); }
        catch (Exception) { }
        return live;
    }

    // ---------------------------------------------------------------- Problems

    private void Clear(Live live)
    {
        live.Problem = FolderProblem.None;
        live.NextLook = default;
        Hold(live);
    }

    private void Stop(Live live, FolderProblem problem)
    {
        live.Problem = problem;
        live.NextLook = _time.GetUtcNow() + (problem switch
        {
            FolderProblem.SignedOut or FolderProblem.SiteUnreachable => TimeSpan.FromMinutes(1),
            FolderProblem.ListIncomplete => TimeSpan.FromMinutes(2),
            FolderProblem.ServerOld or FolderProblem.Unexpected => TimeSpan.FromMinutes(15),
            _ => LookForFolderEvery,
        });
        live.Wanted = true;
        // The account's or the site's, not one pair's: asked again before anything more goes up
        if (problem is FolderProblem.SignedOut or FolderProblem.NoPermission or FolderProblem.ServerOld) _siteKnown = false;
        // Made anew for another channel, or once this one is back
        if (problem == FolderProblem.ChannelGone && live.Pair.BatchId is not null)
        {
            live.Pair = live.Pair with { BatchId = null };
            _store.SavePair(live.Pair);
        }
        Unwatch(live);
        Hold(live);
    }

    private void Hold(Live live) => _queue.HoldPair(live.Pair.Id,
        live.Problem is not (FolderProblem.None or FolderProblem.Unexpected or FolderProblem.SiteUnreachable or FolderProblem.ListIncomplete) || !_siteKnown ? PairHold.All
        : live.Pair.Paused || live.QueuedUnchecked ? PairHold.New : PairHold.None);

    /// <summary>
    /// A site that cannot list every video of a channel cannot say what a folder would bring twice, and an older one makes a deleted
    /// video again without a word: until it has answered, nothing of a pair goes up.
    /// </summary>
    private async Task KnowSiteAsync(string channelId, CancellationToken ct)
    {
        if (_siteKnown) return;
        await _api.ListChannelVideosAsync(channelId, null, 1, ct).ConfigureAwait(false);
        lock (_gate)
        {
            _siteKnown = true;
            foreach (var live in _live) Hold(live);
        }
    }

    private static readonly HashSet<string> ReadCodes = ["file_missing", "file_denied", "drive_gone", "share_lost", "share_not_found", "share_credentials"];

    /// <summary>What is wrong with the pair; null: the failure is not the pair's.</summary>
    private async Task<FolderProblem?> ProblemOfAsync(FolderPair pair, Exception error, CancellationToken ct)
    {
        if (error is FolderEmptyException) return FolderProblem.FolderEmpty;
        if (error is ListIncompleteException) return FolderProblem.ListIncomplete;
        if (error is ImportApiException api)
        {
            return api switch
            {
                { Status: 401 } => FolderProblem.SignedOut,
                { Status: 403 } => FolderProblem.NoPermission,
                { Code: "channel_not_found" } => FolderProblem.ChannelGone,
                { IsRouteMissing: true } => FolderProblem.ServerOld,
                { IsRetryable: true } => FolderProblem.SiteUnreachable,
                _ => null,
            };
        }
        if (error is not (IOException or UnauthorizedAccessException or TimeoutException or StepFailedException { Code: "file_missing" })) return null;
        if (error is not TimeoutException && !ReadCodes.Contains(ImportQueue.ErrorCode(error))) return null;
        return await LookAsync(pair, ct).ConfigureAwait(false);
    }

    /// <summary>Whether the folder can be read now; null: it can.</summary>
    private async Task<FolderProblem?> LookAsync(FolderPair pair, CancellationToken ct)
    {
        FolderProblem? Look()
        {
            FolderProblem? problem = null;
            foreach (var root in _source.Candidates(pair.Folder))
            {
                try
                {
                    if (!_source.Files.FolderExists(root)) throw new DirectoryNotFoundException();
                    _ = Directory.EnumerateFileSystemEntries(root).Any();
                    return null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    problem ??= _source.Classify(ex, root, _source.IsNetwork(root)).Code switch
                    {
                        "file_missing" => FolderProblem.FolderMissing,
                        "file_denied" => FolderProblem.FolderDenied,
                        "drive_gone" => FolderProblem.DriveGone,
                        _ => FolderProblem.ShareAway,
                    };
                }
            }
            return problem;
        }
        try { return await Task.Factory.StartNew(Look, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false); }
        catch (TimeoutException) { return FolderProblem.ShareAway; }
    }

    private async Task<bool> IsPairFailureAsync(QueueItem item, Exception error)
    {
        Live? live;
        lock (_gate) live = Find(item.PairId);
        if (live is null || await ProblemOfAsync(live.Pair, error, CancellationToken.None).ConfigureAwait(false) is not { } problem) return false;
        // The queue's own pauses are for a site that is busy
        if (problem == FolderProblem.SiteUnreachable) return false;
        lock (_gate)
        {
            if (live.Removed) return false;
            Stop(live, problem);
        }
        Tell(live.Pair.Id);
        return true;
    }

    // ---------------------------------------------------------------- The folder tells

    private void Watch(Live live)
    {
        lock (_gate)
        {
            if (live.Watcher is not null || live.Removed || live.Pair.Paused || _run is null || !WatchFolders) return;
            try
            {
                var watcher = new FileSystemWatcher(live.Pair.Folder)
                {
                    IncludeSubdirectories = live.Pair.Subfolders,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
                };
                void Stir()
                {
                    live.Stirred = true;
                    Wake();
                }
                watcher.Created += (_, _) => Stir();
                watcher.Changed += (_, _) => Stir();
                watcher.Deleted += (_, _) => Stir();
                watcher.Renamed += (_, _) => Stir();
                watcher.Error += (_, _) =>
                {
                    // It lost some: a check finds them, and it is made again then. Not on its own thread
                    Task.Run(() => { lock (_gate) if (live.Watcher == watcher) Unwatch(live); });
                    Stir();
                };
                watcher.EnableRaisingEvents = true;
                live.Watcher = watcher;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // The regular check covers it
            }
        }
    }

    internal bool WatchFolders { get; init; } = true;

    private static void Unwatch(Live live)
    {
        var watcher = live.Watcher;
        live.Watcher = null;
        if (watcher is not null) _ = Task.Run(watcher.Dispose);
    }

    // ---------------------------------------------------------------- The queue tells

    private void QueueChanged(string? id)
    {
        lock (_changedItems)
        {
            if (id is null) _allChanged = true;
            else _changedItems.Add(id);
        }
        Wake();
    }

    /// <summary>What became of the pairs' files in the queue.</summary>
    private void SyncQueue()
    {
        bool all;
        string[] ids;
        lock (_changedItems)
        {
            (all, ids) = (_allChanged, _changedItems.ToArray());
            _allChanged = false;
            _changedItems.Clear();
        }
        if (!all && ids.Length == 0) return;
        var leave = new List<string>();
        var told = new List<string>();
        lock (_gate)
        {
            foreach (var live in _live)
            {
                var changed = new List<FolderFile>();
                foreach (var id in all ? live.ByQueue.Keys.ToArray() : ids)
                {
                    if (live.ByQueue.TryGetValue(id, out var file) && Follow(live, file, id, leave)) changed.Add(file);
                }
                if (changed.Count == 0) continue;
                _store.SaveFiles(live.Pair.Id, changed, []);
                told.Add(live.Pair.Id);
            }
        }
        if (leave.Count > 0) _queue.RemoveAll(leave);
        foreach (var id in told) Changed?.Invoke(id);
    }

    private void Unlink(Live live, FolderFile file, string id)
    {
        live.ByQueue.Remove(id);
        file.QueueId = null;
        // The original date it was to bring is still to be sent
        if (!(_queue.Find(id) is { } item && DateIsThere(item))) (file.DateInfo, file.DateSent) = (null, null);
    }

    private bool Follow(Live live, FolderFile file, string id, List<string> leave)
    {
        // Between being written down and added, on the check's own thread
        if (file.State == FolderFileState.Queueing || file.SideSend == SideSend.Queueing) return false;
        if (_queue.Find(id) is not { } item)
        {
            Unlink(live, file, id);
            if (file.State == FolderFileState.Queued) file.State = FolderFileState.TakenOut;
            live.Wanted |= file.OwesCaptions;
            return true;
        }
        var isUp = IsUp(item);
        var failure = item.Phase == ItemPhase.Failed ? item.CurrentStep?.LastErrorCode : null;
        if (failure is "video_deleted" or "video_removed" or "video_gone")
        {
            Unlink(live, file, id);
            (file.State, file.Sha256, file.VideoId, file.ItemId) = (FolderFileState.Deleted, item.Sha256 ?? file.Sha256, item.VideoId ?? file.VideoId, item.ServerItemId ?? file.ItemId);
            leave.Add(id);
            return true;
        }
        var before = (file.State, file.QueueId, file.Sha256);
        if (item.Phase == ItemPhase.NoVideo || (failure == "not_video" && !isUp))
        {
            Unlink(live, file, id);
            (file.State, file.Reason) = (FolderFileState.Unusable, item.Phase == ItemPhase.NoVideo ? "no_video" : "not_video");
            return true;
        }
        if (isUp && file.State == FolderFileState.Queued)
        {
            (file.State, file.Sha256, file.Edges, file.ItemId, file.VideoId) = (FolderFileState.OnChannel, item.Sha256, item.FingerprintHash, item.ServerItemId, item.VideoId);
            // What was uploaded, should the file have changed since
            (file.Size, file.ModifiedMs, file.AllowDeleted, file.Tries) = (item.Video.Size, item.Video.LastModifiedMs, false, 0);
            (file.Matched, file.MatchedSize, file.UploadAnyway) = (MatchedBy.None, 0, false);
        }
        if (item.Phase == ItemPhase.Done)
        {
            Unlink(live, file, id);
            // A caption file whose language was told meanwhile follows its video now
            live.Wanted |= file.OwesCaptions;
        }
        // The file changed under the queue: a check says what became of it
        if (IsFileFailure(failure) && file.State == FolderFileState.Queued && file.Tries < FileTries) live.Wanted = true;
        return before != (file.State, file.QueueId, file.Sha256);
    }

    /// <summary>It was sent, by itself or with the upload's other parts; or there is none to send.</summary>
    private static bool DateIsThere(QueueItem item) => item.Steps.Find(s => s.Kind == (item.AlreadyImported ? ImportStepKind.ExistingDate : ImportStepKind.Attach)) is { Status: StepStatus.Done or StepStatus.Skipped };

    private static string? OriginalDate(ScannedVideo video) => video.Metadata.HasOriginalDate ? video.Metadata.PublishAt : null;

    private static bool IsUp(QueueItem item) => item.AlreadyImported || item.Steps.Find(s => s.Kind == ImportStepKind.Upload) is { Status: StepStatus.Done };

    private static bool IsFileFailure(string? code) => code is "file_missing" or "file_changed" or "file_writing" or "file_link" or "content_changed";

    /// <summary>At the start: a file that was written down and never reached the queue goes there again.</summary>
    private void Recover()
    {
        lock (_gate)
        {
            foreach (var live in _live)
            {
                var changed = new List<FolderFile>();
                foreach (var file in live.Files.Values.Where(f => f.State == FolderFileState.Queueing || f.SideSend == SideSend.Queueing))
                {
                    var added = file.QueueId is { } id && _queue.Find(id) is not null;
                    if (!added && file.QueueId is { } lost) Unlink(live, file, lost);
                    if (file.State == FolderFileState.Queueing) file.State = added ? FolderFileState.Queued : FolderFileState.New;
                    else if (added) file.SideSend = SideSend.None;
                    else SendSideAgain(file);
                    changed.Add(file);
                }
                _store.SaveFiles(live.Pair.Id, changed, []);
            }
        }
    }

    /// <summary>They were not sent after all: a full check that comes first has to find that too.</summary>
    private static void SendSideAgain(FolderFile file) => (file.Side, file.SideSend) = (null, SideSend.Wanted);

    /// <summary>What did not start yet (or everything unfinished) leaves the queue, to come back by a check.</summary>
    private void TakeBack(Live live, List<FolderFile> changed, bool onlyWaiting, Func<FolderFile, bool>? which = null)
    {
        var leave = new List<string>();
        foreach (var (id, file) in live.ByQueue.ToArray())
        {
            if (_queue.Find(id) is not { } item || which?.Invoke(file) == false) continue;
            // The captions of a video that is there are looked for in the folder as it was, and the choices are not about them
            var side = file.State == FolderFileState.OnChannel && item.AlreadyImported && item.Phase != ItemPhase.Done && !onlyWaiting;
            if (!side && (file.State != FolderFileState.Queued || (onlyWaiting && item.Started))) continue;
            Unlink(live, file, id);
            if (side) SendSideAgain(file);
            // It stood still already
            else file.State = FolderFileState.New;
            leave.Add(id);
            changed.Add(file);
        }
        if (leave.Count > 0) _queue.RemoveAll(leave);
    }

    /// <summary>What an earlier version of the app put in the queue without comparing it with all of the channel, and did not start.</summary>
    private void TakeUncheckedBack(Live live)
    {
        if (!live.QueuedUnchecked) return;
        var changed = new List<FolderFile>();
        TakeBack(live, changed, onlyWaiting: true, which: f => !f.Checked);
        // What is going up already goes on
        foreach (var file in live.Files.Values.Where(f => f is { State: FolderFileState.Queued, Checked: false }))
        {
            file.Checked = true;
            changed.Add(file);
        }
        live.QueuedUnchecked = false;
        _store.SaveFiles(live.Pair.Id, changed, []);
        Hold(live);
    }

    /// <summary>What was known of its content: it has another one now.</summary>
    private static void Forget(FolderFile file)
    {
        (file.Ask, file.Answer, file.Suggestion) = (null, null, null);
        (file.Sha256, file.Edges, file.Seconds, file.Matched, file.MatchedSize, file.InDoubt, file.Checked, file.UploadAnyway) = (null, null, null, MatchedBy.None, 0, false, false, false);
    }

    private static void Restart(FolderFile file, DateTimeOffset now) => (file.State, file.Since, file.Reason) = (FolderFileState.Arriving, now.ToUnixTimeMilliseconds(), null);
}
