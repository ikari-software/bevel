using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace Bevel.Taskbar;

/// <summary>
/// Win32 helpers so the taskbar is a non-activating topmost tool window parked on the
/// physical bottom edge (bevel-h0sr). A normal overlapped window is clamped into
/// <c>rcWork</c>, which still insets the native taskbar even after we hide
/// <c>Shell_TrayWnd</c> — that is the "sits too high, as if the system taskbar was
/// still there" report.
/// </summary>
internal static class WindowsTaskbarNative
{
    /// <summary>Turns the bar into a tool window that never takes focus on a click. The caller puts it in
    /// its place in the window order (<see cref="SetOrder"/>).</summary>
    public static void ApplyToolWindowStyles(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        var hwnd = HwndOf(window);
        if (hwnd == IntPtr.Zero) return;

        var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        ex = new IntPtr(ex.ToInt64() | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, ex);
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOZORDER | SWP_FRAMECHANGED);
    }

    /// <summary>Places the bar in the window order: directly behind <paramref name="cover"/> when a
    /// full-screen app has the monitor, otherwise above every window or level with them.</summary>
    public static void SetOrder(Window window, bool onTop, IntPtr cover)
    {
        if (!OperatingSystem.IsWindows()) return;
        SetOrder(HwndOf(window), onTop, cover);
    }

    internal static void SetOrder(IntPtr hwnd, bool onTop, IntPtr cover)
    {
        if (hwnd == IntPtr.Zero) return;
        const uint keep = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE;
        // Leaving the always-on-top band puts a window above all ordinary ones, the full-screen app
        // included, so it has to go behind the app by name.
        if (cover != IntPtr.Zero && IsWindow(cover)) SetWindowPos(hwnd, cover, 0, 0, 0, 0, keep);
        else
        {
            SetWindowPos(hwnd, onTop ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0, keep);
            if (!onTop || IsOnTop(hwnd)) return;
            // Windows now and then ignores the request and still reports success. Leaving the band first
            // makes the next request a real change.
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, keep);
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, keep);
        }
    }

    /// <summary>Windows sometimes ignores a request to be on top, without an error. Asks again when it did.</summary>
    internal static void KeepOnTop(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero && !IsOnTop(hwnd)) SetOrder(hwnd, true, IntPtr.Zero);
    }

    private static bool IsOnTop(IntPtr hwnd) => (GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & 0x8 /* WS_EX_TOPMOST */) != 0;

    public static IntPtr HandleOf(Window window) => OperatingSystem.IsWindows() ? HwndOf(window) : IntPtr.Zero;

    /// <summary>Forces the HWND to a physical-pixel rect, bypassing work-area clamping. Its place in the
    /// window order stays as it is.</summary>
    public static void PlaceAt(Window window, PixelPoint topLeft, int widthPx, int heightPx)
    {
        if (!OperatingSystem.IsWindows()) return;
        var hwnd = HwndOf(window);
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, IntPtr.Zero, topLeft.X, topLeft.Y, widthPx, heightPx,
            SWP_NOACTIVATE | SWP_NOZORDER | SWP_SHOWWINDOW);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);

    /// <summary>Windows refuses a background process that brings its own window forward unless the process
    /// the user is working in allows it first.</summary>
    public static void AllowForeground(int pid)
    {
        if (OperatingSystem.IsWindows() && pid > 0) AllowSetForegroundWindow(pid);
    }

    public static void SetKeyFocus(Window window, bool enabled, ref IntPtr prior)
    {
        var hwnd = HwndOf(window);
        if (hwnd == IntPtr.Zero) return;
        long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_EXSTYLE,
            new IntPtr(enabled ? style & ~WS_EX_NOACTIVATE : style | WS_EX_NOACTIVATE));
        if (enabled)
        {
            prior = GetForegroundWindow();
            SetForegroundWindow(hwnd);
        }
        else
        {
            if (prior != IntPtr.Zero && prior != hwnd && GetForegroundWindow() == hwnd && IsWindow(prior))
                SetForegroundWindow(prior);
            prior = IntPtr.Zero;
        }
    }

    /// <summary>Settings ▸ Accessibility ▸ Visual effects ▸ Animation effects is off.</summary>
    public static bool AnimationsOff()
    {
        int on = 0;
        return AnimationsOff(SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, ref on, 0), on);
    }

    /// <summary>A failed read counts as off, as on macOS: unwanted motion is the worse mistake.</summary>
    internal static bool AnimationsOff(bool read, int on) => !read || on == 0;

    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, ref int value, uint flags);

    private static IntPtr HwndOf(Window window)
    {
        var handle = ((TopLevel)window).TryGetPlatformHandle();
        return handle?.Handle ?? IntPtr.Zero;
    }

    private const int GWL_EXSTYLE = -20;

    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    /// <summary>Live Alt state, the Windows twin of <c>TaskbarNative.OptionKeyDown</c> (bevel-au94).
    /// <c>GetAsyncKeyState</c> reads the physical key independently of which window has focus, which the
    /// non-activating taskbar needs — its buttons never receive a keyboard-modifier-bearing event.</summary>
    public static bool AltKeyDown()
        => OperatingSystem.IsWindows() && (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;

    private const int VK_MENU = 0x12;   // Alt

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private static IntPtr GetWindowLongPtr(IntPtr hwnd, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, index) : new IntPtr(GetWindowLong32(hwnd, index));

    private static IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hwnd, index, value) : new IntPtr(SetWindowLong32(hwnd, index, value.ToInt32()));
}
