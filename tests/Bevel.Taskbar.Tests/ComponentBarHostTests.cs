using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Pal.Abstractions;
using Bevel.Taskbar.Components;
using Bevel.UI;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// bevel-aqr7 Task 14: the bar is actually COMPOSED from the list. Without this the registry,
/// normalizer, panel and health budget are untested islands and spec §9 is unmet.
/// </summary>
[Collection("TaskbarTheme")]
public class ComponentBarHostTests
{
    private static ComponentRegistry Registry()
    {
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), inst => new LocalComponentChannel(
            i => new ComponentState(i.InstanceId,
                new Dictionary<string, string> { ["folder"] = i.Settings.GetValueOrDefault("folder", "") },
                false)));
        return r;
    }

    private static ComponentInstance Stack(string folder) => new(
        ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
        new Dictionary<string, string> { ["folder"] = folder }, Visible: true);

    private static ComponentBarHost Host()
    {
        var geometry = new BarGeometry(1);
        return new(Registry(), new ComponentHealth(), () => geometry);
    }

    [AvaloniaFact]
    public async Task Each_visible_instance_gets_a_slot_in_list_order()
    {
        var host = Host();
        var a = Stack("/one");
        var b = Stack("/two");
        await host.ApplyAsync(new[] { a, b }, CancellationToken.None);

        Assert.Equal(new[] { a.InstanceId, b.InstanceId }, host.Slots.Select(s => s.InstanceId));
    }

    /// <summary>
    /// fix-wave item 6 (whole-branch review Finding 9): the old second assertion was
    /// <c>Assert.Equal("/kept", hidden.Settings["folder"])</c> — a read of the test's OWN record,
    /// which the host never receives a mutable reference to, so no host behaviour could ever fail it.
    /// "Keeps its settings" is only observable by SHOWING the instance again and watching the
    /// settings reach the component through the channel factory, which is what this now does.
    /// </summary>
    [AvaloniaFact]
    public async Task A_hidden_instance_gets_no_slot_and_its_settings_still_reach_the_component_when_shown()
    {
        ComponentInstance? handedToTheComponent = null;
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), inst =>
        {
            handedToTheComponent = inst;
            return new LocalComponentChannel(
                i => new ComponentState(i.InstanceId, new Dictionary<string, string>(), false));
        });
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        var instance = Stack("/kept");
        await host.ApplyAsync(new[] { instance with { Visible = false } }, CancellationToken.None);

        Assert.Empty(host.Slots);
        Assert.Null(handedToTheComponent);   // hidden means no channel at all, not a hidden control

        await host.ApplyAsync(new[] { instance }, CancellationToken.None);

        Assert.Single(host.Slots);
        Assert.NotNull(handedToTheComponent);
        Assert.Equal("/kept", handedToTheComponent!.Settings["folder"]);
    }

    [AvaloniaFact]
    public async Task An_unknown_type_keeps_its_slot_and_renders_inert()
    {
        var host = Host();
        var unknown = new ComponentInstance("gone", "com.example.absent",
            new Dictionary<string, string>(), true);
        await host.ApplyAsync(new[] { Stack("/one"), unknown }, CancellationToken.None);

        Assert.Equal(2, host.Slots.Count);
        var slot = host.Slots.Single(s => s.InstanceId == "gone");
        Assert.True(slot.IsInert);
    }

    [AvaloniaFact]
    public async Task A_bar_with_zero_resolvable_components_still_produces_a_view()
    {
        var host = Host();
        await host.ApplyAsync(Array.Empty<ComponentInstance>(), CancellationToken.None);

        // fix-wave item 6 (whole-branch review Finding 9): this used to be Assert.NotNull(host.View), which
        // cannot fail — View => _panel, a non-nullable readonly field initialised inline. Spec §6's
        // criterion ("zero resolvable components still renders a bar") is about the PANEL being a
        // real, empty, mounted bar region, so assert that instead.
        Assert.Empty(Assert.IsType<TaskbarComponentsPanel>(host.View).Children);
        Assert.Empty(host.Slots);
    }

    [AvaloniaFact]
    public async Task Re_applying_replaces_slots_rather_than_accumulating_them()
    {
        var host = Host();
        await host.ApplyAsync(new[] { Stack("/one") }, CancellationToken.None);
        await host.ApplyAsync(new[] { Stack("/two"), Stack("/three") }, CancellationToken.None);

        Assert.Equal(2, host.Slots.Count);
    }

    [AvaloniaFact]
    public async Task A_duplicate_instanceId_on_disk_is_repaired_before_slots_are_built()
    {
        var host = Host();
        var dup1 = new ComponentInstance("same", TaskbarComponentTypes.Stack,
            new Dictionary<string, string> { ["folder"] = "/a" }, true);
        var dup2 = new ComponentInstance("same", TaskbarComponentTypes.Stack,
            new Dictionary<string, string> { ["folder"] = "/b" }, true);

        await host.ApplyAsync(new[] { dup1, dup2 }, CancellationToken.None);

        Assert.Equal(2, host.Slots.Count);
        Assert.Equal(2, host.Slots.Select(s => s.InstanceId).Distinct().Count());
    }

    // Stacks-switchover Task 4 — the late-joiner hole. A channel that connects AFTER the bar's
    // scale is already known (e.g. the ordinary first apply on a machine already running at 200%)
    // must not have to wait for the NEXT theme/colourway/scale change to learn how big a buffer to
    // paint — until then it has nothing to paint WITH. ApplyCoreAsync's connect-time push (right
    // after ConnectAsync succeeds, before this method returns) is what closes that; delete it and
    // this fails, because LocalComponentChannel.LastPushed would stay null.
    [AvaloniaFact]
    public async Task A_component_that_connects_after_the_bars_scale_is_set_receives_it_immediately()
    {
        LocalComponentChannel? created = null;
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), inst =>
        {
            created = new LocalComponentChannel(
                i => new ComponentState(i.InstanceId, new Dictionary<string, string>(), false));
            return created;
        });
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);
        host.Scale = 2.0;   // set BEFORE the instance ever connects — the scenario the hole names
        host.OnThemeChanged();   // seeds a non-empty LastTokens, so the palette half below is real

        await host.ApplyAsync(new[] { Stack("/one") }, CancellationToken.None);

        Assert.NotNull(created);
        Assert.NotNull(created!.LastPushed);
        Assert.Equal(2.0, created.LastPushed!.Value.Scale);
        // Fix round 1, item 3: the hole is "a late joiner gets no palette AND no scale" — the
        // palette half had zero coverage before this. A bug making LastTokens always return empty
        // (regardless of what OnThemeChanged last cached) would have passed every earlier version
        // of this test.
        Assert.Equal(host.LastTokens, created.LastPushed.Value.Argb);

        await host.DisposeAsync();
    }

    // The "on change" half of the same requirement — through the SAME push mechanism <see
    // cref="ComponentBarHost.Scale"/>'s own doc describes (set Scale, then call OnThemeChanged,
    // exactly the two-step discipline a theme switch already requires), not a separate code path.
    // That reuse is the whole argument for extending the existing theme push rather than adding a
    // second message for scale.
    [AvaloniaFact]
    public async Task A_component_already_connected_receives_a_changed_scale_via_OnThemeChanged()
    {
        LocalComponentChannel? created = null;
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), inst =>
        {
            created = new LocalComponentChannel(
                i => new ComponentState(i.InstanceId, new Dictionary<string, string>(), false));
            return created;
        });
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        await host.ApplyAsync(new[] { Stack("/one") }, CancellationToken.None);
        Assert.Equal(1.0, created!.LastPushed!.Value.Scale);   // the connect-time push, at the default

        host.Scale = 2.0;
        host.OnThemeChanged();

        Assert.Equal(2.0, created.LastPushed!.Value.Scale);
        // Fix round 1, item 3: the palette half of the SAME push — see the connect-time test's own
        // comment on why this needs its own assertion rather than riding along on the scale one.
        Assert.Equal(host.LastTokens, created.LastPushed.Value.Argb);

        await host.DisposeAsync();
    }

    [AvaloniaFact]
    public async Task A_channel_that_throws_on_connect_yields_an_inert_slot_and_the_bar_survives()
    {
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), _ => new ThrowingChannel());
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        await host.ApplyAsync(new[] { Stack("/boom") }, CancellationToken.None);

        // Finding 6 again: Assert.NotNull(host.View) could not fail. The real §6 claim is that the
        // bar still renders the failed component's placeholder — so the panel holds exactly that one
        // slot's control, not nothing and not a second ghost.
        var slot = host.Slots.Single();
        Assert.True(slot.IsInert);
        Assert.Same(slot.Content, Assert.Single(Assert.IsType<TaskbarComponentsPanel>(host.View).Children));
    }

    /// <summary>
    /// Fix round 1, Finding 1 (CRITICAL): <see cref="TaskbarComponentsMigration.BuildDefaultList"/>
    /// populates <c>TaskbarComponents</c> with Start, WindowStrip, Stack, Tray, Clock AND
    /// ShowDesktop — but this region's registry (<see cref="Host"/>) knows only Stack. Handing the
    /// WHOLE migrated list to a Stack-only registry made the normalizer correctly keep every other
    /// type as an "unknown" slot (that part is right — it is exactly how a genuinely uninstalled
    /// third-party component must behave) and <see cref="ComponentBarHost"/> correctly render each
    /// of those as an inert placeholder — except here they are NOT uninstalled, they are rendered
    /// elsewhere on the bar by hand, so the result was 5 ghost 12x12 ignore placeholders sitting
    /// inside the stacks region. <c>TaskbarView.ApplyComponentRegion</c> fixes this by filtering the
    /// list to the types this region's registry actually serves before calling
    /// <see cref="ComponentBarHost.ApplyAsync"/>; this test proves that filtered composition is
    /// correct against a REALISTIC full migrated list — the exact shape the real settings path
    /// produces — rather than only the synthetic single/two-instance lists used above, whose
    /// narrowness is what let the bug through undetected.
    /// </summary>
    [AvaloniaFact]
    public async Task A_full_migrated_list_filtered_to_served_types_produces_only_those_slots()
    {
        var host = Host();   // registers ONLY Stack, same as the real stacks-region registry
        var full = TaskbarComponentsMigration.BuildDefaultList(new BevelSettings());
        // Sanity: the real migration really does produce more than just Stack instances, or this
        // test would not be exercising the bug at all.
        Assert.True(full.Select(i => i.TypeId).Distinct().Count() > 1,
            "the default migrated list should contain more than one component type");

        var filtered = full.Where(i => i.TypeId == TaskbarComponentTypes.Stack).ToArray();
        await host.ApplyAsync(filtered, CancellationToken.None);

        Assert.NotEmpty(host.Slots);   // the default Downloads stack resolves to a live slot
        Assert.All(host.Slots, s => Assert.Equal(TaskbarComponentTypes.Stack, s.TypeId));
        Assert.All(host.Slots, s => Assert.False(s.IsInert));   // no ghost placeholders
    }

    /// <summary>
    /// Whole-branch review Fix 3: <see cref="ComponentListNormalizer"/> computes the one-greedy-per-
    /// bar demotion into <c>NormalizedList.EffectiveSizing</c>, but <see cref="ComponentBarHost"/>
    /// used to bind <c>type.Sizing</c> — the manifest's DECLARED sizing — instead of reading it, so
    /// two greedy components both laid out greedy: exactly the fixed-zone failure spec §4.2 rejected
    /// to avoid. This drives the full <see cref="ComponentBarHost.ApplyAsync"/> path with two
    /// greedy-typed components registered — not the normalizer alone, which is the mistake that let
    /// the original bug through undetected — and asserts only one resulting slot ends up greedy.
    /// </summary>
    [AvaloniaFact]
    public async Task Two_greedy_components_produce_only_one_greedy_slot_through_ApplyAsync()
    {
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(GreedyManifest("test.greedy.one"), _ => new LocalComponentChannel(
            i => new ComponentState(i.InstanceId, new Dictionary<string, string>(), false)));
        r.Register(GreedyManifest("test.greedy.two"), _ => new LocalComponentChannel(
            i => new ComponentState(i.InstanceId, new Dictionary<string, string>(), false)));
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        var a = new ComponentInstance(ComponentInstance.NewId(), "test.greedy.one", new Dictionary<string, string>(), true);
        var b = new ComponentInstance(ComponentInstance.NewId(), "test.greedy.two", new Dictionary<string, string>(), true);
        await host.ApplyAsync(new[] { a, b }, CancellationToken.None);

        Assert.Equal(2, host.Slots.Count);
        var greedyCount = host.Slots.Count(s => TaskbarComponentsPanel.GetSizing(s.Content) == ComponentSizing.Greedy);
        Assert.Equal(1, greedyCount);
    }

    private static ComponentManifest GreedyManifest(string id) => new(
        Id: id,
        ContractVersion: ManifestValidator.CurrentContractVersion,
        DisplayName: id,
        Description: "test fixture",
        MultiInstance: true,
        Sizing: ComponentSizing.Greedy,
        RequiresCapability: null,
        SettingsSchema: Array.Empty<ComponentSettingsField>(),
        View: Array.Empty<ComponentPrimitive>());

    /// <summary>
    /// Whole-branch review Fix 5, spec §6: "Hangs count as failures." A <c>ComponentState</c> with
    /// <c>Inert: true</c> is exactly how a timed-out (hung) component reports — not by throwing —
    /// and <see cref="ComponentBarHost.ApplyCoreAsync"/> used to record nothing on that path, so a
    /// hung component was retried on every settings push forever and never reached the health
    /// budget's quarantine. This applies three times against a channel that always reports hung and
    /// asserts the budget quarantines after <see cref="ComponentHealth"/>'s configured crash budget
    /// (default 3).
    /// </summary>
    [AvaloniaFact]
    public async Task A_hung_component_records_a_crash_and_quarantines_after_the_health_budget()
    {
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), _ => new HungChannel());
        var geometry = new BarGeometry(1);
        var health = new ComponentHealth(crashBudget: 3);
        var host = new ComponentBarHost(r, health, () => geometry);
        var inst = Stack("/hung");

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        Assert.True(host.Slots.Single().IsInert);

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        await host.ApplyAsync(new[] { inst }, CancellationToken.None);

        // Third apply is the component's third recorded crash — the budget quarantines it, and the
        // RecordCrash call on THIS instanceId (not the probe above) must return Quarantine too.
        Assert.Equal(ComponentVerdict.Quarantine, health.RecordCrash(inst.InstanceId));
        Assert.True(host.Slots.Single().IsInert);
    }

    /// <summary>A channel that always reports hung (Inert: true) rather than throwing — the shape a
    /// real timed-out component reports back in (whole-branch review Fix 5).</summary>
    private sealed class HungChannel : IComponentChannel
    {
        public event Action<ComponentState>? StateChanged;
#pragma warning disable CS0067 // never raised by this double — nothing here ever publishes a frame
        public event Action<SurfaceFrame>? FrameReady;
#pragma warning restore CS0067
        public Task<ComponentState> ConnectAsync(ComponentInstance i, CancellationToken ct)
            => Task.FromResult(new ComponentState(i.InstanceId, new Dictionary<string, string>(), Inert: true));
        public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
            => Task.CompletedTask;
#pragma warning disable CS0067   // Task 6b: this double never asks the bar for anything
        public event Action<ComponentRequest>? RequestReceived;
#pragma warning restore CS0067
        public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Whole-branch review Fix 6, spec §6: "Validation rejects the component, never the bar."
    /// <c>ComponentBarHost.ApplyCoreAsync</c> used to call <c>_registry.CreateChannel(inst)</c> —
    /// which invokes a third-party factory — OUTSIDE the per-component try, so one throwing factory
    /// aborted the WHOLE apply and the region silently stayed empty. This registers one type whose
    /// factory always throws alongside the normal Stack type and asserts the other component still
    /// renders.
    /// </summary>
    [AvaloniaFact]
    public async Task A_throwing_factory_costs_only_its_own_slot_and_the_rest_still_render()
    {
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), inst => new LocalComponentChannel(
            i => new ComponentState(i.InstanceId,
                new Dictionary<string, string> { ["folder"] = i.Settings.GetValueOrDefault("folder", "") },
                false)));
        r.Register(GreedyManifest("test.throwing.factory"), _ =>
            throw new InvalidOperationException("factory blew up"));
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        var good = Stack("/fine");
        var bad = new ComponentInstance(ComponentInstance.NewId(), "test.throwing.factory", new Dictionary<string, string>(), true);
        await host.ApplyAsync(new[] { good, bad }, CancellationToken.None);

        Assert.Equal(2, host.Slots.Count);
        var goodSlot = host.Slots.Single(s => s.InstanceId == good.InstanceId);
        var badSlot = host.Slots.Single(s => s.InstanceId == bad.InstanceId);
        Assert.False(goodSlot.IsInert);
        Assert.True(badSlot.IsInert);
    }

    /// <summary>
    /// Fix round 1, Finding 2 (Important): <c>ApplyAsync</c> is fired from startup AND from every
    /// settings push, each on its own background <c>Task.Run</c>, with no serialization between
    /// them. Two overlapping runs would concurrently mutate the plain <c>List&lt;IComponentChannel&gt;</c>/
    /// <c>List&lt;ComponentSlot&gt;</c> fields — "Collection was modified", or a silently corrupted
    /// mix of both runs' slots. <see cref="ComponentBarHost"/> now serializes every call through a
    /// <c>SemaphoreSlim(1,1)</c>; this drives two genuinely overlapping calls (via a channel whose
    /// <c>ConnectAsync</c> actually awaits a delay, so the second call's <c>WaitAsync</c> is forced
    /// to queue behind the first's in-flight critical section) and asserts the result is always
    /// coherent — exactly one run's slot count, with no duplicate instance ids — never a mix.
    /// </summary>
    [AvaloniaFact]
    public async Task Overlapping_ApplyAsync_calls_serialize_so_the_final_slot_set_is_coherent()
    {
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), _ => new DelayedChannel(TimeSpan.FromMilliseconds(30)));
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        var first = host.ApplyAsync(new[] { Stack("/one") }, CancellationToken.None);
        var second = host.ApplyAsync(
            new[] { Stack("/two"), Stack("/three"), Stack("/four") }, CancellationToken.None);
        await Task.WhenAll(first, second);

        Assert.True(host.Slots.Count is 1 or 3,
            $"slot count {host.Slots.Count} matches neither call's input size — the two applies interleaved");
        Assert.Equal(host.Slots.Count, host.Slots.Select(s => s.InstanceId).Distinct().Count());
    }

    /// <summary>
    /// Fix round 2, Finding 2 (Important): every test above calls <c>ApplyAsync</c> directly from
    /// the <c>[AvaloniaFact]</c> UI thread, which already has dispatcher affinity — so none of them
    /// would have caught the off-thread "Call from invalid thread" crash fix round 1 found and
    /// fixed. Production calls it as <c>_ = Task.Run(() => host.ApplyAsync(...))</c>
    /// (<c>TaskbarView.ApplyComponentRegion</c>), which runs the WHOLE method — including, before
    /// that fix, the <c>ComponentSlot.Live</c>/<c>Inert</c> construction — on a thread-pool thread
    /// with no dispatcher affinity at all. This test reproduces that exact call shape so a
    /// regression that reinstated direct construction inside the loop fails HERE, not only on the
    /// first real shell start. Bounded with a timeout so a hang fails loudly instead of wedging CI.
    /// </summary>
    [AvaloniaFact]
    public async Task ApplyAsync_driven_through_TaskRun_like_production_builds_controls_without_crashing()
    {
        var host = Host();
        var work = Task.Run(() => host.ApplyAsync(new[] { Stack("/one"), Stack("/two") }, CancellationToken.None));
        var winner = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.Same(work, winner);   // fails loudly on a hang instead of timing out the whole run
        await work;                 // observe (and surface) any exception the background run threw

        Assert.Equal(2, host.Slots.Count);
        Assert.All(host.Slots, s => Assert.False(s.IsInert));
    }

    /// <summary>
    /// fix-wave item 1 (whole-branch review Finding 1) (BLOCKING). <c>ApplyAsync</c> serialises only against
    /// ITSELF (<c>_applyGate</c>); <c>DisposeAsync</c> used to take nothing at all. So a window close
    /// landing while a settings push was mid-<c>ConnectAsync</c> — an ordinary shutdown interleaving,
    /// not an exotic one — left the apply free to finish: it added its channel to <c>_channels</c>
    /// after dispose had already snapshot-and-cleared that list, then rebuilt <c>_slots</c> and
    /// <c>_panel.Children</c> on a host that believed it was torn down. The review's probe measured
    /// <c>channelDisposals=0 slots=1 panelChildren=1</c>.
    ///
    /// <para>That matters most for a <c>RemoteComponentChannel</c>, whose <c>DisposeAsync</c> is the
    /// ONLY thing that runs <c>_bus.MessageReceived -=</c> and <c>_bus.Revoke(peerIdentity)</c> — a
    /// leaked channel leaves the peer identity authenticated for the life of the bus, which that
    /// code's own comment calls the whole threat model on loopback TCP.</para>
    ///
    /// <para>Driven deterministically through the real window: a channel whose <c>ConnectAsync</c>
    /// blocks until the test releases it, with <c>DisposeAsync</c> started (and therefore its
    /// disposed flag set) in between. The discriminating assertions are that the slot set and the
    /// panel are both EMPTY afterwards — pre-fix they are 1 and 1 — and that the channel the
    /// abandoned apply created was disposed exactly once and unsubscribed from <c>FrameReady</c>.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task A_dispose_racing_an_in_flight_apply_leaves_no_slot_and_still_disposes_the_channel()
    {
        using var connectEntered = new ManualResetEventSlim(false);
        using var releaseConnect = new ManualResetEventSlim(false);

        var channel = new GatedChannel(connectEntered, releaseConnect);
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), _ => channel);
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        var apply = Task.Run(() => host.ApplyAsync(new[] { Stack("/racing") }, CancellationToken.None));
        Assert.True(connectEntered.Wait(TimeSpan.FromSeconds(10)), "the apply never reached ConnectAsync");

        // Starting DisposeAsync runs its synchronous prologue — claiming end-of-life — before it
        // awaits the apply gate, so by the time this call RETURNS its ValueTask the disposed flag is
        // already set and the in-flight apply is guaranteed to observe it at its next checkpoint.
        var dispose = host.DisposeAsync().AsTask();
        releaseConnect.Set();

        await apply;
        await dispose;

        Assert.Equal(1, channel.Disposals);
        Assert.False(channel.HasFrameSubscribers, "FrameReady is still wired to a torn-down host");
        Assert.Empty(host.Slots);
        Assert.Empty(Assert.IsType<TaskbarComponentsPanel>(host.View).Children);
    }

    /// <summary>
    /// The other half of Finding 1: an apply that ARRIVES after teardown must be a no-op rather than
    /// a rebuild. Pre-fix, <c>ApplyCoreAsync</c> never consulted the disposed flag at all, so a
    /// settings push landing after the window closed repopulated the panel of a dead host — and
    /// created (and leaked) a channel to do it. The channel factory never running is the proof that
    /// this returns before touching the registry at all.
    /// </summary>
    [AvaloniaFact]
    public async Task An_apply_after_dispose_builds_nothing_and_creates_no_channel()
    {
        var factoryCalls = 0;
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), _ =>
        {
            factoryCalls++;
            return new LocalComponentChannel(
                i => new ComponentState(i.InstanceId, new Dictionary<string, string>(), false));
        });
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        await host.DisposeAsync();
        await host.ApplyAsync(new[] { Stack("/too-late") }, CancellationToken.None);

        Assert.Equal(0, factoryCalls);
        Assert.Empty(host.Slots);
        Assert.Empty(Assert.IsType<TaskbarComponentsPanel>(host.View).Children);
    }

    /// <summary>
    /// Re-review N1, rewritten. The previous version of this test claimed to exercise an apply
    /// racing <c>_applyGate</c>'s DISPOSAL, on the theory that disposing a
    /// <see cref="SemaphoreSlim"/> faults a queued <c>WaitAsync</c> with
    /// <see cref="ObjectDisposedException"/>. Both halves were wrong. Disposal faults only a NEW
    /// <c>WaitAsync</c> and the synchronous <c>Wait</c>; an already-queued async waiter is abandoned
    /// at <c>WaitingForActivation</c> forever. And with the real ten-second wait the test never
    /// reached that case at all — the queue drains FIFO before dispose acquires — so it passed while
    /// documenting behaviour it never touched.
    ///
    /// <para>So: the gate is no longer disposed at all, and this now asserts what GENUINELY happens.
    /// Three overlapping calls, each outcome named rather than implied: every apply completes (not
    /// abandoned, not faulted), the applies that ran after the disposed flag was set built nothing,
    /// and a later apply against the dead host is still a quiet no-op. The bounded
    /// <see cref="Task.WhenAny(Task[])"/> is the load-bearing part — the failure mode this guards is
    /// a task that never completes, which an unbounded <c>WhenAll</c> would turn into a wedged test
    /// host rather than a red test.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task Applies_overlapping_a_dispose_all_complete_as_no_ops()
    {
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), _ => new DelayedChannel(TimeSpan.FromMilliseconds(30)));
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        var first = host.ApplyAsync(new[] { Stack("/one") }, CancellationToken.None);
        var second = host.ApplyAsync(new[] { Stack("/two") }, CancellationToken.None);
        var dispose = host.DisposeAsync().AsTask();

        var all = Task.WhenAll(first, second, dispose);
        Assert.Same(all, await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(30))));
        await all;   // surfaces a fault on any of the three

        Assert.Empty(host.Slots);

        // And a further apply against the disposed host is still a quiet no-op, not a throw.
        await host.ApplyAsync(new[] { Stack("/three") }, CancellationToken.None);
        Assert.Empty(host.Slots);
    }

    /// <summary>
    /// Re-review N1, the case nothing covered: <c>DisposeAsync</c> actually TAKING its timeout
    /// branch. With the production ten-second wait that branch is unreachable in a test — the queued
    /// apply is granted the gate first and the wait never expires — which is exactly why the branch's
    /// written safety argument survived two rounds while being false. Forced here with a zero wait.
    ///
    /// <para>Before the N1 fix this hung indefinitely: dispose gave up, called
    /// <c>_applyGate.Dispose()</c>, and the queued <c>ApplyAsync</c> sitting inside <c>WaitAsync</c>
    /// was abandoned at <c>WaitingForActivation</c> — measured past 120 s with the test host needing
    /// to be killed. Now the gate is never disposed, so the queued apply is granted it when the
    /// in-flight one releases, runs its <c>IsDisposed</c> early-return, and completes.</para>
    ///
    /// <para>Asserted with a bounded wait so the hang fails LOUDLY instead of wedging the run, and
    /// with the properties the timeout branch must still deliver: the channel the abandoned apply
    /// created is disposed and unsubscribed (that is the BLOCKING property — a leaked
    /// <c>RemoteComponentChannel</c> keeps its peer identity authenticated), and nothing reaches the
    /// panel.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task A_dispose_that_times_out_waiting_for_an_apply_still_lets_that_apply_finish()
    {
        using var connectEntered = new ManualResetEventSlim(false);
        using var releaseConnect = new ManualResetEventSlim(false);

        var channel = new GatedChannel(connectEntered, releaseConnect);
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), _ => channel);
        var geometry = new BarGeometry(1);
        // Zero wait: DisposeAsync cannot acquire the gate the in-flight apply holds, so it takes the
        // timeout branch deterministically rather than on a ten-second wall clock.
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry, TimeSpan.Zero);

        var inFlight = Task.Run(() => host.ApplyAsync(new[] { Stack("/parked") }, CancellationToken.None));
        Assert.True(connectEntered.Wait(TimeSpan.FromSeconds(10)), "the apply never reached ConnectAsync");

        // A second apply queues BEHIND the gate the parked apply holds — this is the task N1 showed
        // being abandoned at WaitingForActivation forever once dispose disposed the semaphore under
        // it. Started before the dispose, so it is genuinely a queued waiter rather than a later
        // caller.
        var queued = Task.Run(() => host.ApplyAsync(new[] { Stack("/queued") }, CancellationToken.None));

        await host.DisposeAsync();   // times out immediately and tears down without the gate

        releaseConnect.Set();

        var both = Task.WhenAll(inFlight, queued);
        Assert.Same(both, await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(30))));
        await both;

        Assert.Equal(1, channel.Disposals);
        Assert.False(channel.HasFrameSubscribers, "FrameReady is still wired to a torn-down host");
        Assert.Empty(host.Slots);
        Assert.Empty(Assert.IsType<TaskbarComponentsPanel>(host.View).Children);
    }

    // Re-review N3 (dispose racing a dispose) was ATTEMPTED here and deliberately NOT kept. A test
    // was written — two concurrent DisposeAsync calls against a host with one live channel, asserting
    // the channel is disposed exactly once — and then mutation-tested against both ways the guard can
    // break: replacing Interlocked.Exchange with a non-atomic check-then-set (5 runs), and deleting
    // the idempotence guard outright. It passed every time. The reason is worth more than the test:
    // teardown is idempotent by a SECOND, independent mechanism — DisposeChannelsAsync
    // snapshot-and-clears _channels under _channelsGate, so whichever call gets there first leaves an
    // empty list and the other disposes nothing, flag or no flag. The flag's atomicity is therefore
    // unobservable from outside the class, which is exactly why the re-review could only
    // read-verify it. Shipping a green test for a property no mutation can falsify would read as
    // coverage while proving nothing, which is the failure this whole plan has been correcting.

    /// <summary>A channel whose <c>ConnectAsync</c> parks until the test releases it, so a dispose can
    /// be interleaved at exactly the point Finding 1 names — inside the one genuinely long await the
    /// apply holds <c>_applyGate</c> across.</summary>
    /// <summary>
    /// Fix round 4, finding F1: a component that retires itself WHILE an apply is in flight must not
    /// be resurrected by that apply's reuse path.
    ///
    /// <para><c>ReusableSlots</c> runs on the apply thread and captures the live slot; between then
    /// and the UI-thread hop that installs it, a published <c>Inert: true</c> can retire that slot —
    /// swapping in the placeholder and dropping the render targets. Reinstating the captured control
    /// then put a slot on the bar that LOOKS live, is reattached to the panel, and is permanently
    /// deaf to every later publish, because nothing re-records what the retirement removed.</para>
    ///
    /// <para>Staged deterministically rather than raced: a second instance's <c>ConnectAsync</c> is
    /// gated open, which is the window, and the retirement is published and pumped inside it.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task A_component_that_retires_itself_during_an_apply_is_not_resurrected_by_reuse()
    {
        using var connectEntered = new ManualResetEventSlim(false);
        using var releaseConnect = new ManualResetEventSlim(false);

        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        PublishChannel? reused = null;
        r.Register(GreedyManifest("test.reused"), _ => reused = new PublishChannel());
        r.Register(GreedyManifest("test.gated"), _ => new GatedChannel(connectEntered, releaseConnect));

        var geometry = new BarGeometry(1);
        await using var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        var a = new ComponentInstance("a", "test.reused", new Dictionary<string, string>(), true);
        var b = new ComponentInstance("b", "test.gated", new Dictionary<string, string>(), true);

        // First apply: only A, so it is live and reusable when the second apply starts.
        await host.ApplyAsync(new[] { a }, CancellationToken.None);
        Assert.False(Assert.Single(host.Slots).IsInert);

        // Second apply with A UNCHANGED (so the reuse path takes it) plus B, whose ConnectAsync
        // blocks — that block is the window ReusableSlots' result sits in.
        releaseConnect.Reset();
        var apply = Task.Run(() => host.ApplyAsync(new[] { a, b }, CancellationToken.None));
        Assert.True(connectEntered.Wait(TimeSpan.FromSeconds(10)), "the apply never reached the gated connect");

        // A retires itself INSIDE that window, and the retirement is applied on this (UI) thread.
        reused!.Raise(new ComponentState(a.InstanceId, new Dictionary<string, string>(), Inert: true));
        Dispatcher.UIThread.RunJobs();
        Assert.True(host.Slots.Single(s => s.InstanceId == a.InstanceId).IsInert,
            "the premise: the publish really did retire A before the apply finished");

        releaseConnect.Set();
        for (var i = 0; i < 400 && !apply.IsCompleted; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
        await apply;

        Assert.True(host.Slots.Single(s => s.InstanceId == a.InstanceId).IsInert,
            "the apply resurrected a component that had retired itself mid-flight — the slot looks "
            + "live and is deaf to every publish, because its render targets were dropped with the "
            + "retirement and the reuse path never re-records them");
    }

    /// <summary>A channel the test can publish arbitrary state through after connect.</summary>
    private sealed class PublishChannel : IComponentChannel
    {
        public event Action<ComponentState>? StateChanged;
#pragma warning disable CS0067 // never raised by this double
        public event Action<SurfaceFrame>? FrameReady;
        public event Action<ComponentRequest>? RequestReceived;
#pragma warning restore CS0067
        public void Raise(ComponentState state) => StateChanged?.Invoke(state);
        public Task<ComponentState> ConnectAsync(ComponentInstance i, CancellationToken ct)
            => Task.FromResult(new ComponentState(i.InstanceId, new Dictionary<string, string>(), false));
        public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
            => Task.CompletedTask;
        public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class GatedChannel : IComponentChannel
    {
        private readonly ManualResetEventSlim _entered;
        private readonly ManualResetEventSlim _release;
        private int _disposals;

        public GatedChannel(ManualResetEventSlim entered, ManualResetEventSlim release)
        {
            _entered = entered;
            _release = release;
        }

        public int Disposals => Volatile.Read(ref _disposals);

        /// <summary>Whether the host is still subscribed to this channel's frame notifications.
        /// Readable only from inside the declaring type, which is why this double exposes it.</summary>
        public bool HasFrameSubscribers => FrameReady is not null;

#pragma warning disable CS0067 // never raised by this double — ConnectAsync returns state directly
        public event Action<ComponentState>? StateChanged;
#pragma warning restore CS0067
        public event Action<SurfaceFrame>? FrameReady;

        public Task<ComponentState> ConnectAsync(ComponentInstance i, CancellationToken ct)
        {
            _entered.Set();
            if (!_release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("the test never released ConnectAsync");
            return Task.FromResult(new ComponentState(i.InstanceId, new Dictionary<string, string>(), false));
        }

        public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
            => Task.CompletedTask;
#pragma warning disable CS0067   // Task 6b: this double never asks the bar for anything
        public event Action<ComponentRequest>? RequestReceived;
#pragma warning restore CS0067
        public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct)
            => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposals);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingChannel : IComponentChannel
    {
        public event Action<ComponentState>? StateChanged;
#pragma warning disable CS0067 // never raised by this double — it throws before anything could
        public event Action<SurfaceFrame>? FrameReady;
#pragma warning restore CS0067
        public Task<ComponentState> ConnectAsync(ComponentInstance i, CancellationToken ct)
            => throw new InvalidOperationException("component blew up on start");
        public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
            => Task.CompletedTask;
#pragma warning disable CS0067   // Task 6b: this double never asks the bar for anything
        public event Action<ComponentRequest>? RequestReceived;
#pragma warning restore CS0067
        public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A channel whose <see cref="ConnectAsync"/> genuinely awaits, so two concurrent
    /// <c>ApplyAsync</c> calls against the same host actually overlap in time rather than one
    /// completing synchronously before the other starts.</summary>
    private sealed class DelayedChannel : IComponentChannel
    {
        private readonly TimeSpan _delay;
        public DelayedChannel(TimeSpan delay) => _delay = delay;
        public event Action<ComponentState>? StateChanged;
#pragma warning disable CS0067 // never raised by this double — nothing here publishes a frame
        public event Action<SurfaceFrame>? FrameReady;
#pragma warning restore CS0067
        public async Task<ComponentState> ConnectAsync(ComponentInstance i, CancellationToken ct)
        {
            await Task.Delay(_delay, ct);
            return new ComponentState(i.InstanceId, new Dictionary<string, string>(), false);
        }
        public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
            => Task.CompletedTask;
#pragma warning disable CS0067   // Task 6b: this double never asks the bar for anything
        public event Action<ComponentRequest>? RequestReceived;
#pragma warning restore CS0067
        public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// A channel this task fully controls: ConnectAsync reports live state immediately, and <see
    /// cref="Raise"/> lets a test fire FrameReady on demand, exactly the shape a remote channel's bus
    /// poller thread would — proving ComponentBarHost's routing from the PRODUCTION entry point
    /// (ApplyAsync), not by calling SurfaceHost directly. The bead that opened this task (bevel-g7wa)
    /// names that distinction explicitly: "a conformance assertion that only drives the host
    /// directly is not evidence."
    /// </summary>
    private sealed class FrameChannel : IComponentChannel
    {
        public event Action<ComponentState>? StateChanged;
        public event Action<SurfaceFrame>? FrameReady;
        public Task<ComponentState> ConnectAsync(ComponentInstance i, CancellationToken ct)
            => Task.FromResult(new ComponentState(i.InstanceId, new Dictionary<string, string>(), false));
        public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
            => Task.CompletedTask;
#pragma warning disable CS0067   // Task 6b: this double never asks the bar for anything
        public event Action<ComponentRequest>? RequestReceived;
#pragma warning restore CS0067
        public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Raise(SurfaceFrame frame) => FrameReady?.Invoke(frame);
    }

    /// <summary>A solid BGRA frame, in the premultiplied layout PalImage and SurfaceFrameBuffer
    /// both carry.</summary>
    private static PalImage SolidFrame(int w, int h, byte b, byte g, byte r)
    {
        var px = new byte[w * h * 4];
        for (var i = 0; i < px.Length; i += 4) { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 255; }
        return new PalImage(w, h, px);
    }

    /// <summary>
    /// End-to-end: a real SurfaceFrameBuffer region, a real ComponentBarHost.FrameReader, driven
    /// through the PRODUCTION entry point (ApplyAsync + a FrameReady event), asserting the slot's
    /// actual displayed bitmap now shows the published pixels. This is the test the parent bead
    /// (bevel-g7wa) asked for explicitly: "A FrameReady from a real component reaches SurfaceHost
    /// and updates the rendered surface" — driven the way production drives it, not by calling
    /// SurfaceHost.TryAcceptFrame/CreateView directly.
    /// </summary>
    [AvaloniaFact]
    public async Task A_components_published_frame_paints_the_slots_bitmap_through_ApplyAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bevel-barhost-surf-{Guid.NewGuid():n}");
        var writerPool = SurfaceFrameBuffer.CreateOrOpen(path, 4 * 8 * 8, isWriter: true);
        var readerPool = SurfaceFrameBuffer.CreateOrOpen(path, 4 * 8 * 8, isWriter: false);
        try
        {
            var manifest = new ComponentManifest(
                Id: "test.surface", ContractVersion: 1, DisplayName: "Surface widget", Description: "",
                MultiInstance: false, Sizing: ComponentSizing.Content, RequiresCapability: null,
                SettingsSchema: Array.Empty<ComponentSettingsField>(),
                View: new ComponentPrimitive[] { new SurfacePrimitive("previews", 8, 8, "Previews", "Image") });

            var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
            FrameChannel? captured = null;
            r.Register(manifest, _ => captured = new FrameChannel());
            var geometry = new BarGeometry(1);
            var inst = new ComponentInstance(
                ComponentInstance.NewId(), "test.surface", new Dictionary<string, string>(), true);
            var key = SurfaceFrameReader.KeyFor(inst.InstanceId, "previews");
            var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry)
            {
                FrameReader = new SurfaceFrameReader(k => k == key ? readerPool : null),
            };

            await host.ApplyAsync(new[] { inst }, CancellationToken.None);
            Assert.NotNull(captured);
            Assert.False(host.Slots.Single().IsInert);

            Assert.True(writerPool.TryPublish(SolidFrame(8, 8, 9, 8, 7), frame: 1));

            var slot = host.Surfaces.SlotOf(inst.InstanceId, "previews");
            captured!.Raise(new SurfaceFrame(inst.InstanceId, "previews", slot, Frame: 1, Width: 8, Height: 8));

            Dispatcher.UIThread.RunJobs();   // flush OnFrameReady's Post

            var bitmap = host.Surfaces.BitmapFor(inst.InstanceId, "previews")!;
            using var buf = bitmap.Lock();
            var row = new byte[buf.RowBytes];
            Marshal.Copy(buf.Address, row, 0, row.Length);
            Assert.Equal(9, row[0]);
            Assert.Equal(8, row[1]);
            Assert.Equal(7, row[2]);
            Assert.Equal(255, row[3]);
        }
        finally
        {
            writerPool.Dispose();
            readerPool.Dispose();
            try { File.Delete(path); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Fix round 1, Finding 2 (BLOCKING) + Finding 8: a GENUINE cross-thread race, not same-thread
    /// call reordering. A real background <see cref="Thread"/> accepts a frame (as a remote
    /// channel's bus poller thread would) and then calls the dispatcher-Post half from that SAME
    /// background thread — exercising <c>Dispatcher.UIThread.Post</c> itself being invoked
    /// cross-thread, not merely its callback. Two <see cref="ManualResetEventSlim"/> gates force
    /// the exact interleaving the review named: accept while live, THEN mark inert on the main/UI
    /// thread, THEN — only after that — let the background thread post the blit. Before the Finding
    /// 2 fix, this reliably repaints the stale frame once drained, because the posted closure only
    /// checked <c>BitmapFor</c> (never null once <c>CreateView</c> ran) rather than re-checking
    /// inertness; after the fix, <see cref="SurfaceHost.PaintTargetFor"/> refuses to hand back a
    /// target once <see cref="SurfaceHost.MarkInert"/> has run, regardless of Post order.
    ///
    /// Scope note (Finding 8): this is the ONE race this task's own Finding 2 is about, driven for
    /// real rather than asserted from reading. I did not additionally write true-thread races for
    /// concurrent `TryAcceptFrame`/`MarkInert` dictionary access or concurrent `CreateView`/
    /// `BitmapFor`, because those paths are unchanged plain `_gate`-protected dictionary operations
    /// the reviewer already verified lock-by-lock against the diff — the marginal evidence of
    /// racing already-reviewed, unchanged locking is much lower than for the NEW decision
    /// (`PaintTargetFor`) this fix round adds, which is what this test actually exercises under
    /// real concurrency.
    /// </summary>
    [AvaloniaFact]
    public async Task A_frame_accepted_on_a_background_thread_does_not_repaint_after_MarkInert_races_it()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bevel-barhost-race-{Guid.NewGuid():n}");
        var writerPool = SurfaceFrameBuffer.CreateOrOpen(path, 4 * 8 * 8, isWriter: true);
        var readerPool = SurfaceFrameBuffer.CreateOrOpen(path, 4 * 8 * 8, isWriter: false);
        try
        {
            var manifest = new ComponentManifest(
                Id: "test.surface.race", ContractVersion: 1, DisplayName: "Surface widget", Description: "",
                MultiInstance: false, Sizing: ComponentSizing.Content, RequiresCapability: null,
                SettingsSchema: Array.Empty<ComponentSettingsField>(),
                View: new ComponentPrimitive[] { new SurfacePrimitive("previews", 8, 8, "Previews", "Image") });

            var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
            r.Register(manifest, _ => new FrameChannel());
            var geometry = new BarGeometry(1);
            var inst = new ComponentInstance(
                ComponentInstance.NewId(), "test.surface.race", new Dictionary<string, string>(), true);
            var key = SurfaceFrameReader.KeyFor(inst.InstanceId, "previews");
            var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry)
            {
                FrameReader = new SurfaceFrameReader(k => k == key ? readerPool : null),
            };

            await host.ApplyAsync(new[] { inst }, CancellationToken.None);   // CreateView runs on the UI thread here

            // A REAL frame sits in the region, so an unfixed blit would genuinely repaint
            // something, not merely find nothing to read — the bug this test targets is "repaints
            // stale pixels", not "reads a miss".
            Assert.True(writerPool.TryPublish(SolidFrame(8, 8, 9, 8, 7), frame: 1));

            var slot = host.Surfaces.SlotOf(inst.InstanceId, "previews");
            var frame = new SurfaceFrame(inst.InstanceId, "previews", slot, Frame: 1, Width: 8, Height: 8);

            using var accepted = new ManualResetEventSlim(false);
            using var markedInert = new ManualResetEventSlim(false);
            Exception? backgroundFailure = null;

            var background = new Thread(() =>
            {
                try
                {
                    // The synchronous half of OnFrameReady — accepted while the instance is still
                    // live, exactly as a remote channel's bus poller thread would do it for real.
                    if (!host.Surfaces.TryAcceptFrame(frame.InstanceId, frame.Slot, frame.Frame))
                        throw new InvalidOperationException("frame was not accepted while live");
                    accepted.Set();

                    // Block until the main/UI thread has marked the instance inert — forcing the
                    // exact interleaving Finding 2 names: accept-while-live, THEN mark-inert, THEN
                    // only AFTER that does the delayed Post half run.
                    if (!markedInert.Wait(TimeSpan.FromSeconds(5)))
                        throw new TimeoutException("main thread never signalled MarkInert had run");

                    // The delayed half of OnFrameReady, called from THIS background thread after
                    // the inert verdict already landed — PostBlitFor is internal exactly so this
                    // test can drive it directly (see its own doc comment).
                    host.PostBlitFor(frame);
                }
                catch (Exception ex) { backgroundFailure = ex; }
            }) { IsBackground = true };
            background.Start();

            Assert.True(accepted.Wait(TimeSpan.FromSeconds(5)), "background thread never accepted the frame");
            host.Surfaces.MarkInert(inst.InstanceId);   // queues the clear-post, on the main/UI thread
            markedInert.Set();
            Assert.True(background.Join(TimeSpan.FromSeconds(5)), "background thread never finished");
            Assert.Null(backgroundFailure);

            Dispatcher.UIThread.RunJobs();   // drains the clear, then the blit Post'd after it

            var bitmap = host.Surfaces.BitmapFor(inst.InstanceId, "previews")!;
            using var buf = bitmap.Lock();
            var row = new byte[buf.RowBytes];
            Marshal.Copy(buf.Address, row, 0, row.Length);
            // The fix: PaintTargetFor saw the instance was already inert and refused to hand back
            // a target, so the blit never ran — the clear's zeros are what stuck, not frame 1's
            // (9, 8, 7, 255) pixels.
            Assert.All(row, b => Assert.Equal(0, b));
        }
        finally
        {
            writerPool.Dispose();
            readerPool.Dispose();
            try { File.Delete(path); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Task 3b, Finding 12 — blit coalescing. Task 3 posted ONE dispatcher job per accepted frame,
    /// each doing a full-surface Marshal.Copy on the UI thread, so a component publishing faster
    /// than the UI thread drains floods the queue and starves the bar. At most one blit may be
    /// pending per surface.
    ///
    /// <para>Driven exactly the way the flood happens: many frames accepted and posted with the
    /// dispatcher NOT draining in between (nothing calls RunJobs until the end), then one drain.
    /// Two assertions, and the second is the one that makes coalescing honest rather than merely
    /// cheap: the pixels on screen are the LAST frame's, not an earlier one. Dropping a job must
    /// drop redundant WORK, never the newest frame — which holds because the transport is
    /// double-buffered, so the single surviving job reads whatever the front buffer holds when it
    /// finally runs.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task Frames_arriving_faster_than_the_dispatcher_drains_coalesce_to_the_newest_frame()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bevel-barhost-coalesce-{Guid.NewGuid():n}");
        var writer = SurfaceFrameBuffer.CreateOrOpen(path, 4 * 8 * 8, isWriter: true);
        var reader = SurfaceFrameBuffer.CreateOrOpen(path, 4 * 8 * 8, isWriter: false);
        try
        {
            var manifest = new ComponentManifest(
                Id: "test.surface.coalesce", ContractVersion: 1, DisplayName: "Surface widget", Description: "",
                MultiInstance: false, Sizing: ComponentSizing.Content, RequiresCapability: null,
                SettingsSchema: Array.Empty<ComponentSettingsField>(),
                View: new ComponentPrimitive[] { new SurfacePrimitive("previews", 8, 8, "Previews", "Image") });

            var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
            FrameChannel? captured = null;
            r.Register(manifest, _ => captured = new FrameChannel());
            var geometry = new BarGeometry(1);
            var inst = new ComponentInstance(
                ComponentInstance.NewId(), "test.surface.coalesce", new Dictionary<string, string>(), true);
            var key = SurfaceFrameReader.KeyFor(inst.InstanceId, "previews");
            var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry)
            {
                FrameReader = new SurfaceFrameReader(k => k == key ? reader : null),
            };

            await host.ApplyAsync(new[] { inst }, CancellationToken.None);
            Assert.NotNull(captured);
            var slot = host.Surfaces.SlotOf(inst.InstanceId, "previews");

            const int frames = 200;
            for (var n = 1; n <= frames; n++)
            {
                // The component publishes, then notifies — the production order, and the reason a
                // coalesced job can safely read "whatever is current" instead of frame n.
                Assert.True(writer.TryPublish(SolidFrame(8, 8, (byte)n, 1, 2), (ulong)n));
                captured!.Raise(new SurfaceFrame(inst.InstanceId, "previews", slot, (ulong)n, 8, 8));
            }

            // Every frame was ACCEPTED (ownership + ordering both passed), but the dispatcher was
            // never drained, so the jobs are what must have collapsed.
            Assert.True(host.BlitJobsPosted < frames / 10,
                $"expected coalescing; {host.BlitJobsPosted} jobs posted for {frames} frames");
            Assert.True(host.BlitJobsPosted >= 1, "nothing was posted at all");

            Dispatcher.UIThread.RunJobs();

            var bitmap = host.Surfaces.BitmapFor(inst.InstanceId, "previews")!;
            using var buf = bitmap.Lock();
            var px = new byte[4];
            Marshal.Copy(buf.Address, px, 0, 4);
            // The LAST frame's blue channel, not frame 1's: coalescing dropped redundant work, not
            // the newest pixels.
            Assert.Equal(frames, px[0]);
            Assert.Equal(1, px[1]);
            Assert.Equal(2, px[2]);
        }
        finally
        {
            writer.Dispose();
            reader.Dispose();
            try { File.Delete(path); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// The other half of coalescing, and the half that is easy to get wrong: a frame arriving while
    /// a blit is ALREADY RUNNING must still get a job of its own. The pending mark is therefore
    /// cleared BEFORE the read, not after — clear it after and such a frame is dropped with no
    /// later frame to supersede it, so the surface freezes on whatever that job happened to read,
    /// which is precisely the class of bug this whole task exists to kill.
    ///
    /// <para>Driven by hooking the one seam that runs inside the posted job on the UI thread: the
    /// region resolver <see cref="SurfaceFrameReader"/> calls per blit. It raises a second
    /// FrameReady from inside the first blit, which is exactly the interleaving in question. The
    /// discriminating assertion is the job COUNT — clear-after-read leaves the mark set while the
    /// nested frame arrives, so no second job is ever posted.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task A_frame_arriving_while_a_blit_is_running_still_gets_its_own_job()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bevel-barhost-nested-{Guid.NewGuid():n}");
        var writer = SurfaceFrameBuffer.CreateOrOpen(path, 4 * 8 * 8, isWriter: true);
        var reader = SurfaceFrameBuffer.CreateOrOpen(path, 4 * 8 * 8, isWriter: false);
        try
        {
            var manifest = new ComponentManifest(
                Id: "test.surface.nested", ContractVersion: 1, DisplayName: "Surface widget", Description: "",
                MultiInstance: false, Sizing: ComponentSizing.Content, RequiresCapability: null,
                SettingsSchema: Array.Empty<ComponentSettingsField>(),
                View: new ComponentPrimitive[] { new SurfacePrimitive("previews", 8, 8, "Previews", "Image") });

            var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
            FrameChannel? captured = null;
            r.Register(manifest, _ => captured = new FrameChannel());
            var geometry = new BarGeometry(1);
            var inst = new ComponentInstance(
                ComponentInstance.NewId(), "test.surface.nested", new Dictionary<string, string>(), true);
            var key = SurfaceFrameReader.KeyFor(inst.InstanceId, "previews");

            uint slot = 0;
            var raisedNested = false;
            // Fix round 1: ARMED only once this test's own interleaving begins. The bar legitimately
            // posts a blit of its own when it registers a surface's region (PushAssignment, so that
            // a frame published before the bar knew the path is not lost) — which reaches this
            // resolver. Without the arming flag that blit fires the nested frame prematurely and
            // destroys the very interleaving this test constructs.
            var armed = false;
            var frameReader = new SurfaceFrameReader(k =>
            {
                if (k != key) return null;
                if (armed && !raisedNested)
                {
                    // We are INSIDE the first blit, on the UI thread. A second frame lands now.
                    raisedNested = true;
                    Assert.True(writer.TryPublish(SolidFrame(8, 8, 22, 1, 2), frame: 2));
                    captured!.Raise(new SurfaceFrame(inst.InstanceId, "previews", slot, 2, 8, 8));
                }
                return reader;
            });

            var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry) { FrameReader = frameReader };
            await host.ApplyAsync(new[] { inst }, CancellationToken.None);
            Assert.NotNull(captured);
            slot = host.Surfaces.SlotOf(inst.InstanceId, "previews");

            // Drain the bar's own registration blit, THEN take a baseline and arm. Counts are
            // asserted as INCREMENTS from here rather than absolutes (fix round 1): this test is
            // about one frame getting its own job, not about how many blits the bar posts for its
            // own reasons during an apply.
            Dispatcher.UIThread.RunJobs();
            var baseline = host.BlitJobsPosted;
            armed = true;

            Assert.True(writer.TryPublish(SolidFrame(8, 8, 11, 1, 2), frame: 1));
            captured!.Raise(new SurfaceFrame(inst.InstanceId, "previews", slot, 1, 8, 8));
            Assert.Equal(baseline + 1, host.BlitJobsPosted);

            Dispatcher.UIThread.RunJobs();   // runs blit 1, which raises frame 2 from inside itself
            Assert.True(raisedNested, "the nested frame never fired");

            // The frame that arrived mid-blit got its own job rather than being swallowed by the
            // mark the running job had not yet cleared.
            Assert.Equal(baseline + 2, host.BlitJobsPosted);

            Dispatcher.UIThread.RunJobs();   // runs blit 2

            var bitmap = host.Surfaces.BitmapFor(inst.InstanceId, "previews")!;
            using var buf = bitmap.Lock();
            var px = new byte[4];
            Marshal.Copy(buf.Address, px, 0, 4);
            Assert.Equal(22, px[0]);
        }
        finally
        {
            writer.Dispose();
            reader.Dispose();
            try { File.Delete(path); } catch { /* best effort */ }
        }
    }

    // ── Stacks-switchover Task 6b: the per-instance metadata channel ─────────────────────────────

    /// <summary>
    /// A channel double that can raise a <see cref="ComponentRequest"/> on demand and records every
    /// <see cref="SurfaceAssignment"/> the bar pushed. <see cref="Raise"/> deliberately applies NO
    /// binding check of its own — both shipped channel implementations do, but a built-in may
    /// implement <see cref="IComponentChannel"/> directly, and this double is how the BAR's own
    /// third line of defence (<c>ComponentBarHost.OnRequest</c>'s closed-over instance id) is
    /// reachable at all.
    /// </summary>
    private sealed class RequestChannel : IComponentChannel
    {
#pragma warning disable CS0067   // never raised by this double
        public event Action<ComponentState>? StateChanged;
        public event Action<SurfaceFrame>? FrameReady;
#pragma warning restore CS0067
        public event Action<ComponentRequest>? RequestReceived;

        public readonly List<SurfaceAssignment> Assignments = new();

        public Task<ComponentState> ConnectAsync(ComponentInstance i, CancellationToken ct)
            => Task.FromResult(new ComponentState(i.InstanceId, new Dictionary<string, string>(), false));
        public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
            => Task.CompletedTask;
        public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct)
        {
            lock (Assignments) Assignments.Add(assignment);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void Raise(ComponentRequest request) => RequestReceived?.Invoke(request);

        public SurfaceAssignment[] Pushed
        {
            get { lock (Assignments) return Assignments.ToArray(); }
        }
    }

    /// <summary>A manifest whose view is a flyout wrapping a surface — the stack's own shape, and the
    /// minimum needed to exercise both request kinds and the assignment push.</summary>
    private static ComponentManifest SurfaceInFlyoutManifest(string id, int w = 8, int h = 8) => new(
        Id: id, ContractVersion: 1, DisplayName: "Surface widget", Description: "",
        MultiInstance: true, Sizing: ComponentSizing.Content, RequiresCapability: null,
        SettingsSchema: Array.Empty<ComponentSettingsField>(),
        View: new ComponentPrimitive[]
        {
            new FlyoutPrimitive("grid", new ComponentPrimitive[]
            {
                new SurfacePrimitive("previews", w, h, "Previews", "Image"),
            }),
        });

    /// <summary>
    /// bevel-gfsi, through the production entry point: after <c>ApplyAsync</c> the component has been
    /// TOLD its slot, its region file and the exact device size of the bitmap the bar built. Before
    /// Task 6b nothing carried any of it, so the only way to learn the slot was an injected delegate
    /// over the bar's own <c>SurfaceHost</c> — which made the surface primitive built-in-only.
    ///
    /// <para>Asserted against the bar's OWN state (<c>SlotOf</c>, the real bitmap's PixelSize), not
    /// against restated constants: an assignment that merely looked plausible would otherwise pass
    /// while naming a slot <c>TryAcceptFrame</c> refuses.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task The_bar_tells_a_component_its_surface_slot_region_and_device_size()
    {
        var regions = Path.Combine(Path.GetTempPath(), $"bevel-assign-{Guid.NewGuid():n}");
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        RequestChannel? captured = null;
        r.Register(SurfaceInFlyoutManifest("test.assign"), _ => captured = new RequestChannel());
        var geometry = new BarGeometry(1);
        var inst = new ComponentInstance(
            ComponentInstance.NewId(), "test.assign", new Dictionary<string, string>(), true);
        await using var host = new ComponentBarHost(
            r, new ComponentHealth(), () => geometry, regionDirectory: regions);

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);

        var assignment = Assert.Single(captured!.Pushed);
        Assert.Equal(inst.InstanceId, assignment.InstanceId);
        Assert.Equal("previews", assignment.PrimitiveKey);
        Assert.Equal(host.Surfaces.SlotOf(inst.InstanceId, "previews"), assignment.Slot);

        var bitmap = host.Surfaces.BitmapFor(inst.InstanceId, "previews")!;
        Assert.Equal((uint)bitmap.PixelSize.Width, assignment.DeviceWidth);
        Assert.Equal((uint)bitmap.PixelSize.Height, assignment.DeviceHeight);
        Assert.Equal(bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4, assignment.MaxBgraBytes);
        // The BAR names the region (see SurfaceAssignment's own doc on why a component-named path
        // would be the bar memory-mapping whatever a component chose), in the directory it was given.
        Assert.StartsWith(regions, assignment.RegionPath, StringComparison.Ordinal);
    }

    /// <summary>
    /// Fix round 1, finding 6: <b>the BAR creates and hardens the region directory</b>, before it
    /// sends any assignment naming a file inside it — so a component only ever opens an
    /// already-existing, already-correct path. It used to be the COMPONENT that created it, which
    /// made the permissions on a directory full of rendered previews of the user's files depend on a
    /// writer that may be third-party, had no way to know the requirement, and was never told it by
    /// the proto. An obligation a third party must read about and then remember is one that gets
    /// missed; this moves it to the process that already names the path.
    ///
    /// <para>Owner-only asserted where the platform expresses it: 0700 off Windows, and on Windows
    /// the inherited user-profile ACL is the equivalent (<c>SurfaceRegions.EnsureDirectory</c>'s own
    /// note), so only existence is checkable there.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task The_bar_creates_and_hardens_the_region_directory_before_assigning()
    {
        var regions = Path.Combine(
            Path.GetTempPath(), $"bevel-regiondir-{Guid.NewGuid():n}", "surfaces");
        Assert.False(Directory.Exists(regions), "the premise: nothing has created it yet");

        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        RequestChannel? captured = null;
        r.Register(SurfaceInFlyoutManifest("test.regiondir"), _ => captured = new RequestChannel());
        var geometry = new BarGeometry(1);
        var inst = new ComponentInstance(
            ComponentInstance.NewId(), "test.regiondir", new Dictionary<string, string>(), true);
        await using var host = new ComponentBarHost(
            r, new ComponentHealth(), () => geometry, regionDirectory: regions);

        try
        {
            await host.ApplyAsync(new[] { inst }, CancellationToken.None);

            var assignment = Assert.Single(captured!.Pushed);
            Assert.StartsWith(regions, assignment.RegionPath, StringComparison.Ordinal);
            // EXISTS BY THE TIME THE COMPONENT WAS TOLD — that ordering is the whole point.
            Assert.True(Directory.Exists(regions),
                "the bar sent a region path inside a directory it had not created, so the component "
                + "is back to creating it — and to owning permissions it cannot know the rule for");

            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(regions);
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode);
            }
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(regions)!, recursive: true); }
            catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Fix round 3, finding I: when the region directory cannot be created or restricted to the
    /// user, the bar <b>withholds the assignment</b> rather than sending a path inside it.
    /// <c>SurfaceAssignment</c> PROMISES a writer an owner-only parent, and the previous version
    /// swallowed a hardening failure and sent the path anyway — so the contract's own statement could
    /// be false exactly when it mattered (a pre-existing <c>$TMPDIR/bevel-surfaces</c> owned by
    /// somebody else). Losing one surface's pixels, visibly, beats silently downgrading a guarantee
    /// about the user's rendered documents.
    ///
    /// <para>Platform-independent, by making the directory genuinely impossible rather than
    /// un-chmod-able: the parent is a regular FILE, so <c>CreateDirectory</c> fails on every
    /// platform. The slot must still be LIVE — the component started fine; it simply has no region
    /// to paint into, which is honest degradation and not a failed component.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task No_assignment_is_sent_when_the_region_directory_cannot_be_secured()
    {
        var blocker = Path.Combine(Path.GetTempPath(), $"bevel-blocked-{Guid.NewGuid():n}");
        File.WriteAllText(blocker, "a file where a directory would have to be");
        var regions = Path.Combine(blocker, "surfaces");

        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        RequestChannel? captured = null;
        r.Register(SurfaceInFlyoutManifest("test.blocked"), _ => captured = new RequestChannel());
        var geometry = new BarGeometry(1);
        var inst = new ComponentInstance(
            ComponentInstance.NewId(), "test.blocked", new Dictionary<string, string>(), true);
        await using var host = new ComponentBarHost(
            r, new ComponentHealth(), () => geometry, regionDirectory: regions);

        try
        {
            await host.ApplyAsync(new[] { inst }, CancellationToken.None);

            Assert.Empty(captured!.Pushed);
            Assert.False(Assert.Single(host.Slots).IsInert,
                "the component started fine — it just has nowhere safe to paint, which must not be "
                + "reported as a failed component");
        }
        finally
        {
            try { File.Delete(blocker); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Fix round 3, findings G and H: the bar reclaims orphaned region files at startup — which is
    /// both the leak fix (nothing cleans up after a crash, and <c>TaskbarWindow.Closed</c> is not
    /// reached on one) and what lets components stop deleting entirely, closing finding G's class
    /// rather than its third door.
    ///
    /// <para>Three properties, because the sweep is a deletion primitive pointed at a configurable
    /// directory: it removes what a previous run left, it removes ONLY files the bar itself names
    /// (an unrelated file in the same directory survives), and it happens exactly ONCE — a sweep on
    /// a later apply would delete the regions of surfaces this host is still reading, which is the
    /// very bug being fixed.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task The_bar_reclaims_orphaned_regions_once_at_startup_and_nothing_else()
    {
        var regions = Path.Combine(Path.GetTempPath(), $"bevel-sweep-{Guid.NewGuid():n}");
        Directory.CreateDirectory(regions);
        var orphan = Path.Combine(regions, "surface-deadbeef1234-previews-8x8.sfb");
        var bystander = Path.Combine(regions, "not-a-region.txt");
        File.WriteAllText(orphan, "left behind by a crashed run");
        File.WriteAllText(bystander, "nothing to do with surfaces");

        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        RequestChannel? captured = null;
        r.Register(SurfaceInFlyoutManifest("test.sweep"), _ => captured = new RequestChannel());
        var geometry = new BarGeometry(1);
        var inst = new ComponentInstance(
            ComponentInstance.NewId(), "test.sweep", new Dictionary<string, string>(), true);
        await using var host = new ComponentBarHost(
            r, new ComponentHealth(), () => geometry, regionDirectory: regions);

        try
        {
            await host.ApplyAsync(new[] { inst }, CancellationToken.None);

            Assert.False(File.Exists(orphan), "the orphaned region from a previous run was not reclaimed");
            Assert.True(File.Exists(bystander),
                "the sweep deleted a file the bar never named — it must match SurfaceRegions'"
                + " own pattern, not 'everything in the directory'");

            // ONCE: a file created after the first apply (as a live component's region would be)
            // must survive every later apply.
            var live = Assert.Single(captured!.Pushed).RegionPath;
            File.WriteAllText(live, "a live surface's region");
            await host.ApplyAsync(new[] { inst }, CancellationToken.None);
            Assert.True(File.Exists(live),
                "a re-apply swept again and deleted a live surface's region — that is the bug the "
                + "sweep exists to avoid, reintroduced by the sweep itself");
        }
        finally
        {
            try { Directory.Delete(regions, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Fix round 2, finding C: the promise the proto makes to a third-party writer — "the parent of
    /// your region path already exists and is restricted to the user" — must hold for a
    /// PRE-EXISTING directory too, not just one the bar created. The default location sits under
    /// the temp root off Windows, where an existing directory may be anything at all, and
    /// <c>EnsureDirectory</c> deliberately did not re-mode one. A contract that overstates what it
    /// keeps is worse than a modest one; this keeps it.
    ///
    /// <para>Off Windows only, and SKIPPED rather than silently vacuous there: on Windows the
    /// guarantee is the inherited user-profile ACL, which this code does not set, so there is no
    /// mode to assert and the proto says so in those words.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task The_bar_re_hardens_a_pre_existing_region_directory()
    {
        if (OperatingSystem.IsWindows()) return;   // no mode to assert; see the summary

        var regions = Path.Combine(Path.GetTempPath(), $"bevel-reharden-{Guid.NewGuid():n}");
        // World-readable and world-traversable, the state the old code would have left alone.
        Directory.CreateDirectory(regions);
        File.SetUnixFileMode(
            regions,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        RequestChannel? captured = null;
        r.Register(SurfaceInFlyoutManifest("test.reharden"), _ => captured = new RequestChannel());
        var geometry = new BarGeometry(1);
        var inst = new ComponentInstance(
            ComponentInstance.NewId(), "test.reharden", new Dictionary<string, string>(), true);
        await using var host = new ComponentBarHost(
            r, new ComponentHealth(), () => geometry, regionDirectory: regions);

        try
        {
            await host.ApplyAsync(new[] { inst }, CancellationToken.None);

            Assert.Single(captured!.Pushed);   // the premise: a path inside it really was sent
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(regions));
        }
        finally
        {
            try { Directory.Delete(regions, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// The scale half: <c>SurfaceHost.PushTheme</c> rebuilds a surface's bitmap at the new device
    /// size, and the region is SIZED AND NAMED from that size — so the component has to be re-assigned
    /// or it keeps writing into a region of the old geometry and every frame is refused silently,
    /// which is the mirror of the bug the bitmap rebuild itself was added for.
    /// </summary>
    [AvaloniaFact]
    public async Task A_scale_change_re_assigns_the_surface_so_the_region_matches_the_new_bitmap()
    {
        var regions = Path.Combine(Path.GetTempPath(), $"bevel-reassign-{Guid.NewGuid():n}");
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        RequestChannel? captured = null;
        r.Register(SurfaceInFlyoutManifest("test.rescale"), _ => captured = new RequestChannel());
        var geometry = new BarGeometry(1);
        var inst = new ComponentInstance(
            ComponentInstance.NewId(), "test.rescale", new Dictionary<string, string>(), true);
        await using var host = new ComponentBarHost(
            r, new ComponentHealth(), () => geometry, regionDirectory: regions);

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        var first = Assert.Single(captured!.Pushed);

        host.Scale = 2.0;
        host.OnThemeChanged();

        var pushed = captured.Pushed;
        Assert.Equal(2, pushed.Length);
        var second = pushed[1];
        Assert.Equal(first.Slot, second.Slot);                    // the slot is stable; the region is not
        Assert.Equal(first.DeviceWidth * 2, second.DeviceWidth);
        Assert.Equal(first.DeviceHeight * 2, second.DeviceHeight);
        Assert.NotEqual(first.RegionPath, second.RegionPath);
        Assert.Equal(
            (uint)host.Surfaces.BitmapFor(inst.InstanceId, "previews")!.PixelSize.Width,
            second.DeviceWidth);
    }

    /// <summary>
    /// bevel-kn5g at the bar: an accepted <c>IntrinsicSizeRequest</c> must rebuild the
    /// <c>WriteableBitmap</c> AND the <c>Image</c>'s logical footprint AND re-assign the region.
    /// Rebuilding only the bitmap moves the empty space instead of removing it; rebuilding only the
    /// footprint refuses every subsequent frame silently; forgetting the re-assignment leaves the
    /// component writing into a region of the old geometry. All three asserted here.
    /// </summary>
    [AvaloniaFact]
    public async Task An_intrinsic_size_request_rebuilds_the_bitmap_the_footprint_and_the_region()
    {
        var regions = Path.Combine(Path.GetTempPath(), $"bevel-resize-{Guid.NewGuid():n}");
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        RequestChannel? captured = null;
        r.Register(SurfaceInFlyoutManifest("test.resize", 40, 40), _ => captured = new RequestChannel());
        var geometry = new BarGeometry(1);
        var inst = new ComponentInstance(
            ComponentInstance.NewId(), "test.resize", new Dictionary<string, string>(), true);
        await using var host = new ComponentBarHost(
            r, new ComponentHealth(), () => geometry, regionDirectory: regions);

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        var first = Assert.Single(captured!.Pushed);
        Assert.Equal(40u, first.DeviceHeight);

        captured.Raise(new IntrinsicSizeRequest(inst.InstanceId, "previews", 40, 12));
        Dispatcher.UIThread.RunJobs();

        var bitmap = host.Surfaces.BitmapFor(inst.InstanceId, "previews")!;
        Assert.Equal(12, bitmap.PixelSize.Height);
        var image = host.Surfaces.ImageFor(inst.InstanceId, "previews")!;
        Assert.Equal(12, image.Height);                  // the LAYOUT footprint, not just the pixels
        Assert.Equal(40, image.Width);

        var pushed = captured.Pushed;
        Assert.Equal(2, pushed.Length);
        Assert.Equal(12u, pushed[1].DeviceHeight);
        Assert.Equal(40 * 12 * 4, pushed[1].MaxBgraBytes);
        Assert.NotEqual(first.RegionPath, pushed[1].RegionPath);
    }

    /// <summary>
    /// Registering a region REQUESTS A BLIT (<c>PushAssignment</c>'s own
    /// <c>PostBlitFor(assignment…)</c>). That line was added to fix a real stall — a frame accepted
    /// before the bar knew the region's path has its one blit consumed reading nothing, and nothing
    /// retries a blit that read nothing — and then survived the entire suite when deleted, because
    /// every OTHER path to a blit runs after registration anyway.
    ///
    /// <para>Asserted on the bar's own <c>BlitJobsPosted</c> counter rather than on pixels, and that
    /// is the honest level for it: the race the line defends against cannot be staged deterministically
    /// from the public API (the ordering inside <c>PushAssignment</c> is Set → PostBlitFor →
    /// AssignSurfaceAsync, so a cooperating component can never publish into the window), but the
    /// BEHAVIOUR the fix consists of — "a newly registered region is re-read, unprompted" — is
    /// exactly what the counter observes. The pending-blit gate is drained first, since a blit
    /// already queued makes the next request coalesce into it and post nothing.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task Registering_a_region_re_reads_it_without_waiting_for_another_frame()
    {
        var regions = Path.Combine(Path.GetTempPath(), $"bevel-reblit-{Guid.NewGuid():n}");
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        RequestChannel? captured = null;
        r.Register(SurfaceInFlyoutManifest("test.reblit", 40, 40), _ => captured = new RequestChannel());
        var geometry = new BarGeometry(1);
        var inst = new ComponentInstance(
            ComponentInstance.NewId(), "test.reblit", new Dictionary<string, string>(), true);
        await using var host = new ComponentBarHost(
            r, new ComponentHealth(), () => geometry, regionDirectory: regions);
        // The production wiring (TaskbarView.InitComponentRegion). Without a reader attached,
        // PostBlitFor returns immediately and this test would read 0 → 0 whatever the code does —
        // which is exactly what it did on the first run, and is worth leaving recorded: a host with
        // no FrameReader posts no blits at all.
        host.FrameReader = new SurfaceFrameReader(host.Regions.Find);

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        Dispatcher.UIThread.RunJobs();          // drain the blit the first assignment posted
        var before = host.BlitJobsPosted;

        // A resize is the production path that registers a NEW region on a live surface.
        captured!.Raise(new IntrinsicSizeRequest(inst.InstanceId, "previews", 40, 12));
        Dispatcher.UIThread.RunJobs();

        Assert.True(host.BlitJobsPosted > before,
            $"registering the resized region posted no blit ({before} → {host.BlitJobsPosted}) — a "
            + "frame already sitting in the transport for it will never be read, and nothing retries");
    }

    /// <summary>
    /// The bar DECLINES a resize it will not build, silently and without touching the surface: a
    /// non-positive size, and one past <c>SurfaceHost.MaxSurfacePixels</c>. These are numbers a
    /// possibly-third-party component chose, and they size an allocation — so they are bounded rather
    /// than trusted, and refusing is a no-op (the surface keeps the size it has), never a throw,
    /// because spec §6 does not let a component's bad input reach the bar as an exception. A
    /// no-change request is declined too, so a repainting component cannot make the bar rebuild a
    /// bitmap per frame.
    /// </summary>
    [AvaloniaFact]
    public async Task A_resize_the_bar_refuses_leaves_the_surface_exactly_as_it_was()
    {
        var regions = Path.Combine(Path.GetTempPath(), $"bevel-badresize-{Guid.NewGuid():n}");
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        RequestChannel? captured = null;
        r.Register(SurfaceInFlyoutManifest("test.badresize", 40, 40), _ => captured = new RequestChannel());
        var geometry = new BarGeometry(1);
        var inst = new ComponentInstance(
            ComponentInstance.NewId(), "test.badresize", new Dictionary<string, string>(), true);
        await using var host = new ComponentBarHost(
            r, new ComponentHealth(), () => geometry, regionDirectory: regions);

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        var before = host.Surfaces.BitmapFor(inst.InstanceId, "previews")!;

        foreach (var (w, h) in new[] { (0, 10), (40, -1), (40, 40), (1 << 16, 1 << 16) })
        {
            captured!.Raise(new IntrinsicSizeRequest(inst.InstanceId, "previews", w, h));
            Dispatcher.UIThread.RunJobs();
            Assert.Same(before, host.Surfaces.BitmapFor(inst.InstanceId, "previews"));
        }

        Assert.Single(captured!.Pushed);   // nothing was re-assigned, because nothing was rebuilt
    }

    /// <summary>
    /// bevel-pka3 at the bar, through the production path AND with discrimination in the same test:
    /// instance A's own dismissal request closes the flyout the bar opened for it, and instance B's
    /// request NAMING A does not. B's channel double applies no binding check of its own (see
    /// <see cref="RequestChannel"/>), so what refuses it is <c>ComponentBarHost.OnRequest</c>'s
    /// closed-over instance id — the bar's own guard, which exists because a built-in may implement
    /// <see cref="IComponentChannel"/> directly and "the bar honours whatever a channel claims" is
    /// not a property worth having.
    /// </summary>
    [AvaloniaFact]
    public async Task A_components_dismissal_closes_its_own_flyout_and_never_another_instances()
    {
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        var channels = new Dictionary<string, RequestChannel>(StringComparer.Ordinal);
        r.Register(SurfaceInFlyoutManifest("test.dismiss"), i => channels[i.InstanceId] = new RequestChannel());
        var geometry = new BarGeometry(1);
        var a = new ComponentInstance(
            ComponentInstance.NewId(), "test.dismiss", new Dictionary<string, string>(), true);
        var b = new ComponentInstance(
            ComponentInstance.NewId(), "test.dismiss", new Dictionary<string, string>(), true);
        await using var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        await host.ApplyAsync(new[] { a, b }, CancellationToken.None);

        var window = new Window { Width = 600, Height = 400, Content = host.View };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // A's flyout anchor: the first slot's own Button-with-a-Flyout, found through the real visual
        // tree rather than by reaching into ComponentSlot's internals.
        var anchors = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window)
            .OfType<Button>().Where(x => x.Flyout is not null).ToList();
        Assert.Equal(2, anchors.Count);
        var flyout = (Avalonia.Controls.Flyout)anchors[0].Flyout!;

        flyout.ShowAt(anchors[0]);
        Dispatcher.UIThread.RunJobs();
        Assert.True(flyout.IsOpen, "the premise: A's flyout really is open");

        // B asks for A's flyout to close. Refused.
        channels[b.InstanceId].Raise(new DismissFlyoutRequest(a.InstanceId, "grid"));
        Dispatcher.UIThread.RunJobs();
        Assert.True(flyout.IsOpen, "another instance's component closed this instance's flyout");

        // A asks for its own. Honoured — discrimination, not a blanket drop.
        channels[a.InstanceId].Raise(new DismissFlyoutRequest(a.InstanceId, "grid"));
        Dispatcher.UIThread.RunJobs();
        Assert.False(flyout.IsOpen);

        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// The bar is free to DECLINE a dismissal, and declining is a no-op rather than an error: a
    /// flyout that is not open, and a primitive key that owns no flyout at all. Neither may throw —
    /// this runs on a posted dispatcher job, where an escape would take the shell down (spec §6).
    /// </summary>
    [AvaloniaFact]
    public async Task A_dismissal_the_bar_cannot_honour_is_a_no_op_rather_than_a_throw()
    {
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        RequestChannel? captured = null;
        r.Register(SurfaceInFlyoutManifest("test.nodismiss"), _ => captured = new RequestChannel());
        var geometry = new BarGeometry(1);
        var inst = new ComponentInstance(
            ComponentInstance.NewId(), "test.nodismiss", new Dictionary<string, string>(), true);
        await using var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);

        captured!.Raise(new DismissFlyoutRequest(inst.InstanceId, "grid"));        // not open
        captured.Raise(new DismissFlyoutRequest(inst.InstanceId, "previews"));     // owns no flyout
        captured.Raise(new DismissFlyoutRequest(inst.InstanceId, "not-a-key"));    // renders nothing
        Dispatcher.UIThread.RunJobs();   // an escape from the posted job surfaces here

        Assert.Single(host.Slots);
        Assert.False(host.Slots[0].IsInert);
    }
}
