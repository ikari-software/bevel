using Avalonia.Media.Imaging;
using Bevel.UI;

namespace Bevel.Taskbar.Components;

/// <summary>
/// Reads a component-published BGRA frame out of the shared pool and blits it into the bitmap a
/// slot's Image already shows. The pool is the same kind of <see cref="MmfBgraPool"/> the shell
/// already uses for icons, so surfaces cost no new transport — and pixels never traverse the
/// component bus, which carries only the FrameReady notification naming the slot that now holds them.
/// </summary>
public sealed class SurfaceFrameReader(MmfBgraPool pool)
{
    /// <summary>
    /// Copies the frame published under <paramref name="key"/> into <paramref name="target"/>.
    /// Returns false when nothing is published, or when the frame's dimensions do not match the
    /// target — a mismatched blit would tear rather than fail, so it is refused.
    /// </summary>
    public bool TryReadInto(string key, WriteableBitmap target)
    {
        if (!pool.TryGet(key, out var image) || image is null) return false;
        if (image.Width != target.PixelSize.Width || image.Height != target.PixelSize.Height) return false;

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

    /// <summary>The pool key for one instance's surface primitive.</summary>
    public static string KeyFor(string instanceId, string primitiveKey) => $"{instanceId}:{primitiveKey}";
}
