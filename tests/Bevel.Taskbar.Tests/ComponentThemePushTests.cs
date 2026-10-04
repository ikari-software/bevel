using Avalonia.Headless.XUnit;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Bevel.UI;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// A component that paints its own pixels must be told when the palette changed, or its surface is
/// stale on the next theme or colourway switch — the bevel-voqo failure class, which already bit the
/// macOS tray mirror. A colourway re-hue yields the SAME token keys with DIFFERENT values, so a push
/// must never coalesce on key equality.
/// </summary>
[Collection("TaskbarTheme")]
public class ComponentThemePushTests
{
    private sealed class RecordingChannel : IComponentChannel
    {
        public readonly List<int> Revisions = new();
        public event Action<ComponentState>? StateChanged;
        public event Action<SurfaceFrame>? FrameReady;
        public Task<ComponentState> ConnectAsync(ComponentInstance i, CancellationToken ct)
        {
            var s = new ComponentState(i.InstanceId, new Dictionary<string, string>(), false);
            StateChanged?.Invoke(s);
            return Task.FromResult(s);
        }
        public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, CancellationToken ct)
        {
            Revisions.Add(revision);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [AvaloniaFact]
    public async Task A_theme_change_pushes_a_rising_revision_to_every_live_channel()
    {
        var ch = new RecordingChannel();
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        registry.Register(StackComponentManifest.Create(), _ => ch);
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => new BarGeometry(1));

        await host.ApplyAsync(new[] { new ComponentInstance(
            ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
            new Dictionary<string, string> { ["folder"] = "/d" }, true) }, CancellationToken.None);

        host.OnThemeChanged();
        host.OnThemeChanged();

        Assert.Equal(2, ch.Revisions.Count);
        Assert.True(ch.Revisions[1] > ch.Revisions[0]);

        await host.DisposeAsync();
    }

    // Review Focus 4 — a switch with no live component must not blank the region or throw.
    [AvaloniaFact]
    public async Task A_theme_change_with_no_live_component_is_a_no_op_rather_than_a_throw()
    {
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => new BarGeometry(1));
        await host.ApplyAsync(Array.Empty<ComponentInstance>(), CancellationToken.None);

        host.OnThemeChanged();   // must not throw

        Assert.NotNull(host.View);
        Assert.Empty(host.Slots);

        await host.DisposeAsync();
    }

    [AvaloniaFact]
    public async Task Two_identical_pushes_still_bump_the_revision()
    {
        var ch = new RecordingChannel();
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        registry.Register(StackComponentManifest.Create(), _ => ch);
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => new BarGeometry(1));
        await host.ApplyAsync(new[] { new ComponentInstance(
            ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
            new Dictionary<string, string>(), true) }, CancellationToken.None);

        host.OnThemeChanged();
        host.OnThemeChanged();
        Assert.NotEqual(ch.Revisions[0], ch.Revisions[1]);

        await host.DisposeAsync();
    }

    // NOTE: this deliberately checks host.Surfaces.Revision rather than a channel's recorded
    // pushes. DisposeAsync clears _channels as part of its own teardown, so a channel-count
    // assertion would stay green even with the Glyphs.ThemeCacheInvalidated unsubscribe deleted
    // (verified by mutation: removing the unsubscribe left a channel-based version of this test
    // passing, because the empty channel list — not the missing unsubscribe — was what kept the
    // count from rising). Revision is bumped directly by OnThemeChanged and is untouched by
    // channel teardown, so it is the one signal that actually proves the static event stopped
    // reaching this host.
    [AvaloniaFact]
    public async Task A_disposed_host_stops_receiving_theme_pushes()
    {
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => new BarGeometry(1));
        await host.ApplyAsync(Array.Empty<ComponentInstance>(), CancellationToken.None);

        host.OnThemeChanged();
        var revisionAfterFirstPush = host.Surfaces.Revision;

        await host.DisposeAsync();

        // The static Glyphs.ThemeCacheInvalidated event must no longer reach this host — a leaked
        // subscription would root it for the process and keep pushing to channels already disposed.
        Glyphs.InvalidateThemeCache();

        Assert.Equal(revisionAfterFirstPush, host.Surfaces.Revision);
    }

    [AvaloniaFact]
    public async Task Disposing_a_host_with_no_live_channels_does_not_throw()
    {
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => new BarGeometry(1));
        await host.ApplyAsync(Array.Empty<ComponentInstance>(), CancellationToken.None);

        await host.DisposeAsync();   // must not throw

        // Disposing twice must also not throw.
        await host.DisposeAsync();
    }
}
