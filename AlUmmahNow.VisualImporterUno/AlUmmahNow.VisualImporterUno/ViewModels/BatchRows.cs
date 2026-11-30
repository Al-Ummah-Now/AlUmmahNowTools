using System.Collections.Specialized;
using System.Collections.ObjectModel;
using System.ComponentModel;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

public sealed class BatchRows<T> : ObservableCollection<T>
{
    internal void Replace(IEnumerable<T> rows)
    {
        CheckReentrancy();
        var replacement = rows.ToList();
        Items.Clear();
        foreach (var row in replacement) Items.Add(row);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
