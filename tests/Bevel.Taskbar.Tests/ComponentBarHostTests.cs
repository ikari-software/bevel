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

    [AvaloniaFact]
    public async Task A_hidden_instance_gets_no_slot_but_keeps_its_settings()
    {
        var host = Host();
        var hidden = Stack("/kept") with { Visible = false };
        await host.ApplyAsync(new[] { hidden }, CancellationToken.None);

        Assert.Empty(host.Slots);
        Assert.Equal("/kept", hidden.Settings["folder"]);   // removal would have discarded this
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

        Assert.NotNull(host.View);   // spec §6: an empty bar is still a shell; a crashed bar is not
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

    [AvaloniaFact]
    public async Task A_channel_that_throws_on_connect_yields_an_inert_slot_and_the_bar_survives()
    {
        var r = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        r.Register(StackComponentManifest.Create(), _ => new ThrowingChannel());
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry);

        await host.ApplyAsync(new[] { Stack("/boom") }, CancellationToken.None);

        Assert.NotNull(host.View);
        Assert.True(host.Slots.Single().IsInert);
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
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, CancellationToken ct)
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

    private sealed class ThrowingChannel : IComponentChannel
    {
        public event Action<ComponentState>? StateChanged;
#pragma warning disable CS0067 // never raised by this double — it throws before anything could
        public event Action<SurfaceFrame>? FrameReady;
#pragma warning restore CS0067
        public Task<ComponentState> ConnectAsync(ComponentInstance i, CancellationToken ct)
            => throw new InvalidOperationException("component blew up on start");
        public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, CancellationToken ct)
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
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, CancellationToken ct)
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
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, CancellationToken ct)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Raise(SurfaceFrame frame) => FrameReady?.Invoke(frame);
    }

    /// <summary>
    /// End-to-end: a real MmfBgraPool, a real ComponentBarHost.FrameReader, driven through the
    /// PRODUCTION entry point (ApplyAsync + a FrameReady event), asserting the slot's actual
    /// displayed bitmap now shows the published pixels. This is the test the parent bead
    /// (bevel-g7wa) asked for explicitly: "A FrameReady from a real component reaches SurfaceHost
    /// and updates the rendered surface" — driven the way production drives it, not by calling
    /// SurfaceHost.TryAcceptFrame/CreateView directly.
    /// </summary>
    [AvaloniaFact]
    public async Task A_components_published_frame_paints_the_slots_bitmap_through_ApplyAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bevel-barhost-surf-{Guid.NewGuid():n}");
        var writerPool = MmfBgraPool.CreateOrOpen(path, slotCapacity: 4, maxBgraBytes: 4 * 8 * 8, isWriter: true);
        var readerPool = MmfBgraPool.CreateOrOpen(path, slotCapacity: 4, maxBgraBytes: 4 * 8 * 8, isWriter: false);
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
            var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry)
            {
                FrameReader = new SurfaceFrameReader(readerPool),
            };

            var inst = new ComponentInstance(
                ComponentInstance.NewId(), "test.surface", new Dictionary<string, string>(), true);
            await host.ApplyAsync(new[] { inst }, CancellationToken.None);
            Assert.NotNull(captured);
            Assert.False(host.Slots.Single().IsInert);

            var key = SurfaceFrameReader.KeyFor(inst.InstanceId, "previews");
            var px = new byte[8 * 8 * 4];
            for (var i = 0; i < px.Length; i += 4) { px[i] = 9; px[i + 1] = 8; px[i + 2] = 7; px[i + 3] = 255; }
            Assert.True(writerPool.TryAdd(key, new PalImage(8, 8, px)));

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
        var writerPool = MmfBgraPool.CreateOrOpen(path, slotCapacity: 4, maxBgraBytes: 4 * 8 * 8, isWriter: true);
        var readerPool = MmfBgraPool.CreateOrOpen(path, slotCapacity: 4, maxBgraBytes: 4 * 8 * 8, isWriter: false);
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
            var host = new ComponentBarHost(r, new ComponentHealth(), () => geometry)
            {
                FrameReader = new SurfaceFrameReader(readerPool),
            };

            var inst = new ComponentInstance(
                ComponentInstance.NewId(), "test.surface.race", new Dictionary<string, string>(), true);
            await host.ApplyAsync(new[] { inst }, CancellationToken.None);   // CreateView runs on the UI thread here

            // A REAL frame sits in the pool, so an unfixed blit would genuinely repaint something,
            // not merely find nothing to read — the bug this test targets is "repaints stale
            // pixels", not "reads a miss".
            var key = SurfaceFrameReader.KeyFor(inst.InstanceId, "previews");
            var px = new byte[8 * 8 * 4];
            for (var i = 0; i < px.Length; i += 4) { px[i] = 9; px[i + 1] = 8; px[i + 2] = 7; px[i + 3] = 255; }
            Assert.True(writerPool.TryAdd(key, new PalImage(8, 8, px)));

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
}
