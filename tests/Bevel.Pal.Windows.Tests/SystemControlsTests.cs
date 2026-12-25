using Xunit;
using Bevel.Pal.Abstractions;

namespace Bevel.Pal.Windows.Tests;

public sealed class SystemControlsTests
{
    [Fact]
    public void Desktop_restores_without_activation_except_for_the_prior_foreground_window()
    {
        var request = new LiveWindowRequest(new("55"), 12, "Editor", true, LiveWindowAction.Restore);
        Assert.Equal(4, WindowsWindowManager.DesktopShowCommand(request));
        request = request with { Action = LiveWindowAction.RestoreAndActivate };
        Assert.Equal(9, WindowsWindowManager.DesktopShowCommand(request));
        Assert.Equal(4, WindowsWindowManager.DesktopShowCommand(request with { PreserveFocus = true }));
    }

    [Theory]
    [InlineData(1, 128, 255, "AC power")]
    [InlineData(0, 1, 72, "72% · On battery")]
    [InlineData(1, 255, 0, "AC power")]
    [InlineData(255, 255, 255, null)]
    public void Power_skips_unknown_or_missing_battery(byte ac, byte flags, byte percent, string? expected) =>
        Assert.Equal(expected, WindowsSystemControls.PowerText(ac, flags, percent));

    [Theory]
    [InlineData(0x40, true, true)]      // IPv4 internet
    [InlineData(0x400, false, true)]    // IPv6 internet over a link with no gateway
    [InlineData(0x22, true, true)]      // a LAN with a router but no internet
    [InlineData(0x22, false, false)]    // only a WSL or Hyper-V switch is up
    [InlineData(0, true, false)]
    [InlineData(null, false, false)]    // Windows did not answer
    [InlineData(null, true, true)]
    public void A_virtual_switch_alone_is_offline(int? connectivity, bool gateway, bool online) =>
        Assert.Equal(online, WindowsSystemControls.IsOnline(connectivity, gateway));

    [Fact]
    public void Windows_answers_the_connectivity_question()
    {
        if (OperatingSystem.IsWindows()) Assert.NotNull(WindowsSystemControls.Connectivity());
    }
}
