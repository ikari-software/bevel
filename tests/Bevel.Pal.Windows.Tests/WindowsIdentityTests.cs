using System.Runtime.InteropServices;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Pal.Windows.Tests;

/// <summary>Which app a window belongs to, for Quit, Hide, grouping and pins.</summary>
public class WindowsIdentityTests
{
    private const string Calculator = "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App";

    [Fact]
    public void Two_minimized_store_apps_never_share_an_identity()
    {
        var known = new WindowsWindowManager.FrameOwner(Calculator, 42, @"C:\calc.exe");

        Assert.Equal((Calculator, Calculator, @"C:\calc.exe"), WindowsWindowManager.FrameIdentity(1, Calculator, known));
        Assert.Equal((Calculator, Calculator, @"C:\calc.exe"), WindowsWindowManager.FrameIdentity(1, null, known));
        Assert.Equal((Calculator, Calculator, (string?)null), WindowsWindowManager.FrameIdentity(1, Calculator, null));
        // The handle was reused by another app: its own id wins, and the old exe is not its icon.
        Assert.Equal(("Other_x!App", "Other_x!App", (string?)null), WindowsWindowManager.FrameIdentity(1, "Other_x!App", known));

        Assert.NotEqual(WindowsWindowManager.FrameIdentity(1, null, null).BundleId,
            WindowsWindowManager.FrameIdentity(2, null, null).BundleId);
    }

    [Theory]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.WindowsNotepad_11.2_x64__8wekyb3d8bbwe\Notepad\Notepad.exe", true)]
    [InlineData(@"D:\WindowsApps\Some.App_1.0_x64__abc\app.exe", true)]
    [InlineData(@"C:\Program Files\Microsoft VS Code\Code.exe", false)]
    public void Only_an_installed_package_is_keyed_by_its_app_id(string exe, bool packaged) =>
        Assert.Equal(packaged, WindowsWindowManager.IsPackagedExe(exe));

    [Fact]
    public void A_window_without_an_app_id_has_none()
    {
        if (!OperatingSystem.IsWindows()) return;
        var window = CreateWindowEx(0, "STATIC", null, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        try { Assert.Null(WindowsWindowManager.WindowAumid(window)); }
        finally { DestroyWindow(window); }
    }

    /// <summary>Reads whatever is open right now, and changes nothing.</summary>
    [Fact]
    public async Task No_live_window_is_keyed_by_the_store_app_host()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var wm = new WindowsWindowManager();
        foreach (var w in await wm.EnumerateAsync())
        {
            Assert.DoesNotContain("ApplicationFrameHost", w.BundleId ?? "", StringComparison.OrdinalIgnoreCase);
            if (w.BundlePath is { } exe && WindowsWindowManager.IsPackagedExe(exe)) Assert.Contains("!", w.BundleId);
        }
    }

    [Fact]
    public async Task A_minimized_window_has_no_preview()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var wm = new WindowsWindowManager();
        // Never shown: a window can be minimized and hidden at once.
        var window = CreateWindowEx(0, "STATIC", "Bevel test", WS_MINIMIZE | WS_CAPTION, 0, 0, 160, 28, 0, 0, 0, 0);
        try
        {
            Assert.True(IsIconic(window));
            var capture = wm.CaptureWindowAsync(new ForeignWindowId(window.ToString()), 0, 0);
            Assert.Null(await capture.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { DestroyWindow(window); }
    }

    private const uint WS_MINIMIZE = 0x20000000, WS_CAPTION = 0x00C00000;

    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint exStyle, string cls, string? name, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);
}
