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
        Assert.Equal("40 bytes", b.SizeDisplay);
        var container = (Control)view.ItemsControl.ContainerFromItem(b)!;
        Assert.Contains(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(container)
            .OfType<TextBlock>(), t => t.Text == "40 bytes");
    }

    private static readonly TimeSpan SortTimeout = TimeSpan.FromSeconds(10);

    private static ItemViewModel[] Rows(ItemView view) =>
        ((IEnumerable<ItemViewModel>)view.ItemsControl.ItemsSource!).ToArray();

    [AvaloniaFact]
    public async Task Async_sort_of_large_list_preserves_every_item()
    {
        var view = new ItemView { ViewMode = ViewMode.Details };
        var window = new Window { Content = view, Width = 600, Height = 400 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            view.ResetItems();
            view.AddItems(Files());
            Dispatcher.UIThread.RunJobs();

            var expected = Rows(view).Reverse().ToArray();
            view.SortBy("size");   // the file sizes run opposite to the names
            await view.SortCompletion.WaitAsync(SortTimeout);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expected, Rows(view));
        }
        finally { window.Close(); }
    }

    // Only the background size comparison can open this gate. Reads by the UI (including
    // AddItems and ReconcileItems) always proceed, so they can change the listing mid-sort.
    private sealed class GatedFile(string name, long size) : IVfsNode
    {
        private readonly int _uiThread = Environment.CurrentManagedThreadId;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _resume = new();
        public int UiSizeReads { get; private set; }

        public long? Size
        {
            get
            {
                if (Environment.CurrentManagedThreadId == _uiThread)
                    UiSizeReads++;
                else if (_entered.TrySetResult() && !_resume.Wait(SortTimeout))
                    throw new TimeoutException("The test did not release the sort worker.");
                return size;
            }
        }

        public async Task WaitForWorker(Task sort)
        {
            await Task.WhenAny(_entered.Task, sort).WaitAsync(SortTimeout);
            Assert.False(sort.IsCompleted, "Sort finished without comparing the gated file on a worker.");
        }

        public void Release() => _resume.Set();

        public VfsPath Path { get; } = new("test", name);
        public string DisplayName => name;
        public VfsNodeKind Kind => VfsNodeKind.File;
        public bool MightHaveChildren => false;
        public DateTimeOffset? Modified => DateTimeOffset.UnixEpoch;
        public string TypeDescription => "Text Document";
        public IconKey IconKey => default;
        public VfsCapabilities Caps => default;
    }

    private static IVfsNode[] Files() => Enumerable.Range(0, 600)
        .Select(i => (IVfsNode)FakeNode.File($"file_{i:D4}.txt", size: 2 * (600 - i))).ToArray();

    private static ItemView StartSizeSort(GatedFile gate)
    {
        var view = new ItemView();
        view.ResetItems();
        view.AddItems([.. Files(), gate]);
        view.SortBy("size");
        return view;
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_background_sort_never_writes_the_previous_folders_rows_into_a_new_listing(bool streaming)
    {
        var gate = new GatedFile("old.txt", 1);
        var view = StartSizeSort(gate);
        var sort = view.SortCompletion;
        try
        {
            await gate.WaitForWorker(sort);
            IVfsNode[] next = [FakeNode.File("new_a.txt", 20), FakeNode.File("new_b.txt", 10)];
            if (streaming)
            {
                view.ResetItems();
                view.AddItems(next);
            }
            else view.Items = next;
        }
        finally { gate.Release(); }

        await sort.WaitAsync(SortTimeout);
        Assert.Equal(new[] { "new_b.txt", "new_a.txt" }, Rows(view).Select(r => r.DisplayName));
    }

    [AvaloniaFact]
    public async Task A_newer_sort_wins_even_when_the_older_sort_finishes_last()
    {
        // This name sorts first descending, but its size falls in the middle.
        var gate = new GatedFile("old.txt", 307);
        var view = StartSizeSort(gate);
        var older = view.SortCompletion;
        ItemViewModel[] expected;
        try
        {
            await gate.WaitForWorker(older);
            view.AddItems([FakeNode.File("late.txt", 21)]);
            expected = Rows(view).OrderByDescending(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
            view.SetSort("Name", ascending: false);
            await view.SortCompletion.WaitAsync(SortTimeout);
            Assert.Equal(expected, Rows(view));
        }
        finally { gate.Release(); }

        await older.WaitAsync(SortTimeout);
        Assert.Equal(expected, Rows(view));
    }

    [AvaloniaFact]
    public async Task Rows_that_arrive_or_change_during_a_background_sort_are_merged_in_order()
    {
        var first = new GatedFile("first.txt", 1);
        var view = StartSizeSort(first);
        var sort = view.SortCompletion;
        var growing = Rows(view).Single(r => r.DisplayName == "file_0042.txt");
        var late = new GatedFile("late.txt", 501);
        IVfsNode[] batch = [late, .. Enumerable.Range(0, 512)
            .Select(i => FakeNode.File($"new_{i:D4}.txt", size: 2 * i + 1))];
        var reload = Files().Where(n => n.DisplayName != "file_0007.txt")
            .Select(n => n.Path == growing.Path ? FakeNode.File(n.DisplayName, 9999) : n)
            .Concat(batch).Append(FakeNode.File("watcher.txt", 87)).ToArray();
        try
        {
            await first.WaitForWorker(sort);
            view.AddItems(batch);
            Assert.Equal(0, late.UiSizeReads);   // no duplicate sort as the batch arrives
            Assert.Contains(Rows(view), r => r.Node == late);
            view.ReconcileItems(reload);   // removes first and file_0007, changes the active key of file_0042
        }
        finally { first.Release(); }

        var last = FakeNode.File("last.txt", 37);
        try
        {
            await late.WaitForWorker(sort);   // even the catch-up must run off the UI thread
            view.AddItems([last]);            // a second batch while the first one is being merged
        }
        finally { late.Release(); }

        await sort.WaitAsync(SortTimeout);
        var rows = Rows(view);
        var expected = reload.Append(last).OrderBy(n => n.Size)
            .ThenBy(n => n.DisplayName, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(expected.Select(n => n.Path), rows.Select(r => r.Path));
        Assert.Same(growing, rows[^1]);
        Assert.Equal(9999, growing.Size);
    }
}
