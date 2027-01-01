using System.Collections.ObjectModel;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>Whose files the page shows and its buttons act on, a channel's, a source's or both together, and what of them is paused.</summary>
public sealed partial class QueueViewModel
{
    /// <summary>All channels, then those with files in the queue in the order of their first file, and those that are paused.</summary>
    public ObservableCollection<QueueChannel> QueueChannels { get; } = new();

    /// <summary>Everywhere, by hand, and each channel folder: of the chosen channel, when there is one.</summary>
    public ObservableCollection<QueueSource> QueueSources { get; } = new();

    /// <summary>The two boxes: once there is more than one channel, a channel folder, or something paused by itself.</summary>
    [ObservableProperty]
    private bool _hasQueueSources;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NothingShownText), nameof(ShowsEverything))]
    private QueueChannel? _queueChannel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NothingShownText), nameof(ShowsEverything))]
    private QueueSource? _queueSource;

    partial void OnQueueChannelChanged(QueueChannel? value) => ScopeChanged();
    partial void OnQueueSourceChanged(QueueSource? value) => ScopeChanged();

    private bool _readingScopes;

    private void ScopeChanged()
    {
        if (!_readingScopes) Show(OfChannel, From);
    }

    /// <summary>These files alone. A channel without files in the queue is shown as such, never everybody's in its place.</summary>
    /// <param name="channelId">Null: of all channels</param>
    /// <param name="source">Null: from everywhere; empty: added by hand; else a channel folder</param>
    public void Show(string? channelId, string? source)
    {
        BulkRetryStatus = "";
        ReadScopes(channelId, source);
        SyncQueue();
    }

    public void ShowChannel(string? id) => Show(id, From);

    /// <param name="pairId">Null: everything; empty: what was added by hand</param>
    public void ShowFrom(string? pairId) => Show(null, pairId);

    private string? OfChannel => QueueChannel?.ChannelId;
    private string? From => QueueSource?.PairId;
    private bool Narrowed => From is not null || OfChannel is not null;
    public bool ShowsEverything => QueueFilter == QueueGroup.All && !Narrowed;
    private bool IsFrom(QueueStatus status) => new QueueHold(OfChannel, From).Covers(status.ChannelId, status.PairId);

    // ------------------------------------------------------------ Pausing new uploads

    /// <summary>What is paused by itself, each with its Resume. Without the pause that the button in the bar ends.</summary>
    public ObservableCollection<QueuePause> Pauses { get; } = new();

    [ObservableProperty]
    private bool _hasPauses;

    private IReadOnlyList<FolderPair> _folders = [];
    private List<QueueHold> _paused = [];

    /// <summary>What is chosen. A folder is its own, whatever its channel: it has one pause.</summary>
    private QueueHold Scope => From is { Length: > 0 } folder ? new(null, folder) : new(OfChannel, From);

    /// <summary>The pause that everything chosen waits for, its own or a wider one: that is what Resume ends.</summary>
    private QueueHold? Covering => _paused.Where(h => (h.ChannelId is null || h.ChannelId == ChannelOf(Scope)) && (h.Source is null || h.Source == Scope.Source))
        .OrderBy(h => h == Scope ? 0 : h == QueueHold.Everything ? 2 : 1).Select(h => (QueueHold?)h).FirstOrDefault();

    private string? ChannelOf(QueueHold scope) => scope.ChannelId ?? (scope.IsFolder ? _folders.FirstOrDefault(p => p.Id == scope.Source)?.ChannelId : null);

    /// <summary>Some file could be of both.</summary>
    private bool Touches(QueueHold pause) => (ChannelOf(pause) is not { } channel || ChannelOf(Scope) is not { } chosen || channel == chosen)
        && (pause.Source is null || Scope.Source is null || pause.Source == Scope.Source);

    private void ReadPaused()
    {
        _paused = [];
        if (_workspace.Queue.NewPaused) _paused.Add(QueueHold.Everything);
        _paused.AddRange(_workspace.Queue.Holds.Select(h => h.Of));
        _paused.AddRange(_folders.Where(p => p.Paused).Select(p => new QueueHold(null, p.Id)));
    }

    /// <summary>One button: pauses what is chosen, and once that is paused resumes it.</summary>
    public string NewUploadsText => Covering is { } pause
        ? Narrowed ? Loc.Format("Queue_ResumeNewFor", NameOf(pause)) : Loc.Get("Import_ResumeNew")
        : Narrowed ? Loc.Format("Queue_PauseNewFor", ScopeName) : Loc.Get("Import_PauseNew");

    public string NewUploadsTip => Loc.Get((Covering ?? Scope).IsFolder
        ? Covering is null ? "Queue_PauseFolderTip" : "Queue_ResumeFolderTip"
        : Covering is null ? "Import_PauseNewTip" : "Import_ResumeNewTip");

    [RelayCommand]
    private Task ToggleNewUploadsAsync() => Covering is { } pause ? ResumeAsync(pause) : PauseAsync(Scope);

    /// <summary>Ends one of <see cref="Pauses"/>.</summary>
    public Task ResumeAsync(QueuePause pause) => ResumeAsync(pause.Hold);

    private Task PauseAsync(QueueHold hold)
    {
        var channel = hold.ChannelId is { } id ? _workspace.Queue.Items.LastOrDefault(i => i.ChannelId == id)?.Channel ?? _folders.FirstOrDefault(p => p.ChannelId == id)?.Channel : null;
        return hold.IsFolder ? _workspace.PauseFolderAsync(hold.Source!, pause: true) : Task.Run(() => _workspace.Queue.Hold(hold, channel));
    }

    private Task ResumeAsync(QueueHold hold) =>
        hold.IsFolder ? _workspace.PauseFolderAsync(hold.Source!, pause: false) : Task.Run(() => _workspace.Queue.Release(hold));

    // ------------------------------------------------------------ In words

    private Dictionary<string, string> _names = new();
    /// <summary>The names that no file, folder or pause has were asked for: what is still unknown stays so.</summary>
    private bool _namesAsked;

    /// <summary>What the buttons act on: the channel, the source, both, or the whole queue.</summary>
    public string ScopeName => NameOf(new QueueHold(OfChannel, From));
    public string ScopeCount
    {
        get
        {
            var count = Loc.Plural("Import_VideoCount", Shown.Files);
            return QueueFilter == QueueGroup.All ? count : Loc.Format("Queue_ScopeOnly_" + QueueFilter, count);
        }
    }

    private string NameOf(QueueHold scope)
    {
        var channel = scope.ChannelId is { } id ? NameOf(id) : null;
        if (scope.Source is null) return channel ?? Loc.Get("Queue_Whole");
        if (!scope.IsFolder) return channel is null ? Loc.Get("Import_FromHand") : Loc.Format("Queue_ScopeByHand", channel);
        return Loc.Format("Queue_FolderOf", channel ?? NameOf(ChannelOf(scope) ?? ""));
    }

    /// <summary>The name of the channel the files go to, which was settled when they were added: never the one chosen on a page now.</summary>
    private string NameOf(string channelId) => _names.GetValueOrDefault(channelId) ?? Loc.Get("Queue_NoName");

    private string RowSource(QueueItem item) =>
        _names.ContainsKey(item.ChannelId) || (_namesAsked && item.ChannelId is { Length: > 0 }) ? Loc.Format(item.PairId is null ? "Queue_RowByHand" : "Queue_RowFolder", NameOf(item.ChannelId)) : "";

    /// <summary>Why a file waits for somebody's Resume; null: as the row says by itself.</summary>
    private string? HeldReason(QueueItem item) => item.Phase != ItemPhase.Held ? null : item.HeldBy switch
    {
        { Source: not null } => Loc.Get("Queue_HeldByHand"),
        { ChannelId: not null } => Loc.Get("Queue_HeldChannel"),
        null when _paused.Contains(new(null, item.PairId)) => Loc.Get("Queue_HeldFolder"),
        null => null,
        _ => Loc.Get("ImportPhase_Held"),
    };

    /// <summary>Files an older app added have only their channel's id: its name is asked once.</summary>
    private async Task NameChannelsAsync()
    {
        var unnamed = _workspace.Queue.Items.Select(item => item.ChannelId).Concat(_workspace.Queue.Holds.Select(h => h.ChannelId)).OfType<string>()
            .Where(id => id.Length > 0 && !_names.ContainsKey(id)).Distinct().ToArray();
        foreach (var id in unnamed)
        {
            try
            {
                if (await _workspace.Api.GetChannelNameAsync(id) is { Length: > 0 } name) _workspace.ChannelNames.Learn(id, name);
            }
            catch (Exception ex) when (ex is ImportApiException or ArgumentException)
            {
                // Asked again at the next visit. One that is gone says nothing about the others; without an answer they have none either
                if (ex is ImportApiException { Status: 0 or 401 or >= 500 }) break;
            }
        }
        _namesAsked = true;
        if (unnamed.Length > 0 && _attached && !_disposed) SyncQueue();
    }

    // ------------------------------------------------------------ The boxes

    /// <summary>Files of each channel from each source, and how many of them wait for a Resume.</summary>
    private readonly Dictionary<(string Channel, string Source), (int Files, int Held)> _scopes = new();

    private void CountScope(QueueStatus status, int direction)
    {
        var key = (status.ChannelId, status.PairId ?? QueueHold.ByHand);
        var (files, held) = _scopes.GetValueOrDefault(key);
        _scopes[key] = (files + direction, held + (status.Phase == ItemPhase.Held ? direction : 0));
    }

    /// <summary>What the folders are now; false: nothing about them that shows here changed.</summary>
    private bool ReadFolders()
    {
        var folders = _workspace.QueueFolders;
        if (folders.Select(Seen).SequenceEqual(_folders.Select(Seen))) return false;
        _folders = folders;
        return true;

        static (string, string, string, bool, string?) Seen(FolderPair p) => (p.Id, p.ChannelId, p.Folder, p.Paused, p.Channel?.LocalizedName);
    }

    /// <summary>The boxes with their numbers, the choice in them, and what is paused.</summary>
    /// <returns>Something else is chosen now: what was asked for is not there</returns>
    private bool ReadScopes(string? channel, string? source)
    {
        if (_readingScopes) return false;
        _readingScopes = true;
        try
        {
            var before = (OfChannel, From);
            // A folder that is gone, or one of another channel than the chosen one
            if (source is { Length: > 0 } && _folders.FirstOrDefault(p => p.Id == source) is var folder && (folder is null || (channel is not null && folder.ChannelId != channel))) source = null;
            // The next files that are added are seen
            if (_queueStatuses.Count == 0) channel = source = null;

            var present = _scopes.Where(s => s.Value.Files > 0).ToList();
            (int Files, int Held) Sum(QueueHold of) => present.Where(s => of.Covers(s.Key.Channel, s.Key.Source)).Aggregate((Files: 0, Held: 0), (sum, s) => (sum.Files + s.Value.Files, sum.Held + s.Value.Held));
            string Detail(QueueHold of, QueueHold? paused = null) => Loc.Plural("Import_VideoCount", Sum(of).Files) + (_paused.Contains(paused ?? of) ? Loc.Get("Queue_AndPaused") : "");

            var channels = new string?[] { null }.Concat(present.Select(s => s.Key.Channel)).Concat(_paused.Select(h => h.ChannelId)).Append(channel).Distinct().ToList();
            Follow(QueueChannels, channels, c => c.ChannelId, id => new QueueChannel(id), c =>
            {
                c.Name = c.ChannelId is { } id ? NameOf(id) : Loc.Get("Queue_AllChannels");
                c.Detail = Detail(new(c.ChannelId, null));
            }, () => QueueChannel = QueueChannels.First(c => c.ChannelId == channel));

            var folders = _folders.Where(p => channel is null || p.ChannelId == channel).ToList();
            Follow(QueueSources, [null, QueueHold.ByHand, .. folders.Select(p => p.Id)], s => s.PairId, id => new QueueSource(id, folders.FirstOrDefault(p => p.Id == id)?.Folder ?? ""), s =>
            {
                s.Name = s.PairId is null ? Loc.Get("Queue_Everywhere") : NameOf(new QueueHold(null, s.PairId));
                s.Detail = Detail(new(channel, s.PairId), s.PairId is { Length: > 0 } ? new(null, s.PairId) : null);
            }, () => QueueSource = QueueSources.First(s => s.PairId == source));

            HasQueueSources = QueueChannels.Count > 2 || _folders.Count > 0 || Narrowed || _paused.Any(h => h != QueueHold.Everything);

            // With an empty queue there is no bar, and a pause must always have its way out
            var inBar = _queueStatuses.Count == 0 ? null : Covering;
            Follow(Pauses, _paused.Where(h => h != inBar && Touches(h)).ToList(), p => p.Hold, hold => new QueuePause(hold, _folders.FirstOrDefault(f => hold.IsFolder && f.Id == hold.Source)?.Folder ?? ""), p =>
            {
                p.Name = NameOf(p.Hold);
                p.Waiting = Loc.Plural("Queue_PausedWaiting", Sum(p.Hold).Held);
            });
            HasPauses = Pauses.Count > 0;
            return before != (OfChannel, From);
        }
        finally
        {
            _readingScopes = false;
        }
    }

    /// <summary>The entries that stay are the same ones, so a box that is open, a choice and the keyboard stay where they are.</summary>
    /// <param name="choose">Once the new ones are in and before the others leave: the chosen one is always in the list</param>
    private static void Follow<T, TKey>(ObservableCollection<T> list, IReadOnlyList<TKey> keys, Func<T, TKey> keyOf, Func<TKey, T> make, Action<T> write, Action? choose = null)
    {
        for (var i = 0; i < keys.Count; i++)
        {
            if (list.Any(entry => Equals(keyOf(entry), keys[i]))) continue;
            var entry = make(keys[i]);
            write(entry);
            // After the one it follows; an order that changed meanwhile is no reason to move what somebody looks at
            var before = i == 0 ? -1 : list.ToList().FindIndex(other => Equals(keyOf(other), keys[i - 1]));
            list.Insert(before + 1, entry);
        }
        foreach (var entry in list) write(entry);
        choose?.Invoke();
        for (var i = list.Count - 1; i >= 0; i--)
            if (!keys.Contains(keyOf(list[i]))) list.RemoveAt(i);
    }
}
