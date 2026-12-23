using System.Collections;
using System.Collections.Specialized;

namespace Bevel.FileManager.Components;

/// <summary>
/// The sorted, observable list behind the Filer item views. A deliberately non-generic
/// <see cref="IList"/> because Avalonia's <see cref="Avalonia.Controls.ItemsPresenter"/> binds
/// ItemsSource to non-generic <see cref="IList"/>, but typed ItemViewModel members stay visible for
/// callers and tests. Only one collection event is raised per mutation:
/// <list type="bullet">
/// <item><see cref="MergeSorted"/> and <see cref="ReplaceAll"/> — one Reset (the virtualized panel
/// recycles only the realized viewport, so a Reset is cheap; the win is one O(n+m) merge instead of
/// m per-item O(n) inserts — bevel-onyp item 2)</item>
/// <item><see cref="InsertSorted"/> and <see cref="RemoveAt"/> — one Add/Remove with a starting
/// index, for the reconcile path, which keeps selection identity across rows.</item>
/// </list>
/// </summary>
public sealed class SortedItemList : IList, IReadOnlyList<ItemViewModel>, INotifyCollectionChanged
{
    private readonly List<ItemViewModel> _items = new();

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public ItemViewModel this[int index] => _items[index];

    public int Count => _items.Count;

    public int IndexOf(ItemViewModel vm) => _items.IndexOf(vm);

    /// <summary>One O(n+m) merge of the sorted current list with <paramref name="sortedBatch"/>,
    /// then a single Reset. Equal keys from the batch land after existing ones (stable).</summary>
    public void MergeSorted(List<ItemViewModel> sortedBatch, Comparison<ItemViewModel> cmp)
    {
        if (sortedBatch.Count == 0) return;
        ReplaceInternal(Merge(_items, sortedBatch, cmp));
    }

    /// <summary>Keep arrivals visible while a worker is reordering the list. The owner must use
    /// ReplaceAll to finish that sort before calling MergeSorted or InsertSorted again.</summary>
    internal void AppendDuringSort(List<ItemViewModel> batch)
    {
        _items.AddRange(batch);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Reset));
    }

    /// <summary>Merges two lists already sorted by <paramref name="cmp"/> in one O(n+m) pass; on equal keys
    /// <paramref name="first"/>'s rows come first.</summary>
    internal static List<T> Merge<T>(IReadOnlyList<T> first, IReadOnlyList<T> second, Comparison<T> cmp)
    {
        var merged = new List<T>(first.Count + second.Count);
        int i = 0, j = 0;
        while (i < first.Count && j < second.Count)
            merged.Add(cmp(second[j], first[i]) < 0 ? second[j++] : first[i++]);
        while (i < first.Count) merged.Add(first[i++]);
        while (j < second.Count) merged.Add(second[j++]);
        return merged;
    }

    /// <summary>Replace the whole contents with <paramref name="ordered"/> in one Reset.</summary>
    public void ReplaceAll(IReadOnlyList<ItemViewModel> ordered)
    {
        ReplaceInternal(ordered as List<ItemViewModel> ?? ordered.ToList());
    }

    /// <summary>Clear the list in one Reset.</summary>
    public void Clear()
    {
        ReplaceInternal(new List<ItemViewModel>());
    }

    /// <summary>Binary-search the sorted position for <paramref name="vm"/> and insert it there
    /// (equal keys land after existing ones). Returns the index; one Add event.</summary>
    public int InsertSorted(ItemViewModel vm, Comparison<ItemViewModel> cmp)
    {
        int lo = 0, hi = _items.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (cmp(_items[mid], vm) <= 0) lo = mid + 1;
            else hi = mid;
        }
        _items.Insert(lo, vm);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Add, vm, lo));
        return lo;
    }

    /// <summary>Remove the item at <paramref name="index"/>; one Remove event.</summary>
    public void RemoveAt(int index)
    {
        var vm = _items[index];
        _items.RemoveAt(index);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Remove, vm, index));
    }

    void ReplaceInternal(List<ItemViewModel> merged)
    {
        _items.Clear();
        _items.AddRange(merged);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Reset));
    }

    #region IReadOnlyList / IEnumerable
    IEnumerator<ItemViewModel> IEnumerable<ItemViewModel>.GetEnumerator() => _items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();
    #endregion

    #region IList (non-generic, for the ItemsPresenter binding)
    object? IList.this[int index] { get => _items[index]; set => throw new NotSupportedException(); }
    bool IList.IsFixedSize => false;
    bool IList.IsReadOnly => false;
    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();

    bool IList.Contains(object? value) => value is ItemViewModel vm && _items.Contains(vm);
    int IList.IndexOf(object? value) => value is ItemViewModel vm ? _items.IndexOf(vm) : -1;
    void ICollection.CopyTo(Array array, int arrayIndex) => ((ICollection)_items).CopyTo(array, arrayIndex);
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => ((ICollection)_items).SyncRoot;
    #endregion
}
