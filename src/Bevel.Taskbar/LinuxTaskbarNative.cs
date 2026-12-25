using System.Runtime.InteropServices;
using Avalonia;
using Bevel.Core;

namespace Bevel.Taskbar;

/// <summary>What the taskbar needs from X11 and Avalonia does not offer: the keyboard while a menu is open, and
/// space that maximized windows leave free. UI thread only.</summary>
internal static class LinuxTaskbarNative
{
    private const int RevertToParent = 2;

    private static IntPtr _display, _prior;

    private static bool Connect() => _display != IntPtr.Zero || (_display = XOpenDisplay(null)) != IntPtr.Zero;

    /// <summary>Gives the bar the keyboard, and gives it back afterwards. The window manager never focuses the
    /// bar by itself, because it is a dock.</summary>
    public static void SetKeyFocus(IntPtr bar, bool allowed)
    {
        if (bar == IntPtr.Zero || !Connect()) return;
        XGetInputFocus(_display, out var current, out _);
        if (allowed)
        {
            _prior = current;
            XSetInputFocus(_display, bar, RevertToParent, IntPtr.Zero);
        }
        else if (current == bar && _prior != IntPtr.Zero && _prior != bar)   // else the menu activated something
            XSetInputFocus(_display, _prior, RevertToParent, IntPtr.Zero);
        XFlush(_display);
    }

    /// <summary>Asks the window manager to keep windows off the space in <paramref name="strut"/>
    /// (<see cref="Strut"/>).</summary>
    public static void Reserve(IntPtr bar, int[] strut)
    {
        if (bar == IntPtr.Zero || !Connect()) return;
        var values = Array.ConvertAll(strut, v => (nint)v);   // X11 reads 32-bit properties as C longs
        const int cardinal = 6, replace = 0;
        XChangeProperty(_display, bar, XInternAtom(_display, "_NET_WM_STRUT_PARTIAL", false), cardinal, 32, replace, values, 12);
        XChangeProperty(_display, bar, XInternAtom(_display, "_NET_WM_STRUT", false), cardinal, 32, replace, values, 4);
        XFlush(_display);
    }

    /// <summary>The _NET_WM_STRUT_PARTIAL of a bar: left, right, top, bottom, then the start and end of each.
    /// It counts from the edge of all displays together, so nothing is reserved (all zeros) when another
    /// display lies between the bar and that edge.</summary>
    internal static int[] Strut(PixelRect bar, TaskbarEdge edge, IReadOnlyList<PixelRect> displays)
    {
        var strut = new int[12];
        if (displays.Count == 0) return strut;
        var all = displays.Aggregate((a, b) => a.Union(b));
        var (side, space) = edge switch
        {
            TaskbarEdge.Left => (0, new PixelRect(all.X, bar.Y, bar.Right - all.X, bar.Height)),
            TaskbarEdge.Right => (1, new PixelRect(bar.X, bar.Y, all.Right - bar.X, bar.Height)),
            TaskbarEdge.Top => (2, new PixelRect(bar.X, all.Y, bar.Width, bar.Bottom - all.Y)),
            _ => (3, new PixelRect(bar.X, bar.Y, bar.Width, all.Bottom - bar.Y)),
        };
        if (displays.Any(d => !d.Intersects(bar) && d.Intersects(space))) return strut;
        bool vertical = side < 2;
        strut[side] = vertical ? space.Width : space.Height;
        strut[4 + side * 2] = vertical ? bar.Y : bar.X;
        strut[5 + side * 2] = (vertical ? bar.Bottom : bar.Right) - 1;
        return strut;
    }

    private const string X11 = "libX11.so.6";
    [DllImport(X11)] private static extern IntPtr XOpenDisplay(string? name);
    [DllImport(X11)] private static extern int XGetInputFocus(IntPtr display, out IntPtr focus, out int revertTo);
    [DllImport(X11)] private static extern int XSetInputFocus(IntPtr display, IntPtr window, int revertTo, IntPtr time);
    [DllImport(X11)] private static extern IntPtr XInternAtom(IntPtr display, string name, bool onlyIfExists);
    [DllImport(X11)] private static extern int XChangeProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr type,
        int format, int mode, nint[] data, int count);
    [DllImport(X11)] private static extern int XFlush(IntPtr display);
}
