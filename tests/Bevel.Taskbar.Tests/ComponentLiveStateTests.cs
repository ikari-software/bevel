using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// Task 1 (bevel-4jmz): nothing subscribed to <see cref="IComponentChannel.StateChanged"/>, so every
/// value-bearing primitive was frozen at whatever state <c>ConnectAsync</c> returned — a label never
/// changed, a badge never changed. <see cref="PrimitiveRenderer"/> already resolves
/// <c>state.Values[primitive.Key]</c> correctly; it was simply never asked a second time. These tests
/// drive <see cref="ComponentBarHost"/> through its PRODUCTION entry point — a real
/// <c>StateChanged</c> publish via the <see cref="StateChannel"/> double below — not by calling any
/// internal apply method directly.
/// </summary>
[Collection("TaskbarTheme")]
public class ComponentLiveStateTests
{
    private static ComponentManifest LiveManifest(string id = "test.live.state") => new(
        Id: id, ContractVersion: ManifestValidator.CurrentContractVersion, DisplayName: "Live widget",
        Description: "test fixture", MultiInstance: true, Sizing: ComponentSizing.Content,
        RequiresCapability: null, SettingsSchema: Array.Empty<ComponentSettingsField>(),
        View: new ComponentPrimitive[] { new LabelPrimitive("name", "fallback"), new BadgePrimitive("count", 0) });

    private static ComponentInstance LiveInstance(string typeId = "test.live.state") =>
        new(ComponentInstance.NewId(), typeId, new Dictionary<string, string>(), true);

    /// <summary>A mutable cell for the channel the registry's factory creates. The factory only
    /// actually RUNS inside <c>host.ApplyAsync(...)</c> (CreateChannel is called from
    /// <c>ComponentBarHost.ApplyCoreAsync</c>, not from <c>Register</c>), so a caller of
    /// <see cref="BuildLiveHost"/> must await ApplyAsync before reading <see cref="Box{T}.Value"/> —
    /// exactly the sequencing every pre-existing test in this project (e.g. ComponentBarHostTests'
    /// <c>FrameChannel? captured</c>) already follows; this just shares that pattern across every
    /// test below instead of repeating it seven times.</summary>
    private sealed class Box<T> { public T? Value; }

    private static (ComponentBarHost Host, Box<StateChannel> Channel, ComponentInstance Instance)
        BuildLiveHost(IReadOnlyDictionary<string, string>? initialValues = null)
    {
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        var box = new Box<StateChannel>();
        r.Register(LiveManifest(), _ =>
        {
            var channel = new StateChannel(initialValues);
            box.Value = channel;
            return channel;
        });
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);
        var inst = LiveInstance();
        return (host, box, inst);
    }

    /// <summary>The primitive tree's Nth top-level control is a Button wrapper (fix round 1,
    /// Finding 1) around the primitive's own visual — see PrimitiveRendererTests for the same drill.</summary>
    private static TextBlock LabelAt(ComponentSlot slot, int index)
    {
        var strip = Assert.IsType<StackPanel>(Assert.IsType<Border>(slot.Content).Child);
        return Assert.IsType<TextBlock>(Assert.IsType<Button>(strip.Children[index]).Content);
    }

    private static ContentControl BadgeAt(ComponentSlot slot, int index)
    {
        var strip = Assert.IsType<StackPanel>(Assert.IsType<Border>(slot.Content).Child);
        return Assert.IsType<ContentControl>(Assert.IsType<Button>(strip.Children[index]).Content);
    }

    [AvaloniaFact]
    public async Task A_label_updates_when_its_component_publishes_a_new_value()
    {
        var (host, channelBox, inst) = BuildLiveHost(new Dictionary<string, string> { ["name"] = "first" });

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        var channel = channelBox.Value!;
        var slot = host.Slots.Single();
        // Captured ONCE: the assertion after the publish re-reads THIS SAME TextBlock, which is
        // what proves the slot was updated in place rather than rebuilt.
        var label = LabelAt(slot, 0);
        Assert.Equal("first", label.Text);

        channel.Raise(new ComponentState(inst.InstanceId, new Dictionary<string, string> { ["name"] = "second" },
            Inert: false));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("second", label.Text);
        Assert.Same(slot, host.Slots.Single());   // still the same ComponentSlot — no rebuild
    }

    [AvaloniaFact]
    public async Task A_badges_visibility_and_count_follow_published_values_including_hidden_at_zero()
    {
        var (host, channelBox, inst) = BuildLiveHost(new Dictionary<string, string> { ["count"] = "3" });

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        var channel = channelBox.Value!;
        var slot = host.Slots.Single();
        var badge = BadgeAt(slot, 1);
        Assert.True(badge.IsVisible);
        Assert.Equal(3, badge.Content);

        channel.Raise(new ComponentState(inst.InstanceId, new Dictionary<string, string> { ["count"] = "7" },
            Inert: false));
        Dispatcher.UIThread.RunJobs();
        Assert.True(badge.IsVisible);
        Assert.Equal(7, badge.Content);

        // Dropping back to hidden at zero — not merely "the number changed" (Review Focus 1's
        // second half): a stale non-zero badge left visible is as wrong as one frozen altogether.
        channel.Raise(new ComponentState(inst.InstanceId, new Dictionary<string, string> { ["count"] = "0" },
            Inert: false));
        Dispatcher.UIThread.RunJobs();
        Assert.False(badge.IsVisible);
    }

    [AvaloniaFact]
    public async Task A_published_key_with_no_corresponding_primitive_is_ignored_rather_than_throwing()
    {
        var (host, channelBox, inst) = BuildLiveHost();

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        var channel = channelBox.Value!;
        var slot = host.Slots.Single();
        var label = LabelAt(slot, 0);

        // The unknown key sits alongside a VALID one so the test proves the loop keeps going past
        // the miss, not merely that nothing visibly crashed.
        channel.Raise(new ComponentState(inst.InstanceId,
            new Dictionary<string, string> { ["no-such-key"] = "whatever", ["name"] = "updated" }, Inert: false));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("updated", label.Text);
    }

    /// <summary>
    /// Review Focus 1: a component publishing state faster than the UI thread drains must coalesce,
    /// exactly like the surface frame path already does (see
    /// <c>ComponentBarHostTests.Frames_arriving_faster_than_the_dispatcher_drains_coalesce_to_the_newest_frame</c>).
    /// Two assertions, and the second is the one that makes coalescing honest rather than merely
    /// cheap: the rendered value is the LAST publish, not an earlier one a coalescing scheme that
    /// kept the FIRST value would still pass the count assertion with.
    /// </summary>
    [AvaloniaFact]
    public async Task Two_hundred_states_published_before_draining_coalesce_to_the_last_value()
    {
        var (host, channelBox, inst) = BuildLiveHost();

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        var channel = channelBox.Value!;
        var slot = host.Slots.Single();
        var label = LabelAt(slot, 0);

        const int publishes = 200;
        for (var n = 1; n <= publishes; n++)
            channel.Raise(new ComponentState(inst.InstanceId,
                new Dictionary<string, string> { ["name"] = $"value-{n}" }, Inert: false));

        // Every publish updated _latestState, but the dispatcher was never drained in the loop
        // above, so the jobs actually posted is what must have collapsed.
        Assert.True(host.StateApplyJobsPosted < publishes / 10,
            $"expected coalescing; {host.StateApplyJobsPosted} jobs posted for {publishes} publishes");
        Assert.True(host.StateApplyJobsPosted >= 1, "nothing was posted at all");

        Dispatcher.UIThread.RunJobs();

        Assert.Equal("value-200", label.Text);
    }

    /// <summary>
    /// Review Focus 2: an Inert publish arriving after the slot is already live must move it to the
    /// SAME placeholder a connect-time failure gets — visible and keyboard-focusable
    /// (<see cref="ComponentSlot.Inert"/>'s own doc), not merely absent from the panel. Today this
    /// transition only happened at apply time; this is the gap Task 1 closes.
    /// </summary>
    [AvaloniaFact]
    public async Task A_published_Inert_state_moves_the_live_slot_to_the_connect_time_placeholder()
    {
        var (host, channelBox, inst) = BuildLiveHost();

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        var channel = channelBox.Value!;
        Assert.False(host.Slots.Single().IsInert);

        channel.Raise(new ComponentState(inst.InstanceId, new Dictionary<string, string>(), Inert: true));
        Dispatcher.UIThread.RunJobs();

        var slot = Assert.Single(host.Slots);
        Assert.True(slot.IsInert);

        var placeholder = Assert.IsType<Border>(slot.Content);
        // Visible AND keyboard-reachable — ComponentSlot.Inert's whole point, per its own doc: "a
        // failure a sighted user cannot see and a keyboard user cannot reach is worse than a
        // visible gap, because nobody discovers it."
        Assert.True(placeholder.Focusable);
        Assert.Equal(new Avalonia.Thickness(1), placeholder.BorderThickness);
        Assert.Equal(AutomationControlType.Text, AutomationProperties.GetControlTypeOverride(placeholder));
        Assert.Equal(AccessibilityView.Content, AutomationProperties.GetAccessibilityView(placeholder));
        // The resolved manifest's DisplayName, not the raw TypeId — proves TransitionToInert looked
        // the type up through the registry rather than fabricating a bare placeholder.
        Assert.Equal("Component unavailable: Live widget", AutomationProperties.GetName(placeholder));

        // Replaced IN the panel at the same position, not merely in the Slots list.
        var panel = Assert.IsType<TaskbarComponentsPanel>(host.View);
        Assert.Same(placeholder, panel.Children[0]);
    }

    /// <summary>
    /// A state published OFF the UI thread must be applied without a cross-thread exception. Driven
    /// with a REAL <see cref="Thread"/>, joined before the dispatcher is drained — a prior plan in
    /// this project shipped "marshalling" tests that called the dispatcher drain from the posting
    /// thread itself, which proves nothing about a genuine race. This is that race, run for real.
    /// </summary>
    [AvaloniaFact]
    public async Task A_state_published_on_a_real_background_thread_is_applied_without_a_cross_thread_exception()
    {
        var (host, channelBox, inst) = BuildLiveHost();

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        var channel = channelBox.Value!;
        var slot = host.Slots.Single();
        var label = LabelAt(slot, 0);

        Exception? backgroundFailure = null;
        var background = new Thread(() =>
        {
            try
            {
                channel.Raise(new ComponentState(inst.InstanceId,
                    new Dictionary<string, string> { ["name"] = "from-background" }, Inert: false));
            }
            catch (Exception ex) { backgroundFailure = ex; }
        }) { IsBackground = true };
        background.Start();

        Assert.True(background.Join(TimeSpan.FromSeconds(5)), "background thread never finished");
        Assert.Null(backgroundFailure);

        Dispatcher.UIThread.RunJobs();   // drains the job OnStateChanged posted from the background thread

        Assert.Equal("from-background", label.Text);
    }

    /// <summary>
    /// Fix round 1: the ORIGINAL version of this test only checked that a late publish left
    /// <c>label.Text</c> unchanged — which also passes if the teardown unsubscribe is deleted
    /// entirely, because <c>ComponentBarHost.PostStateApply</c>'s independent <c>IsDisposed</c>
    /// checkpoint saves it. Two defences, one assertion, so the test could not tell which one was
    /// doing the work — a reviewer commented out the <c>ch.StateChanged -= OnStateChanged;</c> line
    /// in <c>DisposeChannelsAsync</c> and this test stayed green. Fixed by asserting on something
    /// ONLY the unsubscribe can produce: that the channel has NO subscriber left at all, so a late
    /// publish reaches no handler, rather than reaching a handler that then declines to act.
    /// </summary>
    [AvaloniaFact]
    public async Task After_dispose_a_late_publish_changes_nothing_and_does_not_throw()
    {
        var (host, channelBox, inst) = BuildLiveHost();

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        var channel = channelBox.Value!;
        var slot = host.Slots.Single();
        var label = LabelAt(slot, 0);
        Assert.Equal("fallback", label.Text);
        Assert.True(channel.HasStateSubscribers, "sanity: the host must be subscribed while live");

        await host.DisposeAsync();

        // Pins the UNSUBSCRIBE in DisposeChannelsAsync specifically — NOT the independent
        // IsDisposed checkpoint in PostStateApply, which would also make the publish below inert
        // even if this line were deleted. Only a genuine `StateChanged -=` can make this false.
        Assert.False(channel.HasStateSubscribers,
            "teardown must unsubscribe StateChanged, not merely ignore a publish that still arrives");

        var thrown = Record.Exception(() =>
        {
            channel.Raise(new ComponentState(inst.InstanceId,
                new Dictionary<string, string> { ["name"] = "too-late" }, Inert: false));
            Dispatcher.UIThread.RunJobs();
        });

        Assert.Null(thrown);
        Assert.Equal("fallback", label.Text);   // unchanged — the publish reached nothing
    }

    /// <summary>
    /// A channel fully controlled by the test: <c>ConnectAsync</c> returns the configured initial
    /// state immediately, and <see cref="Raise"/> fires <c>StateChanged</c> on demand — exactly the
    /// shape a remote channel's bus poller thread would, proving ComponentBarHost's routing from the
    /// PRODUCTION entry point (ApplyAsync + a real StateChanged event), not by calling any internal
    /// apply method directly. Mirrors <c>ComponentBarHostTests.FrameChannel</c>.
    /// </summary>
    private sealed class StateChannel : IComponentChannel
    {
        private readonly IReadOnlyDictionary<string, string> _initialValues;

        public StateChannel(IReadOnlyDictionary<string, string>? initialValues = null)
            => _initialValues = initialValues ?? new Dictionary<string, string>();

        public event Action<ComponentState>? StateChanged;
#pragma warning disable CS0067 // never raised by this double — nothing here publishes a frame
        public event Action<SurfaceFrame>? FrameReady;
#pragma warning restore CS0067

        /// <summary>Whether anything is still subscribed to <see cref="StateChanged"/>. Mirrors
        /// <c>ComponentBarHostTests.FrameChannel.HasFrameSubscribers</c> — exposed so a test can pin
        /// the TEARDOWN UNSUBSCRIBE specifically, as distinct from the independent <c>IsDisposed</c>
        /// checkpoint inside <c>ComponentBarHost.PostStateApply</c>: a publish that reaches no
        /// handler at all (this false) is a different, stronger guarantee than one that reaches a
        /// handler which then declines to act (this still true).</summary>
        public bool HasStateSubscribers => StateChanged is not null;

        public Task<ComponentState> ConnectAsync(ComponentInstance i, CancellationToken ct)
            => Task.FromResult(new ComponentState(i.InstanceId, _initialValues, Inert: false));

        public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
            => Task.CompletedTask;
#pragma warning disable CS0067   // Task 6b: this double never asks the bar for anything
        public event Action<ComponentRequest>? RequestReceived;
#pragma warning restore CS0067
        public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void Raise(ComponentState state) => StateChanged?.Invoke(state);
    }
}
