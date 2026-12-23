using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace SqlVitals.Desktop.ViewModels;

/// <summary>
/// A grid's rows in its view model (#184): one collection for the page's life, refilled on each
/// read with <see cref="Replace"/>. The grid stays bound to the same collection, so its view
/// keeps the sort and the filter (<c>GridFilterBox</c>) the user chose, which a new list would
/// drop. A refill is one reset, not an event per row.
/// </summary>
public sealed class GridRows<T> : ObservableCollection<T>, IGridRows
{
    public bool IsFilled { get; private set; }

    // More changes than this cost more one at a time than filling the grid again.
    private const int MaxChanges = 1000;

    /// <summary>
    /// The rows there are now, by adding and removing only those that differ (#308): a grid that is
    /// refilled draws every cell in view again, which a list that grows every two seconds would show
    /// as a stutter. The rows kept must be the same objects. In another order, or with too many
    /// changes, it is a <see cref="Replace"/>.
    /// </summary>
    public void Update(IReadOnlyList<T> rows)
    {
        var now = new HashSet<object>(rows.Cast<object>(), ReferenceEqualityComparer.Instance);
        var before = new HashSet<object>(Items.Cast<object>(), ReferenceEqualityComparer.Instance);
        var kept = Items.Where(r => now.Contains(r!));
        var changes = Items.Count(r => !now.Contains(r!)) + rows.Count(r => !before.Contains(r!));
        if (!IsFilled || changes > MaxChanges || before.Count == 0
            || !kept.SequenceEqual(rows.Where(r => before.Contains(r!)), EqualityComparer<T>.Create((a, b) => ReferenceEquals(a, b))))
        {
            Replace(rows);
            return;
        }

        for (var i = Count - 1; i >= 0; i--)
            if (!now.Contains(Items[i]!))
                RemoveAt(i);
        for (var i = 0; i < rows.Count; i++)
            if (i >= Count || !ReferenceEquals(Items[i], rows[i]))
                Insert(i, rows[i]);
    }

    /// <summary>The rows read now, in place of the last ones.</summary>
    public void Replace(IEnumerable<T> rows)
    {
        IsFilled = true;
        Items.Clear();
        foreach (var row in rows)
            Items.Add(row);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
