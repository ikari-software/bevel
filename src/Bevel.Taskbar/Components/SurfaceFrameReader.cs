using Avalonia.Media.Imaging;
using Bevel.UI;

namespace Bevel.Taskbar.Components;

/// <summary>
/// Reads a component-published BGRA frame out of that surface's shared-memory region and blits it
/// into the bitmap the slot's Image already shows. Pixels never traverse the component bus, which
/// carries only the FrameReady notification naming the slot that now holds them.
///
/// <para>The transport is <see cref="SurfaceFrameBuffer"/> — a per-surface, double-buffered,
/// seqlock-versioned region — and NOT the <c>MmfBgraPool</c> the shell uses for icons. The pool is
/// append-only by design (re-adding a key is an idempotent no-op), so a surface routed through it
/// would show exactly ONE frame forever while every layer above behaved as though streaming worked.
/// See <see cref="SurfaceFrameBuffer"/>'s own doc for the full argument.</para>
///
/// <para>Pixels are BGRA PREMULTIPLIED, stride <c>width * 4</c>, top-down, copied into the target
/// verbatim — which is why <c>SurfaceHost.CreateView</c> pins its <see cref="WriteableBitmap"/> to
/// <c>Bgra8888</c> + <c>AlphaFormat.Premul</c> rather than inheriting a backend default.</para>
/// </summary>
/// <param name="regions">Resolves a surface key (see <see cref="KeyFor"/>) to the region holding
/// that surface's frames, or null when nothing has published one. A delegate rather than a
/// dictionary so the bar can attach regions lazily — a region's file is created by its component,
/// at the path the BAR named for it in its <see cref="SurfaceAssignment"/> (stacks-switchover Task
/// 6b), so it does not exist until that component first paints. Point this at
/// <see cref="SurfaceRegionCache.Find"/> on the host's own <c>Regions</c>, which is where those
/// names are registered. Called on the UI thread from inside the posted blit, so it must not block;
/// opening a region is cheap, but cache the result rather than re-mapping per frame.</param>
public sealed class SurfaceFrameReader(Func<string, SurfaceFrameBuffer?> regions)
{
    /// <summary>
    /// Copies the newest frame published for <paramref name="key"/> into <paramref name="target"/>.
    /// Returns false when no region is attached for that key, when nothing has been published yet,
    /// when the region's header is corrupt, when a racing writer kept flipping, or when the frame's
    /// dimensions do not match the target — a mismatched blit would tear rather than fail, so it is
    /// refused (and refused inside the transport, BEFORE any pixel is copied).
    ///
    /// <para>Always reads the CURRENT front buffer, never a queue, which is what makes
    /// <c>ComponentBarHost</c>'s blit coalescing correct: one dispatcher job that runs late still
    /// paints the newest frame rather than working through a backlog.</para>
    /// </summary>
    // Validated at CONSTRUCTION, not at first read: a null resolver would otherwise NRE inside
    // ComponentBarHost's posted blit, where its try/catch would swallow it as a per-frame "blit
    // failed" forever instead of surfacing the wiring mistake at the point that made it.
    private readonly Func<string, SurfaceFrameBuffer?> _regions =
        regions ?? throw new ArgumentNullException(nameof(regions));

    public bool TryReadInto(string key, WriteableBitmap target)
    {
        var region = _regions(key);
        if (region is null) return false;

        if (!region.TryRead(target.PixelSize.Width, target.PixelSize.Height, out var image, out _))
            return false;

        using var buf = target.Lock();
        var stride = image.Width * 4;
        for (var y = 0; y < image.Height; y++)
        {
            var src = y * stride;
            var dst = buf.Address + y * buf.RowBytes;
            System.Runtime.InteropServices.Marshal.Copy(image.Bgra, src, dst, stride);
        }
        return true;
    }

    /// <summary>The region key for one instance's surface primitive.</summary>
    public static string KeyFor(string instanceId, string primitiveKey) => $"{instanceId}:{primitiveKey}";
}
