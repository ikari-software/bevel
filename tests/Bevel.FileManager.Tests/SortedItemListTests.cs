using System.Collections.Specialized;
using Bevel.FileManager.Components;
using Xunit;

namespace Bevel.FileManager.Tests;

public class SortedItemListTests
{
    static ItemViewModel Vm(int i) => new(FakeNode.File($"file_{i:D6}.txt"));

    [Fact]
    public void MergeSorted_of_100k_in_512_batches_stays_sorted_and_raises_one_event_per_batch()
    {
        var list = new SortedItemList();
        Comparison<ItemViewModel> comparison = (a, b) =>
            string.Compare(a.DisplayName, b.DisplayName, StringComparison.Ordinal);
        var events = 0;
        ((System.Collections.Specialized.INotifyCollectionChanged)list).CollectionChanged += (_, e) =>
        {
            Assert.Equal(NotifyCollectionChangedAction.Reset, e.Action);
            events++;
        };

        var batches = 0;
        foreach (var batch in Enumerable.Range(0, 100_000).Reverse().Chunk(512))
        {
            var sorted = batch.Select(Vm).ToList();
            sorted.Sort(comparison);
            list.MergeSorted(sorted, comparison);
            batches++;
        }

        Assert.Equal(batches, events);
        Assert.Equal(100_000, list.Count);
        Assert.Equal(Enumerable.Range(0, 100_000).Select(i => $"file_{i:D6}.txt"), list.Select(v => v.DisplayName));
    }

    [Fact]
    public void InsertSorted_and_RemoveAt_raise_single_item_events()
    {
        var list = new SortedItemList();
        Comparison<ItemViewModel> comparison = (a, b) =>
            string.Compare(a.DisplayName, b.DisplayName, StringComparison.Ordinal);
        list.MergeSorted(new List<ItemViewModel> { Vm(1), Vm(3) }, comparison);
        var events = new List<NotifyCollectionChangedEventArgs>();
        ((INotifyCollectionChanged)list).CollectionChanged += (_, e) => events.Add(e);

        var added = Vm(2);
        var index = list.InsertSorted(added, comparison);
        list.RemoveAt(index);

        Assert.Equal(1, index);
        Assert.Collection(events,
            e =>
            {
                Assert.Equal(NotifyCollectionChangedAction.Add, e.Action);
                Assert.Same(added, Assert.Single(e.NewItems!.Cast<ItemViewModel>()));
                Assert.Equal(1, e.NewStartingIndex);
            },
            e =>
            {
                Assert.Equal(NotifyCollectionChangedAction.Remove, e.Action);
                Assert.Same(added, Assert.Single(e.OldItems!.Cast<ItemViewModel>()));
                Assert.Equal(1, e.OldStartingIndex);
            });
    }
}
