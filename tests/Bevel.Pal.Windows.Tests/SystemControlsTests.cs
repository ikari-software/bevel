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
}
