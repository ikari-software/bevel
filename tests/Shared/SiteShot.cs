using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Bevel.TestSupport;

/// <summary>
/// Saves a laid-out window as a landing-page screenshot, rendered at HiDPI.
///
/// The page used to ship every shot at scale 1.0, so on a Retina display each one was smeared across
/// 2x2 device pixels — the worst possible asset for a page whose subject is crisp bevels and vector
/// chrome. Bevel's whole premise is the classic design at modern quality, not a pixel-accurate
/// reproduction of a 2001 CRT, and the screenshots have to make that argument rather than undermine it.
///
/// The window itself is drawn at 2x, by the same compositor that draws it on screen. Avalonia headless has no
/// public scaling knob, so <see cref="SetScale"/> sets the scale of its window. Drawing through a
/// RenderTargetBitmap instead misplaces clipped and animated content above 1x: buttons and task icons came
/// out blank or magnified (bevel-xwex).
///
/// The logical size comes from a 1x capture, so the result is
/// exactly 2x what the page used to ship. index.html keeps declaring the LOGICAL size: the browser
/// lays out to the attributes and spends the extra pixels on HiDPI displays.
/// </summary>
public static class SiteShot
{
    /// <summary>Device-pixel ratio the shots are rendered for. One constant, every shot.</summary>
    public const double Scale = 2.0;

    /// <summary>
    /// Renders <paramref name="window"/> at <paramref name="scale"/> (default <see cref="Scale"/>) and
    /// writes a PNG. Returns the logical size. The pointer keeps its place in device pixels when the scale changes,
    /// so a test that hovers something passes that point as <paramref name="pointer"/>.
    /// </summary>
    public static PixelSize Save(Window window, string path, double scale = Scale, Point? pointer = null)
    {
        var logical = WaitForStableFrame(window, path).PixelSize;

        if (pointer is not null) window.MouseMove(new Point(-1, -1));   // scaling moves it over another row for a moment
        SetScale(window, scale);
        if (pointer is { } at) window.MouseMove(at);
        try
        {
            WithTransparency(WaitForStableFrame(window, path, new PixelSize((int)(logical.Width * scale), (int)(logical.Height * scale)))).Save(path);
        }
        finally { SetScale(window, 1); }
        return logical;
    }

    /// <summary>A headless frame holds the right transparency but is marked opaque, so the outside of a rounded
    /// corner would be saved black.</summary>
    private static WriteableBitmap WithTransparency(WriteableBitmap frame)
    {
        using var from = frame.Lock();
        var copy = new WriteableBitmap(from.Size, from.Dpi, from.Format, AlphaFormat.Premul);
        using var to = copy.Lock();
        var row = new byte[Math.Min(from.RowBytes, to.RowBytes)];
        for (int y = 0; y < from.Size.Height; y++)
        {
            Marshal.Copy(from.Address + y * from.RowBytes, row, 0, row.Length);
            Marshal.Copy(row, 0, to.Address + y * to.RowBytes, row.Length);
        }
        return copy;
    }

    internal static void SetScale(Window window, double scale)
    {
        var impl = window.PlatformImpl!;
        var field = impl.GetType().GetField("<RenderScaling>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Avalonia's headless window changed: SiteShot can no longer set its scale");
        field.SetValue(impl, scale);
        (impl.GetType().GetProperty("ScalingChanged")?.GetValue(impl) as Action<double>)?.Invoke(scale);
    }

    /// <summary>
    /// The settled frame of <paramref name="window"/>: polls until a capture exists, satisfies
    /// <paramref name="ready"/> (when given) and is byte-identical to the capture before it, then returns it.
    /// Throws when that does not happen within <paramref name="timeout"/> (default 10 s), naming what never
    /// became ready, so a render that never finished fails loudly instead of saving a half-drawn frame.
    ///
    /// This is the one settle loop for every render test (bevel-i145). The hand-rolled ones it replaces each
    /// stopped at the first frame that passed a size check: CaptureRenderedFrame can still return the
    /// PREVIOUS frame, or transiently null under a loaded full-suite run, so what they saved depended on
    /// timing. Synchronous on purpose: an async settle loop resumes on whatever dispatcher is current after
    /// the await, which is how a test ends up driving a dead one (bevel-2nn2).
    ///
    /// Stability is checked on the RENDERED FRAME rather than on layout state, because that is what gets
    /// written to disk. The short sleep between polls is not a settle delay: it yields to the thread-pool
    /// work some renders wait on (icon decodes), and the loop exits on the first stable frame.
    /// </summary>
    public static WriteableBitmap CaptureSettled(Window window, Func<WriteableBitmap, bool>? ready = null,
        TimeSpan? timeout = null, string? what = null)
    {
        if (TryCaptureSettled(window, ready, timeout ?? TimeSpan.FromSeconds(10), out var last) is { } settled)
            return settled;
        var name = what ?? window.Title ?? "window";
        throw new InvalidOperationException(last is null
            ? $"{name}: no frame became ready within the timeout"
            : $"{name}: the frame never settled (kept changing) within the timeout");
    }

    /// <summary>The settle loop: the settled frame, or null on timeout with <paramref name="last"/> set to the
    /// last ready frame seen (null if none was).</summary>
    private static WriteableBitmap? TryCaptureSettled(Window window, Func<WriteableBitmap, bool>? ready,
        TimeSpan timeout, out WriteableBitmap? last)
    {
        byte[]? previous = null;
        last = null;
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var frame = window.CaptureRenderedFrame();
            if (frame is not null && (ready is null || ready(frame)))
            {
                using var buffer = new MemoryStream();
                frame.Save(buffer);
                var bytes = buffer.ToArray();
                if (previous is not null && bytes.AsSpan().SequenceEqual(previous)) return frame;
                previous = bytes;
                last = frame;
            }
            else
            {
                previous = null;   // a not-ready frame breaks the run of identical ones
            }
            Thread.Sleep(15);
        }
        return null;
    }

    /// <summary>
    /// The settle loop for <see cref="Save"/>, which keeps its old contract: a frame that never settles is
    /// still saved at the last size seen (the shot is then reported by the site's drift check, not lost), and
    /// only a window that never rendered at all throws.
    /// </summary>
    private static WriteableBitmap WaitForStableFrame(Window window, string path, PixelSize? size = null)
    {
        var settled = TryCaptureSettled(window, size is null ? null : f => f.PixelSize == size, TimeSpan.FromSeconds(5), out var last);
        return settled ?? last ?? throw new InvalidOperationException($"nothing rendered for {path}");
    }
}
