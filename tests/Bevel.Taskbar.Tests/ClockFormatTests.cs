using System.Globalization;
using Bevel.Taskbar;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// Unit coverage for the clock format policy (bevel-cust.clock). Exercises the pure
/// <see cref="ClockWidget.TimeFormat"/> seam across the 12/24h x seconds matrix by formatting a
/// fixed afternoon time and asserting the rendered string, so a regression in the branch logic
/// (e.g. dropping the "tt" for 12-hour, or the ":ss") is caught without a visual tree.
/// </summary>
public class ClockFormatTests
{
    private static string Render(bool h24, bool seconds)
    {
        var t = new DateTime(2020, 1, 1, 14, 30, 45);
        return t.ToString(ClockWidget.TimeFormat(h24, seconds), CultureInfo.InvariantCulture);
    }

    [Fact] public void TwentyFour_hour_no_seconds() => Assert.Equal("14:30", Render(true, false));
    [Fact] public void TwentyFour_hour_with_seconds() => Assert.Equal("14:30:45", Render(true, true));
    [Fact] public void Twelve_hour_no_seconds() => Assert.Equal("2:30 PM", Render(false, false));
    [Fact] public void Twelve_hour_with_seconds() => Assert.Equal("2:30:45 PM", Render(false, true));

    // bevel-dfv7: the minute tick lands just after :00, whatever second the clock was started at.
    [Theory]
    [InlineData(45, 15_000)]   // 14:30:45.000 → 15s to 14:31:00
    [InlineData(0, 60_000)]    // exactly on the boundary → the NEXT minute, never a zero-length re-tick
    [InlineData(59, 1_000)]
    public void Minute_tick_is_aligned_to_the_next_whole_minute(int second, int expectedMs)
    {
        var now = new DateTimeOffset(2020, 1, 1, 14, 30, second, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs) + ClockWidget.BoundaryMargin,
            ClockWidget.DelayToNextBoundary(now, seconds: false));
    }

    [Fact]
    public void Second_tick_is_aligned_to_the_next_whole_second()
    {
        var now = new DateTimeOffset(2020, 1, 1, 14, 30, 45, 250, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromMilliseconds(750) + ClockWidget.BoundaryMargin,
            ClockWidget.DelayToNextBoundary(now, seconds: true));
    }
}
