using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Xunit;
using Xunit.Abstractions;

namespace Bevel.FileManager.Tests;

/// <summary>
/// The CI-side half of bevel-b8t: coarse budgets that fail on a complexity regression (an O(n²)
/// realization, a streaming insert collapse), not on runner variance. The precise numbers from
/// <c>FilerListBenchmarks</c> and the spec targets live in docs/perf.md.
/// </summary>
public sealed class LargeFolderBudgetTests
{
    private const int N = 100_000;
    private readonly ITestOutputHelper _out;

    public LargeFolderBudgetTests(ITestOutputHelper output) => _out = output;

    private static IVfsNode[] Nodes()
    {
        var nodes = new IVfsNode[N];
        for (var i = 0; i < N; i++)
        {
            var folder = i % 10 == 0;
            nodes[i] = new BudgetNode(
                new VfsPath("file", $"/bulk/{(folder ? "d" : "f")}{i:D6}{(folder ? "" : ".dat")}"),
                folder ? VfsNodeKind.Folder : VfsNodeKind.File,
                folder ? null : (i * 7919L) % 5_000_000,
                DateTimeOffset.UtcNow.AddMinutes(-(i % 10_000)),
                folder ? "File folder" : "DAT File");
        }
        return nodes;
    }

    [AvaloniaTheory]
    [InlineData(ViewMode.LargeIcons)]
    [InlineData(ViewMode.SmallIcons)]
    [InlineData(ViewMode.List)]
    [InlineData(ViewMode.Thumbnails)]
    [InlineData(ViewMode.Details)]
    public void Every_view_mode_realizes_a_bounded_number_of_rows_at_100k(ViewMode mode)
    {
        var view = new ItemView { ViewMode = mode };
        var window = new Window { Content = view, Width = 600, Height = 500 };
        window.Show();
        Dispatcher.UIThread.RunJobs();      // OnLoaded applies the mode's panel before items arrive
        view.Items = Nodes();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var realized = view.ItemsControl.GetRealizedContainers().Count();
        _out.WriteLine($"{mode}: {realized} realized containers");
        Assert.True(realized is > 0 and < 400,
            $"{mode} realized {realized} of 100k rows — the panel is not viewport-bounded");
        window.Close();
    }

    [AvaloniaFact]
    public void First_batch_paints_within_budget()
    {
        const int batch = 512;
        var nodes = Nodes()[..batch];
        var times = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var view = new ItemView { ViewMode = ViewMode.Details };
            var window = new Window { Content = view, Width = 900, Height = 600 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var sw = Stopwatch.StartNew();
            view.AddItems(nodes);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            sw.Stop();
            times.Add(sw.Elapsed.TotalMilliseconds);
            window.Close();
        }

        // Warm one discarded above; this is the average of the next four. Generous: spec target is
        // 250 ms for the first 200 rows of a 100k load; this also covers control construction/layout
        // on a CI runner, not just the steady-state hot path.
        var average = times.Skip(1).Average();
        _out.WriteLine($"first batch: {string.Join(", ", times.Select(t => t.ToString("F1")))} ms; avg(excl. warm) {average:F1} ms");
        Assert.True(average < 1000, $"first batch averaged {average:F1} ms (budget 1000 ms; spec target 250 ms)");
    }

    [AvaloniaFact]
    public void Resort_100k_within_budget()
    {
        var nodes = Nodes();
        var items = nodes.Select(n => new ItemViewModel(n)).ToArray();

        // Warm up (JIT + first-touch allocations), then measure the same production routine the
        // header click calls.
        for (var w = 0; w < 2; w++) ItemView.OrderItems(items, ItemView.SortColumn.Size, asc: false);
        var times = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            var sorted = ItemView.OrderItems(items, ItemView.SortColumn.Size, asc: false);
            sw.Stop();
            Assert.Equal(N, sorted.Count);
            times.Add(sw.Elapsed.TotalMilliseconds);
        }

        var average = times.Average();
        _out.WriteLine($"re-sort: {string.Join(", ", times.Select(t => t.ToString("F1")))} ms; avg {average:F1} ms");
        Assert.True(average < 500,
            $"100k re-sort averaged {average:F1} ms (budget 500 ms; spec target 150 ms)");
    }

    private sealed record BudgetNode(
        VfsPath Path,
        VfsNodeKind Kind,
        long? Size,
        DateTimeOffset? Modified,
        string TypeDescription) : IVfsNode
    {
        public string DisplayName => Path.FileName;
        public bool MightHaveChildren => Kind == VfsNodeKind.Folder;
        public IconKey IconKey => Kind == VfsNodeKind.Folder ? IconKey.Folder() : IconKey.File(".dat");
        public VfsCapabilities Caps => VfsCapabilities.None;
    }

}
