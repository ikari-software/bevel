using System.Collections;
using System.Collections.Specialized;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core.Vfs;
using Bevel.FileManager;
using Bevel.FileManager.Components;
using Bevel.FileManager.FileOperations;

namespace Bevel.Benchmarks;

/// <summary>
/// End-to-end Filer 100k probe for bevel-b8t, run by <c>--measure-filer-100k</c>. Creates a real
/// temp folder of 100k files, opens it in the actual <see cref="FileManagerWindow"/> on the UI thread,
/// and measures: first-200-row merge and paint, enumeration completion, a 100k re-sort, scroll-frame
/// render times, and managed/working-set growth.
///
/// This is NOT the packaged app on a physical display: it drives the real VFS/controller/view on
/// headless Skia, so frame numbers are a UI-pipeline proxy, not a vsync measurement. It exists
/// because the alternative was leaving the spec rows unmeasured.
/// </summary>
internal static class FilerWindowPerfProbe
{
    private const int FileCount = 100_000;

    public static void Run()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bevel-perf100k-" + Guid.NewGuid().ToString("N"));
        var fixture = Stopwatch.StartNew();
        Directory.CreateDirectory(dir);
        for (var i = 0; i < FileCount; i++)
            using (File.Create(Path.Combine(dir, $"f{i:D6}.dat"))) { }
        Console.WriteLine($"fixture: {FileCount:N0} files in {fixture.Elapsed.TotalSeconds:F1}s");

        var managedBefore = Managed();
        var root = new VfsRoot();
        root.Register(new LocalFsProvider());
        var controller = new FileManagerController(root, new FileOperationService(root, new DefaultConflictHandler()));
        var win = new FileManagerWindow { Width = 1280, Height = 800 };
        win.SetVfsRoot(root);
        win.Show();
        PumpOnce();
        var itemView = win.GetVisualDescendants().OfType<ItemView>().First();
        PumpOnce();

        long? rows200Ms = null, firstPaintMs = null, completeMs = null, completePaintMs = null;
        var sw = Stopwatch.StartNew();
        itemView.ItemsControl.PropertyChanged += (_, e) =>
        {
            if (e.Property == ItemsControl.ItemsSourceProperty)
                Attach(itemView.ItemsControl.ItemsSource);
        };

        void Attach(object? source)
        {
            if (source is not INotifyCollectionChanged changed) return;
            changed.CollectionChanged += (_, _) =>
            {
                var count = RowCount(itemView);
                if (rows200Ms is null && count >= 200)
                {
                    rows200Ms = sw.ElapsedMilliseconds;
                    win.UpdateLayout();
                    win.CaptureRenderedFrame();
                    firstPaintMs = sw.ElapsedMilliseconds;
                }
                if (count == FileCount)
                {
                    completeMs = sw.ElapsedMilliseconds;
                    win.UpdateLayout();
                    win.CaptureRenderedFrame();
                    completePaintMs = sw.ElapsedMilliseconds;
                }
            };
        }
        Attach(itemView.ItemsControl.ItemsSource);

        win.SetController(controller, new VfsPath("file", dir));
        // SetController applies the folder's saved/default view (Large Icons without a settings
        // service). The spec measures Details, so force it before the first batch arrives.
        itemView.ViewMode = ViewMode.Details;
        PumpUntil(() => completePaintMs is not null, TimeSpan.FromSeconds(90));
        sw.Stop();
        Console.WriteLine($"open: first >=200 rows {rows200Ms} ms; first painted frame {firstPaintMs} ms; " +
                          $"100k merged {completeMs} ms; complete frame {completePaintMs} ms");
        Console.WriteLine($"realized rows after load: {itemView.ItemsControl.GetRealizedContainers().Count():N0}");

        // Re-sort through the production path (SortAsync: snapshot off-thread, one Reset).
        var sortDone = false;
        long sortMs = 0;
        var sortSw = Stopwatch.StartNew();
        var source = (INotifyCollectionChanged)itemView.ItemsControl.ItemsSource;
        NotifyCollectionChangedEventHandler onReset = (_, e) =>
        {
            if (e.Action != NotifyCollectionChangedAction.Reset || sortDone) return;
            sortDone = true;
            sortMs = sortSw.ElapsedMilliseconds;
        };
        source.CollectionChanged += onReset;
        itemView.SortBy("size");
        PumpUntil(() => sortDone, TimeSpan.FromSeconds(30));
        source.CollectionChanged -= onReset;
        Console.WriteLine($"re-sort by size through ItemView: {sortMs} ms");

        // Memory after the load and sort settle (GC first, so it is live data, not garbage).
        var managedAfter = Managed();
        using (var proc = Process.GetCurrentProcess())
        {
            proc.Refresh();
            Console.WriteLine($"memory: managed {managedAfter / 1048576.0:F1} MiB " +
                              $"(delta from empty shell {Math.Max(0, managedAfter - managedBefore) / 1048576.0:F1} MiB); " +
                              $"working set {proc.WorkingSet64 / 1048576.0:F1} MiB (total process)");
        }

        // Scroll through the whole range in viewport-sized steps, forcing layout + a rendered frame
        // each time. First 10 are warmup; the measured 120 include the compositor-free render cost.
        var scroller = itemView.GetVisualDescendants().OfType<ScrollViewer>()
            .First(s => s.Name == "ItemsScroller");
        var max = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
        var step = Math.Max(1, scroller.Viewport.Height * 0.8);
        var offset = 0.0;
        for (var i = 0; i < 10; i++)
        {
            offset = NextOffset(offset, step, max);
            scroller.Offset = new Vector(0, offset);
            win.UpdateLayout();
            win.CaptureRenderedFrame();
        }
        var frameTimes = new List<double>(120);
        for (var i = 0; i < 120; i++)
        {
            offset = NextOffset(offset, step, max);
            scroller.Offset = new Vector(0, offset);
            var frame = Stopwatch.StartNew();
            win.UpdateLayout();
            win.CaptureRenderedFrame();
            frameTimes.Add(frame.Elapsed.TotalMilliseconds);
        }
        frameTimes.Sort();
        Console.WriteLine(
            $"scroll frames: n={frameTimes.Count} mean={frameTimes.Average():F2} ms " +
            $"median={frameTimes[frameTimes.Count / 2]:F2} ms p95={frameTimes[(int)(frameTimes.Count * 0.95)]:F2} ms " +
            $"max={frameTimes[^1]:F2} ms (>16.67 ms misses 60 fps)");
        var empty = itemView.GetVisualDescendants().OfType<ItemImage>().Count(i => i.Child is null);
        Console.WriteLine($"realized rows after scroll: {itemView.ItemsControl.GetRealizedContainers().Count():N0}; empty ItemImage slots: {empty}");

        win.Close();
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }

        MeasureOneThousandRows();
    }

    /// <summary>The spec's other open row: a 1k folder, fully merged and painted. Short enough to
    /// measure with the same real window without a second fixture directory in the way.</summary>
    private static void MeasureOneThousandRows()
    {
        const int count = 1000;
        var dir = Path.Combine(Path.GetTempPath(), "bevel-perf1k-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        for (var i = 0; i < count; i++)
            using (File.Create(Path.Combine(dir, $"f{i:D4}.dat"))) { }

        var root = new VfsRoot();
        root.Register(new LocalFsProvider());
        var controller = new FileManagerController(root, new FileOperationService(root, new DefaultConflictHandler()));
        var win = new FileManagerWindow { Width = 1280, Height = 800 };
        win.SetVfsRoot(root);
        win.Show();
        PumpOnce();
        var itemView = win.GetVisualDescendants().OfType<ItemView>().First();
        long? merged = null, painted = null;
        var sw = Stopwatch.StartNew();
        itemView.ItemsControl.PropertyChanged += (_, e) =>
        {
            if (e.Property == ItemsControl.ItemsSourceProperty)
                Attach(itemView.ItemsControl.ItemsSource);
        };

        void Attach(object? source)
        {
            if (source is not INotifyCollectionChanged changed) return;
            changed.CollectionChanged += (_, _) =>
            {
                if (RowCount(itemView) < count) return;
                merged ??= sw.ElapsedMilliseconds;
                win.UpdateLayout();
                win.CaptureRenderedFrame();
                painted ??= sw.ElapsedMilliseconds;
            };
        }
        Attach(itemView.ItemsControl.ItemsSource);

        win.SetController(controller, new VfsPath("file", dir));
        itemView.ViewMode = ViewMode.Details;
        PumpUntil(() => painted is not null, TimeSpan.FromSeconds(10));
        Console.WriteLine($"1k open: merged {merged} ms; painted frame {painted} ms");
        win.Close();
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }

    private static double NextOffset(double offset, double step, double max)
    {
        offset += step;
        return offset > max ? 0 : offset;
    }

    private static long Managed()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    private static int RowCount(ItemView view)
        => view.ItemsControl.ItemsSource is IList list ? list.Count : 0;

    private static void PumpOnce()
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(1);
        Dispatcher.UIThread.RunJobs();
    }

    private static void PumpUntil(Func<bool> done, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!done())
        {
            Dispatcher.UIThread.RunJobs();
            if (DateTime.UtcNow > deadline) throw new TimeoutException("100k operation timed out.");
            Thread.Sleep(1);
        }
        Dispatcher.UIThread.RunJobs();
    }
}
