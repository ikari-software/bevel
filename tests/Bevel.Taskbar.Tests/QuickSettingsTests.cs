using Avalonia.Headless.XUnit;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Taskbar.Tests;

[Collection("TaskbarTheme")]
public sealed class QuickSettingsTests
{
    private sealed class Devices : ISystemControls
    {
        internal SystemStatus Current = new();
        internal Func<string, int?, bool?, Task<AudioOutput?>>? Write;
        internal TaskCompletionSource<SystemStatus>? Delayed;
        internal int Calls;
        public Task<SystemStatus> ReadAsync(CancellationToken ct) => Delayed?.Task ?? Task.FromResult(Current);

        public Task<AudioOutput?> SetOutputAsync(string expectedDevice, int? volume, bool? mute, CancellationToken ct)
        {
            Calls++;
            return Write!(expectedDevice, volume, mute);
        }
    }

    [AvaloniaFact]
    public async Task Readonly_no_provider_and_revocation_do_not_leave_live_buttons()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var bar = new TaskbarViewModel(model, new StartMenuViewModel(model));
        using var local = new QuickSettingsView(bar);
        await local.RefreshAsync();
        Assert.False(local.CanAdjust);
        Assert.False(local.CanMute);

        var devices = new Devices { Current = new(new("A", "HDMI", 47, null), null, "AC power") };
        using var managed = new TaskbarViewModel(model, new StartMenuViewModel(model), systemControls: devices);
        using var panel = new QuickSettingsView(managed);
        await panel.RefreshAsync();
        Assert.Equal("AC power", panel.Status.Power);
        Assert.Null(panel.Status.NetworkAvailable);
        Assert.False(panel.CanAdjust);
        await panel.AdjustAsync(5);
        Assert.Equal(0, devices.Calls);
        devices.Current = new(new("B", "USB", null, true, CanMute: true));
        await panel.RefreshAsync();
        Assert.True(panel.CanMute);
        Assert.False(panel.CanAdjust);
        devices.Write = (_, _, _) => throw new UnauthorizedAccessException();
        await panel.ToggleMuteAsync();
        Assert.False(panel.CanMute);
        Assert.NotEmpty(panel.Error!);
    }

    [AvaloniaFact]
    public async Task Writes_wait_for_actual_readback_and_never_retarget_a_hot_swap()
    {
        var a = new AudioOutput("A", "Speakers", 97, false, true, true);
        var b = new AudioOutput("B", "New headphones", 30, true, true, false);
        var devices = new Devices { Current = new(a) };
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var bar = new TaskbarViewModel(model, new StartMenuViewModel(model), systemControls: devices);
        using var panel = new QuickSettingsView(bar);
        await panel.RefreshAsync();
        var write = new TaskCompletionSource<AudioOutput?>();
        (string, int?, bool?) target = default;
        devices.Write = (key, level, mute) => { target = (key, level, mute); return write.Task; };
        var pending = panel.AdjustAsync(5);
        Assert.Equal(("A", (int?)100, (bool?)null), target);
        Assert.Equal(97, panel.Status.Output!.Volume);
        await panel.ToggleMuteAsync();
        Assert.Equal(1, devices.Calls);
        write.SetResult(a with { Volume = 99 });
        await pending;
        Assert.Equal(99, panel.Status.Output.Volume);
        Assert.NotEmpty(panel.Error!);
        devices.Current = new(b);
        devices.Write = (key, level, mute) => { target = (key, level, mute); return Task.FromResult<AudioOutput?>(null); };
        await panel.ToggleMuteAsync();
        Assert.Equal(("A", (int?)null, (bool?)true), target);
        Assert.Equal(2, devices.Calls);
        Assert.Equal(b, panel.Status.Output);
        Assert.False(panel.CanMute);
        Assert.NotEmpty(panel.Error!);
        devices.Delayed = new();
        var late = panel.RefreshAsync();
        panel.Dispose();
        devices.Delayed.SetResult(new(a));
        await late;
        Assert.Equal(b, panel.Status.Output);
    }
}
