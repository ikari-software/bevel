using System.Runtime.InteropServices;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Bevel.Core.Components;
using Bevel.Pal.Abstractions;
using Bevel.Taskbar.Components;
using Bevel.UI;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// The surface path: a component paints its own pixels into its own shared-memory region and the bar
/// blits them. Spec §3.3 makes this a PRIMITIVE rather than a parallel mode, so a component can be
/// entirely bar-rendered, entirely a surface, or a surface for the one region that needs arbitrary
/// pixels. Pixels never traverse the bus — only the FrameReady notification does.
///
/// <para>Task 3b: the transport is <see cref="SurfaceFrameBuffer"/>, not the append-only icon pool
/// Task 3 was (wrongly) written against. The transport's own contract is tested without a UI in
/// <c>Bevel.UI.Tests/SurfaceFrameBufferTests</c>; what is tested HERE is the bar's half — the
/// reader, the dimension refusal, and the host's size/inertness guarantees.</para>
/// </summary>
[Collection("TaskbarTheme")]
public class SurfaceFrameTests : IDisposable
{
    private const int MaxBytes = 64 * 64 * 4;

    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), $"bevel-surf-{Guid.NewGuid():n}");
    private readonly Dictionary<string, SurfaceFrameBuffer> _writers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SurfaceFrameBuffer> _readers = new(StringComparer.Ordinal);

    public SurfaceFrameTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var r in _readers.Values) r.Dispose();
        foreach (var w in _writers.Values) w.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>The component's end of a surface key: creates (once) the region it publishes into.
    /// Separate instance from <see cref="Reader"/> on purpose — writer and reader roles are distinct
    /// in production (different processes), and the tests should not quietly share one accessor.</summary>
    private SurfaceFrameBuffer Writer(string key, int maxBytes = MaxBytes)
    {
        if (!_writers.TryGetValue(key, out var w))
            _writers[key] = w = SurfaceFrameBuffer.CreateOrOpen(PathFor(key), maxBytes, isWriter: true);
        return w;
    }

    private SurfaceFrameBuffer Reader(string key, int maxBytes = MaxBytes)
    {
        if (!_readers.TryGetValue(key, out var r))
            _readers[key] = r = SurfaceFrameBuffer.CreateOrOpen(PathFor(key), maxBytes, isWriter: false);
        return r;
    }

    private string PathFor(string key) => Path.Combine(_dir, key.Replace(':', '_') + ".surf");

    /// <summary>The bar's reader over whatever regions this test has opened. Mirrors production's
    /// shape: a key-to-region resolver, with a miss returning null rather than throwing.</summary>
    private SurfaceFrameReader BarReader() =>
        new(key => _readers.TryGetValue(key, out var r) ? r : null);

    private static PalImage Solid(int w, int h, byte b, byte g, byte r, byte a = 255)
    {
        var px = new byte[w * h * 4];
        for (var i = 0; i < px.Length; i += 4) { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = a; }
        return new PalImage(w, h, px);
    }

    [AvaloniaFact]
    public void A_published_frame_is_read_into_the_bitmap()
    {
        Assert.True(Writer("inst-1:previews").TryPublish(Solid(8, 8, 10, 20, 30), frame: 1));
        _ = Reader("inst-1:previews");
        var target = new WriteableBitmap(new Avalonia.PixelSize(8, 8), new Avalonia.Vector(96, 96));
        Assert.True(BarReader().TryReadInto("inst-1:previews", target));
    }

    /// <summary>
    /// Task 3b's reason for existing, asserted through the BAR's own read path rather than only the
    /// transport's: a surface must show its SECOND frame. Task 3 shipped on <c>MmfBgraPool</c>,
    /// whose <c>TryAdd</c> is an idempotent no-op for an existing key, so this read returned frame
    /// 1's pixels while <c>_lastFrame</c> advanced, <c>TryAcceptFrame</c> returned true and a blit
    /// was posted for every frame — the screen frozen with every layer above it reporting success.
    /// </summary>
    [AvaloniaFact]
    public void A_second_published_frame_replaces_the_first_on_screen()
    {
        var writer = Writer("inst-1:stream");
        _ = Reader("inst-1:stream");
        var target = new WriteableBitmap(
            new Avalonia.PixelSize(8, 8), new Avalonia.Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        var reader = BarReader();

        Assert.True(writer.TryPublish(Solid(8, 8, 1, 2, 3), frame: 1));
        Assert.True(reader.TryReadInto("inst-1:stream", target));
        Assert.Equal(new byte[] { 1, 2, 3, 255 }, FirstPixel(target));

        Assert.True(writer.TryPublish(Solid(8, 8, 4, 5, 6), frame: 2));
        Assert.True(reader.TryReadInto("inst-1:stream", target));
        Assert.Equal(new byte[] { 4, 5, 6, 255 }, FirstPixel(target));
    }

    private static byte[] FirstPixel(WriteableBitmap bitmap)
    {
        using var buf = bitmap.Lock();
        var px = new byte[4];
        Marshal.Copy(buf.Address, px, 0, 4);
        return px;
    }

    [AvaloniaFact]
    public void An_unpublished_key_reads_false_without_throwing()
        => Assert.False(BarReader().TryReadInto(
            "nobody:here", new WriteableBitmap(new Avalonia.PixelSize(8, 8), new Avalonia.Vector(96, 96))));

    /// <summary>A region exists but its component has not published yet: still false, still no
    /// throw, and nothing garbage blitted.</summary>
    [AvaloniaFact]
    public void An_attached_region_with_no_frame_yet_reads_false()
    {
        _ = Writer("inst-1:silent");
        _ = Reader("inst-1:silent");
        Assert.False(BarReader().TryReadInto(
            "inst-1:silent", new WriteableBitmap(new Avalonia.PixelSize(8, 8), new Avalonia.Vector(96, 96))));
    }

    // Review Focus 2 — a surface whose component never publishes must keep its declared size.
    [AvaloniaFact]
    public void A_surface_with_no_frame_keeps_its_declared_intrinsic_size()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var view = host.CreateView(
            new SurfacePrimitive("previews", 320, 98, "Recent items", "List"), "inst-1");
        Assert.Equal(320, view.Width);
        Assert.Equal(98, view.Height);
    }

    /// <summary>
    /// Review Focus 2 — a component OVERPUBLISHES to its OWN surface, and that surface must stay
    /// safely empty at its declared intrinsic size rather than collapsing or tearing the bar's
    /// layout.
    ///
    /// <para>Task 3's version of this test was miswired (carried finding, Task 3b): it wrote the
    /// oversized blob under <c>"inst-1:huge"</c> and then asserted "nothing readable" against the
    /// surface's real key <c>"inst-1:previews"</c> — two unrelated keys, so the two assertions were
    /// logically independent and removing either left the other passing, while the size assertions
    /// held unconditionally from <c>CreateView</c>. This version drives the SAME surface the whole
    /// way through: the oversized publish targets the surface's own region, and the read that must
    /// come back empty reads that same region.</para>
    ///
    /// <para>What each assertion actually discriminates (fix round 1, Finding 12 — the original
    /// version of this note claimed the read-back assertion pinned the transport's <c>bgraLen</c>
    /// validation, and it does not: with that validation gone, <c>width</c>/<c>height</c> read 0 and
    /// the size-checked overload refuses on <c>0 != 32</c> anyway). Delete the writer's
    /// <c>maxBgraBytes</c> guard and the FIRST assertion fails — the oversized <c>WriteArray</c>
    /// throws instead of returning false. The read-back and all-transparent assertions are the
    /// evidence that the refusal happened BEFORE shared memory was touched: a transport that wrote
    /// the pixels and only then refused would leave this surface partially scribbled on, which is
    /// the "collapsing or tearing the bar's layout" half of the Review Focus.</para>
    /// </summary>
    [AvaloniaFact]
    public void A_component_overpublishing_to_its_own_surface_leaves_it_empty_at_its_declared_size()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var primitive = new SurfacePrimitive("previews", 32, 16, "Recent items", "List");
        var view = host.CreateView(primitive, "inst-1");

        // The region is sized for exactly this surface's declared 32x16. The component publishes a
        // 256x256 frame into it — the same key the bar reads, not a decoy.
        const string key = "inst-1:previews";
        var writer = Writer(key, maxBytes: 32 * 16 * 4);
        _ = Reader(key, maxBytes: 32 * 16 * 4);

        Assert.False(writer.TryPublish(Solid(256, 256, 1, 2, 3), frame: 1));

        // Refused BEFORE touching shared memory, so the surface the bar reads is still empty.
        Assert.False(BarReader().TryReadInto(key, host.BitmapFor("inst-1", "previews")!));

        // And the surface it leaves behind is fully transparent, not partially scribbled on.
        var bitmap = host.BitmapFor("inst-1", "previews")!;
        using (var buf = bitmap.Lock())
        {
            var all = new byte[buf.RowBytes * bitmap.PixelSize.Height];
            Marshal.Copy(buf.Address, all, 0, all.Length);
            Assert.All(all, b => Assert.Equal(0, b));
        }

        // Layout stays honest: the declared intrinsic size, not collapsed and not torn.
        Assert.Equal(32, view.Width);
        Assert.Equal(16, view.Height);
    }

    // Review Focus 2 — a mismatched blit tears rather than fails, so it must be refused. Fix round
    // 1, Finding 4: SurfaceFrameReader.TryReadInto's width/height guard (the one line whose removal
    // corrupts memory rather than merely misrendering) had no test at all — deleting it kept the
    // whole suite green. Task 3b moves the guard INTO the transport, where it also refuses before
    // any pixel is copied; the behaviour this pins is unchanged.
    [AvaloniaFact]
    public void A_published_frame_whose_dimensions_do_not_match_the_target_is_refused()
    {
        Assert.True(Writer("inst-1:mismatch").TryPublish(Solid(8, 8, 1, 2, 3), frame: 1));
        _ = Reader("inst-1:mismatch");
        var target = new WriteableBitmap(new Avalonia.PixelSize(16, 16), new Avalonia.Vector(96, 96));
        Assert.False(BarReader().TryReadInto("inst-1:mismatch", target));
    }

    /// <summary>
    /// Stacks-switchover Task 4, end-to-end: the refusal mechanism above already existed (Task 3b);
    /// what this task adds is that <see cref="SurfaceHost.CreateView"/>'s bitmap size now depends on
    /// <see cref="SurfaceHost.Scale"/>. A frame sized for the OLD, unscaled 1x intrinsic size — what
    /// a component that ignored the pushed scale would publish — must now be refused, because the
    /// host's own bitmap is no longer 1x. Delete the <c>* scale</c> from <c>CreateView</c>'s device-
    /// size calculation and this fails: the bitmap goes back to 32x16, the "wrong" 32x16 publish
    /// below suddenly matches, and the regression this task exists to close (soft pixels on a HiDPI
    /// display) ships silently.
    /// </summary>
    [AvaloniaFact]
    public void A_frame_sized_for_the_old_1x_intrinsic_size_is_refused_once_the_host_is_scaled()
    {
        var host = new SurfaceHost(new SurfaceOwnership()) { Scale = 2.0 };
        var primitive = new SurfacePrimitive("previews", 32, 16, "Recent items", "List");
        host.CreateView(primitive, "inst-1");

        const string key = "inst-1:previews";
        var writer = Writer(key, maxBytes: 64 * 32 * 4);
        _ = Reader(key, maxBytes: 64 * 32 * 4);
        var bitmap = host.BitmapFor("inst-1", "previews")!;
        Assert.Equal(64, bitmap.PixelSize.Width);
        Assert.Equal(32, bitmap.PixelSize.Height);

        // Published at the UNSCALED 32x16 — a component that never looked at the pushed scale.
        Assert.True(writer.TryPublish(Solid(32, 16, 1, 2, 3), frame: 1));
        Assert.False(BarReader().TryReadInto(key, bitmap));

        // The CORRECTLY-sized 64x32 publish (32*2 x 16*2) is accepted.
        Assert.True(writer.TryPublish(Solid(64, 32, 4, 5, 6), frame: 2));
        Assert.True(BarReader().TryReadInto(key, bitmap));
    }

    /// <summary>
    /// Fix round 1, item 1 — the end-to-end regression the bitmap-rebuild fix exists to prevent. A
    /// surface created at 1x works; the scale then changes WHILE it is already live (the window
    /// moves to a different-DPI monitor, say); without <see cref="SurfaceHost.PushTheme"/> rebuilding
    /// the bitmap, every subsequent frame — even one correctly sized for the NEW scale — would be
    /// refused forever by the OLD bitmap's PixelSize, with nothing distinguishing that from ordinary
    /// staleness. This drives the bitmap handle ACROSS the rescale (via <see
    /// cref="SurfaceHost.BitmapFor"/>, read fresh each time, exactly as
    /// <c>ComponentBarHost.PaintTargetFor</c> does) rather than capturing it once, which is what
    /// would hide a failure to rebuild: a captured 1x bitmap reference would just go on being a
    /// valid (if orphaned) target that 1x frames keep satisfying, masking the exact bug this guards.
    /// </summary>
    [AvaloniaFact]
    public void A_surface_already_live_at_1x_keeps_accepting_frames_after_the_bar_rescales_to_2x()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var primitive = new SurfacePrimitive("previews", 32, 16, "Recent items", "List");
        host.CreateView(primitive, "inst-1");

        const string key = "inst-1:previews";
        var writer = Writer(key, maxBytes: 64 * 32 * 4);
        _ = Reader(key, maxBytes: 64 * 32 * 4);

        // Works at 1x, before any rescale.
        Assert.True(writer.TryPublish(Solid(32, 16, 1, 2, 3), frame: 1));
        Assert.True(BarReader().TryReadInto(key, host.BitmapFor("inst-1", "previews")!));

        // The bar rescales — the SAME call OnThemeChanged makes on a live DPI change.
        host.Scale = 2.0;
        host.PushTheme(new Dictionary<string, string>());

        // The component, now told 2.0 via the identical push, re-publishes at the new device size.
        // Re-reads BitmapFor fresh (see this test's own doc on why a captured handle would lie).
        Assert.True(writer.TryPublish(Solid(64, 32, 4, 5, 6), frame: 2));
        Assert.True(BarReader().TryReadInto(key, host.BitmapFor("inst-1", "previews")!));
    }

    // Review Focus 3 — a dead component's last image must not persist.
    [AvaloniaFact]
    public void A_frame_for_an_inert_instance_is_refused_by_the_host()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        host.CreateView(new SurfacePrimitive("previews", 32, 16, "P", "Image"), "inst-1");
        var slot = host.SlotOf("inst-1", "previews");
        Assert.True(host.TryAcceptFrame("inst-1", slot, 1));
        host.MarkInert("inst-1");
        Assert.False(host.TryAcceptFrame("inst-1", slot, 2));
    }

    [AvaloniaFact]
    public void A_surface_view_is_the_bitmap_the_reader_paints_into()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var primitive = new SurfacePrimitive("previews", 8, 8, "P", "Image");
        host.CreateView(primitive, "inst-1");
        Assert.NotNull(host.BitmapFor("inst-1", "previews"));
    }

    // A hard constraint from the task brief, not merely a Review Focus: "A frame for an inert
    // instance must not paint, and the last good image must not stay on screen: a stale image is
    // indistinguishable from a working component." TryAcceptFrame refusing FUTURE frames (above)
    // does not by itself guarantee this — the bitmap could still show whatever the LAST accepted
    // frame painted. This drives MarkInert directly (SurfaceHost's own seam) rather than through
    // SurfaceFrameReader, so it isolates MarkInert's clearing behaviour from the read path.
    [AvaloniaFact]
    public void Marking_inert_clears_the_last_painted_frame_so_it_does_not_linger_on_screen()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        host.CreateView(new SurfacePrimitive("previews", 4, 4, "P", "Image"), "inst-1");
        var bitmap = host.BitmapFor("inst-1", "previews")!;

        // Paint a known non-zero frame directly, simulating what a prior accepted FrameReady would
        // have left behind (the read path itself is SurfaceFrameReader's own job, tested above).
        using (var buf = bitmap.Lock())
        {
            var row = new byte[buf.RowBytes];
            for (var i = 0; i < row.Length; i += 4) { row[i] = 10; row[i + 1] = 20; row[i + 2] = 30; row[i + 3] = 255; }
            for (var y = 0; y < bitmap.PixelSize.Height; y++)
                Marshal.Copy(row, 0, buf.Address + y * buf.RowBytes, row.Length);
        }

        host.MarkInert("inst-1");
        Dispatcher.UIThread.RunJobs();   // MarkInert posts the clear rather than blocking its caller

        using var after = bitmap.Lock();
        var cleared = new byte[after.RowBytes];
        Marshal.Copy(after.Address, cleared, 0, cleared.Length);
        Assert.All(cleared, b => Assert.Equal(0, b));
    }
}
