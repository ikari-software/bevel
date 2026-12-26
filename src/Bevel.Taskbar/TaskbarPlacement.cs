using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Bevel.Core;
using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar;

/// <summary>Native frames use Avalonia screen pixels. PAL window coordinates are physical on
/// Windows and points on macOS. Conversion happens once, including for negative origins.</summary>
public readonly record struct TaskbarDisplay(PixelRect Bounds, PixelRect Work, double Scale)
{
    internal static TaskbarDisplay FromScreen(Screen s) =>
        new(s.Bounds, s.WorkingArea, s.Scaling > 0 ? s.Scaling : 1);

    internal PalRect ToWindowSpace(PixelRect rect, bool physical)
    {
        var scale = physical || Scale <= 0 ? 1 : Scale;
        int Point(int value) => (int)Math.Round(value / scale);
        return new(Point(rect.X), Point(rect.Y), Point(rect.Right) - Point(rect.X), Point(rect.Bottom) - Point(rect.Y));
    }
}

internal readonly record struct TaskbarPlacement(PixelRect Frame, PalRect Band, PalRect Zoom, PalRect Available)
{
    // Borderless fullscreen games often have no native fullscreen marker. Require the complete
    // display frame instead of the usable work area, which a maximized desktop window fills.
    public static bool CoversDisplay(PalRect window, PalRect screen) =>
        window.Width > 0 && window.Height > 0 &&
        Near(window.X, screen.X) && Near(window.Y, screen.Y) &&
        Near((long)window.X + window.Width, (long)screen.X + screen.Width) &&
        Near((long)window.Y + window.Height, (long)screen.Y + screen.Height);

    // A native fullscreen window can be shorter than its display (below a notch or a pinned menu
    // bar) or narrower (a Split View tile), but it always runs to the bottom edge. The height floor
    // rejects small windows that belong to every Space, which also report as fullscreen.
    public static bool FillsFullscreenSpace(PalRect window, PalRect screen) =>
        Overlap(window, screen) > 0 &&
        Near((long)window.Y + window.Height, (long)screen.Y + screen.Height) &&
        window.Height * 4L >= screen.Height * 3L;

    private static bool Near(long a, long b) => Math.Abs(a - b) <= 2;

    private static long Overlap(PalRect a, PalRect b)
    {
        long w = Math.Min((long)a.X + a.Width, (long)b.X + b.Width) - Math.Max(a.X, b.X);
        long h = Math.Min((long)a.Y + a.Height, (long)b.Y + b.Height) - Math.Max(a.Y, b.Y);
        return w <= 0 || h <= 0 ? 0 : w * h;
    }

    public static bool Vertical(TaskbarEdge edge) => edge is TaskbarEdge.Left or TaskbarEdge.Right;

    public static PlacementMode Popup(TaskbarEdge edge) => edge switch
    {
        TaskbarEdge.Top => PlacementMode.Bottom,
        TaskbarEdge.Left => PlacementMode.Right,
        TaskbarEdge.Right => PlacementMode.Left,
        _ => PlacementMode.Top
    };

    // The overlap tie-breaker is the primary screen, then the stable order supplied by the coordinator.
    // Unknown/minimized/off-screen bounds stay on the primary bar so a window never becomes unreachable.
    public static int DisplayFor(PalRect window, IReadOnlyList<PalRect> displays)
    {
        int result = 0;
        long best = 0;
        for (int i = 0; i < displays.Count; i++)
        {
            long overlap = Overlap(window, displays[i]);
            if (overlap <= best) continue;
            best = overlap;
            result = i;
        }
        return result;
    }

    public static TaskbarPlacement Compute(TaskbarDisplay display, TaskbarEdge edge, int thicknessDip,
        bool autoHide, bool physical, bool useWorkingArea = false)
    {
        var bounds = display.Bounds;
        // The global macOS menu bar occupies the top of the usable desktop. The Dock, when visible,
        // is transient while Bevel takes over. Never follow it upwards from the bottom.
        var top = physical || display.Work.Height <= 0 ? bounds.Y :
            Math.Clamp(display.Work.Y, bounds.Y, bounds.Bottom - 1);
        var zoom = new PixelRect(bounds.X, top, bounds.Width, bounds.Bottom - top);
        if (physical && useWorkingArea && display.Work is { Width: > 0, Height: > 0 })
        {
            var work = bounds.Intersect(display.Work);
            if (work.Width > 0 && work.Height > 0) zoom = work;
        }
        int px = Math.Clamp((int)Math.Round(thicknessDip * Math.Max(display.Scale, 1)), 1,
            Vertical(edge) ? zoom.Width : zoom.Height);
        var frame = edge switch
        {
            TaskbarEdge.Left => new PixelRect(zoom.X, zoom.Y, px, zoom.Height),
            TaskbarEdge.Right => new PixelRect(zoom.Right - px, zoom.Y, px, zoom.Height),
            TaskbarEdge.Top => new PixelRect(zoom.X, zoom.Y, zoom.Width, px),
            _ => new PixelRect(zoom.X, zoom.Bottom - px, zoom.Width, px)
        };
        var z = display.ToWindowSpace(zoom, physical);
        var b = display.ToWindowSpace(frame, physical);
        return new(frame, b, z, autoHide ? z : Exclude(z, b, edge));
    }

    // Measure from the actual outer edge, including the native tray or menu bar inset.
    // The pointer and Frame are both in screen pixels, independent of PAL window coordinates.
    internal int RowsAt(PixelPoint pointer, TaskbarEdge edge, double scale, int firstDip, int stepDip)
    {
        double extent = (edge switch
        {
            TaskbarEdge.Top => pointer.Y - Frame.Y,
            TaskbarEdge.Left => pointer.X - Frame.X,
            TaskbarEdge.Right => Frame.Right - pointer.X,
            _ => Frame.Bottom - pointer.Y
        }) / Math.Max(1, scale);
        return Math.Max(1, 1 + (int)Math.Round((extent - firstDip) / stepDip));
    }

    public static PalRect Exclude(PalRect area, PalRect bar, TaskbarEdge edge)
    {
        int left = area.X, top = area.Y, right = area.X + area.Width, bottom = area.Y + area.Height;
        switch (edge)
        {
            case TaskbarEdge.Top: top = Math.Max(top, bar.Y + bar.Height); break;
            case TaskbarEdge.Left: left = Math.Max(left, bar.X + bar.Width); break;
            case TaskbarEdge.Right: right = Math.Min(right, bar.X); break;
            default: bottom = Math.Min(bottom, bar.Y); break;
        }
        return new(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }
}
