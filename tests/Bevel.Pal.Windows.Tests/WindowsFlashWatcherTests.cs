using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Xunit;

namespace Bevel.Pal.Windows.Tests;

public class WindowsFlashWatcherTests
{
    [Fact]
    public void A_run_of_blinks_is_one_request_until_it_pauses_or_the_user_answers()
    {
        var watcher = new WindowsFlashWatcher();
        Assert.Equal(0, watcher.AttentionAt(7));

        Assert.True(watcher.Blink(7, 10_000));
        for (long t = 11_000; t <= 20_000; t += 1_000) Assert.False(watcher.Blink(7, t));
        Assert.Equal(10_000, watcher.AttentionAt(7));

        Assert.True(watcher.Blink(7, 20_001 + WindowsFlashWatcher.QuietMs));
        watcher.Clear(7);
        Assert.Equal(0, watcher.AttentionAt(7));
        Assert.True(watcher.Blink(7, 24_000));   // asked again straight after
    }

    /// <summary>The real FlashWindowEx, on a desktop of its own that is never shown.</summary>
    [Fact]
    public void Windows_reports_a_flashing_window()
    {
        if (!OperatingSystem.IsWindows()) return;
        bool? flashed = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { flashed = FlashOnPrivateDesktop(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        Assert.Null(failure);
        Assert.NotEqual(false, flashed);   // null: this session may not create a desktop
    }

    [SupportedOSPlatform("windows")]
    private static bool? FlashOnPrivateDesktop()
    {
        var desktop = CreateDesktop("BevelTest" + Environment.ProcessId, 0, 0, 0, GENERIC_ALL, 0);
        if (desktop == 0) return null;
        try
        {
            if (!SetThreadDesktop(desktop)) return null;
            var shell = CreateWindowEx(0, "STATIC", null, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            SetShellWindow(shell);      // the notifications need a shell, as Explorer is on the real desktop
            SetTaskmanWindow(shell);
            var watcher = new WindowsFlashWatcher();
            watcher.Start();
            var app = CreateWindowEx(0, "STATIC", "App", WS_OVERLAPPEDWINDOW | WS_VISIBLE, 0, 0, 90, 90, 0, 0, 0, 0);
            var front = CreateWindowEx(0, "STATIC", "Front", WS_OVERLAPPEDWINDOW | WS_VISIBLE, 0, 0, 90, 90, 0, 0, 0, 0);
            var info = new FLASHWINFO { Size = (uint)Marshal.SizeOf<FLASHWINFO>(), Window = app, Flags = FLASHW_ALL | FLASHW_TIMER, Count = uint.MaxValue };
            FlashWindowEx(ref info);

            bool flashed = false;
            for (var end = Environment.TickCount64 + 10_000; !flashed && Environment.TickCount64 < end; Thread.Sleep(10))
                while (PeekMessage(out var msg, 0, 0, 0, 1))
                {
                    flashed |= watcher.IsFlash(msg.Window, msg.Message, msg.WParam) && msg.LParam == app;
                    DispatchMessage(ref msg);
                }
            watcher.Stop();
            foreach (var window in new[] { app, front, shell }) DestroyWindow(window);
            return flashed;
        }
        finally { CloseDesktop(desktop); }
    }

    private const uint GENERIC_ALL = 0x10000000, WS_OVERLAPPEDWINDOW = 0x00CF0000, WS_VISIBLE = 0x10000000;
    private const uint FLASHW_ALL = 3, FLASHW_TIMER = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO { public uint Size; public nint Window; public uint Flags, Count, Timeout; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public nint Window; public uint Message; public nint WParam, LParam; public uint Time; public int X, Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll")] private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern bool SetShellWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SetTaskmanWindow(nint window);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FLASHWINFO info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PeekMessage(out MSG msg, nint window, uint min, uint max, uint remove);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DispatchMessage(ref MSG msg);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint exStyle, string cls, string? name, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);
}
