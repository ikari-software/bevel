using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Bevel.UI.Native;

/// <summary>
/// Makes Avalonia re-read the monitor/work-area list when Windows only announces a WORK-AREA change
/// (bevel-897a).
///
/// Avalonia 11.3's Win32 backend caches each <c>Screen</c>'s <c>WorkingArea</c> and refreshes it from
/// exactly one place: <c>WindowImpl.AppWndProc</c> on <c>WM_DISPLAYCHANGE</c>, which calls
/// <c>Screen.OnChanged()</c> (<c>WinScreen.Refresh</c> re-reads <c>rcWork</c>). It deliberately
/// ignores <c>WM_SETTINGCHANGE</c> for screens — <c>Win32Platform</c> handles that message only for
/// theming parameters.
///
/// That is the wrong event for our taskbar: hiding Explorer's <c>Shell_TrayWnd</c> and releasing its
/// AppBar reservation changes only the work area, so our process keeps the pre-claim inset until a
/// real display change happens. Everything that clamps to <see cref="Avalonia.Platform.Screen.WorkingArea"/>
/// then floats above the bar — notably the Start menu, tooltips and flyouts, which Avalonia positions
/// with <c>ManagedPopupPositioner</c> (bevel-897a, the Windows half of bevel-h0sr).
///
/// <see cref="Install"/> hooks the window's WndProc (through Avalonia's own
/// <see cref="Avalonia.Controls.Win32Properties.AddWndProcHookCallback"/>, so no subclassing) and
/// re-posts the broadcast as a private <c>WM_DISPLAYCHANGE</c> to that same HWND — never to
/// HWND_BROADCAST, which would make every app in the session re-enumerate its monitors. The post is
/// asynchronous, so it is safe to do from inside the WndProc (our own
/// <c>SystemParametersInfo(SPI_SETWORKAREA)</c> broadcasts to our window synchronously while the
/// claim is running on the UI thread).
///
/// It cannot loop: Avalonia's screen refresh raises <c>Screens.Changed</c>, whose taskbar handler
/// re-anchors the bar and recomputes the work-area band but never sets a work area, so no new
/// <c>SPI_SETWORKAREA</c> is broadcast.
/// </summary>
public static class WindowsScreenRefresh
{
    /// <summary><c>SPI_SETWORKAREA</c>, the <c>wParam</c> Windows stamps on the broadcast when an
    /// AppBar reservation is released or re-asserted.</summary>
    internal const int SpiSetWorkArea = 0x002F;

    private const uint WmSettingChange = 0x001A;
    private const uint WmDisplayChange = 0x007E;

    /// <summary>
    /// Starts turning work-area broadcasts into Avalonia screen refreshes for <paramref name="topLevel"/>.
    /// Returns a handle to dispose, or null off Windows. On a top-level with no Win32 platform
    /// implementation (headless) the handle is inert: Avalonia attaches nothing, and disposing it is a
    /// no-op. Only the TOP-LEVEL windows of a process receive the broadcast, and each process has its own
    /// cached screen list, so every process that positions popups against the work area needs its own hook.
    /// </summary>
    public static IDisposable? Install(TopLevel topLevel)
    {
        if (!OperatingSystem.IsWindows()) return null;

        Win32Properties.CustomWndProcHookCallback callback = OnWndProc;
        Win32Properties.AddWndProcHookCallback(topLevel, callback);
        return new Subscription(topLevel, callback);
    }

    private static IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (IsWorkAreaChange(msg, wParam))
            PostMessage(hWnd, WmDisplayChange, IntPtr.Zero, IntPtr.Zero);
        return IntPtr.Zero;   // never claim the message: Avalonia still handles its own WM_SETTINGCHANGE cases
    }

    /// <summary>Pure decision seam: is this the work-area change that the cached screen list misses?</summary>
    internal static bool IsWorkAreaChange(uint msg, IntPtr wParam)
        => msg == WmSettingChange && wParam.ToInt64() == SpiSetWorkArea;

    private sealed class Subscription(TopLevel topLevel, Win32Properties.CustomWndProcHookCallback callback) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Win32Properties.RemoveWndProcHookCallback(topLevel, callback);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
