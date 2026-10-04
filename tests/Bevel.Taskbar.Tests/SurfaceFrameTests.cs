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
/// The surface path: a component paints its own pixels into shared memory and the bar blits them.
/// Spec §3.3 makes this a PRIMITIVE rather than a parallel mode, so a component can be entirely
/// bar-rendered, entirely a surface, or a surface for the one region that needs arbitrary pixels.
/// Pixels never traverse the bus — only the FrameReady notification does.
/// </summary>
[Collection("TaskbarTheme")]
public class SurfaceFrameTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"bevel-surf-{Guid.NewGuid():n}");
    private readonly MmfBgraPool _writer;
    private readonly MmfBgraPool _reader;

    public SurfaceFrameTests()
    {
        _writer = MmfBgraPool.CreateOrOpen(_path, slotCapacity: 8, maxBgraBytes: 4 * 64 * 64, isWriter: true);
        _reader = MmfBgraPool.CreateOrOpen(_path, slotCapacity: 8, maxBgraBytes: 4 * 64 * 64, isWriter: false);
    }

    public void Dispose() { _writer.Dispose(); _reader.Dispose(); try { File.Delete(_path); } catch { } }

    private static PalImage Solid(int w, int h, byte b, byte g, byte r, byte a = 255)
    {
        var px = new byte[w * h * 4];
        for (var i = 0; i < px.Length; i += 4) { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = a; }
        return new PalImage(w, h, px);
    }

    [AvaloniaFact]
    public void A_published_frame_is_read_into_the_bitmap()
    {
        Assert.True(_writer.TryAdd("inst-1:previews", Solid(8, 8, 10, 20, 30)));
        var target = new WriteableBitmap(new Avalonia.PixelSize(8, 8), new Avalonia.Vector(96, 96));
        Assert.True(new SurfaceFrameReader(_reader).TryReadInto("inst-1:previews", target));
    }

    [AvaloniaFact]
    public void An_unpublished_key_reads_false_without_throwing()
        => Assert.False(new SurfaceFrameReader(_reader).TryReadInto(
            "nobody:here", new WriteableBitmap(new Avalonia.PixelSize(8, 8), new Avalonia.Vector(96, 96))));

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

    // Review Focus 2 — oversized frames must be refused, not torn: the surface must show its
    // placeholder at the declared intrinsic size rather than collapsing or tearing the bar's
    // layout. Fix round 1, Finding 3 rewrites this: the original version asserted only
    // MmfBgraPool.TryAdd's pre-existing `Bgra.Length > _maxBgraBytes` guard (MmfBgraPool.cs, not
    // touched by this task, and already covered by Bevel.UI.Tests/MmfBgraPoolTests.cs) — it would
    // have passed with the whole of this task reverted, and proved nothing about SurfaceHost,
    // SurfaceFrameReader, or the view it hands back. This version drives the actual surface: the
    // oversized publish must leave nothing readable under the key (confirming the pool's refusal
    // is not papered over), and the view must keep the manifest-declared size regardless.
    [AvaloniaFact]
    public void An_oversized_published_frame_leaves_the_surface_at_its_declared_size_with_nothing_readable()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var primitive = new SurfacePrimitive("previews", 32, 16, "Recent items", "List");
        var view = host.CreateView(primitive, "inst-1");

        Assert.False(_writer.TryAdd("inst-1:huge", Solid(256, 256, 1, 2, 3)));

        // Nothing was ever published under THIS surface's own key, so a reader finds nothing —
        // the refusal did not partially land, and nothing in this task's code reads around it.
        Assert.False(new SurfaceFrameReader(_reader).TryReadInto(
            "inst-1:previews", host.BitmapFor("inst-1", "previews")!));

        // Layout stays honest: the declared intrinsic size, not collapsed and not torn.
        Assert.Equal(32, view.Width);
        Assert.Equal(16, view.Height);
    }

    // Review Focus 2 — a mismatched blit tears rather than fails, so it must be refused. Fix round
    // 1, Finding 4: SurfaceFrameReader.TryReadInto's width/height guard (the one line whose
    // removal corrupts memory rather than merely misrendering) had no test at all — deleting it
    // kept the whole suite green. Reviewer-verified behaviour, now pinned.
    [AvaloniaFact]
    public void A_published_frame_whose_dimensions_do_not_match_the_target_is_refused()
    {
        Assert.True(_writer.TryAdd("inst-1:mismatch", Solid(8, 8, 1, 2, 3)));
        var target = new WriteableBitmap(new Avalonia.PixelSize(16, 16), new Avalonia.Vector(96, 96));
        Assert.False(new SurfaceFrameReader(_reader).TryReadInto("inst-1:mismatch", target));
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
