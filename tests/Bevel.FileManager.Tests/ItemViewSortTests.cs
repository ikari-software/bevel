using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>
/// Tests for ItemView sorting (bevel-rn9): the shared OrderItems logic, and the async
/// (large-list) sort path preserving every item without a virtualization crash.
/// </summary>
public class ItemViewSortTests
{
    private static ItemViewModel Vm(string name, long size = 0, string type = "File", DateTimeOffset? modified = null)
        => new(FakeNode.File(name, size, type, modified ?? DateTimeOffset.UnixEpoch));

    [Fact]
    public void OrderItems_sorts_by_name()
    {
        var b = Vm("banana"); var a = Vm("apple"); var c = Vm("cherry");
        Assert.Equal(new[] { a, b, c }, ItemView.OrderItems(new[] { b, a, c }, ItemView.SortColumn.Name, asc: true));
        Assert.Equal(new[] { c, b, a }, ItemView.OrderItems(new[] { b, a, c }, ItemView.SortColumn.Name, asc: false));
    }

    [Fact]
    public void OrderItems_sorts_by_size()
    {
        var big = Vm("a", size: 30); var small = Vm("b", size: 10); var mid = Vm("c", size: 20);
        Assert.Equal(new[] { small, mid, big }, ItemView.OrderItems(new[] { big, small, mid }, ItemView.SortColumn.Size, asc: true));
        Assert.Equal(new[] { big, mid, small }, ItemView.OrderItems(new[] { big, small, mid }, ItemView.SortColumn.Size, asc: false));
    }

    [Fact]
    public void OrderItems_sorts_by_type_then_modified()
    {
        var zType = Vm("a", type: "Zip"); var aType = Vm("b", type: "Application");
        Assert.Equal(new[] { aType, zType }, ItemView.OrderItems(new[] { zType, aType }, ItemView.SortColumn.Type, asc: true));

        var older = Vm("a", modified: DateTimeOffset.UnixEpoch);
        var newer = Vm("b", modified: DateTimeOffset.UnixEpoch.AddDays(1));
        Assert.Equal(new[] { older, newer }, ItemView.OrderItems(new[] { newer, older }, ItemView.SortColumn.Modified, asc: true));
    }

    [AvaloniaFact]
    public void SortBy_reorders_by_the_given_column()
    {
        var view = new ItemView { ViewMode = ViewMode.LargeIcons };
        new Window { Content = view, Width = 400, Height = 300 }.Show();
        Dispatcher.UIThread.RunJobs();
        view.ResetItems();
        view.AddItems(new IVfsNode[]
        {
            FakeNode.File("b.txt", size: 30),
            FakeNode.File("a.txt", size: 10),
            FakeNode.File("c.txt", size: 20),
        });
        Dispatcher.UIThread.RunJobs();

        view.SortBy("size");   // the "Arrange Icons > by Size" context-menu action
        Dispatcher.UIThread.RunJobs();

        var order = ((System.Collections.IList)view.ItemsControl.ItemsSource!)
            .Cast<ItemViewModel>().Select(v => v.DisplayName).ToArray();
        Assert.Equal(new[] { "a.txt", "c.txt", "b.txt" }, order);   // sizes 10, 20, 30
    }

    [Fact]
    public void OrderItems_lists_folders_before_files_in_both_directions()
    {
        var fileA = Vm("aaa");
        var folderZ = new ItemViewModel(FakeNode.Folder("zzz"));
        var folderM = new ItemViewModel(FakeNode.Folder("mmm"));
        // Ascending: folders (m, z) precede the file, then the file.
        Assert.Equal(new[] { folderM, folderZ, fileA },
            ItemView.OrderItems(new[] { fileA, folderZ, folderM }, ItemView.SortColumn.Name, asc: true));
        // Descending: folders STILL precede files (only the within-group order flips).
        Assert.Equal(new[] { folderZ, folderM, fileA },
            ItemView.OrderItems(new[] { fileA, folderZ, folderM }, ItemView.SortColumn.Name, asc: false));
    }

    [AvaloniaFact]
    public void Streaming_add_keeps_the_list_sorted_folders_first_without_full_resort()
    {
        var view = new ItemView { ViewMode = ViewMode.Details };
        new Window { Content = view, Width = 600, Height = 400 }.Show();
        Dispatcher.UIThread.RunJobs();
        view.ResetItems();
        // Deliberately unsorted, mixed folders/files, delivered in several streamed batches —
        // each item is inserted in sorted position, so the final order is fully sorted with no
        // per-batch teardown.
        view.AddItems(new IVfsNode[] { FakeNode.File("delta.txt"), FakeNode.Folder("Zebra") });
        view.AddItems(new IVfsNode[] { FakeNode.File("alpha.txt"), FakeNode.Folder("Apple") });
        view.AddItems(new IVfsNode[] { FakeNode.File("charlie.txt") });
        Dispatcher.UIThread.RunJobs();

        var names = ((System.Collections.IList)view.ItemsControl.ItemsSource!)
            .Cast<ItemViewModel>().Select(v => v.DisplayName).ToArray();
        Assert.Equal(new[] { "Apple", "Zebra", "alpha.txt", "charlie.txt", "delta.txt" }, names);
    }

    [AvaloniaFact]
    public void Reconcile_moves_a_row_whose_sort_key_changed()
    {
        var view = new ItemView { ViewMode = ViewMode.Details };
        new Window { Content = view, Width = 600, Height = 400 }.Show();
        Dispatcher.UIThread.RunJobs();
        view.ResetItems();
        view.AddItems(new IVfsNode[]
        {
            FakeNode.File("a.txt", size: 10),
            FakeNode.File("b.txt", size: 20),
            FakeNode.File("c.txt", size: 30),
        });
        Dispatcher.UIThread.RunJobs();
        view.SortBy("size");   // size ascending
        Dispatcher.UIThread.RunJobs();

        var list = (System.Collections.IList)view.ItemsControl.ItemsSource!;
        var b = list.Cast<ItemViewModel>().Single(v => v.DisplayName == "b.txt");

        // b grows past c: the surviving row must move to its new sorted position AND show the new size.
        view.ReconcileItems(new IVfsNode[]
        {
            FakeNode.File("a.txt", size: 10),
            FakeNode.File("b.txt", size: 40),
            FakeNode.File("c.txt", size: 30),
        });
        Dispatcher.UIThread.RunJobs();

        var names = list.Cast<ItemViewModel>().Select(v => v.DisplayName).ToArray();
        Assert.Equal(new[] { "a.txt", "c.txt", "b.txt" }, names);
        Assert.Equal("40 B", b.SizeDisplay);
        var container = (Control)view.ItemsControl.ContainerFromItem(b)!;
        Assert.Contains(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(container)
            .OfType<TextBlock>(), t => t.Text == "40 B");
    }

    [AvaloniaFact]
    public void Async_sort_of_large_list_preserves_every_item()
    {
        // The async path triggers for >= 500 items. It must keep all items (no dropped
        // late arrivals) and not crash on the ItemsSource swap.
        var view = new ItemView { ViewMode = ViewMode.Details };
        new Window { Content = view, Width = 600, Height = 400 }.Show();
        Dispatcher.UIThread.RunJobs();

        var nodes = Enumerable.Range(0, 600).Select(i => FakeNode.File($"file_{i:D4}.txt")).ToArray();
        view.ResetItems();
        view.AddItems(nodes);
        Dispatcher.UIThread.RunJobs();

        var sortAsync = typeof(ItemView).GetMethod("SortAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task)sortAsync.Invoke(view, null)!;

        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted && sw.ElapsedMilliseconds < 5000)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();

        Assert.True(task.IsCompletedSuccessfully, "SortAsync did not complete successfully");
        var src = (System.Collections.IList)view.ItemsControl.ItemsSource!;
        Assert.Equal(600, src.Count);
    }
    // ── Background sort races (bevel-igb5) ─────────────────────────────────────────────────────

    private static ItemView ShownView()
    {
        var view = new ItemView { ViewMode = ViewMode.Details };
        new Window { Content = view, Width = 600, Height = 400 }.Show();
        Dispatcher.UIThread.RunJobs();
        return view;
    }

    /// <summary>Starts the background sort and returns its task WITHOUT pumping the dispatcher, so the
    /// sort's continuation cannot run until the test has changed the list under it.</summary>
    private static Task StartBackgroundSort(ItemView view)
        => (Task)typeof(ItemView).GetMethod("SortAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(view, null)!;

    private static void PumpUntilDone(Task task)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted && sw.ElapsedMilliseconds < 5000)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(task.IsCompletedSuccessfully, "SortAsync did not complete successfully");
    }

    private static List<ItemViewModel> Rows(ItemView view)
        => ((IEnumerable<ItemViewModel>)view.ItemsControl.ItemsSource!).ToList();

    [AvaloniaFact]
    public void A_background_sort_never_writes_the_previous_folders_rows_into_a_new_listing()
    {
        var view = ShownView();
        view.ResetItems();
        view.AddItems(Enumerable.Range(0, 600).Select(i => FakeNode.File($"old_{i:D4}.txt")).ToArray());
        Dispatcher.UIThread.RunJobs();

        var sort = StartBackgroundSort(view);   // e.g. the folder's saved sort, applied as we navigate away
        view.ResetItems();                      // …then the new folder's listing replaces the old one
        view.AddItems(new[] { FakeNode.File("new_b.txt"), FakeNode.File("new_a.txt") });
        PumpUntilDone(sort);

        Assert.Equal(new[] { "new_a.txt", "new_b.txt" }, Rows(view).Select(r => r.DisplayName));
    }

    [AvaloniaFact]
    public void Rows_that_arrive_or_change_during_a_background_sort_are_merged_in_order()
    {
        var view = ShownView();
        view.ResetItems();
        view.AddItems(Enumerable.Range(0, 600).Select(i => FakeNode.File($"file_{i:D4}.txt", size: i)).ToArray());
        Dispatcher.UIThread.RunJobs();

        var sort = StartBackgroundSort(view);
        // While it runs: a streamed batch lands between existing names, and a watcher reload renames
        // nothing but drops one row and grows another's size (not the sort column, so it stays put).
        view.AddItems(new[] { FakeNode.File("file_0100a.txt"), FakeNode.File("file_0499a.txt") });
        var reload = Enumerable.Range(0, 600).Where(i => i != 7)
            .Select(i => (IVfsNode)FakeNode.File($"file_{i:D4}.txt", size: i == 42 ? 9999 : i))
            .Append(FakeNode.File("file_0100a.txt")).Append(FakeNode.File("file_0499a.txt"))
            .ToArray();
        view.ReconcileItems(reload);
        PumpUntilDone(sort);

        var names = Rows(view).Select(r => r.DisplayName).ToList();
        Assert.Equal(names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase), names);   // fully sorted
        Assert.Equal(601, names.Count);
        Assert.DoesNotContain("file_0007.txt", names);
        Assert.Contains("file_0100a.txt", names);
    }
}
