using System.Collections;
using System.Collections.Specialized;
using AlUmmahNow.ToolsCore.Import;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>Indexed access for the repeater. Only rows requested by the layout get a view model.</summary>
public sealed class VirtualQueueRows(Func<QueueItem, QueueRow> create) : IReadOnlyList<QueueRow>, IList, INotifyCollectionChanged
{
    private IReadOnlyList<QueueItem> _items = [];
    private readonly Dictionary<string, WeakReference<QueueRow>> _rows = new();
    private int _created;

    public int Count => _items.Count;
    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public QueueRow this[int index]
    {
        get
        {
            var item = _items[index];
            if (Realized(item.Id) is { } existing) return existing;
            if (++_created % 512 == 0)
            {
                foreach (var key in _rows.Where(entry => !entry.Value.TryGetTarget(out _)).Select(entry => entry.Key).ToArray())
                    _rows.Remove(key);
            }
            var row = create(item);
            _rows[item.Id] = new WeakReference<QueueRow>(row);
            return row;
        }
    }

    internal QueueRow? Realized(string id) =>
        _rows.TryGetValue(id, out var entry) && entry.TryGetTarget(out var row) ? row : null;

    /// <summary>More changes than this at once are told as a new list.</summary>
    private const int FewChanges = 16;

    /// <summary>
    /// A few rows that came or went are told one by one: the others stay where they are, with the keyboard and an open log on them.
    /// </summary>
    internal void Replace(IReadOnlyList<QueueItem> items)
    {
        if (_items.SequenceEqual(items)) return;
        if (Changes(items) is not { } changes)
        {
            _items = items;
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            return;
        }

        var now = _items.ToList();
        foreach (var index in changes.Gone)
        {
            var row = Realized(now[index].Id);
            now = [.. now[..index], .. now[(index + 1)..]];
            _items = now;
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, row, index));
        }
        foreach (var index in changes.New)
        {
            now = [.. now[..index], items[index], .. now[index..]];
            _items = now;
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, this[index], index));
        }
    }

    /// <summary>
    /// The places of the rows that went (last first, in the old list) and that came (first first, in the new one); null when there
    /// are many or the order changed.
    /// </summary>
    private (List<int> Gone, List<int> New)? Changes(IReadOnlyList<QueueItem> items)
    {
        if (_items.Count == 0 || items.Count == 0 || Math.Abs(_items.Count - items.Count) > FewChanges) return null;
        var (before, after) = (_items.ToHashSet(), items.ToHashSet());
        List<int> gone = [], came = [];
        for (var i = _items.Count - 1; i >= 0; i--)
            if (!after.Contains(_items[i])) gone.Add(i);
        for (var i = 0; i < items.Count; i++)
            if (!before.Contains(items[i])) came.Add(i);
        if (gone.Count + came.Count > FewChanges) return null;
        return _items.Where(after.Contains).SequenceEqual(items.Where(before.Contains)) ? (gone, came) : null;
    }

    public IEnumerator<QueueRow> GetEnumerator()
    {
        for (var index = 0; index < Count; index++) yield return this[index];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    bool IList.IsFixedSize => true;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
    object? IList.this[int index] { get => this[index]; set => throw new NotSupportedException(); }
    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    bool IList.Contains(object? value) => ((IList)this).IndexOf(value) >= 0;
    int IList.IndexOf(object? value)
    {
        if (value is not QueueRow row) return -1;
        for (var index = 0; index < _items.Count; index++)
            if (_items[index].Id == row.Id) return index;
        return -1;
    }
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();
    void ICollection.CopyTo(Array array, int index)
    {
        foreach (var row in this) array.SetValue(row, index++);
    }
}
