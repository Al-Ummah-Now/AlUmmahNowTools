using System.Collections.ObjectModel;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>
/// The Queue page (wiki TOOLS-ADMIN TA-11): every file on its way to a channel, sent from the Import page or found in a channel
/// folder, and what can be done with them. The queue itself (<see cref="ImportQueue"/>) goes on whatever page is open.
/// </summary>
public sealed partial class QueueViewModel : ObservableObject, IKeptPage, IDisposable
{
    private readonly ShellState _shell;
    private readonly ImportWorkspace _workspace;
    internal ImportQueueLogs Logs { get; }
    private readonly DispatcherQueue? _dispatcher;
    private readonly Dictionary<string, string> _channelNames = new();
    private bool _attached;
    private bool _disposed;

    public QueueViewModel() : this(ShellState.Current, ImportWorkspace.Current,
        App.Current?.MainWindow?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread())
    {
    }

    internal QueueViewModel(ShellState shell, ImportWorkspace workspace, DispatcherQueue? dispatcher)
    {
        (_shell, _workspace, _dispatcher) = (shell, workspace, dispatcher);
        Choices = new AppChoices(shell, workspace);
        QueueRows = new VirtualQueueRows(CreateQueueRow);
        Logs = new ImportQueueLogs(_workspace.Queue, _workspace.Api);
        foreach (var c in DemoImport.Channels.Where(_ => _workspace.IsDemo)) _channelNames[c.Id] = c.LocalizedName;
        Attach();
    }

    /// <summary>How much runs at once: made in Settings.</summary>
    public AppChoices Choices { get; private set; }

    /// <summary>The rows of the queue that <see cref="QueueFilter"/> shows.</summary>
    public VirtualQueueRows QueueRows { get; }

    /// <summary>Which files of the queue are shown. Select all and the buttons for many files act on these alone.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NothingShownText), nameof(ShowsEverything), nameof(OnlyNeedsYou), nameof(NeedsYouButtonText), nameof(ShowNeedsYouButton))]
    private QueueGroup _queueFilter;

    partial void OnQueueFilterChanged(QueueGroup value)
    {
        BulkRetryStatus = "";
        SyncQueue();
    }

    /// <summary>Where the files come from: all, by hand, and each channel folder. Only offered once there is a channel folder.</summary>
    public ObservableCollection<QueueSource> QueueSources { get; } = new();

    [ObservableProperty]
    private bool _hasQueueSources;

    /// <summary>Whose files the queue shows and counts, and its buttons act on; null: everybody's.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NothingShownText), nameof(ShowsEverything))]
    private QueueSource? _queueSource;

    partial void OnQueueSourceChanged(QueueSource? value)
    {
        BulkRetryStatus = "";
        SyncQueue();
    }

    /// <summary>The channels with files in the queue, all of them first.</summary>
    public ObservableCollection<QueueChannel> QueueChannels { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NothingShownText), nameof(ShowsEverything))]
    private QueueChannel? _queueChannel;

    partial void OnQueueChannelChanged(QueueChannel? value)
    {
        BulkRetryStatus = "";
        SyncQueue();
    }

    /// <summary>What is paused by itself, each with its Resume.</summary>
    public ObservableCollection<QueuePause> Pauses { get; } = new();

    [ObservableProperty]
    private bool _hasPauses;

    private IReadOnlyList<QueueHold> Holds => _workspace.IsDemo && DemoQueue.On ? DemoQueue.Holds : [];
    /// <summary>The pause that what is chosen waits for, its own or a wider one: that is what Resume ends.</summary>
    private QueueHold? Covering => !Narrowed ? null : Holds.Where(h => (h.ChannelId is null || h.ChannelId == OfChannel || (From is { Length: > 0 } && h.Source == From)) && (h.Source is null || h.Source == From)).Select(h => (QueueHold?)h).FirstOrDefault();
    private string? OfChannel => QueueChannel?.ChannelId;
    private string? From => QueueSource?.PairId;
    private bool Narrowed => From is not null || OfChannel is not null;
    public bool ShowsEverything => QueueFilter == QueueGroup.All && !Narrowed;
    private bool IsFrom(QueueStatus status) => (From is not { } from || (status.PairId ?? "") == from) && (OfChannel is not { } channel || status.ChannelId == channel);

    /// <summary>What the buttons act on: the channel, the source, both, or the whole queue.</summary>
    public string ScopeName => ScopeOf(new(OfChannel, From));
    public string ScopeCount => Loc.Plural("Import_VideoCount", Shown.Files);

    private string ScopeOf(QueueHold scope)
    {
        var channel = scope.ChannelId is { } id ? NameOf(id) : null;
        if (scope.Source is null) return channel ?? Loc.Get("Queue_Whole");
        if (scope.Source.Length == 0) return channel is null ? Loc.Get("Import_FromHand") : Loc.Format("Queue_ScopeByHand", channel);
        return Loc.Format("Queue_FolderOf", channel ?? NameOf(Pairs().First(p => p.Id == scope.Source).ChannelId));
    }

    private string NameOf(string channelId) => _workspace.Queue.Items.LastOrDefault(i => i.ChannelId == channelId)?.Channel?.LocalizedName ?? _channelNames.GetValueOrDefault(channelId) ?? Loc.Get("Queue_NoName");

    private IReadOnlyList<FolderPair> Pairs() => _workspace.IsDemo ? DemoFolders.QueuePairs : _workspace.Folders?.Pairs().Select(p => p.Pair).ToList() ?? [];

    private bool _readingScopes;

    /// <summary>The two boxes with their counts, and what is paused.</summary>
    private void ReadScopes()
    {
        if (_readingScopes || _queueStatuses.Count == 0) return;
        _readingScopes = true;
        var all = _queueStatuses.Values;
        string Detail(int count, bool paused) => Loc.Plural("Import_VideoCount", count) + (paused ? Loc.Get("Queue_AndPaused") : "");
        var (channel, from) = (OfChannel, From);
        var channels = new List<QueueChannel> { new(null, Loc.Get("Queue_AllChannels"), Detail(all.Count, false)) };
        channels.AddRange(all.Select(s => s.ChannelId).Distinct().Select(id => new QueueChannel(id, NameOf(id), Detail(all.Count(s => s.ChannelId == id), Holds.Contains(new(id, null))))));
        if (!channels.SequenceEqual(QueueChannels))
        {
            QueueChannels.Clear();
            foreach (var entry in channels) QueueChannels.Add(entry);
            QueueChannel = QueueChannels.FirstOrDefault(c => c.ChannelId == channel) ?? QueueChannels[0];
            channel = OfChannel;
        }
        var own = all.Where(s => channel is null || s.ChannelId == channel).ToList();
        var pairs = Pairs().Where(p => channel is null || p.ChannelId == channel).ToList();
        var sources = new List<QueueSource> { new(null, Loc.Get("Queue_Everywhere"), "", Detail(own.Count, false)), new("", Loc.Get("Import_FromHand"), "", Detail(own.Count(s => s.PairId is null), Holds.Contains(new(channel, "")))) };
        sources.AddRange(pairs.Select(p => new QueueSource(p.Id, Loc.Format("Queue_FolderOf", p.Channel?.LocalizedName ?? NameOf(p.ChannelId)), p.Folder, Detail(own.Count(s => s.PairId == p.Id), Holds.Any(h => h.Source == p.Id)))));
        if (!sources.SequenceEqual(QueueSources))
        {
            QueueSources.Clear();
            foreach (var entry in sources) QueueSources.Add(entry);
            ShowFrom(from);
        }
        HasQueueSources = channels.Count > 2 || sources.Count > 2;
        var pauses = Holds.Select(h => new QueuePause(h, ScopeOf(h), Pairs().FirstOrDefault(p => p.Id == h.Source)?.Folder ?? "",
            Loc.Plural("Queue_PausedWaiting", all.Count(s => s.Phase == ItemPhase.Held && h.Covers(s.ChannelId, s.PairId))))).ToList();
        if (!pauses.SequenceEqual(Pauses))
        {
            Pauses.Clear();
            foreach (var pause in pauses) Pauses.Add(pause);
        }
        HasPauses = Pauses.Count > 0 && !Narrowed;
        _readingScopes = false;
    }

    public void ShowChannel(string? id) => QueueChannel = QueueChannels.FirstOrDefault(c => c.ChannelId == id) ?? QueueChannels.FirstOrDefault();

    public string PauseText => Loc.Format("Queue_Pause", Shown.Pausable);
    public string ResumeText => Loc.Format("Queue_Resume", Shown.Count(ItemPhase.Paused));
    public string RecheckText => Loc.Format("Queue_Recheck", Shown.Count(ItemPhase.ServerWorking));
    public string ClearText => Loc.Format("Queue_Clear", Shown.Clearable);
    public string SelectText => Loc.Format("Queue_Select", Shown.Files);

    internal void ReadSources()
    {
        if (DemoQueue.On) return;
        var pairs = _workspace.IsDemo ? DemoFolders.QueuePairs : _workspace.Folders?.Pairs().Select(p => p.Pair).ToList() ?? [];
        var sources = pairs.Count == 0 ? [] : new List<QueueSource> { new(null, Loc.Get("Import_FromAll"), ""), new("", Loc.Get("Import_FromHand"), "") };
        sources.AddRange(pairs.Select(p => new QueueSource(p.Id, p.Channel?.LocalizedName ?? "", p.Folder)));
        foreach (var pair in pairs)
            if (pair.Channel is { } channel) _channelNames[pair.ChannelId] = channel.LocalizedName;
        if (sources.SequenceEqual(QueueSources)) return;
        var from = From;
        QueueSources.Clear();
        foreach (var source in sources) QueueSources.Add(source);
        HasQueueSources = sources.Count > 0;
        ShowFrom(from);
    }

    /// <param name="pairId">Null: everything; empty: what was added by hand</param>
    public void ShowFrom(string? pairId) => QueueSource = QueueSources.FirstOrDefault(s => s.PairId == pairId) ?? QueueSources.FirstOrDefault();

    public string NeedsYouText => Loc.Format("Import_FilterNeedsYou", _groups[QueueGroup.NeedsYou].Files);

    public string NeedsYouTip => Loc.Get("Import_NeedsYouTip");
    public bool HasNeedsYou => _groups[QueueGroup.NeedsYou].Files > 0;
    public bool OnlyNeedsYou => QueueFilter == QueueGroup.NeedsYou;

    /// <summary>In the bar, on screen wherever the page is: how many stopped, and one press to list those alone or all again.</summary>
    public bool ShowNeedsYouButton => HasNeedsYou || OnlyNeedsYou;
    public string NeedsYouButtonText => OnlyNeedsYou ? Loc.Get("Import_ShowWholeQueue") : NeedsYouText;

    /// <summary>Said in place of the rows when the filter has none.</summary>
    public string NothingShownText => QueueFilter == QueueGroup.All ? From is null ? "" : Loc.Get(From.Length == 0 ? "Import_FromHandNone" : "Import_FromNone") : Loc.Get("Import_FilterNone_" + QueueFilter);

    [ObservableProperty]
    private bool _nothingShown;

    private bool IsShown(string id) => _queueStatuses.TryGetValue(id, out var status) && IsShown(status);
    private bool IsShown(QueueStatus status) => IsFrom(status) && (QueueFilter == QueueGroup.All || status.Group == QueueFilter);

    /// <summary>Null: every file of the queue.</summary>
    private HashSet<string>? ShownIds() => ShowsEverything ? null
        : _queueStatuses.Where(entry => IsShown(entry.Value)).Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>How the files that are shown stand.</summary>
    private QueueTotals Shown => _groups[QueueFilter];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQueue))]
    private int _queueCount;

    public bool HasQueue => QueueCount > 0;

    [ObservableProperty]
    private string _queueSummary = "";

    /// <summary>A file can be paused: Pause all is offered.</summary>
    [ObservableProperty]
    private bool _canPauseAll;

    /// <summary>A file is paused: Resume all is offered (with Pause all when others still run).</summary>
    [ObservableProperty]
    private bool _canResumeAll;

    [ObservableProperty]
    private bool _canRecheckAll;

    /// <summary>Pause new uploads is on: files that started finish, the rest wait for Resume uploads.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewUploadsText), nameof(NewUploadsTip))]
    private bool _newPaused;

    /// <summary>One button: Pause new uploads, and Resume uploads once it is on.</summary>
    public string NewUploadsText => Covering is { } hold ? Loc.Format("Queue_ResumeNewFor", ScopeOf(hold))
        : Narrowed && !NewPaused ? Loc.Format("Queue_PauseNewFor", ScopeName) : Loc.Get(NewPaused ? "Import_ResumeNew" : "Import_PauseNew");

    public string NewUploadsTip => Loc.Get(NewPaused ? "Import_ResumeNewTip" : "Import_PauseNewTip");

    [ObservableProperty]
    private bool _hasFinished;

    [RelayCommand]
    private Task PauseAllAsync() => RunOnShown(only => _workspace.Queue.PauseAll(only));

    [RelayCommand]
    private Task ResumeAllAsync() => RunOnShown(only => _workspace.Queue.ResumeAll(only));

    [RelayCommand]
    private Task ToggleNewUploadsAsync()
    {
        var queue = _workspace.Queue;
        return Task.Run(() =>
        {
            if (queue.NewPaused) queue.ResumeNew();
            else queue.PauseNew();
        });
    }

    [RelayCommand]
    private Task RecheckAllAsync() => RunOnShown(only => _workspace.Queue.RecheckAll(only));

    private Task RunOnShown(Action<HashSet<string>?> act)
    {
        var shown = ShownIds();
        return Task.Run(() => act(shown));
    }

    [RelayCommand]
    private async Task ClearFinishedAsync()
    {
        // A chosen folder's alone, as every other button
        var only = !Narrowed ? null : _queueStatuses.Where(entry => entry.Value.Clearable && IsFrom(entry.Value)).Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        await Task.Run(() => _workspace.Queue.ClearDone(only));
    }

    public void Pause(QueueRow row) => _workspace.Queue.Pause(row.Id);
    public void Resume(QueueRow row) => _workspace.Queue.Resume(row.Id);
    public void Recheck(QueueRow row) => _workspace.Queue.Recheck(row.Id);
    public void Retry(QueueRow row) => _workspace.Queue.Retry(row.Id);
    public void LeaveToServer(QueueRow row) => _workspace.Queue.SetServerEncodes(true, row.Id);
    public void Remove(QueueRow row) => _workspace.Queue.Remove(row.Id);

    private readonly HashSet<string> _selectedQueueIds = new(StringComparer.Ordinal);

    public bool HasQueueSelection => _selectedQueueIds.Count > 0;
    public string QueueSelectionText => Loc.Plural("Import_QueueSelected", _selectedQueueIds.Count);
    public string RetryAllFailedText => Loc.Format("Import_RetryAllFailed", Shown.RetryableFailures);
    public bool CanRetrySelected => !IsSubmittingRetries && _selectedQueueIds.Any(id => _queueStatuses.GetValueOrDefault(id).Retryable);
    public bool CanRetryAllFailed => !IsSubmittingRetries && Shown.RetryableFailures > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRetrySelected), nameof(CanRetryAllFailed))]
    private bool _isSubmittingRetries;

    [ObservableProperty]
    private string _bulkRetryStatus = "";

    [RelayCommand]
    private void SelectQueue() => SetQueueSelection(_queueStatuses.Where(entry => IsShown(entry.Value)).Select(entry => entry.Key), true);

    [RelayCommand]
    private void ClearQueueSelection() => SetQueueSelection(_selectedQueueIds.ToArray(), false);

    private void SetQueueSelection(IEnumerable<string> ids, bool selected)
    {
        foreach (var id in ids)
        {
            if (selected) _selectedQueueIds.Add(id);
            else _selectedQueueIds.Remove(id);
            if (QueueRows.Realized(id) is { } row) row.IsSelected = selected;
        }
        OnPropertyChanged(nameof(HasQueueSelection));
        OnPropertyChanged(nameof(QueueSelectionText));
        OnPropertyChanged(nameof(CanRetrySelected));
    }

    private void QueueRowSelected(string id, bool selected)
    {
        if (selected && !IsShown(id)) return;
        if (selected ? _selectedQueueIds.Add(id) : _selectedQueueIds.Remove(id))
        {
            OnPropertyChanged(nameof(HasQueueSelection));
            OnPropertyChanged(nameof(QueueSelectionText));
            OnPropertyChanged(nameof(CanRetrySelected));
        }
    }

    [RelayCommand]
    private Task RetrySelectedAsync() => CanRetrySelected ? SubmitRetriesAsync(_selectedQueueIds.ToArray()) : Task.CompletedTask;

    public bool HasThumbnailsToResend => Shown.Thumbnails > 0;
    public string ResendThumbnailsText => Loc.Format("Import_ResendThumbnails", Shown.Thumbnails);

    /// <summary>Only the pictures an older app sent with their bars; nothing else of their files is sent again.</summary>
    [RelayCommand]
    private Task ResendThumbnailsAsync()
    {
        var pictures = ShowsEverything ? null : _queueStatuses.Where(entry => entry.Value.Thumbnail && IsShown(entry.Value)).Select(entry => entry.Key).ToArray();
        return Task.Run(() => _workspace.Queue.ResendThumbnails(pictures));
    }

    public void ResendThumbnail(QueueRow row) => _workspace.Queue.ResendThumbnails([row.Id]);

    [RelayCommand]
    private Task RetryAllFailedAsync() => !CanRetryAllFailed ? Task.CompletedTask
        : SubmitRetriesAsync(ShowsEverything ? null : _queueStatuses.Where(entry => entry.Value.Failed && IsShown(entry.Value)).Select(entry => entry.Key).ToArray());

    private async Task SubmitRetriesAsync(string[]? selected)
    {
        IsSubmittingRetries = true;
        var skipped = selected?.Count(id => !_queueStatuses.GetValueOrDefault(id).Retryable) ?? _groups[QueueGroup.All].BlockedFailures;
        var retrying = selected is null ? _groups[QueueGroup.All].RetryableFailures : selected.Length - skipped;
        BulkRetryStatus = RetryStatus("Import_BulkRetrying", retrying, skipped);
        try
        {
            var result = await Task.Run(() => _workspace.Queue.RetryMany(selected));
            BulkRetryStatus = RetryStatus("Import_BulkRetryQueued", result.Queued, result.Skipped);
        }
        finally
        {
            IsSubmittingRetries = false;
        }
    }

    internal static string RetryStatus(string key, int count, int skipped)
    {
        var status = Loc.Plural(key, count);
        if (skipped > 0) status = Loc.Format("Import_BulkRetryWithSkipped", status, Loc.Plural("Import_BulkRetrySkipped", skipped));
        return Loc.RightToLeftLine(status);
    }

    /// <summary>The confirmation and its snapshot of files. Work added after the confirmation stays in the queue.</summary>
    public (ConfirmRequest Request, IReadOnlyList<string> Files) RemoveAllRequest(bool selectedOnly = false)
    {
        var items = _workspace.Queue.Items.Where(item => !selectedOnly || _selectedQueueIds.Contains(item.Id)).ToList();
        var uploads = items.Count(i => i.UploadUnfinished);
        var stays = Loc.Get("Import_RemoveAllBody");
        var title = Loc.Plural("Import_RemoveAllTitle", items.Count);
        var confirm = Loc.Plural("Queue_RemoveConfirm", items.Count);
        // Whose they are, each channel with its number
        var whose = items.GroupBy(i => (i.ChannelId, Source: From is null ? null : i.PairId ?? "")).Select(g => Loc.Format("Queue_RemoveWhose", ScopeOf(new(g.Key.ChannelId, g.Key.Source)), g.Count()));
        return (new ConfirmRequest(title, [.. whose, stays, .. uploads == 0 ? Array.Empty<string>() : [Loc.Plural("Import_RemoveAllUploads", uploads)]], confirm),
            items.Select(i => i.Id).ToList());
    }

    /// <summary>Removes these files (after the dialog).</summary>
    public async Task RemoveAllAsync(IReadOnlyCollection<string> files)
    {
        await Task.Run(() => _workspace.Queue.RemoveAll(files));
        SetQueueSelection(files, false);
    }

    /// <summary>Now, not once the page has followed.</summary>
    public bool QueueIsEmpty => _workspace.Queue.Count == 0;

    private readonly object _queueChanges = new();
    private readonly HashSet<string> _changedIds = new();
    private bool _rebuildQueue;
    private bool _syncScheduled;

    private void OnQueueChanged(string? id)
    {
        if (_dispatcher is null)
        {
            if (_attached && !_disposed) SyncQueue(id is null ? null : [id]);
            return;
        }

        lock (_queueChanges)
        {
            if (id is null)
            {
                _rebuildQueue = true;
                _changedIds.Clear();
            }
            else if (!_rebuildQueue) _changedIds.Add(id);
            if (_syncScheduled) return;
            _syncScheduled = true;
        }

        _ = DispatchQueueChangesAsync();
    }

    private async Task DispatchQueueChangesAsync()
    {
        await Task.Delay(100).ConfigureAwait(false);
        if (_dispatcher!.TryEnqueue(DispatcherQueuePriority.Low, ApplyQueueChanges)) return;
        lock (_queueChanges) _syncScheduled = false;
    }

    private void ApplyQueueChanges()
    {
        string[]? ids;
        lock (_queueChanges)
        {
            ids = _rebuildQueue ? null : _changedIds.ToArray();
            _changedIds.Clear();
            _rebuildQueue = _syncScheduled = false;
        }
        if (_attached && !_disposed) SyncQueue(ids);
    }

    private QueueRow CreateQueueRow(QueueItem item)
    {
        var row = new QueueRow(item.Id, item.Video.FileName, BulkImportViewModel.TitleFor(item.Video.Metadata))
        {
            IsSelected = _selectedQueueIds.Contains(item.Id),
            SelectionChanged = QueueRowSelected,
        };
        UpdateQueueRow(item, row);
        return row;
    }

    private void UpdateQueueRow(QueueItem item, QueueRow row)
    {
        var recentLog = item.Phase is ItemPhase.Failed or ItemPhase.RetryWaiting ? _workspace.Queue.RecentLog(item.Id).Lines : [];
        row.Update(item, ChannelName(item), recentLog);
        if (row.HasChannel) row.Channel = Loc.Format(item.PairId is null ? "Queue_RowByHand" : "Queue_RowFolder", row.Channel);
        if (item.Phase == ItemPhase.Held && Holds.FirstOrDefault(h => h.Covers(item.ChannelId, item.PairId)) is { ChannelId: not null } hold)
            row.Status = Loc.Get(hold.Source is null ? "Queue_HeldChannel" : "Queue_HeldFolder");
        if (row.ShowLog) Logs.Refresh(row);
    }

    /// <summary>The name of the channel the file goes to, which was settled when it was added: never the one chosen on the page now.</summary>
    private string? ChannelName(QueueItem item) => item.Channel is { } own && own.Id == item.ChannelId ? own.LocalizedName : _channelNames.GetValueOrDefault(item.ChannelId);

    /// <summary>Files an older app added have only their channel's id: its name is asked once.</summary>
    private async Task NameChannelsAsync()
    {
        var unnamed = _workspace.Queue.Items.Where(item => ChannelName(item) is null).Select(item => item.ChannelId).Distinct().ToArray();
        var found = false;
        foreach (var id in unnamed)
        {
            try
            {
                if (await _workspace.Api.GetChannelNameAsync(id) is not { Length: > 0 } name) continue;
                _channelNames[id] = name;
                found = true;
            }
            catch (Exception ex) when (ex is ImportApiException or ArgumentException)
            {
                // The rows go without; asked again at the next visit
                break;
            }
        }
        if (found && _attached && !_disposed) SyncQueue();
    }

    private readonly Dictionary<string, QueueStatus> _queueStatuses = new();
    private readonly QueueTotals _everything = new();
    /// <summary>All files of the chosen source, and each group of them by itself</summary>
    private readonly Dictionary<QueueGroup, QueueTotals> _groups = Enum.GetValues<QueueGroup>().ToDictionary(group => group, _ => new QueueTotals());

    private void SyncQueue(IReadOnlyList<string>? changed = null)
    {
        var queue = _workspace.Queue;
        var whole = _groups[QueueGroup.All];
        // Other rows are shown: files came or went, or one goes from a group to another
        var moved = changed is null;
        if (changed is null)
        {
            _queueStatuses.Clear();
            foreach (var group in _groups.Values) group.Clear();
            _everything.Clear();
            foreach (var item in queue.Items) Update(item);
        }
        else
        {
            foreach (var id in changed)
                if (queue.Find(id) is { } item) Update(item);
        }

        // The next files that are added are seen
        if (_queueStatuses.Count == 0) QueueFilter = QueueGroup.All;
        if (moved)
        {
            // A row that is not shown is never acted on
            if (_selectedQueueIds.Where(id => !IsShown(id)).ToArray() is { Length: > 0 } hidden) SetQueueSelection(hidden, false);
            if (Logs.OpenRow is { } open && !IsShown(open.Id)) Logs.Close();
            QueueRows.Replace(ShowsEverything ? queue.Items : queue.Items.Where(item => IsShown(item.Id)).ToList());
        }

        QueueCount = _queueStatuses.Count;
        NothingShown = QueueCount > 0 && Shown.Files == 0;
        // Pausing what already stopped would only hide it from Needs you
        CanPauseAll = Shown.Pausable > 0 && QueueFilter != QueueGroup.NeedsYou;
        CanResumeAll = Shown.Count(ItemPhase.Paused) > 0;
        CanRecheckAll = Shown.Count(ItemPhase.ServerWorking) > 0;
        NewPaused = queue.NewPaused || (Narrowed && Covering is not null);
        ReadScopes();
        foreach (var name in new[] { nameof(ScopeName), nameof(ScopeCount), nameof(PauseText), nameof(ResumeText), nameof(RecheckText), nameof(ClearText), nameof(SelectText), nameof(NewUploadsText) }) OnPropertyChanged(name);
        HasFinished = Shown.Clearable > 0;
        QueueSummary = whole.Summary();
        OnPropertyChanged(nameof(NeedsYouText));
        OnPropertyChanged(nameof(HasNeedsYou));
        OnPropertyChanged(nameof(NeedsYouButtonText));
        OnPropertyChanged(nameof(ShowNeedsYouButton));
        OnPropertyChanged(nameof(CanRetrySelected));
        OnPropertyChanged(nameof(CanRetryAllFailed));
        OnPropertyChanged(nameof(RetryAllFailedText));
        OnPropertyChanged(nameof(HasThumbnailsToResend));
        OnPropertyChanged(nameof(ResendThumbnailsText));
        if (QueueCount == 0) BulkRetryStatus = "";

        void Update(QueueItem item)
        {
            var status = QueueStatus.Of(item);
            if (!_queueStatuses.TryGetValue(item.Id, out var old))
                Count(status, 1);
            else if (status != old)
            {
                Count(old, -1);
                Count(status, 1);
                moved |= (QueueFilter != QueueGroup.All && old.Group != status.Group) || (Narrowed && (old.PairId, old.ChannelId) != (status.PairId, status.ChannelId));
            }
            _queueStatuses[item.Id] = status;
            if (QueueRows.Realized(item.Id) is { } row) UpdateQueueRow(item, row);
        }

        void Count(QueueStatus status, int direction)
        {
            _everything.Add(status, direction);
            if (!IsFrom(status)) return;
            whole.Add(status, direction);
            _groups[status.Group].Add(status, direction);
        }
    }

    internal static string Summary(IReadOnlyList<QueueItem> items)
    {
        var totals = new QueueTotals();
        foreach (var item in items) totals.Add(QueueStatus.Of(item), 1);
        return totals.Summary();
    }

    private readonly record struct QueueStatus(ItemPhase Phase, bool Existing, bool Pausable, bool Retryable, bool Failed, bool Thumbnail, bool Clearable, string? PairId, string ChannelId)
    {
        /// <summary>Paused files wait because they were told to: nothing is wrong with them.</summary>
        public QueueGroup Group => Phase switch
        {
            ItemPhase.Failed or ItemPhase.NoVideo => QueueGroup.NeedsYou,
            ItemPhase.Done => QueueGroup.Finished,
            _ => QueueGroup.InProgress,
        };

        public static QueueStatus Of(QueueItem item) => new(item.Phase, item.AlreadyImported, item.Pausable, item.CanRetry, item.IsFailedRetryCandidate, item.ThumbnailNotTriedCut, item.Clearable, item.PairId, item.ChannelId);
    }

    private sealed class QueueTotals
    {
        private readonly int[] _phases = new int[Enum.GetValues<ItemPhase>().Length];
        private int _existing;
        public int Files { get; private set; }
        public int Pausable { get; private set; }
        public int RetryableFailures { get; private set; }
        public int BlockedFailures { get; private set; }
        /// <summary>Pictures an older app sent with their bars</summary>
        public int Thumbnails { get; private set; }
        public int Clearable { get; private set; }
        public int Count(ItemPhase phase) => _phases[(int)phase];

        public void Add(QueueStatus status, int direction)
        {
            Files += direction;
            _phases[(int)status.Phase] += direction;
            if (status is { Phase: ItemPhase.Done, Existing: true }) _existing += direction;
            if (status.Pausable) Pausable += direction;
            if (status is { Failed: true, Retryable: true }) RetryableFailures += direction;
            if (status is { Failed: true, Retryable: false }) BlockedFailures += direction;
            if (status.Thumbnail) Thumbnails += direction;
            if (status.Clearable) Clearable += direction;
        }

        public void Clear()
        {
            Array.Clear(_phases);
            Files = _existing = Pausable = RetryableFailures = BlockedFailures = Thumbnails = Clearable = 0;
        }

        public string Summary()
        {
            var parts = new List<string>();
            void Add(int count, string key)
            {
                if (count > 0) parts.Add(Loc.Plural(key, count).Replace(' ', '\u00A0'));
            }

            Add(Count(ItemPhase.Done) - _existing, "Import_SumDone");
            Add(_existing, "Import_SumExisting");
            Add(Count(ItemPhase.Running), "Import_SumRunning");
            Add(Count(ItemPhase.ServerWorking), "Import_SumServer");
            Add(Count(ItemPhase.Waiting), "Import_SumWaiting");
            Add(Count(ItemPhase.Held), "Import_SumHeld");
            Add(Count(ItemPhase.RetryWaiting), "Import_SumRetrying");
            Add(Count(ItemPhase.Paused), "Import_SumPaused");
            Add(Count(ItemPhase.Failed), "Import_SumFailed");
            Add(Count(ItemPhase.NoVideo), "Import_SumNoVideo");
            // A separator stays with the count before it, so no line starts with «·».
            return Loc.KeepLastWords(string.Join(Loc.IsArabic ? "، " : "\u00A0· ", parts));
        }
    }

    // ---------------------------------------------------------------- The page

    /// <summary>Follows the queue while the page is shown.</summary>
    public void Attach()
    {
        if (_attached || _disposed) return;
        _attached = true;
        _workspace.Queue.Changed += OnQueueChanged;
        ReadSources();
        SyncQueue();
        _ = NameChannelsAsync();
    }

    /// <summary>Stops following the queue when the page goes away; the queue itself carries on.</summary>
    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _workspace.Queue.Changed -= OnQueueChanged;
        Logs.Close();
    }

    public void Dispose()
    {
        Detach();
        _disposed = true;
    }

    /// <summary>How much runs at once may have been changed in Settings meanwhile.</summary>
    void IKeptPage.ComeBack() => Choices = new AppChoices(_shell, _workspace);

    void IKeptPage.TakeChoices(object before)
    {
        if (before is not QueueViewModel old) return;
        foreach (var (id, name) in old._channelNames) _channelNames.TryAdd(id, name);
        QueueFilter = old.QueueFilter;
        ShowFrom(old.From);
    }
}
