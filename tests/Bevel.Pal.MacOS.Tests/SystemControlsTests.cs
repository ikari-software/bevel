using Xunit;

namespace Bevel.Pal.MacOS.Tests;

public sealed class SystemControlsTests
{
    [Theory]
    [InlineData("Now drawing from 'AC Power'", "AC power")]
    [InlineData("Battery Power\n -InternalBattery-0 (id=5)  15%; discharging", "15% · On battery")]
    [InlineData("AC Power\n  100%; charged", "100% · Plugged in")]
    [InlineData("unknown", null)]
    [InlineData("no charge %", null)]
    public void Power_readings_work_without_a_battery(string raw, string? expected) =>
        Assert.Equal(expected, MacOSSystemControls.PowerText(raw));

    [Fact]
    public async Task Real_status_probe_is_read_only_and_tolerates_unavailable_devices()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = await new MacOSSystemControls().ReadAsync(limit.Token).WaitAsync(limit.Token);
        if (read.Output is not { } output) return;
        Assert.NotEmpty(output.DeviceKey);
        if (output.Volume != null) Assert.InRange(output.Volume.Value, 0, 100);
        if (output.CanMute) Assert.NotNull(output.Muted);
        if (output.CanAdjust) Assert.NotNull(output.Volume);
    }
}
