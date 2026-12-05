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

    /// <summary>Replaces everything with <paramref name="items"/>, with one change notification.</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        var list = (List<T>)Items;
        list.Clear();
        list.AddRange(items);
        RaiseReset();
    }

    /// <summary>
    /// Adds <paramref name="items"/> and, past <paramref name="max"/> items, removes the oldest down to
    /// <paramref name="keep"/>. A few new items are added one by one (so a list keeps its selection and scroll
    /// position); a big batch, or a trim, raises one Reset instead of a notification per item.
    /// </summary>
    public void AppendTrimmed(IReadOnlyList<T> items, int max, int keep, int maxSingleAdds = 50)
    {
        if (items.Count == 0) return;
        if (items.Count <= maxSingleAdds && Count + items.Count <= max)
        {
            foreach (T item in items) Add(item);
            return;
        }

        CheckReentrancy();
        var list = (List<T>)Items;
        list.AddRange(items);
        if (list.Count > max) list.RemoveRange(0, list.Count - Math.Min(keep, max));
        RaiseReset();
    }

    private void RaiseReset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
