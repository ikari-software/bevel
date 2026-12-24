using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Bevel.Pal.Windows;

/// <summary>
/// Which windows ask for attention (bevel-qb19). Windows tells every registered shell hook window when a
/// taskbar button should flash (HSHELL_FLASH, from an app's FlashWindowEx), which is exactly what
/// <c>ForeignWindow.AttentionAt</c> means. The message arrives once per blink, so a run of them is one event.
/// It is only sent while some program is the registered shell, as Explorer normally is.
/// </summary>
internal sealed class WindowsFlashWatcher
{
    /// <summary>A flash this long after the last one is a new request, not the next blink.</summary>
    internal const long QuietMs = 3_000;

    private readonly ConcurrentDictionary<IntPtr, (long Stamp, long LastBlink)> _asking = new();
    private uint _message;
    private IntPtr _hook;

    public long AttentionAt(IntPtr hwnd) => _asking.TryGetValue(hwnd, out var a) ? a.Stamp : 0;

    /// <summary>Records one blink. True when it starts a new request.</summary>
    public bool Blink(IntPtr hwnd, long nowMs)
    {
        bool isNew = !_asking.TryGetValue(hwnd, out var a) || nowMs - a.LastBlink > QuietMs;
        _asking[hwnd] = (isNew ? nowMs : a.Stamp, nowMs);
        return isNew;
    }

    /// <summary>The user went to the window, or it closed.</summary>
    public void Clear(IntPtr hwnd) => _asking.TryRemove(hwnd, out _);

    /// <summary>Starts listening. Call on the thread whose message loop then asks <see cref="IsFlash"/>.</summary>
    [SupportedOSPlatform("windows")]
    public void Start()
    {
        _message = RegisterWindowMessage("SHELLHOOK");
        _hook = CreateWindowEx(0, "Static", null, 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_hook == IntPtr.Zero || !RegisterShellHookWindow(_hook))
            Trace.TraceWarning($"[Bevel.Pal.Windows] no flash notifications: {Marshal.GetLastWin32Error()}");
    }

    public bool IsFlash(IntPtr hwnd, uint message, IntPtr code) =>
        _hook != IntPtr.Zero && hwnd == _hook && message == _message && code == HSHELL_FLASH;

    /// <summary>Call on the thread that called <see cref="Start"/>.</summary>
    [SupportedOSPlatform("windows")]
    public void Stop()
    {
        if (_hook == IntPtr.Zero) return;
        DeregisterShellHookWindow(_hook);
        DestroyWindow(_hook);
        _hook = IntPtr.Zero;
    }

    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private static readonly IntPtr HSHELL_FLASH = new(0x8006);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterShellHookWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool DeregisterShellHookWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string? name, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
}
