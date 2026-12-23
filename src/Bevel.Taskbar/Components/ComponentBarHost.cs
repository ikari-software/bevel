using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Bevel.Core.Components;
using Bevel.Taskbar;
using Bevel.UI;

namespace Bevel.Taskbar.Components;

/// <summary>
/// Composes a region of the bar from a persisted component list. This is where the registry,
/// normalizer, layout panel, health budget and bar geometry stop being islands and become the bar
/// (spec §9). A component failing anywhere in here costs its own slot and nothing else.
/// </summary>
public sealed class ComponentBarHost : IAsyncDisposable
{
    private readonly ComponentRegistry _registry;
    private readonly ComponentHealth _health;
    private readonly Func<BarGeometry> _geometry;
    private readonly TaskbarComponentsPanel _panel = new();
    private readonly List<IComponentChannel> _channels = new();
    private readonly List<ComponentSlot> _slots = new();

    // Fix round 1, F1 (directed item): _channels is written by ApplyCoreAsync — confirmed to run on
    // a THREAD-POOL thread, since TaskbarView's one production caller reaches it via
    // `Task.Run(() => host.ApplyAsync(...))` — and read by OnThemeChanged on the UI thread
    // (Glyphs.ThemeCacheInvalidated is raised synchronously from inside a Dispatcher.UIThread.Post
    // callback in App.axaml.cs's theme apply). _applyGate only serialises ApplyAsync against itself,
    // never against a reader. A plain List<T> torn by a concurrent Clear()/Add() during ToArray() can
    // hand back a snapshot containing null, which throws NullReferenceException INLINE in
    // OnThemeChanged's foreach — on the UI thread, during event dispatch, outside any Task boundary
    // TaskbarLog.Swallowed could catch. This is the same unsynchronized-shared-state class already
    // fixed four times over in this sub-project (SurfaceOwnership, ComponentHealth, SurfaceHost,
    // BarGeometry, all `lock (_gate)`-protected) — same idiom here. Held only across an in-memory
    // ToArray/Clear/Add (no I/O, no await inside the critical section), so this is not the kind of
    // UI-thread blocking the "never block the UI thread" rule targets.
    private readonly object _channelsGate = new();

    // Owns surface slot assignment and the theme-push revision for every SurfacePrimitive this bar
    // hosts. Kept here (rather than threaded through the constructor) so this task does not have to
    // change the existing constructor signature that TaskbarView.axaml.cs and the conformance tests
    // already call. Exposed via <see cref="Surfaces"/> so the theme services and the bus-message
    // dispatch for FrameReady/ThemePush (both still owned by call sites outside this class) have a
    // single place to reach.
    private readonly SurfaceHost _surfaces;

    // Stacks-switchover Task 6b: the bar NAMES every surface region (see SurfaceAssignment's own
    // doc), so the bar is also what registers those names on the reader side. Owned here rather than
    // handed in, because the naming and the mapping have to agree and nothing else is in a position
    // to guarantee that. FrameReader stays a settable property — attach a SurfaceFrameReader over
    // this cache's Find to actually paint (see that property's doc).
    private readonly SurfaceRegionCache _regions = new();

    // instanceId → its live channel. Needed because a re-push of a SurfaceAssignment is addressed to
    // ONE instance (a resize request, a scale change), where _channels alone is an unkeyed list.
    // Maintained under _channelsGate, beside _channels, so the two cannot drift.
    private readonly Dictionary<string, IComponentChannel> _channelOf = new(StringComparer.Ordinal);

    // Task 6b: each channel's RequestReceived handler, which CLOSES OVER the instance that channel
    // was created for — so a channel that raises a request naming a DIFFERENT instance is refused by
    // the bar itself, not merely by whatever check that channel chose to apply. Both shipped channel
    // implementations do apply one (and for a remote peer the bus applies a third), but a built-in
    // may implement IComponentChannel directly, and "the bar trusts whatever a channel claims" is
    // not a property worth having. Kept here because a closure cannot be `-=`'d unless it is stored;
    // reference-keyed, under _channelsGate with _channels and _channelOf.
    private readonly Dictionary<IComponentChannel, Action<ComponentRequest>> _requestHandlers = new();

    // ApplyAsync is fired from startup AND from every settings push, each on a background thread.
    // Two overlapping runs would concurrently mutate _channels, _slots, and the plain
    // Dictionary/HashSet state inside ComponentHealth and BarGeometry — throwing
    // "Collection was modified" or silently corrupting slot order. Serialise them.
    private readonly SemaphoreSlim _applyGate = new(1, 1);

    // Task 3b, Finding 12 — blit coalescing. Which surfaces already have a dispatcher job queued,
    // so a component publishing faster than the UI thread drains cannot flood the queue with one
    // full-surface Marshal.Copy per frame. LOCKED rather than a ConcurrentDictionary: FrameReady
    // arrives on the bus poller thread (many of them, one per remote channel) while the posted job
    // clears the entry on the UI thread, and "add-if-absent and decide whether to post" has to be
    // one indivisible step — a Concurrent* type would make each operation atomic without making the
    // pair atomic, which is exactly the double-post this is here to prevent.
    private readonly object _pendingGate = new();
    private readonly HashSet<(string Instance, string Key)> _pendingBlits = new();
    private long _blitJobs;

    /// <summary>Diagnostic: how many surface blit jobs have been POSTED to the dispatcher. With
    /// coalescing this is far below the number of frames accepted under load, which is the whole
    /// point; a test asserts the gap, and a perf investigation can read it.</summary>
    internal long BlitJobsPosted => Volatile.Read(ref _blitJobs);

    // Task 1 (bevel-4jmz): which control renders which (instanceId, primitiveKey). Rebuilt on every
    // apply (cleared, then repopulated as each ComponentSlot.Live is built, inside the SAME
    // UI-thread hop that constructs the controls) and read only from the UI-thread-marshalled job
    // OnStateChanged posts below — see SlotRenderTargets' own doc for why that means no lock is
    // needed here, unlike _channelsGate/_pendingGate.
    private readonly SlotRenderTargets _renderTargets = new();

    // The ComponentInstance behind every currently-LIVE (non-inert) slot, keyed by instanceId. Needed
    // so a late StateChanged publish with Inert: true can build the SAME placeholder ApplyCoreAsync
    // would have built at connect time (ComponentSlot.Inert wants the instance, and the resolved
    // manifest for its DisplayName) without re-resolving anything through the channel. Touched only
    // on the UI thread — populated in ApplyCoreAsync's UI-thread hop, read/mutated in
    // TransitionToInert, which only ever runs from the UI-thread job PostStateApply posts.
    private readonly Dictionary<string, ComponentInstance> _liveInstances = new(StringComparer.Ordinal);

    /// <summary>
    /// What each live slot was BUILT with, beyond its instance: everything else that, had it been
    /// different, would have produced a different control. Compared on re-apply to decide whether a
    /// slot can be kept (<see cref="ReusableSlots"/>). Same thread discipline and lifetime as
    /// <see cref="_liveInstances"/> — written in the apply's UI-thread hop, cleared with it.
    /// </summary>
    private readonly Dictionary<string, (ComponentSizing Sizing, int GlyphSize)> _builtWith =
        new(StringComparer.Ordinal);

    // Task 1, Review Focus 1 — state coalescing. Mirrors _pendingGate/_pendingBlits exactly: a
    // component publishing state faster than the UI thread drains must not queue one apply job per
    // publish, and the one job that does run must read the NEWEST state, not whichever one happened
    // to schedule it. _latestState is the "double buffer" (OnFrameReady's analogue is the transport's
    // own front buffer); _pendingStateApplies is the at-most-one-job-per-instance gate. LOCKED for the
    // same reason _pendingGate is: StateChanged arrives on the bus poller thread for a remote channel
    // (many of them), while the posted job clears the entry on the UI thread, and "stash the newest
    // value and decide whether to post" must be one indivisible step.
    private readonly object _stateGate = new();
    private readonly Dictionary<string, ComponentState> _latestState = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingStateApplies = new(StringComparer.Ordinal);
    private long _stateApplyJobs;

    /// <summary>Diagnostic: how many state-apply jobs have been POSTED to the dispatcher. With
    /// coalescing this is far below the number of states published under load — the same shape as
    /// <see cref="BlitJobsPosted"/>, and for the same reason.</summary>
    internal long StateApplyJobsPosted => Volatile.Read(ref _stateApplyJobs);

    /// <param name="geometry">Accessor for the bar's LIVE geometry, not a snapshot (whole-branch
    /// review Fix 4). <see cref="TaskbarWindow.SetRows"/> replaces its <c>_geometry</c> field with a
    /// rebuilt instance on every row-count change; a plain <see cref="BarGeometry"/> captured once
    /// at construction would go stale the moment that happens, and this host would keep calling
    /// <see cref="BarGeometry.RemoveContribution"/> on an instance <c>TaskbarWindow</c> no longer
    /// reads from.</param>
    /// <param name="disposeApplyWait">How long <see cref="DisposeAsync"/> waits for an in-flight
    /// apply before tearing down anyway. OPTIONAL and defaulted so no existing call site changes;
    /// it exists so a test can force the timeout branch (see
    /// <see cref="DefaultDisposeApplyWait"/>), not as production configuration.</param>
    /// <param name="regionDirectory">Where this bar names surface region files (stacks-switchover
    /// Task 6b — the bar names them, not the component; see <see cref="SurfaceAssignment"/>).
    /// OPTIONAL and defaulted to <see cref="SurfaceRegions.DefaultDirectory"/> so no existing call
    /// site changes; the shell may pass its own runtime dir, and a test its temp dir.</param>
    public ComponentBarHost(ComponentRegistry registry, ComponentHealth health, Func<BarGeometry> geometry,
                            TimeSpan? disposeApplyWait = null, string? regionDirectory = null)
    {
        _registry = registry;
        _health = health;
        _geometry = geometry;
        _disposeApplyWait = disposeApplyWait ?? DefaultDisposeApplyWait;
        _surfaces = new SurfaceHost(new SurfaceOwnership(), regionDirectory);
    }

    private bool _themeListenerAttached;

    // fix-wave item 1 (whole-branch review Finding 1). Interlocked rather than a plain bool for two separate
    // reasons: (a) it is WRITTEN on the UI thread (DisposeAsync, from TaskbarWindow.Closed) and READ
    // on a thread-pool thread (every checkpoint in ApplyCoreAsync), so a plain field has no barrier
    // on either side; (b) the previous `if (_disposed) return; _disposed = true;` pair was not
    // atomic, so two concurrent DisposeAsync calls could both run the teardown. Exchange makes
    // "claim end-of-life" one step, which is what lets the doc's "safe to call more than once" hold
    // under concurrency rather than only sequentially.
    //
    // Re-review N3, worth writing down because it is why no test can cover this: the atomicity here
    // is NOT independently observable. Teardown is already idempotent by a second mechanism —
    // DisposeChannelsAsync snapshot-and-clears _channels under _channelsGate, so whichever concurrent
    // disposer arrives first leaves an empty list and the other disposes nothing. Mutating this to a
    // non-atomic check-then-set, and even deleting the guard entirely, changes no outcome any caller
    // can see. Reason (a) above is the live reason to keep it; (b) is defence in depth.
    private int _disposedFlag;

    /// <summary>End-of-life has been claimed: every apply from here on is a no-op.</summary>
    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;

    /// <summary>
    /// How long <see cref="DisposeAsync"/> waits for an in-flight <see cref="ApplyAsync"/> to leave
    /// its critical section before tearing down anyway. DELIBERATELY bounded: <c>_applyGate</c> is
    /// held across <c>channel.ConnectAsync</c>, which for a remote channel is up to
    /// <c>connectTimeoutMs</c> (default 5 s) PER INSTANCE, so an unbounded wait would hand a hostile
    /// or hung component the power to stall the bar's teardown for as long as it likes — and this
    /// runs from <c>TaskbarWindow.Closed</c>, i.e. on the shutdown path. Timing out is SAFE rather
    /// than merely expedient because <see cref="_disposedFlag"/> is set BEFORE the wait: an apply
    /// still running past the timeout sees it at its next checkpoint, builds no slots, and disposes
    /// whatever it already created itself (see <see cref="ApplyCoreAsync"/>). Two instances' worth of
    /// connect timeout: enough for the common "one slow component" case to complete in order, and
    /// NOT a budget for the whole apply — the gate is held across <c>ConnectAsync</c> for every
    /// instance the loop reaches, including the ones BEFORE a hung one, so a bar with two hung
    /// components and a couple of slow ones reaches this ceiling too. Taking the branch is correct
    /// there, not a failure: the checkpoints carry it.
    ///
    /// <para>Overridable per instance ONLY so a test can take the timeout branch deterministically
    /// (<c>TimeSpan.Zero</c>) instead of racing a ten-second wall clock. Re-review N1 exists because
    /// that branch's written safety argument had never been executed — with the real default the
    /// queue always drains first, so every test "covering" it was covering the fast path.</para>
    /// </summary>
    private static readonly TimeSpan DefaultDisposeApplyWait = TimeSpan.FromSeconds(10);

    private readonly TimeSpan _disposeApplyWait;

    /// <summary>
    /// Subscribes to <see cref="Glyphs.ThemeCacheInvalidated"/> so this host repaints on the next
    /// theme/colourway switch. Fix round 1, F2: deliberately NOT done in the constructor or tied to
    /// <see cref="DisposeAsync"/> — <c>TaskbarView</c>'s own pre-existing comment
    /// ("OnLoaded runs again on every re-attach to the visual tree") proves attach/detach of the
    /// owning view is a routine, repeatable event, not end-of-life. This is the cheap, symmetric,
    /// idempotent half of that lifecycle (mirrors <see cref="GlyphIcon"/>'s
    /// OnAttachedToVisualTree/OnDetachedFromVisualTree pair): call once per attach. Safe to call
    /// more than once — a second call while already attached is a no-op.
    /// </summary>
    public void AttachThemeListener()
    {
        if (_themeListenerAttached) return;
        _themeListenerAttached = true;
        Glyphs.ThemeCacheInvalidated += OnThemeChanged;
    }

    /// <summary>
    /// Unsubscribes from <see cref="Glyphs.ThemeCacheInvalidated"/> without touching any channel.
    /// Call once per detach (see <see cref="AttachThemeListener"/>) — this is the cheap half of the
    /// split lifecycle fix round 1, F2 introduced: a transient reparent must stop the push, not tear
    /// down and reconnect every live (possibly IPC-backed) component. Safe to call more than once.
    /// </summary>
    public void DetachThemeListener()
    {
        if (!_themeListenerAttached) return;
        _themeListenerAttached = false;
        Glyphs.ThemeCacheInvalidated -= OnThemeChanged;
    }

    /// <summary>
    /// Genuine end-of-life teardown: detaches the theme listener (safety net — a caller that forgot
    /// <see cref="DetachThemeListener"/>, or called this instead, still unsubscribes) and disposes
    /// every live channel. Mirrors the channel-teardown loop <see cref="ApplyCoreAsync"/> already
    /// runs on re-apply — the async shape is the honest one here too, since channel disposal may do
    /// real I/O. Fix round 1, F2: call this from the owning window's genuinely-final hook (its
    /// <c>Closed</c> event in production), never from a detach hook that can fire on a routine
    /// reparent. Safe to call more than once, and safe to call with no live channels.
    ///
    /// <para>fix-wave item 1 (whole-branch review Finding 1) (BLOCKING): this used to take NO lock, so it
    /// raced an <see cref="ApplyAsync"/> running on a thread-pool thread — which serialises only
    /// against ITSELF through <see cref="_applyGate"/>. The observed result was
    /// <c>channelDisposals=0 slots=1 panelChildren=1</c>: a channel created by the in-flight apply
    /// was added to <see cref="_channels"/> AFTER this method had already snapshot-and-cleared it, so
    /// it was never disposed — and for a <see cref="RemoteComponentChannel"/> that disposal is the
    /// only thing that runs <c>_bus.MessageReceived -=</c> and <c>_bus.Revoke(peerIdentity)</c>,
    /// leaving the peer identity AUTHENTICATED for the life of the bus (that method's own comment
    /// names this as the whole threat model on loopback TCP). The apply also went on to rebuild
    /// <see cref="_slots"/> and <c>_panel.Children</c> after teardown. The production trigger is
    /// ordinary: a settings push landing inside the window of a window close.</para>
    ///
    /// <para>So disposal now takes <see cref="_applyGate"/> too — making apply and dispose mutually
    /// exclusive — with a bounded wait (<see cref="DefaultDisposeApplyWait"/>) and a pre-set disposed flag
    /// that turns any apply still in flight into a no-op. <c>_applyGate</c> stays a
    /// <see cref="SemaphoreSlim"/>: it is held across <c>await</c>s and across
    /// <c>Dispatcher.UIThread.InvokeAsync</c>, which is legal for a semaphore and illegal for a
    /// monitor. This method is `await`ing that semaphore, never blocking on it, so running it on the
    /// UI thread (its production call site, <c>TaskbarView.DisposeComponentHostOnWindowClosed</c>)
    /// still lets the dispatcher pump an in-flight apply's <c>InvokeAsync</c> to completion.</para>
    ///
    /// <para><b><see cref="_applyGate"/> is deliberately NOT disposed.</b> Re-review N1: an earlier
    /// version of this method disposed it, with a comment claiming that disposal makes a queued
    /// <c>ApplyAsync</c>'s <c>WaitAsync</c> throw <see cref="ObjectDisposedException"/>. That is
    /// FALSE, and was measured: <see cref="SemaphoreSlim.Dispose"/> faults a NEW
    /// <c>WaitAsync</c> and the synchronous <c>Wait</c>, but an ALREADY-QUEUED async waiter is simply
    /// abandoned at <c>WaitingForActivation</c> — forever, never completing and never faulting. With
    /// the dispose wait forced to zero (i.e. the timeout branch taken deterministically)
    /// a queued apply hung past 120 s and the test host had to be killed. So the disposal bought
    /// nothing — <c>Dispose</c> only releases the lazily-allocated <c>AvailableWaitHandle</c>, which
    /// nothing here ever touches — and was the sole cause of a never-completing fire-and-forget task
    /// on the shutdown path. Not disposing it removes that case entirely; the gate is plain managed
    /// state collected with this host. (The eventual improvement is a
    /// <see cref="CancellationTokenSource"/> cancelled here, so a queued or in-flight apply is
    /// CANCELLED rather than left to run to completion against a dead host — that is also what would
    /// make the timeout branch tidy rather than merely safe. Filed, not done here.)</para>
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        // Claim end-of-life FIRST, before the wait: every checkpoint in ApplyCoreAsync reads this, so
        // an apply that is mid-ConnectAsync stops building as soon as it comes back, whether or not
        // the gate below is ever acquired. Interlocked, so the loser of a dispose-vs-dispose race
        // returns here rather than running the teardown a second time.
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        DetachThemeListener();

        // No try/catch around this wait: _applyGate is never disposed (see the remarks above), and
        // this is the only disposer, so there is no ObjectDisposedException to catch. The earlier
        // version's catch here described a race the Interlocked claim above already prevents.
        var exclusive = await _applyGate.WaitAsync(_disposeApplyWait).ConfigureAwait(false);

        if (!exclusive)
            TaskbarLog.Info("component bar host dispose proceeded without the apply gate " +
                            $"(an apply held it for more than {_disposeApplyWait.TotalSeconds:0}s)");

        try
        {
            await DisposeChannelsAsync("component bar host dispose").ConfigureAwait(false);
            // Task 6b: the host owns the region cache now that the bar names the regions, so the
            // host closes its read-only mappings. AFTER the channels, so nothing is still publishing
            // into a region whose mapping has just been dropped. Never throws (SurfaceRegionCache's
            // own Dispose swallows per-region failures), but this runs on the shutdown path, so it
            // is wrapped anyway rather than being allowed to skip the gate release below.
            try { _regions.Dispose(); }
            catch (Exception ex) { TaskbarLog.Swallowed("component bar host regions dispose", ex); }
        }
        finally
        {
            // Only if we actually acquired it — releasing a semaphore this call never entered would
            // raise its count above 1 and let two applies run concurrently, which is the whole thing
            // _applyGate exists to prevent. Releasing rather than leaving it held matters even on the
            // way out: an apply queued behind us still has to be able to run its IsDisposed
            // early-return and complete, instead of being abandoned in WaitAsync.
            if (exclusive) _applyGate.Release();
        }
    }

    /// <summary>
    /// Snapshot-and-clear <see cref="_channels"/> under L1, then UNSUBSCRIBE and dispose each one
    /// OUTSIDE it — never hold <c>_channelsGate</c> across an await, and <c>DisposeAsync</c> may do
    /// real I/O. Shared by <see cref="DisposeAsync"/> and <see cref="ApplyCoreAsync"/>'s re-apply
    /// teardown so the two can never drift apart.
    ///
    /// <para>fix-wave item 1 (whole-branch review Finding 1): the <c>FrameReady -=</c> is new. Nothing used
    /// to unsubscribe it, so a torn-down channel that kept publishing still reached
    /// <see cref="OnFrameReady"/> on a host that believed it was gone. Unsubscribing before disposing
    /// is the order that matters: a channel may raise a final event from inside its own
    /// <c>DisposeAsync</c>.</para>
    /// </summary>
    /// <param name="keepInstanceIds">Instances whose channel SURVIVES this teardown (fix round 3) —
    /// the ones <see cref="ReusableSlots"/> found unchanged. Their channel keeps its subscriptions,
    /// its component keeps its state, and nothing about them is touched here. Null (the
    /// <see cref="DisposeAsync"/> case) disposes everything, which is what end-of-life means.</param>
    private async Task DisposeChannelsAsync(
        string logContext, IReadOnlyCollection<string>? keepInstanceIds = null)
    {
        IComponentChannel[] toDispose;
        Dictionary<IComponentChannel, Action<ComponentRequest>> handlers;
        lock (_channelsGate)
        {
            var keepChannels = new HashSet<IComponentChannel>();
            if (keepInstanceIds is { Count: > 0 })
                foreach (var id in keepInstanceIds)
                    if (_channelOf.TryGetValue(id, out var keep)) keepChannels.Add(keep);

            toDispose = _channels.Where(c => !keepChannels.Contains(c)).ToArray();
            handlers = new Dictionary<IComponentChannel, Action<ComponentRequest>>(_requestHandlers);

            _channels.RemoveAll(c => !keepChannels.Contains(c));
            foreach (var id in _channelOf.Keys.ToArray())
                if (!keepChannels.Contains(_channelOf[id])) _channelOf.Remove(id);
            foreach (var ch in toDispose) _requestHandlers.Remove(ch);
        }

        foreach (var ch in toDispose)
        {
            try
            {
                ch.FrameReady -= OnFrameReady;
                // Task 6b: the RequestReceived counterpart of the two unsubscribes beside it, for
                // the identical reason — a torn-down channel that keeps asking must not reach a host
                // that believes it is gone (and a dismissal or resize applied to a rebuilt panel
                // would touch controls from the previous apply).
                if (handlers.TryGetValue(ch, out var onRequest)) ch.RequestReceived -= onRequest;
                // Task 1: the StateChanged counterpart of the FrameReady unsubscribe above, and for
                // the identical reason — a torn-down channel that keeps publishing must not reach
                // OnStateChanged on a host that believes it is gone.
                ch.StateChanged -= OnStateChanged;
                await ch.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) { TaskbarLog.Swallowed(logContext, ex); }
        }
    }

    /// <summary>The control to place on the bar. Stable across <see cref="ApplyAsync"/> calls.</summary>
    public Control View => _panel;

    /// <summary>When set, the owner places the slots itself (TaskbarView mounts each one among the
    /// native tools, so list order holds across both kinds) and <see cref="View"/> stays empty.
    /// Called on the UI thread after every apply and after a slot goes inert.</summary>
    internal Action<IReadOnlyList<ComponentSlot>>? Arrange { get; set; }

    public IReadOnlyList<ComponentSlot> Slots => _slots;

    /// <summary>
    /// The surface pixel path for every <c>SurfacePrimitive</c> this bar hosts. A theme or colourway
    /// change must call <see cref="SurfaceHost.PushTheme"/> on this instance — not on a private
    /// SurfaceHost elsewhere — or a surface keeps painting a stale palette (bevel-voqo). Likewise,
    /// FrameReady envelopes arriving off the component bus must resolve to <see
    /// cref="SurfaceHost.TryAcceptFrame"/> here so ownership and frame ordering are enforced against
    /// the SAME slot table the bar's own teardown (<see cref="ApplyCoreAsync"/>) releases from.
    /// </summary>
    public SurfaceHost Surfaces => _surfaces;

    /// <summary>
    /// Where this bar's surface regions are registered on the READ side. The bar names a region when
    /// it assigns a surface (<see cref="SurfaceAssignment"/>) and records the name here, so the
    /// mapping and the naming cannot disagree. Attach a <see cref="SurfaceFrameReader"/> over
    /// <see cref="SurfaceRegionCache.Find"/> to <see cref="FrameReader"/> to actually paint; this
    /// cache is disposed with the host. Mapped READ-ONLY, always — a component is the single writer
    /// of its own region even when it is a built-in sharing this process.
    /// </summary>
    public SurfaceRegionCache Regions => _regions;

    // CROSS-THREAD: read from OnFrameReady, which for a remote channel fires on the bus poller
    // thread; written once from wherever constructs this host (the UI thread in production). A
    // plain auto-property has no memory barrier on either side, so Volatile.Read/Write — the same
    // idiom SurfaceHost.Revision already uses for the identical cross-thread shape — makes the write
    // visible to the poller thread rather than relying on incidental ordering.
    private SurfaceFrameReader? _frameReader;

    /// <summary>
    /// Where this bar reads published surface pixels from. Settable rather than threaded through the
    /// constructor, for the same reason <see cref="Surfaces"/> is a property: existing call sites
    /// (TaskbarView.axaml.cs, the conformance tests) already construct this host with three
    /// arguments, and this task must not change that. FrameReady still runs ownership and frame-
    /// ordering through <see cref="Surfaces"/> even with no reader attached — only the actual pixel
    /// blit needs one, so a bar that never sets this simply never paints a surface, which is honest:
    /// with no surface region attached there are no pixels published for it to show.
    /// </summary>
    public SurfaceFrameReader? FrameReader
    {
        get => Volatile.Read(ref _frameReader);
        set => Volatile.Write(ref _frameReader, value);
    }

    /// <summary>
    /// The bar's current composite scale (Avalonia's RenderScaling convention). Forwards straight
    /// to <see cref="SurfaceHost.Scale"/> — the single source of truth <see
    /// cref="SurfaceHost.CreateView"/> sizes a surface's bitmap against — kept here too, rather than
    /// making every caller reach through <see cref="Surfaces"/>, for the same reason <see
    /// cref="FrameReader"/> is a plain settable property on THIS class instead: a future caller
    /// (wiring <c>TaskbarWindow.ScalingChanged</c> — out of this task's scope; see Task 4's own
    /// "Files" list) sets one thing on one host, not two.
    ///
    /// <para>Plain forwarding, no side effect: setting this does NOT by itself push anything to any
    /// channel, matching <see cref="FrameReader"/>'s own precedent. A caller that changes this MUST
    /// also call <see cref="OnThemeChanged"/> — exactly the existing discipline for a theme or
    /// colourway change, now extended to scale (see that method's own doc).</para>
    /// </summary>
    public double Scale
    {
        get => _surfaces.Scale;
        set => _surfaces.Scale = value;
    }

    // Stacks-switchover Task 4 — the late-joiner hole. CROSS-THREAD, same shape as _frameReader
    // immediately above: written only inside OnThemeChanged (the UI thread, per that method's own
    // doc) and read from ApplyCoreAsync's connect loop, which runs on a thread-pool thread (see that
    // method's own doc on why). A plain field reference has no barrier on either side; Volatile,
    // matching _frameReader's own idiom. NOT recomputed on the reader's thread: CurrentTokens()
    // calls into Avalonia resource lookup, which ComponentThemePushTests' own
    // Stress_concurrent_apply_and_theme_change_do_not_throw comment records as "itself not safe to
    // call off the dispatcher thread" — measured by trying exactly that and hitting a different
    // crash than the one that test means to isolate. Caching what OnThemeChanged already computed
    // on the UI thread, rather than recomputing here, is what keeps the connect-time push below
    // thread-safe without taking on that risk.
    private IReadOnlyDictionary<string, string> _lastTokens = EmptyTokens;
    private static readonly IReadOnlyDictionary<string, string> EmptyTokens =
        new Dictionary<string, string>();

    // internal, not private (fix round 1, item 3): the two late-joiner tests below only asserted
    // the SCALE half of this hole, never the palette half — a bug making this always return
    // EmptyTokens would have passed every pre-fix-round-1 test. internal (Bevel.Taskbar.csproj
    // already declares <InternalsVisibleTo Include="Bevel.Taskbar.Tests" />, same seam
    // PostBlitFor/PostStateApply use) so a test can assert the exact tokens a late joiner receives
    // against the exact tokens this property holds, not merely that SOME dictionary arrived.
    internal IReadOnlyDictionary<string, string> LastTokens
    {
        get => Volatile.Read(ref _lastTokens);
        set => Volatile.Write(ref _lastTokens, value);
    }

    /// <summary>
    /// Rebuilds the region from <paramref name="instances"/>. Safe to call on a settings change —
    /// re-applying replaces slots rather than accumulating them, and a hidden instance releases its
    /// geometry contribution. NOTE: no Stack slot CONTRIBUTES height yet, so the shrink path is not
    /// exercised end-to-end by this task; whoever migrates Tray or Clock must not assume it is proven.
    /// </summary>
    public async Task ApplyAsync(IReadOnlyList<ComponentInstance> instances, CancellationToken ct)
    {
        // fix-wave item 1 (whole-branch review Finding 1): a post-dispose apply is a NO-OP, not a rebuild.
        // Checked here as well as inside ApplyCoreAsync so a call that arrives after teardown never
        // even queues on a gate that is about to be disposed.
        if (IsDisposed) return;

        // Re-review N1: no catch around either of these. _applyGate is never disposed, so there is no
        // ObjectDisposedException to tolerate — and the earlier version's two catches could never
        // have fired anyway, because disposing a SemaphoreSlim does NOT fault a waiter already queued
        // inside WaitAsync; it abandons it. The honest fix was to stop disposing the gate (see
        // DisposeAsync), not to catch an exception that never arrives. A call that queues here while
        // a dispose is in flight is granted the gate normally and early-returns on IsDisposed below.
        await _applyGate.WaitAsync(ct).ConfigureAwait(false);

        try { await ApplyCoreAsync(instances, ct).ConfigureAwait(false); }
        finally { _applyGate.Release(); }
    }

    private async Task ApplyCoreAsync(IReadOnlyList<ComponentInstance> instances, CancellationToken ct)
    {
        // Finding 1 again: disposal can land between ApplyAsync's check and the gate being acquired
        // (DisposeAsync sets the flag BEFORE it waits on the gate), so re-check now that this call
        // actually holds exclusivity.
        if (IsDisposed) return;

        SweepRegionDirectoryOnce();

        var normalized = ComponentListNormalizer.Normalize(
            instances, id => _registry.TryResolve(id, out var m) ? m : null);

        // WHAT SURVIVES THIS APPLY (stacks-switchover Task 7, fix round 3). Normalizing BEFORE the
        // teardown — it used to come after — is what makes the question answerable at all.
        //
        // Every settings change calls ApplyComponentRegion, and this method used to dispose every
        // channel and rebuild every slot unconditionally. MEASURED on an IDENTICAL instance list:
        // channelsCreated=2, sameBitmap=False, sameSlotControl=False. For a stack that means the grid
        // blanks, every thumbnail re-decodes, an open flyout is orphaned — and the "New items" cue
        // CLEARS, because the cue lives in the StackViewModel the discarded channel owned. Losing an
        // attention cue the user has not seen yet is data loss, not a flicker, and the legacy
        // StacksViewModel it replaced persisted across settings changes.
        //
        // Worth knowing how it got here, because neither change was wrong alone: the unconditional
        // rebuild was written while this region's filter matched NOTHING, so tearing everything down
        // cost exactly nothing. Task 7 widened the filter to Stack and made the same line
        // user-visible.
        var reusable = ReusableSlots(normalized);

        // Fix round 1, F1: snapshot-and-clear under _channelsGate, then dispose OUTSIDE it — see the
        // gate's own doc. Without this, OnThemeChanged's concurrent read (UI thread) of this same
        // list via ToArray() could observe a torn snapshot while this Clear() runs on the thread
        // pool thread ApplyAsync's one caller (TaskbarView's Task.Run) uses.
        await DisposeChannelsAsync("component re-apply teardown", reusable.Keys).ConfigureAwait(false);

        // Whole-branch review Fix 3: these used to be computed and discarded. A hand-edited or
        // version-skewed settings.db can repair silently every apply (dropped duplicates,
        // reassigned instanceIds, demoted greedy components) with nobody able to see why the bar
        // looks different from what settings.db says — log every repair so that is diagnosable.
        foreach (var repair in normalized.Repairs)
            TaskbarLog.Info($"component list repair: {repair}");

        // What each surviving instance should render as, WITHOUT constructing any Avalonia control
        // yet. ApplyAsync is invoked via Task.Run from TaskbarView (so ConnectAsync's IPC never
        // blocks the UI thread) — which means this whole method runs on a thread-pool thread, with
        // no UI dispatcher affinity at all, for EVERY call, sync channel or not. ComponentSlot.Live/
        // Inert construct real Button/Border controls, and Avalonia's AvaloniaObject constructor
        // asserts VerifyAccess(); building one here would throw "Call from invalid thread" on the
        // very first real apply. Defer construction to the UI-thread hop below instead.
        // Task 1: each plan now carries the ComponentInstance it was built from alongside the
        // Func<ComponentSlot> itself, so the UI-thread hop below can populate _liveInstances (needed
        // if a later StateChanged publish marks this slot Inert) without re-deriving it from
        // anywhere else.
        // One read, used both to BUILD each slot and to record what it was built with, so the
        // reuse check on the next apply compares against the value this apply actually used. Two
        // separate _geometry() reads could straddle a live button-size change and record a glyph
        // size no slot was ever built at, which would make every later apply rebuild forever.
        var glyphSize = _geometry().TaskIconSize;

        var plans = new List<(ComponentInstance Instance, Func<ComponentSlot> Plan)>();

        foreach (var inst in normalized.Instances)
        {
            if (!inst.Visible)
            {
                // Hidden, not removed: the instance and its settings stay on disk.
                _geometry().RemoveContribution(inst.InstanceId);
                continue;
            }

            if (!_registry.TryResolve(inst.TypeId, out var type))
            {
                plans.Add((inst, () => ComponentSlot.Inert(inst, "This component is not installed.")));
                continue;
            }

            // UNCHANGED: keep the slot that is already on the bar, and with it the channel that was
            // never disposed above, the component's own state (its enumerated items, its unseen
            // "New items" cue) and the WriteableBitmap its surface has already been painting into.
            // No CreateChannel, no ConnectAsync, no CreateView — so no new surface assignment either,
            // which is why PushAssignments below is restricted to the instances this apply actually
            // connected. Deliberately BEFORE the try: there is nothing here that can throw, and
            // routing it through the catch would charge the health budget for a no-op.
            if (reusable.TryGetValue(inst.InstanceId, out var kept))
            {
                plans.Add((inst, () => ReuseIfStillLive(inst, kept, type)));
                continue;
            }

            try
            {
                // CreateChannel invokes a third-party factory (spec §6:
                // "Validation rejects the component, never the bar"). Keep it INSIDE this try, so a
                // throwing factory costs just its own slot instead of aborting the whole apply and
                // leaving the region silently empty.
                var channel = _registry.CreateChannel(inst);
                if (channel is null)
                {
                    plans.Add((inst, () => ComponentSlot.Inert(inst, "This component could not start.", type)));
                    continue;
                }

                // FrameReady routing: ownership/ordering (TryAcceptFrame) runs immediately on
                // whichever thread raises the event — for a remote channel, the bus poller thread —
                // and the actual pixel blit marshals to the UI thread without blocking that poller.
                // See OnFrameReady's own doc for the full thread-safety accounting.
                //
                // SUBSCRIBE BEFORE ADD (re-review, Finding 1 trace, sub-case 3). With the order
                // reversed there was a window between the Add and the `+=` in which a concurrent
                // DisposeAsync snapshot could take the channel, run its `-=` against nothing, and
                // dispose it — after which this line subscribed to a channel no longer in _channels,
                // so nothing would ever unsubscribe it. Harmless in practice (a disposed
                // RemoteComponentChannel has already left the bus and can raise nothing), but
                // subscribing first means the teardown's `-=` always has something to remove.
                channel.FrameReady += OnFrameReady;
                // Task 1: same subscribe-before-add reasoning as FrameReady immediately above —
                // wired at the identical point so the two can never drift apart, and unsubscribed
                // together in DisposeChannelsAsync.
                channel.StateChanged += OnStateChanged;
                // Task 6b: same subscribe-before-add point as the two above, so all three are
                // wired and unwired together. The handler closes over THIS instance's id, so this
                // channel can only ever ask for things about itself (see _requestHandlers).
                var instanceId = inst.InstanceId;
                Action<ComponentRequest> onRequest = request => OnRequest(instanceId, request);
                channel.RequestReceived += onRequest;
                // Fix round 1, F1: same gate as the teardown loop above and OnThemeChanged's
                // snapshot — this Add races the UI thread's concurrent read via ToArray().
                lock (_channelsGate)
                {
                    _channels.Add(channel);
                    _channelOf[inst.InstanceId] = channel;
                    _requestHandlers[channel] = onRequest;
                }
                var state = await channel.ConnectAsync(inst, ct).ConfigureAwait(false);

                // Finding 1, the checkpoint that actually closes the leak: ConnectAsync is the one
                // genuinely long await in this loop (up to connectTimeoutMs — 5 s by default — per
                // remote instance), so it is the window a window-close lands in. If DisposeAsync
                // claimed end-of-life while we were inside it, stop here and tear down everything
                // this apply created — including the channel just added above, whose own
                // DisposeAsync is the ONLY thing that unsubscribes from the bus and revokes its peer
                // identity. Breaking out rather than returning so the teardown below runs once.
                if (IsDisposed) break;

                // Stacks-switchover Task 4 — the late-joiner hole. Nothing above this point has
                // ever pushed a theme/scale to THIS channel: OnThemeChanged only fans out to
                // channels that were already in _channels at the time it ran, and this one was
                // added to _channels only a few lines up, inside THIS apply. A channel that connects
                // between two theme/colourway/scale events would otherwise paint in the default skin
                // at the default (1.0) scale forever — immediate and visible for scale, since the
                // component cannot even size its own paint buffer correctly without it. Push
                // whatever this host last knew (the pre-switch defaults — empty tokens, revision 0,
                // scale 1.0 — if OnThemeChanged has never run yet) to this one channel, fire-and-
                // forget and fault-swallowed exactly like OnThemeChanged's own fan-out, and for the
                // identical reason: a component that refuses this push must not cost anything beyond
                // itself. LastTokens/_surfaces.Revision/_surfaces.Scale are all safe to read from
                // this thread-pool thread (see their own docs) — CurrentTokens() itself is not, which
                // is exactly why this reads the CACHE rather than recomputing it here.
                var connectArgb = LastTokens;
                var connectRevision = _surfaces.Revision;
                var connectScale = _surfaces.Scale;
                _ = channel.PushThemeAsync(connectArgb, connectRevision, connectScale, CancellationToken.None)
                      .ContinueWith(t => TaskbarLog.Swallowed(
                          $"component connect-time presentation push {inst.InstanceId}", t.Exception!),
                                    TaskContinuationOptions.OnlyOnFaulted);

                if (state.Inert)
                {
                    // Whole-branch review Fix 5, spec §6: "Hangs count as failures." A timed-out
                    // component reports back via Inert: true rather than throwing, and this path
                    // must record the hang — otherwise a hung component is retried on every settings
                    // push forever and never reaches the health budget's quarantine.
                    var hungVerdict = _health.RecordCrash(inst.InstanceId);
                    plans.Add((inst, () => ComponentSlot.Inert(inst, hungVerdict == ComponentVerdict.Quarantine
                        ? "This component failed repeatedly and has been disabled."
                        : "This component stopped responding.", type)));
                }
                else
                {
                    // EffectiveSizing, not type.Sizing (whole-branch review Fix 3): the normalizer
                    // demotes a second greedy component to content sizing (spec §4.2's one-greedy
                    // rule), and reading the manifest's declared sizing here discarded that
                    // demotion, letting two greedy components both lay out greedy.
                    var sizing = normalized.EffectiveSizing.TryGetValue(inst.InstanceId, out var s)
                        ? s : type.Sizing;
                    plans.Add((inst, () => ComponentSlot.Live(inst, type, state, sizing,
                        glyphSize,
                        input => _ = SendInputAsync(channel, input),
                        _surfaces, _renderTargets)));
                }
            }
            catch (Exception)
            {
                // A component that throws on start (factory or ConnectAsync) costs its own slot.
                // Quarantine decides whether it is retried; it must never reach the shell's
                // CrashLoop budget.
                var verdict = _health.RecordCrash(inst.InstanceId);
                plans.Add((inst, () => ComponentSlot.Inert(inst, verdict == ComponentVerdict.Quarantine
                    ? "This component failed repeatedly and has been disabled."
                    : "This component failed to start.", type)));

                // The SAME checkpoint the success path has (re-review, Finding 1 trace, sub-case 1).
                // A throwing ConnectAsync is also a long await, so a dispose can land inside it; with
                // no check here the loop went on to CreateChannel + Add + ConnectAsync for the NEXT
                // instance, creating a channel after dispose's snapshot. It was still disposed by the
                // post-loop teardown below, so nothing leaked — but the window was real and this
                // closes it.
                if (IsDisposed) break;
            }
        }

        // Finding 1: disposal claimed while this apply was connecting. Nothing may be built into the
        // panel after teardown — the observed bug was `slots=1 panelChildren=1` on a disposed host —
        // and every channel this apply created must be disposed HERE, because DisposeAsync's own
        // snapshot either already ran or found this list empty.
        if (IsDisposed)
        {
            await DisposeChannelsAsync("component apply abandoned by dispose").ConfigureAwait(false);
            return;
        }

        // The ONE UI-thread hop: build every ComponentSlot's actual control here, then swap the
        // panel's children. Everything above this line is plain .NET state (lists, dictionaries,
        // IComponentChannel) with no UI-thread requirement of its own.
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // Last checkpoint. Reached only when DisposeAsync timed out waiting for this apply's
            // critical section (it is otherwise mutually excluded by _applyGate), which is exactly
            // the case where the panel must be left alone.
            if (IsDisposed) return;

            // Task 1: dropped here, in the SAME UI-thread hop that rebuilds _slots and
            // _panel.Children below, so a stale render target or stored instance from the PREVIOUS
            // apply can never survive into this one — a key recorded against a control this apply
            // is about to discard would otherwise let a later StateChanged publish write into a
            // detached control nobody can see.
            //
            // Fix round 3: per-instance rather than Clear(). A REUSED slot keeps the very controls
            // its targets were recorded against, so clearing them wholesale would leave a live slot
            // whose published values route nowhere — the surface would stop taking its accessible
            // name, the attention cue would stop updating, and the flyout's dismiss sink would be
            // gone, all silently. Only the instances being rebuilt or dropped are forgotten.
            foreach (var id in _liveInstances.Keys.ToArray())
            {
                if (reusable.ContainsKey(id)) continue;
                _renderTargets.Remove(id);
                _liveInstances.Remove(id);
                _builtWith.Remove(id);
            }

            // Whole-branch review Fix 6: build into a LOCAL list first, with each plan guarded by
            // its own try/catch, so one throwing plan cannot leave _slots half-built against a
            // _panel.Children that was already cleared — neither field is touched until every plan
            // has been attempted, and a single bad plan costs only its own slot.
            var built = new List<ComponentSlot>(plans.Count);
            foreach (var (instance, plan) in plans)
            {
                try
                {
                    var slot = plan();
                    built.Add(slot);
                    // Task 1: only a LIVE slot can later be told Inert by a publish — an already-
                    // inert slot has nothing for OnStateChanged to transition.
                    if (!slot.IsInert)
                    {
                        _liveInstances[instance.InstanceId] = instance;
                        _builtWith[instance.InstanceId] = (
                            normalized.EffectiveSizing.TryGetValue(instance.InstanceId, out var es)
                                ? es
                                : ComponentSizing.Content,
                            glyphSize);
                    }
                }
                catch (Exception) { /* one failing control must not blank the whole region */ }
            }
            _slots.Clear();
            _slots.AddRange(built);

            // Only touch the panel when the arrangement ACTUALLY changed (fix round 3). Clearing and
            // re-adding the identical controls detaches and reattaches every one of them, which on a
            // reused slot closes an open flyout and throws away the layout pass — the visible half of
            // "every settings change blanks the stack". Reference comparison is the right test: a
            // reused slot is literally the same Control object.
            if (Arrange is not null) Arrange(_slots);
            else if (!SameChildren(_panel.Children, built))
            {
                _panel.Children.Clear();
                foreach (var slot in _slots) _panel.Children.Add(slot.Content);
            }
        });

        // Stacks-switchover Task 6b (bevel-gfsi) — AND THE ORDERING IS THE WHOLE POINT. A surface's
        // slot, region and device size only exist once SurfaceHost.CreateView has run, which happens
        // inside the UI-thread hop immediately above, STRICTLY after every channel's ConnectAsync
        // returned. So this is the earliest moment a component can be told what it needs to publish a
        // frame at all, and that is exactly why bolting a `slot` field onto the connect-time theme
        // push (the obvious shape) could not have worked: at connect time there is nothing to send.
        // The built-in stack papered over the same ordering with a 500 ms bounded retry on an
        // injected slot resolver; this message replaces it, and receiving one is itself the
        // "you may publish now — repaint" signal.
        // Fix round 3: skip the instances this apply REUSED. They already hold a current assignment
        // from the apply that built them, and re-sending one costs a redundant region registration
        // and a repaint the component did not need.
        if (!IsDisposed) PushAssignments(skipInstanceIds: reusable.Keys);
    }

    /// <summary>
    /// The slots this apply may KEEP rather than rebuild: an instance whose identity, settings,
    /// visibility, effective sizing and glyph size are all unchanged, which still has both a live
    /// slot and a live channel.
    ///
    /// <para><b>Why each clause is in the test.</b> Identity and settings because they are what the
    /// component was constructed from. Visibility because a hidden instance contributes no slot at
    /// all. Effective sizing because the normalizer can DEMOTE a greedy component when another one
    /// appears (spec §4.2), and that demotion is baked into the slot's host when it is built. Glyph
    /// size is FORWARD-LOOKING, and says so because the reason first given for it was wrong: the
    /// tier is baked into the slot the same way, so a user changing button size would have to see the
    /// icons change — except that today it cannot move. <c>Geometry.TaskIconSize</c> is a constant 16
    /// in production: <c>TaskbarWindow.ContributeHeight</c> has no caller, and
    /// <c>TaskbarTheme.Configure</c> writes only the static default. The clause stays because it is
    /// correct and costs one integer compare, not because it currently fires.
    ///
    /// <para>TWO TRAPS for whoever wires the button-size tier up. (1) <c>ApplyLiveSettings</c> calls
    /// <c>ApplyComponentRegion</c> BEFORE its button-size branch, so on the apply that changes the
    /// tier this method still reads the OLD glyph size and reuses — the region needs re-applying
    /// after the tier is configured, or the icons lag one settings change behind. (2) Small and
    /// Normal both map to 16, so a test that toggles between those two proves nothing; use Large.</para>
    ///
    /// <para>Anything not in this list is either immaterial to the control or already pushed to the
    /// live component by another path (theme and scale go out through <see cref="OnThemeChanged"/>).</para>
    ///
    /// <para>Runs on the apply thread, before any teardown, and reads <see cref="_slots"/> /
    /// <see cref="_liveInstances"/> / <see cref="_builtWith"/> — all three UI-thread-owned. No apply
    /// is mutating them (<c>_applyGate</c> is held and the previous apply's UI-thread hop was awaited
    /// to completion), but <see cref="TransitionToInert"/> is a second writer that can run at ANY
    /// point after this method returns, so what comes back is a CANDIDATE set and nothing more.
    ///
    /// <para>An earlier version of this paragraph claimed a race here "can at worst lose a reuse and
    /// rebuild, never reuse something it has retired". That was false, and worse than false: it was a
    /// sentence standing in for synchronisation on three cross-thread collections. The guarantee now
    /// lives in <see cref="ReuseIfStillLive"/>, which re-asks on the UI thread at the moment each
    /// slot is installed — serialized against <see cref="TransitionToInert"/> by the dispatcher —
    /// and a retirement there wins. Read this method as "which slots are worth trying to keep", never
    /// as a decision.</para></para>
    /// </summary>
    private Dictionary<string, ComponentSlot> ReusableSlots(NormalizedList normalized)
    {
        var reusable = new Dictionary<string, ComponentSlot>(StringComparer.Ordinal);
        if (_liveInstances.Count == 0) return reusable;

        var glyphSize = _geometry().TaskIconSize;
        foreach (var inst in normalized.Instances)
        {
            if (!inst.Visible) continue;
            if (!_liveInstances.TryGetValue(inst.InstanceId, out var previous)) continue;
            if (!_builtWith.TryGetValue(inst.InstanceId, out var built)) continue;
            if (!SameInstance(previous, inst)) continue;
            if (built.GlyphSize != glyphSize) continue;

            var sizing = normalized.EffectiveSizing.TryGetValue(inst.InstanceId, out var s)
                ? s : ComponentSizing.Content;
            if (built.Sizing != sizing) continue;

            // A slot with no channel behind it is not reusable whatever else matches: the slot's
            // input sink closes over that channel, so keeping the control while disposing the
            // channel yields a stack that looks right and responds to nothing.
            bool hasChannel;
            lock (_channelsGate) hasChannel = _channelOf.ContainsKey(inst.InstanceId);
            if (!hasChannel) continue;

            if (_slots.Find(sl => sl.InstanceId == inst.InstanceId && !sl.IsInert) is { } slot)
                reusable[inst.InstanceId] = slot;
        }
        return reusable;
    }

    /// <summary>
    /// The reuse decision, RE-TAKEN on the UI thread at the moment the slot is installed.
    ///
    /// <para><b>This is the synchronisation, not a comment</b> (Task 7 fix round 4, finding F1).
    /// <see cref="ReusableSlots"/> runs on the apply thread and can only ever produce a CANDIDATE
    /// set: between it and this call the apply does real work (teardown, a factory, a ConnectAsync
    /// per new instance), and <see cref="TransitionToInert"/> can land in that window — a component
    /// publishing <c>Inert: true</c> retires its slot, swaps the inert placeholder into
    /// <see cref="_slots"/> and drops its render targets. Installing the captured slot regardless
    /// resurrected a retired component as a control that LOOKS live, is reattached to the panel, and
    /// is permanently deaf to every publish, because nothing re-records the targets
    /// <see cref="TransitionToInert"/> removed. Staged and measured:
    /// <c>inertAfterTransition=True inertAfterApply=False resurrectedOldControl=True</c>.
    ///
    /// <para>Both this method and <see cref="TransitionToInert"/> run on the UI thread, so the check
    /// and the retirement are serialized by the dispatcher — which is what makes re-asking here an
    /// actual guarantee rather than a narrower race. Unreachable today (no registered component
    /// publishes <c>Inert: true</c>) and live the moment one that can report a hang is registered,
    /// which is precisely the kind of thing that must not be left to a comment asserting it cannot
    /// happen.</para>
    ///
    /// <para>A retirement WINS: the component said it is inert, and this apply carries no newer
    /// information about it — it never reconnected, by construction.</para>
    /// </summary>
    private ComponentSlot ReuseIfStillLive(ComponentInstance inst, ComponentSlot kept, ComponentManifest type)
    {
        // Still live AND still the very slot we captured: a slot replaced by anything else in the
        // meantime is not ours to reinstate either.
        if (_liveInstances.ContainsKey(inst.InstanceId)
            && _slots.Find(s => s.InstanceId == inst.InstanceId) is { } current
            && ReferenceEquals(current, kept))
            return kept;

        // Retired mid-apply. Prefer the placeholder TransitionToInert already built — it is the one
        // the user is looking at — and fall back to an equivalent one if the slot has gone entirely.
        return _slots.Find(s => s.InstanceId == inst.InstanceId && s.IsInert)
               ?? ComponentSlot.Inert(inst, "This component stopped responding.", type);
    }

    /// <summary>Value equality for the two things a component is constructed from — settings are a
    /// mutable dictionary, so the record's own reference-based equality would answer "different"
    /// for every re-apply.</summary>
    private static bool SameInstance(ComponentInstance a, ComponentInstance b)
    {
        if (!string.Equals(a.TypeId, b.TypeId, StringComparison.Ordinal)) return false;
        if (a.Visible != b.Visible) return false;
        var x = a.Settings ?? new Dictionary<string, string>();
        var y = b.Settings ?? new Dictionary<string, string>();
        if (x.Count != y.Count) return false;
        foreach (var (key, value) in x)
            if (!y.TryGetValue(key, out var other) || !string.Equals(value, other, StringComparison.Ordinal))
                return false;
        return true;
    }

    /// <summary>Whether the panel already holds exactly these slots' controls, in this order — by
    /// REFERENCE, since a reused slot is the same <see cref="Control"/> object.</summary>
    private static bool SameChildren(Avalonia.Controls.Controls children, List<ComponentSlot> slots)
    {
        if (children.Count != slots.Count) return false;
        for (var i = 0; i < slots.Count; i++)
            if (!ReferenceEquals(children[i], slots[i].Content)) return false;
        return true;
    }

    /// <summary>
    /// Pushes every live surface assignment to the channel of the instance that owns it, registering
    /// each region's name on the read side as it goes. Fire-and-forget and fault-swallowed, exactly
    /// like the theme fan-out and for the identical reason: a component that refuses this must not
    /// cost anything beyond itself.
    /// </summary>
    private void PushAssignments(IReadOnlyCollection<string>? skipInstanceIds = null)
    {
        KeyValuePair<string, IComponentChannel>[] snapshot;
        lock (_channelsGate) { snapshot = _channelOf.ToArray(); }

        var skip = skipInstanceIds is { Count: > 0 }
            ? new HashSet<string>(skipInstanceIds, StringComparer.Ordinal)
            : null;

        foreach (var (instanceId, channel) in snapshot)
        {
            if (skip is not null && skip.Contains(instanceId)) continue;
            foreach (var assignment in _surfaces.AssignmentsOf(instanceId))
                PushAssignment(channel, assignment);
        }
    }

    /// <summary>
    /// One assignment to one channel. Registers the region on the READ side FIRST: the bar must be
    /// able to map a region before it is told there are pixels in it, which is the same ordering
    /// constraint the old component-announced path had (it announced the region before raising
    /// FrameReady, for exactly this reason) — only now the bar is what knows the name.
    /// </summary>
    private void PushAssignment(IComponentChannel channel, SurfaceAssignment assignment)
    {
        // Fix round 1, finding 1 (bar-side half). This method is reached from two places with no
        // ordering between them — PushAssignments on a pool thread after the apply's hop, and
        // ApplyRequest on the UI thread after an accepted resize — so the assignment in hand may
        // already be superseded. A stale one is not merely redundant: the registration below is what
        // points the bar's READ side at a region path, and since the component correctly keeps
        // writing into the newest one, a stale registration means every blit reads a file that does
        // not exist. The component's own revision check cannot save this; the damage is on the bar's
        // side of the same message.
        //
        // NOTE WHAT IS *NOT* DONE HERE, because it was and it was wrong: asking the SurfaceHost
        // whether this assignment is still current and returning early. That is CHECK-THEN-ACT — a
        // pool thread passes the check, is preempted while the UI thread resizes AND registers, then
        // completes its own stale Set over the top. Measured doing exactly that. The ordering is
        // handled where it can be atomic instead: SurfaceRegionCache.Set ignores a lower revision
        // under the same lock that stores it, and the component CASes on the same number. Neither
        // end needs to know the order things happened in.
        // Finding I: no assignment is sent for a directory we could not restrict to the user. The
        // contract PROMISES a writer an owner-only parent, so sending a path inside a directory we
        // failed to harden would make the proto's own statement false at the one moment it matters.
        // Costs this surface its pixels, visibly, rather than silently downgrading a guarantee.
        if (!EnsureRegionDirectory())
        {
            // Info, not Swallowed (fix round 4, finding O). "Your stack shows no previews and
            // nothing is wrong anywhere" is precisely a state nobody can explain from the bar
            // alone — the kind Info exists for — and Swallowed was measured in round 3 to reach
            // only an attached debugger. OffThread because PushAssignment is reached from
            // ApplyRequest on the UI thread.
            TaskbarLog.InfoOffThread(
                $"surface assignment withheld for {assignment.InstanceId}:{assignment.PrimitiveKey}: "
                + $"region directory '{_surfaces.RegionDirectory}' could not be restricted to the "
                + "user, and SurfaceAssignment promises a writer that it is — this surface will "
                + "show nothing until that is fixed");
            return;
        }

        try
        {
            _regions.Set(
                SurfaceFrameReader.KeyFor(assignment.InstanceId, assignment.PrimitiveKey),
                assignment.RegionPath, assignment.MaxBgraBytes, assignment.Revision);
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"surface region register {assignment.InstanceId}", ex);
        }

        // A region just became readable, so re-read it: a frame published BEFORE this registration
        // was already accepted and had its one blit consumed against a path the bar did not know
        // yet, and nothing retries a blit that read nothing (fix round 1, finding 1 — see
        // PostBlitFor's own doc for the measurement). Sound because the transport is double-buffered
        // rather than a queue: the newest frame is still there. Coalesced like any other blit, and a
        // no-op when nothing has been published.
        PostBlitFor(assignment.InstanceId, assignment.PrimitiveKey);

        _ = channel.AssignSurfaceAsync(assignment, CancellationToken.None)
              .ContinueWith(t => TaskbarLog.Swallowed(
                  $"component surface assignment {assignment.InstanceId}:{assignment.PrimitiveKey}",
                  t.Exception!),
                            TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>
    /// Creates the surface-region directory OWNER-ONLY (0700 off Windows), before any assignment
    /// naming a file inside it is sent. Fix round 1, finding 6: <b>this is the BAR's obligation, not
    /// the component's.</b> A region holds rendered previews of the user's files — the same class of
    /// data the shell already hardens its control-socket directories for — and the component used to
    /// be the thing that created the directory, which made the permissions depend on a writer that
    /// may be third-party, that had no way to know the requirement, and that the proto never told.
    /// Doing it here means a component only ever OPENS an already-existing, already-correct path, so
    /// the obligation is discharged by the one process that both names the path and knows the rule.
    ///
    /// <para><b>Unconditional, and the once-per-host flag it used to carry is GONE</b> (fix round 2,
    /// finding B). That flag was <c>Interlocked.Exchange</c>, so the SECOND concurrent pusher
    /// RETURNED rather than waited — and this method is reached from two threads (the apply's
    /// post-hop fan-out on the pool, a resize on the UI thread), so the UI thread could hand a
    /// component a path while the pool thread was still inside <c>CreateDirectory</c>. It bought
    /// nothing but that race: <c>Directory.CreateDirectory</c> is idempotent and cheap, and
    /// "skipping a syscall" is not worth a window in which the contract's own promise is not yet
    /// true. Failure is swallowed and logged, not thrown — the component's own <c>CreateOrOpen</c>
    /// then fails and that surface shows nothing, which costs one component rather than the apply
    /// (spec §6).</para>
    /// </summary>
    /// <returns>
    /// False when the directory could not be created OR could not be restricted to the user — in
    /// which case no assignment naming a path inside it may be sent (fix round 3, finding I). This
    /// used to swallow a hardening failure and send the path anyway, so the proto's "restricted to
    /// the user" could be false exactly when it mattered: a pre-existing
    /// <c>$TMPDIR/bevel-surfaces</c> owned by somebody else. Of the honest options — refuse, or
    /// weaken the guarantee to best-effort — this refuses: the files hold rendered previews of the
    /// user's own documents, so losing one surface's pixels is the cheaper failure, and it is
    /// visible (the slot renders, empty) rather than a silent downgrade of a stated guarantee.
    /// </returns>
    private bool EnsureRegionDirectory()
    {
        try
        {
            return SurfaceRegions.EnsureDirectory(_surfaces.RegionDirectory);
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"surface region directory {_surfaces.RegionDirectory}", ex);
            return false;
        }
    }

    /// <summary>
    /// Deletes every surface region file left behind by a previous run, ONCE, before this bar
    /// registers or assigns anything (fix round 3, findings G and H).
    ///
    /// <para><b>Why this is where unlinking lives now.</b> Three separate fixes in this task each
    /// closed one path by which a COMPONENT could unlink a region the bar still had mapped — and a
    /// third path appeared anyway, because the bar's <see cref="SurfaceRegionCache"/> outlives the
    /// channel teardown that <see cref="ApplyCoreAsync"/> performs on every re-apply. Rather than
    /// close a third door, components no longer delete at all; the only unlink in the feature is
    /// this one, performed by the process that owns every mapping, at the one moment it holds none.
    /// "A writer unlinks a file a reader has mapped" is then unreachable rather than guarded.</para>
    ///
    /// <para><b>It also fixes the leak teardown never could</b> (finding H). <c>TaskbarWindow.Closed</c>
    /// is not reached on a crash or a hard-killed wedged shutdown — established earlier in this plan
    /// — so nothing cleaned up after one: ~1 MB per region at scale 1 and ~4 MB at scale 2, and a
    /// removed (or re-id'd) instance left files nothing would ever own again, permanently, precisely
    /// because round 1 moved regions off <c>%TEMP%</c> to escape Storage Sense.</para>
    ///
    /// <para>ONCE, and only before the first apply builds anything: a sweep on a LATER apply would
    /// delete the regions of surfaces this host is still reading, which is the very bug being fixed.
    /// The flag needs no interlock — <see cref="ApplyAsync"/> serialises every apply on
    /// <c>_applyGate</c>, so this is only ever reached single-threaded. Matched by NAME PATTERN, not
    /// by "everything in the directory": the path may be configured, and a sweep must not be able to
    /// delete files the bar did not name (<see cref="SurfaceRegions.PathFor"/> builds exactly this
    /// shape). Runs on the apply's thread-pool thread, never the UI thread.</para>
    /// </summary>
    private void SweepRegionDirectoryOnce()
    {
        // ONCE PER PROCESS AND DIRECTORY, not per host: every display has its own bar, and a bar
        // opened later must not unlink regions an earlier one has mapped. Held for the whole sweep,
        // so a second bar cannot name a region while the first is still deleting.
        lock (SweptDirectories)
        {
            if (!SweptDirectories.Add(Path.GetFullPath(_surfaces.RegionDirectory))) return;
            SweepRegionDirectory();
        }
    }

    private void SweepRegionDirectory()
    {
        try
        {
            var directory = _surfaces.RegionDirectory;

            // Nothing to reclaim, and deliberately NOT created just to be swept: an absent
            // directory is created by EnsureRegionDirectory when the first assignment needs it.
            // Racing creation between here and the check is harmless — there is nothing in a
            // just-created directory to reclaim.
            if (!Directory.Exists(directory)) return;

            // FIX ROUND 4 (finding N) — VERIFY BEFORE DELETING, not after. This used to sweep first
            // and let EnsureRegionDirectory vouch for the directory later, on the first assignment.
            // That inverts round 3's own finding-I reasoning: the bar withholds a PATH it cannot
            // vouch for, so it certainly must not DELETE inside a directory it cannot vouch for.
            // Deletion is the more dangerous of the two operations, so its precondition cannot be
            // the weaker one — a directory that is not ours, or not restricted to us, is one whose
            // contents we have no business removing.
            //
            // NOT COVERED BY A TEST, deliberately and with the measurements rather than a shrug.
            // This branch is reachable only when the directory EXISTS and still cannot be prepared,
            // and (a) on Windows that state does not exist — EnsureDirectory's verdict there is
            // CreateDirectory followed by Directory.Exists, so existence implies verification; (b)
            // the real scenario it guards is an existing $TMPDIR/bevel-surfaces owned by ANOTHER
            // USER, whose chmod fails, which needs a second account to reproduce. Two attempts at a
            // test were deleted rather than kept green: "nothing was deleted" does not discriminate
            // (with both guards removed, Directory.GetFiles throws into the catch below and nothing
            // is deleted anyway), and the deliberate-skip line is unreachable for an absent
            // directory because the Exists check above returns first. The sibling half — a path the
            // bar cannot prepare never being SENT — is covered and does discriminate
            // (No_assignment_is_sent_when_the_region_directory_cannot_be_secured).
            if (!EnsureRegionDirectory())
            {
                TaskbarLog.Info(
                    $"surface region sweep skipped: '{directory}' could not be restricted to the "
                    + "user, so its contents are not ours to delete");
                return;
            }

            foreach (var orphan in Directory.GetFiles(directory, SurfaceRegions.RegionFilePattern))
            {
                try { File.Delete(orphan); }
                catch (Exception ex)
                {
                    // A file another live process still has mapped cannot be deleted on Windows.
                    // Reported through Info, not Swallowed (fix round 4, finding O): a region that
                    // would not go away is one of the few states nobody can explain from the bar
                    // alone, and Swallowed reaches only an attached debugger (measured in round 3).
                    // Harmless in itself — the name is derived from the instance and geometry, so
                    // the next writer re-attaches to a matching region rather than being blocked.
                    TaskbarLog.Info(
                        $"surface region sweep could not delete '{Path.GetFileName(orphan)}': "
                        + $"{ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            TaskbarLog.Info(
                $"surface region sweep of '{_surfaces.RegionDirectory}' failed: "
                + $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static readonly HashSet<string> SweptDirectories = new(StringComparer.Ordinal);

    /// <summary>
    /// The ONE subscriber to <c>IComponentChannel.RequestReceived</c> (stacks-switchover Task 6b).
    /// CROSS-THREAD, same caveat as <see cref="OnFrameReady"/> and <see cref="OnStateChanged"/>: for
    /// a remote channel this arrives on the bus poller thread, so the work is POSTED to the UI thread
    /// — dismissing a flyout and rebuilding a surface's bitmap both require it — and this method
    /// never blocks waiting for it.
    ///
    /// <para>NOT coalesced, unlike state and frames: these are rare, discrete commands (a file
    /// opened; a folder's item count changed) rather than a stream, and coalescing a command would
    /// mean DROPPING one, where coalescing a state publish only means skipping a redundant render.
    /// A component that spams them costs itself dispatcher jobs; the bar does bounded work per
    /// request (a flyout Hide, or one bitmap rebuild that TryResize refuses outright when the size
    /// has not actually changed).</para>
    ///
    /// <para><b>Third and last line of per-instance defence.</b> A remote peer's request is already
    /// bound at the bus (<c>ComponentBusServer.InstanceOf</c>), and both shipped channel
    /// implementations re-check it (see <c>LocalComponentChannel.Request</c>) — but a built-in may
    /// implement <see cref="IComponentChannel"/> DIRECTLY and apply no check at all, and "the bar
    /// honours whatever a channel claims" is not a property worth having. <paramref name="expected"/>
    /// is the instance the raising channel was created for, closed over at subscription time, so a
    /// channel asking about anyone else is refused here regardless. Everything below then addresses
    /// its work by <c>request.InstanceId</c>, which by that point is proven to be its own.</para>
    /// </summary>
    private void OnRequest(string expected, ComponentRequest request)
    {
        if (request is null) return;
        if (!string.Equals(request.InstanceId, expected, StringComparison.Ordinal)) return;
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (IsDisposed) return;
                try { ApplyRequest(request); }
                catch (Exception ex)
                {
                    // A POSTED job, so nothing upstream is on the stack to catch this — the same
                    // reasoning PostBlitFor's own try/catch carries. An uncaught exception here runs
                    // on the dispatcher loop and would take the shell down, which spec §6 forbids a
                    // component from being able to do.
                    TaskbarLog.Swallowed($"component request {request.InstanceId}", ex);
                }
            });
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"component request post {request.InstanceId}", ex);
        }
    }

    /// <summary>UI thread: honours one request, or declines it silently. Split out so a test can
    /// drive it without a dispatcher turn, the same seam <see cref="PostBlitFor"/> and
    /// <see cref="PostStateApply"/> already are.</summary>
    internal void ApplyRequest(ComponentRequest request)
    {
        switch (request)
        {
            case DismissFlyoutRequest dismiss:
                // Through the renderer's own sink, so the bar never type-switches on primitives —
                // see PrimitiveRenderer.TryDismissFlyout. A key that names no flyout (or no longer
                // renders anything) is a deliberate silent miss, matching ApplyState's treatment of
                // a published key with no primitive.
                if (_renderTargets.TryGet(dismiss.InstanceId, dismiss.PrimitiveKey, out var anchor))
                    PrimitiveRenderer.TryDismissFlyout(anchor);
                break;

            case DragPayloadRequest drag:
                if (_renderTargets.TryGet(drag.InstanceId, drag.PrimitiveKey, out var surface))
                    PrimitiveRenderer.GestureOf(surface)?.Arm(drag.Position, drag.Paths);
                break;

            case SurfaceTipRequest tip:
                if (_renderTargets.TryGet(tip.InstanceId, tip.PrimitiveKey, out var hovered))
                    PrimitiveRenderer.GestureOf(hovered)?.SetTip(tip.Text);
                break;

            case IntrinsicSizeRequest resize:
            {
                // Rebuilds the bitmap AND the Image's logical footprint (SurfaceHost.TryResize), then
                // RE-ASSIGNS: the region is sized and named from the device size, so the component
                // must be told the new one or it keeps writing into a region whose geometry no longer
                // matches and every frame is refused silently. Null means refused or unchanged —
                // nothing to push.
                var reassigned = _surfaces.TryResize(
                    resize.InstanceId, resize.PrimitiveKey, resize.Width, resize.Height);
                if (reassigned is null) return;

                IComponentChannel? channel;
                lock (_channelsGate) _channelOf.TryGetValue(resize.InstanceId, out channel);
                if (channel is not null) PushAssignment(channel, reassigned);
                break;
            }
        }
    }

    /// <summary>
    /// Call on every theme, colourway, OR SCALE change (stacks-switchover Task 4 widens this from
    /// "theme AND colourway" — a scale change is the identical class of event: "repaint, the world
    /// changed under you"). Bumps the surface revision and pushes the active palette AND the current
    /// <see cref="Scale"/> to each live component, so a component painting its own pixels repaints
    /// in the new skin — and at the new device size — instead of going stale (bevel-voqo) or soft on
    /// a HiDPI display (spec §3.3 rule 3). Wired to <see cref="Glyphs.ThemeCacheInvalidated"/> via
    /// <see cref="AttachThemeListener"/> for the theme/colourway case; a future caller driving a
    /// scale change (not this task's job — see Task 4's own "Files" scope) sets <see cref="Scale"/>
    /// and then calls this method directly, the same two-step <see cref="Scale"/>'s own doc
    /// describes. Documented as raised on the UI thread for exactly this reason: this method touches
    /// <see cref="_channels"/> directly but must never await, or it would block a theme switch for
    /// the whole bar on one component.
    /// </summary>
    public void OnThemeChanged()
    {
        // fix-wave item 8 (whole-branch review Finding 13) (nit): built ONCE, beside `revision`, which was
        // already hoisted for exactly this reason. The per-channel loop below used to call
        // CurrentTokens() again for every channel, so N channels cost N+1 sweeps of four
        // TryFindResource lookups on the UI thread during a theme switch — and two channels could in
        // principle be handed dictionaries built either side of a token write.
        var tokens = CurrentTokens();
        // Stacks-switchover Task 4: cached so a channel that connects AFTER this push but BEFORE the
        // next one (ApplyCoreAsync's own connect-time push, above) can hand it the same tokens
        // without recomputing CurrentTokens() off the UI thread. Written here, on the UI thread —
        // see LastTokens' own doc for why that side of the pairing matters.
        LastTokens = tokens;
        // Task 6b: a SCALE change rebuilds each surface's bitmap, and the region is sized and NAMED
        // from that device size — so the surfaces PushTheme rebuilt have to be re-assigned too, or
        // the component repaints at the new size into a region of the old geometry and every frame is
        // refused silently (the mirror of the bug the bitmap rebuild itself was added for). Empty on
        // an ordinary theme or colourway switch, where no scale moved.
        var reassigned = _surfaces.PushTheme(tokens);
        var revision = _surfaces.Revision;
        var scale = _surfaces.Scale;

        // Fix round 1, F1: snapshot under _channelsGate rather than an unguarded ToArray() — see
        // the gate's own doc for why an unsynchronized read here could throw mid-foreach.
        IComponentChannel[] snapshot;
        Dictionary<string, IComponentChannel> byInstance;
        lock (_channelsGate)
        {
            snapshot = _channels.ToArray();
            byInstance = new Dictionary<string, IComponentChannel>(_channelOf, StringComparer.Ordinal);
        }

        // Re-assign BEFORE the theme push below, so a component acting on the repaint signal the
        // push carries already has the new region and device size to paint into. The reverse order
        // guarantees one wasted, refused frame per surface per scale change.
        foreach (var assignment in reassigned)
            if (byInstance.TryGetValue(assignment.InstanceId, out var owner))
                PushAssignment(owner, assignment);

        foreach (var ch in snapshot)
        {
            // Fire-and-forget, fault observed: a component that refuses a theme push must not stall
            // a theme switch for the whole bar. TaskbarLog.Swallowed, not Debug — Debug is gated on
            // BEVEL_DEBUG_TASKBAR=1, which would make a real failure invisible on a user's machine.
            _ = ch.PushThemeAsync(tokens, revision, scale, CancellationToken.None)
                  .ContinueWith(t => TaskbarLog.Swallowed("component theme push", t.Exception!),
                                TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    /// <summary>
    /// The handful of theme tokens a surface plausibly needs to paint itself in-skin: the
    /// <c>Bevel.Brush.*</c> colours as ARGB hex, plus the shell's UI font family. Deliberately
    /// small — a surface does not need the whole theme, only enough to match the chrome immediately
    /// around it in the bar — and exactly the tokens the bar's OWN primitives already bind via
    /// <c>DynamicResource</c> (<see cref="ComponentSlot"/>, <see cref="PrimitiveRenderer"/>): the
    /// bar's face colour, its text colour, the light/shadow pair every bevelled edge in this region
    /// borders with, and the face its labels are set in.
    /// </summary>
    private static IReadOnlyDictionary<string, string> CurrentTokens()
    {
        (string Token, object Resource)[] keys =
        [
            ("Bevel.Brush.ButtonFace", "Bevel.Brush.ButtonFace"),
            // Two inks: TrayText is for the bar itself, ButtonText for anything inside a flyout.
            ("Bevel.Brush.TrayText", "Bevel.Brush.TrayText"),
            (StackGridPainter.FlyoutTextToken, Classic.CommonControls.SystemColors.ControlTextBrushKey),
            ("Bevel.Brush.ButtonHighlight", "Bevel.Brush.ButtonHighlight"),
            ("Bevel.Brush.ButtonShadow", "Bevel.Brush.ButtonShadow"),
            (Bevel.UI.ThemeTokens.BrushHighlight, Bevel.UI.ThemeTokens.BrushHighlight),
            (Bevel.UI.ThemeTokens.BrushHighlightText, Bevel.UI.ThemeTokens.BrushHighlightText),
        ];

        var tokens = new Dictionary<string, string>(keys.Length, StringComparer.Ordinal);
        if (Application.Current is not { } app) return tokens;

        foreach (var (key, resource) in keys)
        {
            if (!app.TryFindResource(resource, null, out var val)) continue;
            var color = val switch
            {
                ISolidColorBrush b => b.Color,
                // A token travels as one colour. Flat's highlight is a gradient; its first stop stands in.
                IGradientBrush { GradientStops.Count: > 0 } g => g.GradientStops[0].Color,
                Color c => c,
                _ => (Color?)null,
            };
            if (color is { } resolved) tokens[key] = resolved.ToString();
        }

        // The shell's UI FACE, not a colour (stacks-switchover Task 7). A surface paints its own
        // pixels in a DETACHED control tree, which inherits nothing from the application — so with
        // no font pushed its text falls back to Avalonia's default face, which on this shell's own
        // render came out aliased and blocky beside the identical text in a bar-rendered control.
        // The theme's font belongs in the same pushed map as the theme's colours for exactly the
        // reason §3.3 puts the colours there: a surface gets no automatic restyling, so anything it
        // must match has to travel. Carried as the family's string form, which
        // FontFamily.Parse reads back — including the "avares://...#Name" form of an embedded face.
        if (app.TryFindResource(ThemeTokens.FontUI, null, out var font) && font is FontFamily family)
            tokens[ThemeTokens.FontUI] = family.ToString();
        return tokens;
    }

    /// <summary>
    /// Forwards one primitive's input to its component's channel. Exists so a component that faults
    /// on input costs its own input event rather than an unobserved task exception — the plan
    /// delegate invokes this fire-and-forget from a UI-thread event handler, which must never await.
    /// </summary>
    private static async Task SendInputAsync(IComponentChannel channel, ComponentInput input)
    {
        try { await channel.SendAsync(input, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { TaskbarLog.Swallowed($"component input {input.PrimitiveKey}", ex); }
    }

    /// <summary>
    /// Routes one FrameReady notification into the slot's pixels. CROSS-THREAD: for a remote
    /// channel this runs on the bus poller thread (see IComponentChannel.FrameReady's doc), so this
    /// method itself touches only <see cref="SurfaceHost"/> (internally locked) and MUST NOT block
    /// waiting for the UI thread — the actual bitmap blit and InvalidateVisual are POSTED, not
    /// InvokeAsync'd, for exactly that reason.
    /// </summary>
    private void OnFrameReady(SurfaceFrame frame)
    {
        // Ownership and frame-ordering are enforced here, off the UI thread, same as every other
        // caller of TryAcceptFrame — it is safe from any thread (see SurfaceHost's own locking).
        if (!_surfaces.TryAcceptFrame(frame.InstanceId, frame.Slot, frame.Frame)) return;
        PostBlitFor(frame);
    }

    /// <summary>
    /// Posts the pixel blit for a frame <see cref="OnFrameReady"/> has ALREADY accepted. Split out
    /// from <see cref="OnFrameReady"/> (internal, not private — the same <c>InternalsVisibleTo</c>
    /// seam <see cref="RemoteComponentChannel.OnBusMessage"/> already uses) so a test can insert
    /// <see cref="SurfaceHost.MarkInert"/> between "frame accepted" and "blit posted" and
    /// deterministically reproduce fix round 1's Finding 2 ordering inversion from a genuine second
    /// thread, instead of relying on a flaky real-time race to land that exact interleaving.
    ///
    /// Fix round 1, Finding 2: the posted closure re-checks inertness AT PAINT TIME via <see
    /// cref="SurfaceHost.PaintTargetFor"/> — under the SAME lock <see cref="SurfaceHost.MarkInert"/>
    /// uses — rather than trusting the accept-time check `OnFrameReady` already did. Accepting and
    /// posting are not atomic, so a frame accepted while the instance was still live can have its
    /// blit run AFTER another thread's `MarkInert` clears the surface; without this re-check the
    /// stale pixels would repaint right back, permanently (no later clear ever runs, because
    /// `TryAcceptFrame` now refuses every further frame for that instance).
    ///
    /// Fix round 1, Finding 7: wrapped in try/catch — this is the one component-driven callback in
    /// this class that runs on a POSTED dispatcher job rather than inline, so nothing upstream (not
    /// `ComponentBusServer.OnReceiveReady`'s own try/catch around `MessageReceived`, not this
    /// method's own caller) is in the call stack to catch an exception thrown from inside it — e.g.
    /// a read against a disposed region. An uncaught exception here runs on the Avalonia dispatcher
    /// loop, which would take the whole shell down — exactly what spec §6 forbids a component from
    /// being able to do.
    ///
    /// <para>Task 3b, Finding 12: AT MOST ONE pending blit per surface. A component publishing
    /// faster than the UI thread drains would otherwise queue one full-surface <c>Marshal.Copy</c>
    /// job per frame and starve the bar — and every one but the last would be wasted work, since
    /// <see cref="SurfaceFrameReader.TryReadInto"/> always reads the transport's CURRENT front
    /// buffer rather than a queue. So a frame arriving while a blit is already queued for that
    /// surface marks nothing and queues nothing: the job already in flight picks up the newest
    /// frame when it runs. Coalescing is sound precisely because the transport is double-buffered
    /// rather than a FIFO.</para>
    /// </summary>
    internal void PostBlitFor(SurfaceFrame frame)
        => PostBlitFor(frame.InstanceId, frame.PrimitiveKey);

    /// <summary>
    /// As <see cref="PostBlitFor(SurfaceFrame)"/>, by surface identity alone. The frame NUMBER is
    /// deliberately not a parameter: the posted job always reads the transport's current front
    /// buffer (see this method's own doc on why coalescing is sound), so "repaint this surface from
    /// whatever it holds now" is the only thing a blit ever does.
    ///
    /// <para>Fix round 1, finding 1 (the last link). <see cref="PushAssignment"/> calls this right
    /// after registering a region, because a frame published BEFORE the bar knew the path has
    /// already been accepted and had its one blit CONSUMED reading a region that was not there yet —
    /// and nothing retries a blit that read nothing. MEASURED, and it took the frame count, the blit
    /// count and the region-directory listing in a failure message to see: a surface at exactly the
    /// right size, <c>blits=1</c>, the region file present on disk, zero painted pixels, nothing
    /// logged. Re-posting on registration is the honest recovery precisely because the transport is
    /// double-buffered rather than a queue: the newest frame is still sitting there to be read.</para>
    /// </summary>
    internal void PostBlitFor(string instanceId, string primitiveKey)
    {
        var reader = FrameReader;
        if (reader is null) return;   // nothing attached a surface region for this bar to read yet

        var surface = (instanceId, primitiveKey);
        lock (_pendingGate)
        {
            // Already queued: that job will read the newest front buffer, so a second one would do
            // identical work a frame later. Drop it.
            if (!_pendingBlits.Add(surface)) return;
        }
        Interlocked.Increment(ref _blitJobs);

        // Fix round 1, Finding 11. The mark is set OUTSIDE the job that clears it, so if the Post
        // itself fails the mark would stay set and that surface would never blit again — the one
        // piece of state here whose leak is permanent rather than self-healing. A throwing Post
        // releases it. The remaining case (the Post succeeds but the job never runs) is reachable
        // only at dispatcher shutdown, where a surface never blitting again is the correct outcome,
        // so it is deliberately not defended.
        try
        {
            PostBlit();
        }
        catch (Exception ex)
        {
            lock (_pendingGate) _pendingBlits.Remove(surface);
            TaskbarLog.Swallowed($"surface frame blit post {instanceId}:{primitiveKey}", ex);
        }

        void PostBlit() => Dispatcher.UIThread.Post(() =>
        {
            // Cleared BEFORE the read, never after: a frame published while this job is mid-copy
            // must be able to queue a FRESH job, or it would be dropped with no later frame to
            // supersede it — the surface would freeze on whatever this job happened to read. The
            // cost of clearing early is at most one redundant blit; the cost of clearing late is a
            // permanently stale surface, which is the failure this whole task exists to kill.
            lock (_pendingGate) _pendingBlits.Remove(surface);

            try
            {
                var target = _surfaces.PaintTargetFor(instanceId, primitiveKey);
                if (target is null) return;   // torn down, or marked inert, since the frame was accepted

                var key = SurfaceFrameReader.KeyFor(instanceId, primitiveKey);
                if (reader.TryReadInto(key, target.Value.Bitmap))
                    target.Value.Image.InvalidateVisual();
            }
            catch (Exception ex)
            {
                // Never TaskbarLog.Debug: that is gated on BEVEL_DEBUG_TASKBAR=1 and would make a
                // real failure invisible by default. Swallowed logs unconditionally.
                TaskbarLog.Swallowed($"surface frame blit {instanceId}:{primitiveKey}", ex);
            }
        });
    }

    /// <summary>
    /// Task 1 (bevel-4jmz): the ONE subscriber to <c>IComponentChannel.StateChanged</c>. Before this,
    /// every value-bearing primitive was frozen at whatever state <c>ConnectAsync</c> returned — a
    /// label never changed, a badge never changed — because the renderer resolves
    /// <c>state.Values[primitive.Key]</c> correctly but was never asked a second time. CROSS-THREAD,
    /// same caveat as <see cref="OnFrameReady"/>: for a remote channel this runs on the bus poller
    /// thread, so this method touches only the locked coalescing state below and MUST NOT touch any
    /// Avalonia control directly or block waiting for the UI thread — the actual apply is POSTED,
    /// not InvokeAsync'd, for exactly that reason.
    ///
    /// <para>Review Focus 1: a component publishing faster than the UI thread drains must coalesce
    /// like <see cref="OnFrameReady"/>/<see cref="PostBlitFor"/> already do — at most one pending
    /// apply job per INSTANCE (not per key: one ComponentState carries every key's current value
    /// together, so one job can apply all of them), with the queued job reading <see
    /// cref="_latestState"/> at the moment it actually runs rather than the state captured when it
    /// was queued. That is what makes "far fewer re-renders, but the LAST value wins" true at once:
    /// dropping a redundant job never drops the newest publish, because the newest publish already
    /// overwrote <see cref="_latestState"/> before this method decided whether to post.</para>
    /// </summary>
    private void OnStateChanged(ComponentState state)
    {
        bool shouldPost;
        lock (_stateGate)
        {
            // Unconditional overwrite: the latest publish always wins, whether or not a job is
            // already pending — this is the "double buffer" PostBlitFor's job reads from.
            _latestState[state.InstanceId] = state;
            shouldPost = _pendingStateApplies.Add(state.InstanceId);
        }
        if (!shouldPost) return;   // a job is already queued for this instance; it will pick up the above

        Interlocked.Increment(ref _stateApplyJobs);

        // Same discipline as PostBlitFor, Finding 11: the mark is set OUTSIDE the job that clears
        // it, so a throwing Post would otherwise leave this instance's state frozen forever.
        try
        {
            PostStateApply(state.InstanceId);
        }
        catch (Exception ex)
        {
            lock (_stateGate) _pendingStateApplies.Remove(state.InstanceId);
            TaskbarLog.Swallowed($"component state apply post {state.InstanceId}", ex);
        }
    }

    /// <summary>
    /// Posts the UI-thread job that applies whatever <see cref="_latestState"/> holds for <paramref
    /// name="instanceId"/> at the moment the job actually runs — not the state that was current when
    /// <see cref="OnStateChanged"/> queued it. Split out so a test can drive it directly, same reason
    /// <see cref="PostBlitFor"/> is internal rather than private.
    /// </summary>
    internal void PostStateApply(string instanceId) => Dispatcher.UIThread.Post(() =>
    {
        ComponentState? latest;
        lock (_stateGate)
        {
            // Cleared BEFORE the read, never after — identical reasoning to PostBlitFor: a state
            // published while this job is mid-apply must be able to queue a FRESH job, or it would
            // be dropped with no later publish to supersede it and the slot would freeze on
            // whatever this job happened to read.
            _pendingStateApplies.Remove(instanceId);
            _latestState.TryGetValue(instanceId, out latest);
        }
        if (latest is null) return;

        // Last checkpoint, same as ApplyCoreAsync's own UI-thread hop: a dispose that won the race
        // against this job leaves the panel alone rather than mutating a torn-down host.
        if (IsDisposed) return;

        try { ApplyState(latest); }
        catch (Exception ex) { TaskbarLog.Swallowed($"component state apply {instanceId}", ex); }
    });

    /// <summary>
    /// Applies one published <see cref="ComponentState"/> to the already-built slot for its
    /// instance, IN PLACE — never by rebuilding the slot (see this class's own and
    /// <see cref="ComponentSlot"/>'s docs on why: a rebuild would discard focus, close an open
    /// flyout, and throw away a surface's <c>Image</c>/<c>WriteableBitmap</c>). Runs only from the
    /// UI thread, via <see cref="PostStateApply"/>.
    /// </summary>
    private void ApplyState(ComponentState state)
    {
        // Review Focus 2: Inert arriving after the slot is already live must move it to the SAME
        // placeholder ApplyCoreAsync would have built at connect time — today that transition only
        // happens at apply time, which is exactly the gap this closes.
        if (state.Inert)
        {
            TransitionToInert(state.InstanceId);
            return;
        }

        // Task 2 (bevel-k3pr): a LATER publish can rename or re-tooltip a live slot — the case a
        // folder stack actually relies on when the user renames its folder. Updates the already-
        // built host in place, through the SAME fallback ComponentSlot.Live itself uses at build
        // time, so a publish that stops sending AccessibleName falls back to the manifest
        // DisplayName again rather than freezing on whatever name was announced first.
        if (_slots.Find(s => s.InstanceId == state.InstanceId && !s.IsInert) is { } liveSlot &&
            _liveInstances.TryGetValue(state.InstanceId, out var instance) &&
            _registry.TryResolve(instance.TypeId, out var type))
        {
            ComponentSlot.ApplyIdentity(liveSlot.Content, state, type);
        }

        // A hand-built ComponentState can have a null Values (see ComponentState's own doc, and the
        // one other place the renderer already guards this) — nothing to apply, and nothing to
        // throw over.
        if (state.Values is null) return;

        foreach (var (key, value) in state.Values)
        {
            // A published key with no corresponding primitive — a component that publishes more
            // than its manifest declared a view for — is ignored rather than throwing. TryApplyValue
            // itself also returns false for a primitive that has no live value to take (a separator,
            // a glyph); both are silent, deliberate misses, not errors.
            if (_renderTargets.TryGet(state.InstanceId, key, out var control))
                PrimitiveRenderer.TryApplyValue(control, value);
        }
    }

    /// <summary>
    /// Moves one instance's LIVE slot to the placeholder <see cref="ComponentSlot.Inert"/> builds —
    /// visible and keyboard-focusable, the same one a component that failed at connect time gets —
    /// rather than leaving stale content on screen for a component that has since failed. Replaces
    /// only this one slot's entry in <see cref="_slots"/> and <see cref="_panel"/>'s children, at
    /// its existing index, so every sibling slot is left completely alone.
    /// </summary>
    private void TransitionToInert(string instanceId)
    {
        var idx = _slots.FindIndex(s => s.InstanceId == instanceId && !s.IsInert);
        if (idx < 0) return;   // already inert (or transitioned already), or no such slot any more

        if (!_liveInstances.TryGetValue(instanceId, out var instance)) return;

        // The manifest, so the placeholder's accessible name reads type.DisplayName rather than the
        // raw TypeId (ComponentSlot.Inert's own doc) — resolved fresh rather than cached, since
        // nothing here is on a hot path and the registry's contents do not change at runtime.
        _registry.TryResolve(instance.TypeId, out var type);
        var inertSlot = ComponentSlot.Inert(instance, "This component stopped responding.", type);

        _slots[idx] = inertSlot;
        if (Arrange is null) _panel.Children[idx] = inertSlot.Content;

        // The old slot's controls are gone from the panel; nothing may publish into them again.
        _renderTargets.Remove(instanceId);
        _liveInstances.Remove(instanceId);
        // Dropped with the live instance it describes (fix round 3), so a later re-apply cannot
        // match this id against a build signature whose slot has already been replaced by the inert
        // placeholder — that would "reuse" a control the user is looking at a failure message in.
        _builtWith.Remove(instanceId);
        Arrange?.Invoke(_slots);
    }
}
