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

    internal void Replace(IReadOnlyList<QueueItem> items)
    {
        if (_items.SequenceEqual(items)) return;
        _items = items;
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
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
