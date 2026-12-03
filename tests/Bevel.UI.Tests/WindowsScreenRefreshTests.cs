using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Bevel.UI.Native;
using Xunit;

namespace Bevel.UI.Tests;

/// <summary>
/// bevel-897a: Avalonia's Win32 screen cache only re-reads <c>rcWork</c> on WM_DISPLAYCHANGE, so a
/// work-area-only change (hiding Explorer's taskbar / releasing its AppBar) has to be re-posted as one.
/// The real message pump is not reachable headlessly; this pins the decision that arms the repost.
/// </summary>
public class WindowsScreenRefreshTests
{
    private const uint WmSettingChange = 0x001A;
    private const uint WmDisplayChange = 0x007E;
    private const int SpiSetWorkArea = 0x002F;

    [Fact]
    public void Work_area_broadcast_is_the_refresh_trigger()
        => Assert.True(WindowsScreenRefresh.IsWorkAreaChange(WmSettingChange, new IntPtr(SpiSetWorkArea)));

    [Fact]
    public void Other_setting_changes_do_not_trigger_a_screen_refresh()
    {
        // Win32Platform itself handles these (theming); they move no monitor geometry.
        Assert.False(WindowsScreenRefresh.IsWorkAreaChange(WmSettingChange, IntPtr.Zero));
        Assert.False(WindowsScreenRefresh.IsWorkAreaChange(WmSettingChange, new IntPtr(0x0016))); // SPI_GETKEYBOARDDELAY
    }

    [Fact]
    public void A_display_change_is_not_reposted()
    {
        // Avalonia already refreshes on this one; forwarding it would only re-enter OnChanged.
        Assert.False(WindowsScreenRefresh.IsWorkAreaChange(WmDisplayChange, IntPtr.Zero));
        Assert.False(WindowsScreenRefresh.IsWorkAreaChange(WmDisplayChange, new IntPtr(SpiSetWorkArea)));
    }

    [AvaloniaFact]
    public void Install_and_dispose_are_safe_on_a_window_with_no_win32_impl()
    {
        // Headless/CI has no Win32 top-level to hook, so Install must not throw and Dispose must not
        // either; off Windows it must not pretend to have hooked anything.
        var window = new Window();
        window.Show();
        using var hook = WindowsScreenRefresh.Install(window);
        if (!OperatingSystem.IsWindows()) Assert.Null(hook);
    }
}
