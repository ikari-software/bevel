using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core;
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
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
        {
            Revisions.Add(revision);
            return Task.CompletedTask;
        }
#pragma warning disable CS0067   // Task 6b: this double never asks the bar for anything
        public event Action<ComponentRequest>? RequestReceived;
#pragma warning restore CS0067
        // This manifest declares no surface, so nothing is ever assigned to it. The assignment path
        // is asserted where it can be: ComponentBarHostTests' RequestChannel, over a manifest that
        // does declare one.
        public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct)
            => Task.CompletedTask;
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

        // Stacks-switchover Task 4: connecting now pushes the CURRENT presentation once immediately
        // (the late-joiner fix — ApplyCoreAsync's own connect-time push), so Revisions already holds
        // one entry from the apply above, before either OnThemeChanged call below.
        var afterConnect = ch.Revisions.Count;

        host.OnThemeChanged();
        host.OnThemeChanged();

        Assert.Equal(afterConnect + 2, ch.Revisions.Count);
        Assert.True(ch.Revisions[^1] > ch.Revisions[^2]);

        await host.DisposeAsync();
    }

    // Review Focus 4 / fix round 1, F3 (non-blocking): the original version of this test only
    // checked no-throw + an intact View/Slots, which is two-thirds of the stated condition ("bumps
    // the revision, pushes to nobody, and neither blanks the region nor throws"). Asserting the
    // bump too means a future regression that makes OnThemeChanged early-return before
    // _surfaces.PushTheme(...) when _channels is empty would actually fail this test, instead of
    // silently passing because nothing threw.
    [AvaloniaFact]
    public async Task A_theme_change_with_no_live_component_is_a_no_op_rather_than_a_throw()
    {
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => new BarGeometry(1));
        await host.ApplyAsync(Array.Empty<ComponentInstance>(), CancellationToken.None);

        var revisionBefore = host.Surfaces.Revision;

        host.OnThemeChanged();   // must not throw

        Assert.True(host.Surfaces.Revision > revisionBefore);   // pushes to nobody, but still bumps
        // fix-wave item 6 (whole-branch review Finding 9): Assert.NotNull(host.View) cannot fail (View =>
        // _panel, a non-nullable readonly field). "Neither blanks the region" is about the panel's
        // CONTENTS being untouched by a push with nothing to push to.
        Assert.Empty(Assert.IsType<TaskbarComponentsPanel>(host.View).Children);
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
        // Last two, not [0]/[1] — Task 4's connect-time push (ApplyCoreAsync) already added one
        // entry from the apply above, so index 0 is that push, not the first of the "two identical
        // pushes" this test means to compare.
        Assert.NotEqual(ch.Revisions[^2], ch.Revisions[^1]);

        await host.DisposeAsync();
    }

    // NOTE: this deliberately checks host.Surfaces.Revision rather than a channel's recorded
    // pushes. DisposeAsync clears _channels as part of its own teardown, so a channel-count
    // assertion would stay green even with the unsubscribe deleted (verified by mutation: removing
    // the unsubscribe left a channel-based version of this test passing, because the empty channel
    // list — not the missing unsubscribe — was what kept the count from rising). Revision is bumped
    // directly by OnThemeChanged and is untouched by channel teardown, so it is the one signal that
    // actually proves the static event stopped reaching this host.
    //
    // Fix round 1, F2: goes through AttachThemeListener()/the real Glyphs.ThemeCacheInvalidated
    // event rather than calling host.OnThemeChanged() directly — the earlier version of this test
    // called OnThemeChanged() directly and would have passed even with no subscription at all,
    // since subscribing is no longer automatic in the constructor.
    [AvaloniaFact]
    public async Task A_disposed_host_stops_receiving_theme_pushes()
    {
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => new BarGeometry(1));
        await host.ApplyAsync(Array.Empty<ComponentInstance>(), CancellationToken.None);

        host.AttachThemeListener();
        Glyphs.InvalidateThemeCache();
        Dispatcher.UIThread.RunJobs();   // the raise is posted, not inline
        var revisionAfterFirstPush = host.Surfaces.Revision;

        await host.DisposeAsync();

        // The static Glyphs.ThemeCacheInvalidated event must no longer reach this host — a leaked
        // subscription would root it for the process and keep pushing to channels already disposed.
        Glyphs.InvalidateThemeCache();
        Dispatcher.UIThread.RunJobs();   // the raise is posted, not inline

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

    // Fix round 1, F2: the split-lifecycle contract at the ComponentBarHost level, independent of
    // TaskbarView — Attach/Detach must be cheap, symmetric, and idempotent, and must NOT touch any
    // channel. A detach-then-reattach round trip must resume the push with no disposal involved.
    [AvaloniaFact]
    public void Detach_then_reattach_of_the_theme_listener_resumes_the_push_without_disposing()
    {
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => new BarGeometry(1));

        host.AttachThemeListener();
        host.AttachThemeListener();   // idempotent: a second attach must not double-subscribe
        Glyphs.InvalidateThemeCache();
        Dispatcher.UIThread.RunJobs();   // the raise is posted, not inline
        var afterFirst = host.Surfaces.Revision;

        host.DetachThemeListener();
        host.DetachThemeListener();   // idempotent: a second detach must not throw or double-remove
        Glyphs.InvalidateThemeCache();
        Dispatcher.UIThread.RunJobs();   // the raise is posted, not inline
        Assert.Equal(afterFirst, host.Surfaces.Revision);   // detached: no bump

        host.AttachThemeListener();
        Glyphs.InvalidateThemeCache();
        Dispatcher.UIThread.RunJobs();   // the raise is posted, not inline
        Assert.True(host.Surfaces.Revision > afterFirst);   // reattached: bumps again, no dispose needed
    }

    // Fix round 1, F2: the TaskbarView-level round trip. The reviewer's directed concern was that
    // disposing the WHOLE host (including live channels) from OnUnloaded would turn a routine
    // reparent into a full teardown/reconnect of every live component, because OnLoaded/OnUnloaded
    // fire on every re-attach, not only at final teardown (TaskbarView.axaml.cs's own pre-existing
    // comment on the `_wired` guard). This proves the SAME host instance survives a detach and
    // resumes receiving theme pushes on re-attach, through the real production call sites
    // (OnLoaded/OnUnloaded), not a direct call to the host's own methods.
    [AvaloniaFact]
    public void A_detach_and_reattach_of_the_view_restores_the_push_without_rebuilding_the_host()
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        view.Initialize(new BevelSettings());
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var host = view.ComponentHost;
        Assert.NotNull(host);

        Glyphs.InvalidateThemeCache();
        Dispatcher.UIThread.RunJobs();   // the raise is posted, not inline
        var afterAttach = host!.Surfaces.Revision;
        Assert.True(afterAttach > 0);

        // Detach: a transient reparent. Only the cheap theme-listener subscription must stop — the
        // host itself, and any live channel, must survive untouched.
        window.Content = null;
        Dispatcher.UIThread.RunJobs();

        Glyphs.InvalidateThemeCache();
        Dispatcher.UIThread.RunJobs();   // the raise is posted, not inline
        Assert.Equal(afterAttach, host.Surfaces.Revision);   // detached: no bump while unloaded
        Assert.Same(host, view.ComponentHost);               // the SAME host instance survives detach

        // Re-attach: OnLoaded must re-arm the EXISTING host's listener, not rebuild a fresh one
        // (InitComponentRegion's own guard is `_componentHost is null`, which is now false).
        window.Content = view;
        Dispatcher.UIThread.RunJobs();

        Assert.Same(host, view.ComponentHost);
        Glyphs.InvalidateThemeCache();
        Dispatcher.UIThread.RunJobs();   // the raise is posted, not inline
        Assert.True(host.Surfaces.Revision > afterAttach);
    }

    // Fix round 1, F2: proves the hook actually chosen for genuine end-of-life (the owning window's
    // Closed event) really fires and really disposes — a reviewer should be able to see this run
    // rather than take the choice on faith.
    [AvaloniaFact]
    public void Closing_the_window_disposes_the_component_host()
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        view.Initialize(new BevelSettings());
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var host = view.ComponentHost;
        Assert.NotNull(host);
        Glyphs.InvalidateThemeCache();
        Dispatcher.UIThread.RunJobs();   // the raise is posted, not inline
        var beforeClose = host!.Surfaces.Revision;

        window.Close();
        Dispatcher.UIThread.RunJobs();

        Assert.Null(view.ComponentHost);   // nulled by DisposeComponentHostOnWindowClosed

        // The listener must be detached too: a further theme invalidation must not reach the
        // disposed host's OnThemeChanged.
        Glyphs.InvalidateThemeCache();
        Dispatcher.UIThread.RunJobs();   // the raise is posted, not inline
        Assert.Equal(beforeClose, host.Surfaces.Revision);
    }

    // Fix round 2: this is the only artefact in this plan that REPRODUCES one of this sub-project's
    // five unsynchronized-shared-collection races (SurfaceOwnership, ComponentHealth, SurfaceHost,
    // BarGeometry, and this one — _channels) rather than reasoning about it after the fact. Without
    // it, a future edit that removes OnThemeChanged/ApplyCoreAsync's `lock (_channelsGate)` because
    // it "looks unnecessary" has nothing in the suite to catch it — exactly how the previous four
    // were each found only after the next one shipped.
    //
    // Hammers ApplyAsync (Add()s/Clear()s _channels on a background thread, matching production's
    // `Task.Run(() => host.ApplyAsync(...))`) concurrently with OnThemeChanged called repeatedly
    // from THIS test method's own thread/context — which AvaloniaFact gives dispatcher access on,
    // matching production exactly, since Glyphs.ThemeCacheInvalidated always fires on the UI thread.
    // (Calling OnThemeChanged from a second Task.Run instead was tried first and reliably reproduced
    // a DIFFERENT, unrelated crash: Avalonia's resource lookup inside CurrentTokens() is itself not
    // safe to call off the dispatcher thread — not the _channels race this test means to isolate.)
    //
    // MEASURED HIT RATE (fix round 2): with the three `lock (_channelsGate)` sites in
    // ComponentBarHost temporarily reverted to a no-op, this exact iteration count
    // (ApplyIterations=40, InstancesPerApply=60) reproduced the NullReferenceException in
    // Bevel.Taskbar.Components.ComponentBarHost.OnThemeChanged() in 10/10 runs (each run ~1s).
    // With the real locks restored, 10/10 runs were clean. This count was not tuned further once it
    // hit 10/10 — there was no need to chase a smaller number once the hit rate was already
    // maximal and the per-run time already met the "roughly a second or two" target. If a future
    // reader sees this test pass consistently with the lock removed, the race has changed shape (or
    // this count no longer reproduces it) and the count/comment need re-measuring, not silent trust
    // in a green run.
    [AvaloniaFact]
    public async Task Stress_concurrent_apply_and_theme_change_do_not_throw()
    {
        const int ApplyIterations = 40;
        const int InstancesPerApply = 60;

        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        registry.Register(StackComponentManifest.Create(), _ => new RecordingChannel());
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => new BarGeometry(1));

        Exception? captured = null;
        using var stop = new CancellationTokenSource();

        // A bigger _channels list widens the window during Clear()'s two-step zero (clear elements,
        // THEN zero _size) and Add()'s possible backing-array reallocation, raising the odds a
        // concurrently-running ToArray() lands mid-operation.
        var instances = Enumerable.Range(0, InstancesPerApply)
            .Select(_ => new ComponentInstance(ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
                new Dictionary<string, string>(), true))
            .ToArray();

        var applyTask = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < ApplyIterations; i++)
                    await host.ApplyAsync(instances, CancellationToken.None);
            }
            catch (Exception ex) { captured = ex; }
            finally { stop.Cancel(); }
        });

        try
        {
            while (!stop.IsCancellationRequested)
            {
                for (int i = 0; i < 500; i++) host.OnThemeChanged();
                Dispatcher.UIThread.RunJobs();   // let ApplyCoreAsync's UI-thread hop progress
            }
        }
        catch (Exception ex) { captured ??= ex; }

        await applyTask;
        Dispatcher.UIThread.RunJobs();

        Assert.Null(captured);
    }

    /// <summary>
    /// Fix round 1, item 1 — the finding that the host's own correctness (Task 4) was never once
    /// exercised by production: <c>ComponentBarHost.Scale</c> was never set away from its 1.0
    /// default anywhere in <c>src/</c>, including at <c>TaskbarView.axaml.cs</c>'s own construction
    /// site, and <c>TaskbarWindow.ScalingChanged</c> fired already but only drove work-area recompute
    /// and logging. This drives the REAL <c>TaskbarWindow</c>/<c>TaskbarView</c> pair end to end —
    /// construction AND a live change — rather than calling <c>ComponentBarHost</c> in isolation,
    /// which is exactly the gap the finding named.
    ///
    /// <para>There is no PUBLIC Avalonia.Headless API to simulate a live scaling/DPI change (checked
    /// against the version this repo pins: <c>IHeadlessWindow</c> exposes no settable scaling).
    /// <c>TopLevel.RenderScaling</c>'s getter reads its private <c>_scaling</c> field verbatim
    /// (confirmed via IL — a 7-byte ldarg.0/ldfld/ret body), and <c>ScalingChanged</c> is a plain
    /// field-like <c>EventHandler</c> — reflecting into both and invoking the field is the only way
    /// to fire the SAME event every real subscriber receives (this view's own <c>OnLoaded</c> wiring,
    /// <c>TaskbarWindow</c>'s own work-area recompute), rather than calling this view's handler
    /// directly and merely assuming the subscription exists.</para>
    /// </summary>
    [AvaloniaFact]
    public void A_live_scaling_change_reaches_the_component_host_through_the_real_window_event()
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        view.Initialize(new BevelSettings());
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var host = view.ComponentHost;
        Assert.NotNull(host);

        // Construction half: SOMETHING ran OnThemeChanged at construction time (ApplyScale, called
        // from InitComponentRegion), proven by the revision already being non-zero before any theme
        // invalidation has ever fired. The regression this guards against is "the wiring is never
        // called at all" — the actual bug fix round 1 found, not merely a wrong scale VALUE (which
        // headless's fixed 1.0 RenderScaling cannot discriminate numerically either way).
        var afterConstruction = host!.Surfaces.Revision;
        Assert.True(afterConstruction > 0);

        SimulateScalingChanged(window, 2.0);

        // The live-change half: the REAL ScalingChanged event (not a direct call to our own handler)
        // reached ApplyScale, which set Scale and pushed again.
        Assert.Equal(2.0, host.Scale);
        Assert.True(host.Surfaces.Revision > afterConstruction);

        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Reflects into <see cref="Avalonia.Controls.TopLevel"/>'s private <c>_scaling</c>
    /// backing field and its field-like <c>ScalingChanged</c> event to simulate what a real platform
    /// backend does on a DPI change — see the test above for why no public API can do this in
    /// headless mode.</summary>
    private static void SimulateScalingChanged(Avalonia.Controls.TopLevel window, double scaling)
    {
        var scalingField = typeof(Avalonia.Controls.TopLevel)
            .GetField("_scaling", BindingFlags.NonPublic | BindingFlags.Instance)!;
        scalingField.SetValue(window, scaling);

        var eventField = typeof(Avalonia.Controls.TopLevel)
            .GetField(nameof(Avalonia.Controls.TopLevel.ScalingChanged), BindingFlags.NonPublic | BindingFlags.Instance)!;
        var handler = (EventHandler?)eventField.GetValue(window);
        handler?.Invoke(window, EventArgs.Empty);
    }
}
