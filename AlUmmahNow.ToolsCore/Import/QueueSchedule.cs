namespace AlUmmahNow.ToolsCore.Import;

/// <summary>Indexes ready steps by their kind and keeps future retries out of the ready lists.</summary>
internal sealed class QueueSchedule
{
    private sealed record Entry(QueueItem Item, ImportStepKind Kind, DateTimeOffset? RetryAt, long Sequence);

    private static readonly IComparer<Entry> InQueueOrder = Comparer<Entry>.Create((a, b) =>
    {
        var order = a.Item.CreatedAt.CompareTo(b.Item.CreatedAt);
        return order == 0 ? a.Sequence.CompareTo(b.Sequence) : order;
    });

    private readonly Dictionary<string, Entry> _entries = new();
    private readonly Dictionary<ImportStepKind, SortedSet<Entry>> _ready = new();
    private readonly SortedSet<Entry> _delayed = new(Comparer<Entry>.Create((a, b) =>
    {
        var order = Nullable.Compare(a.RetryAt, b.RetryAt);
        return order == 0 ? InQueueOrder.Compare(a, b) : order;
    }));

    public void Remove(string id)
    {
        if (!_entries.Remove(id, out var entry)) return;
        if (entry.RetryAt is null) _ready[entry.Kind].Remove(entry);
        else _delayed.Remove(entry);
    }

    public void Update(QueueItem item, long sequence, bool running)
    {
        if (running || item.Paused || item.NoVideo || (item.HeldNew && !item.Started) || item.CurrentStep is not { Status: StepStatus.Pending } step)
        {
            Remove(item.Id);
            return;
        }
        if (_entries.TryGetValue(item.Id, out var entry) && entry.Kind == step.Kind && entry.RetryAt == step.NextAttemptAt) return;
        Remove(item.Id);
        entry = new Entry(item, step.Kind, step.NextAttemptAt, sequence);
        _entries.Add(item.Id, entry);
        if (entry.RetryAt is null) Ready(entry.Kind).Add(entry);
        else _delayed.Add(entry);
    }

    public void MakeReady(DateTimeOffset now)
    {
        while (_delayed.Min is { } entry && entry.RetryAt <= now)
        {
            _delayed.Remove(entry);
            var ready = entry with { RetryAt = null };
            _entries[entry.Item.Id] = ready;
            Ready(entry.Kind).Add(ready);
        }
    }

    public QueueItem? Next(IEnumerable<ImportStepKind> kinds, Func<QueueItem, ImportStepKind, bool> eligible)
    {
        Entry? oldest = null;
        foreach (var kind in kinds)
        {
            if (!_ready.TryGetValue(kind, out var ready)) continue;
            foreach (var candidate in ready)
            {
                if (!eligible(candidate.Item, kind)) continue;
                if (oldest is null || InQueueOrder.Compare(candidate, oldest) < 0) oldest = candidate;
                break;
            }
        }
        if (oldest is null) return null;
        Remove(oldest.Item.Id);
        return oldest.Item;
    }

    private SortedSet<Entry> Ready(ImportStepKind kind)
    {
        if (!_ready.TryGetValue(kind, out var ready)) _ready[kind] = ready = new SortedSet<Entry>(InQueueOrder);
        return ready;
    }
}
