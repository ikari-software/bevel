using System.Runtime.InteropServices;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>The bar steps behind a full-screen app and comes back. Uses real windows, invisible to the
/// user (fully transparent, never activated), because the window order is the thing under test.</summary>
public class WindowsFullscreenWatcherTests
{
    [Fact]
    public void The_bar_goes_behind_a_full_screen_app_and_returns()
    {
        if (!OperatingSystem.IsWindows()) return;
        int width = GetSystemMetrics(0), height = GetSystemMetrics(1);
        var bar = Create(0x80 | 0x08000000, 0, height - 30, width, 30);   // tool window, no-activate
        var app = Create(0, 0, 0, width, height);
        try
        {
            ShowWindow(bar, 4);   // Windows sometimes ignores the always-on-top request of a hidden window
            ShowWindow(app, 4);
            SetWindowPos(app, IntPtr.Zero, 0, 0, 0, 0, 0x13);   // top of the ordinary windows, not activated
            AssertComesOnTop(bar, app);

            var cover = WindowsFullscreenWatcher.FindCover(bar);
            if (cover != app) return;   // someone is using a real full-screen app on this desktop

            WindowsTaskbarNative.SetOrder(bar, true, cover);
            Assert.True(IsAbove(app, bar), "behind: " + State(bar, app));

            SetWindowPos(app, IntPtr.Zero, 50, 50, 300, 200, 0x14);   // leaves full screen
            Assert.Equal(IntPtr.Zero, WindowsFullscreenWatcher.FindCover(bar));
            AssertComesOnTop(bar, app);
        }
        finally { DestroyWindow(app); DestroyWindow(bar); }
    }

    private static IntPtr Create(uint ex, int x, int y, int w, int h)
    {
        var hwnd = CreateWindowEx(ex | 0x80000, "STATIC", "Bevel test", 0x80000000, x, y, w, h, 0, 0, 0, 0);
        Assert.NotEqual(IntPtr.Zero, hwnd);
        SetLayeredWindowAttributes(hwnd, 0, 0, 2);   // alpha 0
        return hwnd;
    }

    /// <summary>Asks more than once, as the taskbar does: a busy Windows can ignore the request.</summary>
    private static void AssertComesOnTop(IntPtr bar, IntPtr app)
    {
        WindowsTaskbarNative.SetOrder(bar, true, IntPtr.Zero);
        for (int i = 0; i < 20 && !IsAbove(bar, app); i++)
        {
            Thread.Sleep(50);
            WindowsTaskbarNative.KeepOnTop(bar);
        }
        Assert.True(IsAbove(bar, app), State(bar, app));
    }

    private static string State(IntPtr bar, IntPtr app)
    {
        var order = new List<IntPtr>();
        EnumWindows((hwnd, _) => { order.Add(hwnd); return true; }, IntPtr.Zero);
        return $"bar at {order.IndexOf(bar)} ex={GetWindowLong(bar, -20):x} app at {order.IndexOf(app)} ex={GetWindowLong(app, -20):x} of {order.Count}";
    }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr hwnd, int index);

    private static bool IsAbove(IntPtr upper, IntPtr lower)
    {
        // One snapshot, topmost first. Walking with GetWindow breaks off when any program closes a window meanwhile.
        var order = new List<IntPtr>();
        EnumWindows((hwnd, _) => { order.Add(hwnd); return true; }, IntPtr.Zero);
        int at = order.IndexOf(upper);
        return at >= 0 && at < order.IndexOf(lower);
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr param);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc visit, IntPtr param);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr module, IntPtr param);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
