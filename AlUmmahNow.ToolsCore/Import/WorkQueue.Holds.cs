namespace AlUmmahNow.ToolsCore.Import;

/// <summary>
/// Whose new uploads: of a channel (null: of every channel), from a source (null: from everywhere, empty: added by hand, else a
/// channel folder's id).
/// </summary>
public readonly record struct QueueHold(string? ChannelId, string? Source)
{
    public const string ByHand = "";

    /// <summary>Everything in the queue: what <see cref="ImportQueue.PauseNew"/> pauses.</summary>
    public static QueueHold Everything => default;

    /// <summary>A channel folder's: the folder keeps that itself (<see cref="Folders.FolderPairs.PauseAsync"/>), so it has one state.</summary>
    public bool IsFolder => Source is { Length: > 0 };

    public bool Covers(string channelId, string? pairId) => (ChannelId is null || ChannelId == channelId) && (Source is null || Source == (pairId ?? ByHand));
}

/// <summary>New uploads that somebody paused by themselves.</summary>
/// <param name="Channel">The channel as it was then: its name while none of its files are in the queue</param>
public sealed record PausedUploads(string? ChannelId, string? Source, ImportChannel? Channel = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public QueueHold Of => new(ChannelId, Source);
}

/// <summary>While the whole queue is paused: what is added for these from now on goes on by itself, or is paused again.</summary>
public sealed record LaterFiles(string? ChannelId, string? Source, bool Paused)
{
    [System.Text.Json.Serialization.JsonIgnore] public QueueHold Of => new(ChannelId, Source);
}

/// <summary>Pause new uploads of one channel, of what was added by hand, or of both together. Kept over a restart, beside the pause of the whole queue.</summary>
public sealed partial class ImportQueue
{
    private readonly List<PausedUploads> _holds = new();

    /// <summary>Who was resumed by themselves while the whole queue is paused, in that order: the last that covers a file decides. An older app pauses them all.</summary>
    private readonly List<LaterFiles> _later = new();

    /// <summary>A file that is added for this channel now would be paused with the rest of the queue.</summary>
    public bool AddsPaused(string channelId, string? pairId = null)
    {
        lock (_gate) return HeldLocked && PausesLater(channelId, pairId);
    }

    private bool PausesLater(string channelId, string? pairId) => _later.LastOrDefault(l => l.Of.Covers(channelId, pairId))?.Paused ?? true;

    private void SetLaterLocked(QueueHold of, bool paused)
    {
        // Nothing to except from while the queue is not paused as a whole
        if (!_allPaused || (paused && _later.Count == 0)) return;
        _later.RemoveAll(l => (of.ChannelId is null || of.ChannelId == l.ChannelId) && (of.Source is null || of.Source == l.Source));
        if (of != QueueHold.Everything) _later.Add(new(of.ChannelId, of.Source, paused));
        _headerDirty = true;
    }

    /// <summary>What is paused by itself, in the order it was paused. Without the pause of the whole queue and those of channel folders.</summary>
    public IReadOnlyList<PausedUploads> Holds
    {
        get { lock (_gate) return _holds.ToList(); }
    }

    /// <summary>
    /// The new uploads of this channel, source or both wait, also those added later, until <see cref="Release"/>. As with
    /// <see cref="PauseNew"/>, a file that started uploading goes on to its end; no other file is touched.
    /// </summary>
    public void Hold(QueueHold hold, ImportChannel? channel = null)
    {
        if (hold.IsFolder) throw new ArgumentException("A channel folder is paused by itself.", nameof(hold));
        if (hold == QueueHold.Everything)
        {
            PauseNew();
            return;
        }
        lock (_gate)
        {
            if (_holds.Any(h => h.Of == hold)) return;
            // Who owns the channel is not needed for its name
            _holds.Add(new(hold.ChannelId, hold.Source, channel is not null && channel.Id == hold.ChannelId ? channel with { OwnerEmail = null } : null));
            HoldChangedLocked(hold);
        }
        Notify(null);
    }

    /// <summary>Ends this pause alone. A file that another pause covers too goes on waiting.</summary>
    public void Release(QueueHold hold)
    {
        if (hold == QueueHold.Everything)
        {
            ResumeNew();
            return;
        }
        lock (_gate)
        {
            if (_holds.RemoveAll(h => h.Of == hold) == 0) return;
            HoldChangedLocked(hold);
        }
        Notify(null);
        Wake();
    }

    private void HoldChangedLocked(QueueHold hold)
    {
        _headerDirty = true;
        foreach (var item in _items.Where(i => hold.Covers(i.ChannelId, i.PairId)))
        {
            LookAtHolds(item);
            // Stop a running Hash or Encode right away: only what already started uploading keeps running
            if (item.HeldNew && _running.TryGetValue(item.Id, out var cts)) Cancel(cts);
            _schedule.Update(item, _byId[item.Id].Sequence, _running.ContainsKey(item.Id));
        }
        SaveLocked();
    }

    /// <summary>What a file that is added for this channel now would wait for; null: nothing (a channel folder says so itself).</summary>
    public QueueHold? HoldFor(string channelId, string? pairId = null)
    {
        lock (_gate) return HoldForLocked(channelId, pairId);
    }

    /// <summary>The widest, as ending another alone would not let it go on.</summary>
    private QueueHold? HoldForLocked(string channelId, string? pairId) => _newPaused ? QueueHold.Everything
        : _holds.Where(h => h.Of.Covers(channelId, pairId)).OrderBy(h => h.Source is not null).Select(h => (QueueHold?)h.Of).FirstOrDefault();

    private void LookAtHolds(QueueItem item) => item.HeldBy = item.Started ? null : HoldForLocked(item.ChannelId, item.PairId);
}
