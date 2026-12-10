using Avalonia;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using BenchmarkDotNet.Attributes;

namespace Bevel.Benchmarks;

/// <summary>
/// The Filer's 100k pure-CPU paths (bevel-b8t): streamed sorted merge, full re-sort, viewport range
/// arithmetic, and local enumeration. The UI-thread paint/realization costs are measured by
/// <c>LargeFolderBudgetTests</c> instead — BDN cannot host Avalonia controls (see docs/perf.md).
/// </summary>
[MemoryDiagnoser]
public class FilerListBenchmarks
{
    [Params(10_000, 100_000)]
    public int Count;

    private ItemViewModel[] _items = null!;
    private List<List<ItemViewModel>> _batches32 = null!;
    private List<List<ItemViewModel>> _batches512 = null!;
    private readonly SortedItemList _merged = new();
    private string _dir = null!;
    private LocalFsProvider _provider = null!;
    private VfsPath _folder;

    [GlobalSetup]
    public void Setup()
    {
        // 10% folders (which sort first), varied sizes/dates/types so the re-sort does real work.
        var nodes = new BenchNode[Count];
        for (var i = 0; i < Count; i++)
        {
            var isFolder = i % 10 == 0;
            nodes[i] = new BenchNode(
                new VfsPath("file", $"/bench/item{i:D6}{(isFolder ? "" : ".dat")}"),
                isFolder ? VfsNodeKind.Folder : VfsNodeKind.File,
                isFolder ? null : (i * 7919L) % 5_000_000,
                DateTimeOffset.UtcNow.AddMinutes(-(i % 10_000)),
                isFolder ? "File folder" : "DAT File");
        }
        _items = nodes.Select(n => new ItemViewModel(n)).ToArray();

        // Current production chunk (32) and FM-180's candidate (512), each batch sorted with the
        // production order. Two benchmark methods compare them over the SAME items.
        _batches32 = SortedBatches(32);
        _batches512 = SortedBatches(512);

        List<List<ItemViewModel>> SortedBatches(int size)
        {
            var batches = new List<List<ItemViewModel>>(Count / size + 1);
            for (var start = 0; start < _items.Length; start += size)
                batches.Add(ItemView.OrderItems(
                    _items.Skip(start).Take(size), ItemView.SortColumn.Name, asc: true));
            return batches;
        }

        // Real local files for the enumeration benchmark (an empty file still costs a dir entry).
        _dir = Path.Combine(Path.GetTempPath(), "bevel-bench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        for (var i = 0; i < Count; i++)
            using (File.Create(Path.Combine(_dir, $"f{i:D6}.dat"))) { }
        _provider = new LocalFsProvider();
        _folder = new VfsPath("file", _dir);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Benchmark]
    public int MergeStream32() => Merge(_batches32);

    [Benchmark]
    public int MergeStream512() => Merge(_batches512);

    private int Merge(List<List<ItemViewModel>> batches)
    {
        _merged.Clear();
        foreach (var batch in batches)
            _merged.MergeSorted(batch, static (a, b) =>
                ItemView.CompareItems(a, b, ItemView.SortColumn.Name, asc: true));
        return _merged.Count;
    }

    [Benchmark]
    public int Resort()
        => ItemView.OrderItems(_items, ItemView.SortColumn.Size, asc: false).Count;

    [Benchmark]
    public int LayoutRange()
    {
        var layout = WrapLayout.Compute(Count, lineSpan: 800, itemWidth: 80, itemHeight: 72, horizontal: true);
        var (first, last) = layout.RangeFor(new Rect(0, (Count / 2.0) * 72, 800, 600), buffer: 600);
        return first + last;
    }

    [Benchmark]
    public async Task<int> EnumerateLocal()
    {
        var count = 0;
        await foreach (var _ in _provider.EnumerateAsync(_folder, new EnumerateOptions(), CancellationToken.None))
            count++;
        return count;
    }
}

/// <summary>Data-only VFS node — no stat, no icon, no file I/O beyond the benchmark's own files.</summary>
file sealed class BenchNode : IVfsNode
{
    public BenchNode(VfsPath path, VfsNodeKind kind, long? size, DateTimeOffset? modified, string type)
    {
        Path = path;
        Kind = kind;
        Size = size;
        Modified = modified;
        TypeDescription = type;
        DisplayName = path.FileName;
        IconKey = kind == VfsNodeKind.Folder ? IconKey.Folder() : IconKey.File(".dat");
    }

    public VfsPath Path { get; }
    public string DisplayName { get; }
    public VfsNodeKind Kind { get; }
    public bool MightHaveChildren => Kind == VfsNodeKind.Folder;
    public long? Size { get; }
    public DateTimeOffset? Modified { get; }
    public string TypeDescription { get; }
    public IconKey IconKey { get; }
    public VfsCapabilities Caps => VfsCapabilities.None;
}
