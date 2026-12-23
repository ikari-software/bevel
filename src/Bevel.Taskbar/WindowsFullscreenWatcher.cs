using System.Runtime.InteropServices;
using System.Text;

namespace Bevel.Taskbar;

/// <summary>
/// Reports the full-screen app covering a bar's monitor, so the bar can step behind it and return
/// afterwards. The answer comes from the live window order each time, not from remembered
/// activations: a full-screen video keeps its monitor while the user works on another one, and a
/// window opened over it brings the bar back.
/// </summary>
internal sealed class WindowsFullscreenWatcher : IDisposable
{
    private readonly IntPtr _bar;
    private readonly Action<IntPtr> _changed;
    private readonly WinEventProc _proc;   // rooted: the hooks call it for as long as they live
    private uint _threadId;
    private UIntPtr _timer;
    private IntPtr _cover;
    private volatile bool _disposed;

    /// <param name="changed">Called on the watcher's own thread with the covering window, or zero.</param>
    public WindowsFullscreenWatcher(IntPtr bar, Action<IntPtr> changed)
    {
        _bar = bar;
        _changed = changed;
        _proc = OnEvent;
        new Thread(Pump) { IsBackground = true, Name = "Bevel.FullscreenWatcher" }.Start();
    }

    private void Pump()
    {
        _threadId = GetCurrentThreadId();
        (uint Min, uint Max)[] ranges =
            [(0x0003, 0x0003) /* foreground */, (0x0016, 0x0017) /* minimize */,
             (0x8001, 0x8004) /* destroy, show, hide, reorder */, (0x800B, 0x800B) /* location */];
        var hooks = ranges.Select(r => SetWinEventHook(r.Min, r.Max, IntPtr.Zero, _proc, 0, 0, 0)).ToArray();
        try
        {
            Check();
            while (!_disposed && GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.Message == WM_TIMER && msg.Hwnd == IntPtr.Zero) Check();
                else DispatchMessage(ref msg);
            }
        }
        finally
        {
            foreach (var hook in hooks)
                if (hook != IntPtr.Zero) UnhookWinEvent(hook);
        }
    }

    private void OnEvent(IntPtr hook, uint type, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // Events arrive in bursts (every frame of a drag), so one short timer answers for all of them.
        if (hwnd == IntPtr.Zero || hwnd == _bar || idObject != 0 || idChild != 0 || _timer != UIntPtr.Zero) return;
        _timer = SetTimer(IntPtr.Zero, UIntPtr.Zero, 100, IntPtr.Zero);
    }

    private void Check()
    {
        if (_timer != UIntPtr.Zero) KillTimer(IntPtr.Zero, _timer);
        _timer = UIntPtr.Zero;
        var cover = FindCover(_bar);
        if (cover == _cover || _disposed) return;
        _cover = cover;
        _changed(cover);
    }

    /// <summary>The top app window on the bar's monitor when it is full screen, otherwise zero.</summary>
    internal static IntPtr FindCover(IntPtr bar)
    {
        var monitor = MonitorFromWindow(bar, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;
        var screen = info.Monitor;
        var found = IntPtr.Zero;
        EnumWindowsProc visit = (hwnd, _) =>   // topmost first
        {
            if (hwnd == bar || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            if (GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;   // an app's own dialog
            long ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            if ((ex & (WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)) != 0) return true;   // overlays
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            if (MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) != monitor) return true;
            if (!GetWindowRect(hwnd, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) return true;

            bool full = (GetWindowLong(hwnd, GWL_STYLE) & WS_CAPTION) != WS_CAPTION &&
                r.Left <= screen.Left && r.Top <= screen.Top && r.Right >= screen.Right && r.Bottom >= screen.Bottom;
            // A small always-on-top window (picture in picture) floats over a film without ending it.
            if (!full && (ex & WS_EX_TOPMOST) != 0) return true;
            if (full && !IsDesktop(hwnd)) found = hwnd;
            return false;
        };
        EnumWindows(visit, IntPtr.Zero);
        GC.KeepAlive(visit);
        return found;
    }

    private static bool IsDesktop(IntPtr hwnd)
    {
        var name = new StringBuilder(16);
        GetClassName(hwnd, name, name.Capacity);
        return name.ToString() is "Progman" or "WorkerW";
    }

    public void Dispose()
    {
        _disposed = true;
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }

    private const int GWL_STYLE = -16, GWL_EXSTYLE = -20, DWMWA_CLOAKED = 14;
    private const long WS_CAPTION = 0x00C00000;
    private const long WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    private const uint GW_OWNER = 4, MONITOR_DEFAULTTONEAREST = 2, WM_TIMER = 0x0113, WM_QUIT = 0x0012;

    private delegate void WinEventProc(IntPtr hook, uint type, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr param);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int Size; public RECT Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr Hwnd; public uint Message; public IntPtr WParam, LParam; public uint Time; public int X, Y; }

    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint elapse, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, UIntPtr id);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr param);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    // Styles are 32-bit on every Windows, so the 32-bit getter is enough for reading them.
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
