using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Bevel.Pal.Abstractions;
using Bevel.Pal.Fake;
using Bevel.UI;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>
/// bevel-ioxx: a row shows the theme's vector glyph at once and swaps to a real bitmap when it
/// arrives — a content preview in Thumbnails view, or the file's own native icon for a bundle.
/// And because the load starts on ATTACH, only realized rows ever ask: the reason the card had to
/// wait for bevel-rzz's virtualizing panel before wiring real images in.
/// </summary>
public sealed class ItemImageTests
{
    /// <summary>A local file node (the only scheme the PAL can load from).</summary>
    static IVfsNode File(string name, IconKey? key = null) => new ImageTestNode
    {
        Path = new VfsPath("file", "/tmp/" + name),
        DisplayName = name,
        Kind = VfsNodeKind.File,
        Size = 3,
        Modified = DateTimeOffset.UtcNow,
        TypeDescription = "Image",
        IconKey = key ?? IconKey.File(System.IO.Path.GetExtension(name)),
    };

    static (ItemView view, Window window, CountingThumbnails thumbs) Show(int w = 640, int h = 420)
    {
        var thumbs = new CountingThumbnails();
        var view = new ItemView { ViewMode = ViewMode.Thumbnails };
        view.SetImageLoaders(new IconLoader(new FakeIconProvider()), thumbs);
        var window = new Window { Content = view, Width = w, Height = h };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        view.ResetItems();
        return (view, window, thumbs);
    }

    static ItemImage ImageOf(ItemView view, int index)
    {
        var container = view.ItemsControl.ContainerFromIndex(index)
                        ?? throw new InvalidOperationException($"item {index} is not realized");
        return container.GetVisualDescendants().OfType<ItemImage>().First();
    }

    [AvaloniaFact]
    public void Shows_glyph_first_then_swaps_to_the_preview()
    {
        // Directly, with a gated provider, so "before the task completes" is deterministic: the glyph
        // must already be in the tree while the decode is still running.
        var gated = new GatedThumbnails();
        var icons = new IconLoader(new FakeIconProvider());
        var image = new ItemImage(icons, new PreviewLoader(icons, gated, maxPixelSize: 192))
        {
            Key = IconKey.File(".png"), Size = 96, LocalPath = "/tmp/photo.png", Stamp = 1, WantPreview = true,
        };
        var window = new Window { Content = image, Width = 200, Height = 200 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.IsType<GlyphIcon>(image.Child);

        gated.Release();
        DispatcherPump.PumpUntil(() => image.Child is Image);
        Assert.IsType<Image>(image.Child);
    }

    static IVfsNode AtStamp(string name, DateTimeOffset modified) => new ImageTestNode
    {
        Path = new VfsPath("file", "/tmp/" + name),
        DisplayName = name,
        Kind = VfsNodeKind.File,
        Modified = modified,
        TypeDescription = "Image",
        IconKey = IconKey.File(".png"),
    };

    [AvaloniaFact]
    public void Reconcile_refreshes_an_already_realized_thumbnail()
    {
        var t0 = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
        var t1 = t0.AddMinutes(1);
        var thumbs = new CountingThumbnails();
        var view = new ItemView { ViewMode = ViewMode.Thumbnails };
        view.SetImageLoaders(new IconLoader(new FakeIconProvider()), thumbs);
        var window = new Window { Content = view, Width = 640, Height = 420 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        view.ResetItems();

        view.AddItems(new[] { AtStamp("photo.png", t0) });
        DispatcherPump.PumpUntil(() => ImageOf(view, 0).Child is Image);
        Assert.Equal(t0.UtcTicks, ImageOf(view, 0).Stamp);
        var callsBefore = thumbs.Calls;

        view.ReconcileItems(new[] { AtStamp("photo.png", t1) });
        DispatcherPump.PumpUntil(() => thumbs.Calls > callsBefore);

        Assert.Equal(t1.UtcTicks, ImageOf(view, 0).Stamp);
        window.Close();
    }

    [AvaloniaFact]
    public void Only_realized_rows_request_previews()
    {
        var (view, _, thumbs) = Show(600, 400);
        view.AddItems(Enumerable.Range(0, 5000).Select(i => File($"p{i:D4}.png")).ToArray());

        DispatcherPump.PumpUntil(() => thumbs.Calls > 0);
        Dispatcher.UIThread.RunJobs();

        // 120x142 cells in a 600x400 pane: a few dozen realized rows, not the folder.
        Assert.True(thumbs.Calls < 200, $"{thumbs.Calls} preview requests for 5000 files — the load is not attached-row bound");
    }

    [AvaloniaFact]
    public void File_without_a_preview_keeps_its_glyph()
    {
        var (view, _, thumbs) = Show();
        view.AddItems(new[] { File("notes.txt") });   // the fake provider cannot decode text
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0, thumbs.Calls);                // CanPreview gated it before any async hop
        Assert.IsType<GlyphIcon>(ImageOf(view, 0).Child);
    }

    /// <summary>Holds every decode until <see cref="Release"/> — proves the glyph is shown first.</summary>
    sealed class GatedThumbnails : IThumbnailProvider
    {
        private readonly FakeThumbnailProvider _inner = new();
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _gate.TrySetResult();

        public bool CanPreview(string path) => _inner.CanPreview(path);

        public async ValueTask<PalImage?> GetThumbnailAsync(string path, int maxPixelSize, CancellationToken ct = default)
        {
            await _gate.Task.ConfigureAwait(false);
            return await _inner.GetThumbnailAsync(path, maxPixelSize, ct).ConfigureAwait(false);
        }
    }

    sealed class CountingThumbnails : IThumbnailProvider
    {
        private readonly FakeThumbnailProvider _inner = new();
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public bool CanPreview(string path) => _inner.CanPreview(path);

        public ValueTask<PalImage?> GetThumbnailAsync(string path, int maxPixelSize, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            return _inner.GetThumbnailAsync(path, maxPixelSize, ct);
        }
    }
}

file sealed class ImageTestNode : IVfsNode
{
    public VfsPath Path { get; init; }
    public string DisplayName { get; init; } = "";
    public VfsNodeKind Kind { get; init; }
    public bool MightHaveChildren { get; init; }
    public long? Size { get; init; }
    public DateTimeOffset? Modified { get; init; }
    public string TypeDescription { get; init; } = "";
    public IconKey IconKey { get; init; }
    public VfsCapabilities Caps { get; init; }
}
