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
    public static void ApplyToolWindowStyles(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        var hwnd = HwndOf(window);
        if (hwnd == IntPtr.Zero) return;

        var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        ex = new IntPtr(ex.ToInt64() | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST);
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, ex);
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    public static void SetAlwaysOnTop(Window window, bool onTop)
    {
        if (!OperatingSystem.IsWindows()) return;
        var hwnd = HwndOf(window);
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, onTop ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>Forces the HWND to a physical-pixel rect, bypassing work-area clamping.</summary>
    public static void PlaceAt(Window window, PixelPoint topLeft, int widthPx, int heightPx, bool preserveZOrder = false)
    {
        if (!OperatingSystem.IsWindows()) return;
        var hwnd = HwndOf(window);
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HWND_TOPMOST, topLeft.X, topLeft.Y, widthPx, heightPx,
            SWP_NOACTIVATE | SWP_SHOWWINDOW | (preserveZOrder ? SWP_NOZORDER : 0));
    }

    internal static bool ClientAnimationsEnabled() =>
        SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, out int enabled, 0) && enabled != 0;

    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SystemParametersInfoW(uint action, uint parameter, out int value, uint flags);

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);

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

    private static IntPtr HwndOf(Window window)
    {
        var handle = ((TopLevel)window).TryGetPlatformHandle();
        return handle?.Handle ?? IntPtr.Zero;
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOPMOST = 0x00000008;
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
