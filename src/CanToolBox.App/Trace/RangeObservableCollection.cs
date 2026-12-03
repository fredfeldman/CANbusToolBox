using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace CanToolBox.App.Trace;

/// <summary>
/// An observable collection that adds or removes many items with one change notification.
/// WPF list views do not accept range notifications, so a batch raises a single Reset.
/// </summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public void AddRange(IEnumerable<T> items)
    {
        CheckReentrancy();
        var list = (List<T>)Items;
        int before = list.Count;
        list.AddRange(items);
        if (list.Count != before) RaiseReset();
    }

    public void RemoveFirst(int count)
    {
        CheckReentrancy();
        var list = (List<T>)Items;
        count = Math.Min(count, list.Count);
        if (count <= 0) return;
        list.RemoveRange(0, count);
        RaiseReset();
    }

    private void RaiseReset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
