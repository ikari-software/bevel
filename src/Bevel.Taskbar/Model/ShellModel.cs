using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.UI;

namespace Bevel.Taskbar;

/// <summary>
/// The shell's background model service (bevel-d2z). Owns the live, observable projections the
/// taskbar and Start menu bind to — the open windows and the installed programs — and keeps
/// them current off the UI thread. PAL events (window opened/closed/changed) arrive on gRPC /
/// poll worker threads; the heavy work (enumeration, icon rendering/decoding) runs on the
/// thread pool; only the cheap collection mutation and the finished-bitmap assignment marshal
/// onto the dispatcher. Core rule: never block the UI thread.
///
/// The view is now a thin data-bound reflection of these collections — no hand-rolled
/// UpsertButton / Items.Add / re-layout in reaction to each event.
/// </summary>
public sealed class ShellModel : IDisposable
{
    private TrayFeed? _trayFeed;
    internal TrayFeed? SharedTray(ISystemTrayHost? host)
    {
        if (host == null) return null;
        if (_trayFeed == null || _trayFeed.IsDisposed) _trayFeed = new TrayFeed(host);
        return _trayFeed;
    }

    private readonly IWindowManager? _windows;
    private readonly IAppEnvironment? _appEnv;
    private readonly IconLoader _icons;
    private readonly IShellConnectionStatus? _connection;
    /// <summary>Platform unread/attention badges (bevel-ijln). Null when the host publishes none —
    /// then no button ever shows a pill; counts are never inferred.</summary>
    private readonly IAppBadgeSource? _badges;
    private CancellationTokenSource? _cts;
    /// <summary>Live token source of the reconcile loop's between-passes wait, cancelled to wake it
    /// early (a reconnect pokes it so the strip re-syncs at once, not after the next interval).</summary>
    private CancellationTokenSource? _reconcileWait;
    private bool _started;
    private bool _disposed;
    /// <summary>Last known focused window; reconcile keeps this when the snapshot omits focus.</summary>
    private string? _focusedWindowId;

    // Counts window events and focus claims, so a poll that began before one of them cannot undo it.
    private long _revision;
    private long _focusedAt;
    private long Touch() => Interlocked.Increment(ref _revision);

    /// <summary>Decoded window-icon bitmaps keyed by a content hash of the PNG bytes (bevel-gww.8),
    /// so byte-identical app icons across many windows are decoded once and shared. Emptied when full: an app
    /// that animates its icon would otherwise grow it forever, and buttons keep the bitmaps they show.</summary>
    private readonly ConcurrentDictionary<long, Bitmap> _windowIconCache = new();
    internal const int WindowIconCacheLimit = 256;

    /// <summary>Open foreign windows, one entry per taskbar button. UI-thread-owned.</summary>
    public ObservableCollection<TaskItemViewModel> Windows { get; } = new();
    public DesktopToggle Desktop { get; }
    public ActivityCenter Activity { get; }
    internal bool CanArrange => _windows?.Capabilities.SupportsReposition == true;

    /// <summary>Installed applications for the Start menu's Programs cascade. UI-thread-owned.</summary>
    public ObservableCollection<ProgramItemViewModel> Programs { get; } = new();

    /// <summary>The curated Start-menu left column: newly-added apps on top, then the most-frequently-used,
    /// capped to <see cref="FrequentCap"/>. Recomputed in place when Programs or usage changes.</summary>
    public ObservableCollection<ProgramItemViewModel> FrequentPrograms { get; } = new();

    private readonly ProgramUsageStore _usage;
    private int _frequentCap = 6;

    /// <summary>Max entries shown in <see cref="FrequentPrograms"/> (configurable via settings; default 6).</summary>
    public int FrequentCap
    {
        get => _frequentCap;
        set { var v = Math.Max(1, value); if (v == _frequentCap) return; _frequentCap = v; RecomputeFrequent(); }
    }

    /// <summary>bevel-xrx6: when true, apps with an open window are excluded from the frequent column
    /// (they're already on the taskbar), and the column backfills from the remaining ranking up to the
    /// cap. Pushed from settings (taskbarStartMenuFrequentExcludeOpen, default true).</summary>
    public bool FrequentExcludeOpen
    {
        get => _frequentExcludeOpen;
        set { if (value == _frequentExcludeOpen) return; _frequentExcludeOpen = value; RecomputeFrequent(); }
    }
    private bool _frequentExcludeOpen = true;

    /// <summary>Cached set of open windows' app keys (bundle id when known, else app name) — compared by
    /// SetEquals on every window add/remove so a title-only change never triggers a recompute
    /// (bevel-xrx6).</summary>
    private HashSet<string>? _openAppKeys;

    private void RecomputeOpenAppKeys()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in Windows)
        {
            if (w.BundleId is { } b) keys.Add(b);
            if (w.AppId is { } a) keys.Add(a);
        }
        if (_openAppKeys is null || !_openAppKeys.SetEquals(keys))
        {
            _openAppKeys = keys;
            RecomputeFrequent();
        }
    }

    /// <summary>
    /// False until the first installed-apps enumeration finishes (success, failure, or no app
    /// environment), then latched true. Lets the Start menu tell "still loading" (empty + not yet
    /// loaded → "(Loading…)") apart from "genuinely no apps" (empty + loaded → "(No programs
    /// found)"), rather than showing a bare empty cascade during the brief enumeration window.
    /// </summary>
    public bool ProgramsLoaded { get; private set; }

    /// <summary>Raised on the UI thread the moment <see cref="ProgramsLoaded"/> latches true.</summary>
    public event Action? ProgramsLoadedChanged;

    public ShellModel(IWindowManager? windows, IAppEnvironment? appEnv, IIconProvider? icons,
        IShellConnectionStatus? connection = null, ProgramUsageStore? usage = null,
        IAppBadgeSource? badges = null)
    {
        Desktop = new DesktopToggle(Windows);
        Activity = new ActivityCenter(Windows);
        _windows = windows;
        _appEnv = appEnv;
        _icons = new IconLoader(icons);
        _connection = connection;
        _usage = usage ?? new ProgramUsageStore();
        _badges = badges;
        Programs.CollectionChanged += (_, _) =>
        {
            _catalog = null;
            if (_programsBatchDepth == 0) RecomputeFrequent();
        };
    }

    // bevel-ujx8(2): while a Programs batch (one Reconcile) is running, each CollectionChanged event
    // must NOT trigger a full RecomputeFrequent — one at scope exit is enough.
    private int _programsBatchDepth;

    private IDisposable BeginProgramsBatch()
    {
        _programsBatchDepth++;
        return new ProgramsBatchScope(this);
    }

    private sealed class ProgramsBatchScope : IDisposable
    {
        private ShellModel? _m;
        public ProgramsBatchScope(ShellModel m) => _m = m;
        public void Dispose()
        {
            var m = _m; _m = null;
            if (m is null) return;
            if (--m._programsBatchDepth == 0) m.RecomputeFrequent();
        }
    }

    /// <summary>The shared off-thread icon loader, for view-models that render their own icons.</summary>
    public IconLoader Icons => _icons;

    /// <summary>Minimizes every tracked window — the "Show desktop" action (bevel-cust). Best-effort:
    /// per-window failures are swallowed so one stuck window doesn't abort the rest.</summary>
    public async System.Threading.Tasks.Task MinimizeAllAsync()
    {
        if (_windows is null) return;
        var snapshot = new System.Collections.Generic.List<TaskItemViewModel>(Windows);
        foreach (var w in snapshot)
        {
            try { await _windows.MinimizeAsync(w.Id); }
            catch { /* best-effort */ }
        }
    }

    /// <summary>Repositions the arrangeable windows — not minimized, fullscreen, on another Space, or
    /// app-presence — into the rects <paramref name="layout"/> produces for <paramref name="area"/>
    /// (bevel-apm Cascade/Tile). Repositioning runs off the UI thread via Task.Run; per-window failures
    /// are swallowed so one stuck window doesn't abort the rest (same discipline as MinimizeAllAsync).</summary>
    public async System.Threading.Tasks.Task ArrangeAsync(
        Func<PalRect, int, IReadOnlyList<PalRect>> layout, PalRect area)
    {
        if (_windows is null) return;
        var targets = Windows
            .Where(w => !w.IsMinimized && !w.IsFullscreen && !w.IsOnOtherSpace && !w.IsAppPresence)
            .ToList();
        if (targets.Count == 0) return;
        var rects = layout(area, targets.Count);
        await System.Threading.Tasks.Task.Run(async () =>
        {
            for (var i = 0; i < targets.Count && i < rects.Count; i++)
            {
                try { await _windows.RepositionAsync(targets[i].Id, rects[i]); }
                catch { /* best-effort */ }
            }
        });
    }

    /// <summary>PNG thumbnail of a window for hover previews (bevel-cust); null if unavailable. The
    /// token lets the caller bound a hung capture with a timeout (review: reliability).</summary>
    public System.Threading.Tasks.Task<byte[]?> CaptureWindowAsync(
        ForeignWindowId id, int maxWidth, int maxHeight, System.Threading.CancellationToken ct = default)
        => _windows?.CaptureWindowAsync(id, maxWidth, maxHeight, ct)
           ?? System.Threading.Tasks.Task.FromResult<byte[]?>(null);

    /// <summary>Every Mission Control Space on every display (bevel-44vg SPIKE, dev-flagged menu):
    /// empty when the PAL has no such verb or the helper is down — the caller then omits the
    /// "Move to Space" submenu entirely rather than showing a dead one. <paramref name="windowId"/>
    /// names the window whose current Space comes back as <see cref="SpaceList.WindowSpaceId"/>.</summary>
    public async System.Threading.Tasks.ValueTask<SpaceList> ListSpacesAsync(
        ForeignWindowId? windowId = null, System.Threading.CancellationToken ct = default)
        => _windows is null
            ? new SpaceList(Array.Empty<SpaceInfo>())
            : await _windows.ListSpacesAsync(windowId, ct).ConfigureAwait(false);

    /// <summary>
    /// Subscribes to PAL window events and starts the reconcile loop — everything the taskbar
    /// STRIP needs. Idempotent. Call before starting the window manager's stream/poll so the initial
    /// snapshot is captured; existing windows are also seeded directly in case the stream races.
    /// The installed-apps EVENT subscription also lives here (event-only, free) so a broadcast between
    /// Start() and the deferred kick can't be missed; only the enumeration itself is deliberately NOT
    /// kicked here — see <see cref="StartProgramsAsync"/> (bevel-qf95).
    /// </summary>
    public void Start()
    {
        if (_started || _disposed) return;
        _started = true;

        // Live installed-apps: subscribed in Start() (not in StartProgramsAsync) so the gap between
        // Start() and the Opened/ContextIdle-posted kick cannot miss a broadcast (ce-review bevel-qf95).
        if (_appEnv is not null)
            _appEnv.InstalledAppsChanged += OnInstalledAppsChanged;

        if (_windows is not null)
        {
            _windows.WindowOpened += OnWindowOpened;
            _windows.WindowChanged += OnWindowChanged;
            _windows.ForegroundChanged += OnForegroundChanged;
            _windows.WindowClosed += OnWindowClosed;
            _cts = new CancellationTokenSource();
            _ = ReconcileLoopAsync(_cts.Token);

            // Inbound reconnect recovery: the core re-pushes its snapshot on reconnect, but a window
            // that CLOSED during the gap isn't in it, so it would linger until the next reconcile.
            // Poke the loop the moment the link is back so the full add/remove reconcile runs at once.
            if (_connection is not null)
                _connection.ConnectionChanged += OnConnectionChanged;
        }
    }

    /// <summary>
    /// Kicks the off-thread enumeration of installed apps (the Start menu's Programs population and
    /// its icon rendering). Split from <see cref="Start"/> so the taskbar can run it AFTER the first
    /// paint (bevel-qf95): the strip's window events and reconcile loop start immediately, the app
    /// enumeration does not compete with first paint. Live app changes are already subscribed in
    /// <see cref="Start"/>; the connect-time snapshot also lands on that handler, so this only needs to
    /// run the enumeration. Idempotent.
    /// </summary>
    public void StartProgramsAsync()
    {
        if (_programsStarted || _disposed) return;
        _programsStarted = true;

        _ = LoadProgramsAsync();
    }

    // Check-then-set in StartProgramsAsync is atomic in practice because the guard has UI-thread
    // affinity by contract: every kick (the Opened post, the ContextIdle fallback post in App, tests)
    // runs on the UI thread, so no two kicks can interleave between the check and the set.
    private bool _programsStarted;

    /// <summary>UI thread. Diffs <see cref="Programs"/> in place against <paramref name="apps"/>, keyed by
    /// app id: a re-enumeration (app installed/removed) keeps every surviving item's view-model — and so its
    /// menu container, loaded icon and the menu's scroll position — instead of a Clear() that rebuilds them
    /// all. Batched, so CreateProgram's per-app MarkSeen writes collapse to one file write and the per-item
    /// CollectionChanged events recompute FrequentPrograms once, not per app.</summary>
    private void ReconcilePrograms(IReadOnlyList<InstalledApp> apps)
    {
        using (_usage.BeginBatch())
        using (BeginProgramsBatch())
        {
            // An updated app keeps its id but can change its name, icon or target. Swap in a fresh item.
            var latest = new Dictionary<string, InstalledApp>(apps.Count);
            foreach (var app in apps) latest.TryAdd(app.AppId, app);
            for (var i = 0; i < Programs.Count; i++)
                if (latest.TryGetValue(Programs[i].AppId, out var app) && app != Programs[i].App)
                    Programs[i] = CreateProgram(app);

            ObservableReconciler.Reconcile(
                Programs, apps,
                keyOf: vm => vm.AppId,
                sourceKeyOf: a => a.AppId,
                create: CreateProgram);
        }
    }

    private void OnInstalledAppsChanged(object? _, IReadOnlyList<InstalledApp> apps) => Post(() =>
    {
        // A restarted core reports an empty list until it has looked. That never means "no apps".
        if (_disposed || apps.Count == 0) return;
        ReconcilePrograms(apps);
        MarkProgramsLoaded();
        // bevel-be86 review: retry pinned icon loads on EVERY installed-apps change, not only the
        // one-shot ProgramsLoaded latch — an app installed (or first enumerated) after startup must
        // still get its pinned button's icon.
        RetryPinnedIcons();
    });

    // ── Windows ─────────────────────────────────────────────────────────

    /// <summary>
    /// Authoritative backstop for the event stream: seeds the initial list, then every
    /// <see cref="ReconcileInterval"/> enumerates the live windows off-thread and — on the UI
    /// thread — prunes any button whose window is gone and upserts the rest. Events keep the
    /// strip instant; this guarantees a stale button (a missed Close for a transient dialog like
    /// "Open" or "Profiles") can't linger, which pure event-handling can't promise.
    /// </summary>
    private async Task ReconcileLoopAsync(CancellationToken ct)
    {
        // Backoff until the FIRST successful enumerate (bevel-pa3j). The steady-state 2s cadence is
        // right for a backstop, but it was also the cost of a near-miss at boot: this loop starts
        // before the core's Swift helper has finished connecting, so the first tick usually throws,
        // and the strip then stayed empty for a full 2s even if the helper came up 20ms later. Once
        // we have ANY successful enumerate the loop is purely a safety net again, so it drops to the
        // flat interval rather than keeping a fast poll alive for the rest of the session.
        var settled = false;
        var backoff = FirstReconcileBackoff;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var since = Interlocked.Read(ref _revision);
                var live = await _windows!.EnumerateAsync(ct).ConfigureAwait(false);
                // Unread badges ride the same backstop tick (bevel-ijln). Read off-thread — on macOS
                // this walks the Dock's accessibility tree, a synchronous cross-process hop — and pass
                // only the finished key→label index to the UI thread. A badge failure must not cost the
                // window reconcile, so it is caught separately and simply yields no badges this tick.
                Dictionary<string, string> badgeIndex;
                try
                {
                    badgeIndex = _badges is null
                        ? new Dictionary<string, string>()
                        : TaskBadges.Index(await _badges.GetBadgesAsync(ct).ConfigureAwait(false));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    TaskbarLog.Swallowed("BadgePoll", ex);
                    badgeIndex = new Dictionary<string, string>();
                }

                Post(() =>
                {
                    Reconcile(live, since);
                    ApplyBadges(badgeIndex);
                });
                settled = true;   // the window source answered — back to the steady backstop cadence
            }
            // Only OUR shutdown ends the loop (bevel-bg5o). Every IPC command carries its own 5 s deadline
            // (ShellCoreClient.SendAsync), and a slow ListWindows surfaces as an OperationCanceledException
            // that is NOT ct. Treating that as shutdown killed this backstop for the rest of the session:
            // from then on nothing pruned the strip, and any window whose Close the event stream missed
            // stayed as a ghost button until restart. A timeout is "unavailable" — retry next tick.
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { TaskbarLog.Swallowed("ReconcileLoop", ex); } // helper not up / timed out — retry next tick

            // Interruptible wait: OnConnectionChanged cancels this to force an immediate re-enumerate
            // on reconnect. A linked source keeps real shutdown (ct) distinct from a poke.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Volatile.Write(ref _reconcileWait, wait);
            var delay = settled ? ReconcileInterval : backoff;
            if (!settled)
            {
                var doubled = backoff + backoff;
                backoff = doubled < ReconcileInterval ? doubled : ReconcileInterval;
            }
            try { await Task.Delay(delay, wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { /* poked by a reconnect — reconcile now */ }
            finally { Volatile.Write(ref _reconcileWait, null); }
        }
    }

    /// <summary>Reconnect handler: on link-up, wake the reconcile loop so it re-enumerates and prunes
    /// anything that changed during the outage immediately. Fires off a transport thread.</summary>
    private void OnConnectionChanged(object? sender, bool connected)
    {
        if (!connected) { Post(Desktop.Invalidate); return; }
        var wait = Volatile.Read(ref _reconcileWait);
        if (wait is null) return;
        try { wait.Cancel(); } catch (ObjectDisposedException) { /* loop advanced past this wait */ }
    }

    /// <summary>UI thread. Prune windows absent from the fresh enumeration; upsert the present.
    /// <paramref name="since"/> is the revision when the enumeration began: anything an event changed after
    /// that is newer than this list, so it keeps its button and its focus until the next pass.</summary>
    private void Reconcile(IReadOnlyList<ForeignWindow> live, long since)
    {
        if (_disposed) return;

        // Desired button set, ordered to hold the strip STABLE. The helper enumerates in CG
        // z-order — which reshuffles on every focus change — so we must not let the reconciler
        // reorder buttons to match it: rank surviving buttons by their current slot (a stable
        // OrderBy keeps them put) and append genuinely new windows in enumeration order. A window
        // earns a slot if it has a title/app id, or if it already owns a button and is still alive
        // (so a transient empty-title rename doesn't yank an existing button).
        var slotOf = new Dictionary<string, int>(Windows.Count);
        for (var i = 0; i < Windows.Count; i++)
            slotOf[Windows[i].Id.Value] = i;

        var desired = live
            .Where(w => EarnsButton(w) || slotOf.ContainsKey(w.Id.Value))
            .OrderBy(w => slotOf.TryGetValue(w.Id.Value, out var s) ? s : int.MaxValue)
            .ToList();

        // Reconcile is the 2s backstop; log only when it actually changes the button SET (add/remove),
        // not on every no-op tick — a set delta here is what reflows the strip.
        var desiredIds = new HashSet<string>(desired.Select(w => w.Id.Value));
        var added = desired.Where(w => !slotOf.ContainsKey(w.Id.Value)).ToList();
        var removed = Windows.Where(vm => !vm.IsClosing && vm.TouchedAt <= since && !desiredIds.Contains(vm.Id.Value)).ToList();
        if (added.Count > 0 || removed.Count > 0)
        {
            TaskbarLog.Debug($"RECONCILE (2s backstop) live={live.Count} desired={desired.Count} " +
                $"+[{string.Join(", ", added.Select(w => $"'{w.Title}'/{w.Id.Value}"))}] " +
                $"-[{string.Join(", ", removed.Select(vm => $"'{vm.Title}'/{vm.Id.Value}"))}]");
        }

        // Fold onto the shared keyed in-place diff. onRemove: BeginExit gives vanished windows the
        // XP exit animation and defers the actual removal; update: revive + refresh a survivor in
        // place (a re-add of a closing id revives its exact VM/container instead of rebuilding).
        ObservableReconciler.Reconcile(
            Windows, desired,
            keyOf: vm => vm.Id.Value,
            sourceKeyOf: w => w.Id.Value,
            create: CreateItem,
            update: (vm, w) => { if (EarnsButton(w)) ApplyUpdate(vm, w); },
            onRemove: (vm, commit) =>
            {
                if (vm.TouchedAt > since) return;
                vm.StopAttention();   // bevel-qb19 review: a vanished window's attention dies with its button (the event path does this in Remove)
                BeginExit(vm, () => { commit(); RecomputeOpenAppKeys(); });   // bevel-xrx6
            });

        RecomputeOpenAppKeys();   // bevel-xrx6: the reconciled set may have changed
        var liveIds = new HashSet<string>(live.Select(w => w.Id.Value));
        if (_focusedAt <= since) ApplyFocusFromSnapshot(live, liveIds);
    }

    /// <summary>
    /// Reconcile-time focus: apply a snapshot when it names a focused window; otherwise keep
    /// the sticky projection so a transient all-false enumeration does not clear every button.
    /// </summary>
    private void ApplyFocusFromSnapshot(IReadOnlyList<ForeignWindow> live, HashSet<string> liveIds)
    {
        if (TaskbarLog.IsEnabled)
        {
            var focusedInSnap = live.Where(w => w.IsFocused).Select(w => $"'{w.Title}'").ToList();
            var minimizedInSnap = live.Where(w => w.IsMinimized).Select(w => $"'{w.Title}'").ToList();
            TaskbarLog.Debug($"SNAPSHOT focus=[{string.Join(", ", focusedInSnap)}] " +
                $"minimized=[{string.Join(", ", minimizedInSnap)}]");
        }
        var snapshotFocus = live.FirstOrDefault(w => w.IsFocused)?.Id.Value;
        if (snapshotFocus is not null)
        {
            ProjectFocus(snapshotFocus);
            return;
        }

        if (_focusedWindowId is not null)
            ProjectFocus(liveIds.Contains(_focusedWindowId) ? _focusedWindowId : null);
    }

    private void OnWindowOpened(object? sender, ForeignWindow w) => Post(() =>
    {
        if (TaskbarLog.IsEnabled) TaskbarLog.Debug($"event=WindowOpened {Meta(w)}");
        Upsert(w);
        if (w.IsFocused)
            ApplyExclusiveFocus(w.Id.Value);
    });

    /// <summary>Title/minimize/frame updates only — focus is not applied here.</summary>
    private void OnWindowChanged(object? sender, ForeignWindow w) => Post(() =>
    {
        if (TaskbarLog.IsEnabled) TaskbarLog.Debug($"event=WindowChanged {Meta(w)}");
        Upsert(w);
    });

    private void OnForegroundChanged(object? sender, ForeignWindow w) => Post(() =>
    {
        if (TaskbarLog.IsEnabled) TaskbarLog.Debug($"event=ForegroundChanged {Meta(w)}");
        // No window: the user went to the desktop, so no button stays pressed.
        if (w.Id == ForeignWindow.None.Id) { ApplyExclusiveFocus(null); return; }
        Upsert(w);
        if (w.IsFocused)
            ApplyExclusiveFocus(w.Id.Value);
    });
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(2);

    /// <summary>First retry delay while the window source has never answered (bevel-pa3j); doubles
    /// up to <see cref="ReconcileInterval"/>, then stops mattering once a tick succeeds. Internal so
    /// the backoff test asserts against the real value instead of a copy of it.</summary>
    internal static readonly TimeSpan FirstReconcileBackoff = TimeSpan.FromMilliseconds(150);

    /// <summary>UI thread. Exactly one taskbar button may appear pressed at a time. Also the
    /// optimistic-click entry point for <see cref="TaskItemViewModel"/> (bevel-c04q / bevel-yslj).</summary>
    internal void ClaimFocus(string? focusedId) => ApplyExclusiveFocus(focusedId);

    /// <summary>UI thread. Focus from an event or a click, which outranks any poll already under way.</summary>
    private void ApplyExclusiveFocus(string? focusedId)
    {
        _focusedAt = Touch();
        ProjectFocus(focusedId);
    }

    /// <summary>UI thread. Exactly one taskbar button may appear pressed at a time.</summary>
    private void ProjectFocus(string? focusedId)
    {
        if (TaskbarLog.IsEnabled && _focusedWindowId != focusedId)
        {
            var title = Find(focusedId ?? "")?.Title ?? "(none)";
            TaskbarLog.Debug($"FOCUS -> id={focusedId ?? "(null)"} title='{title}'");
            TaskbarLog.Debug($"APPLYFOCUS vms=[{string.Join(",", Windows.Select(v => $"{v.Id.Value}={v.IsFocused}"))}]");
        }
        _focusedWindowId = focusedId;
        foreach (var vm in Windows)
            vm.SetFocused(vm.Id.Value == focusedId);
    }

    private void OnWindowClosed(object? sender, ForeignWindow w) => Post(() =>
    {
        if (TaskbarLog.IsEnabled) TaskbarLog.Debug($"event=WindowClosed {Meta(w)}");
        if (_focusedWindowId == w.Id.Value)
            ApplyExclusiveFocus(null);
        Remove(w.Id.Value);
    });

    /// <summary>Single-window upsert for the instant event path (open/change/foreground). The
    /// full-set backstop goes through <see cref="Reconcile"/> and the shared reconciler instead.</summary>
    private void Upsert(ForeignWindow w)
    {
        if (_disposed || !EarnsButton(w)) return;

        var vm = Find(w.Id.Value);
        if (vm is not null)
            ApplyUpdate(vm, w);
        else if (_windows is not null)
        {
            if (TaskbarLog.IsEnabled) TaskbarLog.Debug($"ADD button (Upsert) {Meta(w)} -> count {Windows.Count + 1}");
            Windows.Add(vm = CreateItem(w));
        }
        if (vm is not null) vm.TouchedAt = Touch();
        RecomputeOpenAppKeys();   // bevel-xrx6: open-app set may have changed → frequent column
    }

    /// <summary>Single-window remove for the instant event path — hands the button to the same
    /// deferred exit animation the reconciler's onRemove hook uses.</summary>
    private void Remove(string id)
    {
        if (Find(id) is { } vm)
        {
            TaskbarLog.Debug($"REMOVE button (event) id={id} title='{vm.Title}' -> exit-anim");
            vm.StopAttention();   // bevel-qb19: a closed window's attention request dies with its button
            BeginExit(vm, () => { Windows.Remove(vm); RecomputeOpenAppKeys(); });   // bevel-xrx6
        }
    }

    /// <summary>A window earns a button once it has at least a title or an app id.</summary>
    private static bool EarnsButton(ForeignWindow w) =>
        !(string.IsNullOrEmpty(w.Title) && string.IsNullOrEmpty(w.AppId));

    /// <summary>Linear scan by stable native id — the collection is taskbar-sized.</summary>
    private TaskItemViewModel? Find(string id)
    {
        foreach (var vm in Windows)
            if (vm.Id.Value == id) return vm;
        return null;
    }

    /// <summary>Builds a button for a newly-seen window. It enters at Width/Opacity 0 (the VM
    /// defaults); the view's next layout pass pushes the target width and Opacity 1 so the
    /// template's transition grows it in (XP-style). Icon is decoded off-thread. App-presence entries
    /// grow in like any button: the ones running at boot now ride the FIRST snapshot with the real
    /// windows (the helper seeds them in ListWindows, bevel-p7ia), so only a genuine later arrival animates.</summary>
    private TaskItemViewModel CreateItem(ForeignWindow w)
    {
        LearnBundlePath(w);   // bevel-be86: feeds the pinned-app icon/path lookup
        var vm = new TaskItemViewModel(w, _windows!, claimFocus: ClaimFocus);
        RefreshAppName(vm);
        LoadWindowIcon(vm, w.IconPng); // decode off-thread, assign on UI thread
        // Seed the unread pill from the last poll (bevel-ijln) so a button born on the instant event
        // path already carries its app's badge instead of waiting out the next backstop tick.
        vm.ApplyBadge(TaskBadges.Lookup(vm, _badgeIndex));
        return vm;
    }

    /// <summary>Last badge snapshot, UI-thread-owned: applied to the strip each poll and used to seed
    /// buttons created between polls. Empty when no source is wired (bevel-ijln).</summary>
    private IReadOnlyDictionary<string, string> _badgeIndex = new Dictionary<string, string>();

    // ── Pinned apps (bevel-be86) ────────────────────────────────────────
    //
    // A pinned app with no window gets a synthetic button built here (the projector asks via
    // <see cref="CreatePinnedItem"/>). It renders like an app-presence entry but launches on click.

    /// <summary>Bundle path learned from any window/presence entry that carried one — a pinned app
    /// that is not running has no window to learn from, so this map (fed by the apps that DO run)
    /// is where its icon path comes from.</summary>
    private readonly Dictionary<string, string> _bundlePathById = new(StringComparer.Ordinal);

    /// <summary>Pinned-button VMs created so far, keyed by bundle id — reused across re-plans so the
    /// button keeps its identity (and its loaded icon) instead of rebuilding.</summary>
    private readonly Dictionary<string, TaskItemViewModel> _pinnedByBundle = new(StringComparer.Ordinal);

    /// <summary>Records a window's bundle id → bundle path pairing so a pinned (currently windowless)
    /// app can still resolve its icon + "Show in Finder" path. UI thread.</summary>
    private void LearnBundlePath(ForeignWindow w)
    {
        if (w.BundleId is not { Length: > 0 } b || string.IsNullOrWhiteSpace(w.BundlePath)) return;
        if (_bundlePathById.TryGetValue(b, out var known) && known == w.BundlePath) return;
        _bundlePathById[b] = w.BundlePath!;
        if (_pinnedByBundle.TryGetValue(b, out var pin) && pin.IconSource is null) LoadPinnedIcon(pin, b);
    }

    /// <summary>Resolves an icon path for a pinned bundle id: the learned bundle path when known, else the
    /// installed-apps entry whose id or window id EXACTLY equals the pin key (on macOS InstalledApp.AppId is
    /// the bundle PATH and WindowAppId the bundle id). No display-name fallback (bevel-be86 review): matching by
    /// friendly name let a crafted pin render another app's icon + label while launching something else —
    /// pins resolve by exact bundle-id / bundle-path match only.</summary>
    private string? PinnedIconPath(string bundleId)
    {
        if (!TaskbarLaunchKeys.IsCatalog(bundleId) && _bundlePathById.TryGetValue(bundleId, out var learned))
            return learned;
        return PinnedProgram(bundleId)?.IconPath;
    }

    private ProgramItemViewModel? PinnedProgram(string key) => TaskbarLaunchKeys.IsCatalog(key)
        ? ResolveCatalog(key)
        : Programs.FirstOrDefault(p => string.Equals(p.AppId, key, StringComparison.Ordinal) ||
                                       string.Equals(p.WindowAppId, key, StringComparison.Ordinal));

    /// <summary>bevel-be86: builds (or returns the cached) taskbar button for a PINNED app that has no
    /// window and no running-windowless presence entry. The VM is app-presence-shaped (id
    /// <c>app:&lt;bundle&gt;</c>, dim + label) but carries a launch hook, so a click LAUNCHES the app
    /// rather than activating it. Icon loads off-thread when a path resolves.</summary>
    public TaskItemViewModel CreatePinnedItem(string bundleId)
    {
        if (_pinnedByBundle.TryGetValue(bundleId, out var existing)) return existing;
        var name = LauncherTitle(bundleId);
        var w = new ForeignWindow(
            Id: new ForeignWindowId(TaskbarPins.AppIdPrefix + bundleId),
            Title: name,
            AppId: name,
            IsMinimized: false,
            IsFocused: false,
            Bounds: default,
            IconPng: null,
            IsAppPresence: true,
            BundleId: bundleId,
            BundlePath: _bundlePathById.TryGetValue(bundleId, out var p) ? p : null);
        var vm = new TaskItemViewModel(w, _windows!, claimFocus: ClaimFocus, launchApp: LaunchPinnedAppAsync);
        vm.RefreshLauncher(name, LauncherHint(bundleId));
        _pinnedByBundle[bundleId] = vm;
        LoadPinnedIcon(vm, bundleId);
        return vm;
    }

    /// <summary>Launches a pinned app by bundle id (bevel-be86). NSWorkspace resolves the bundle id to
    /// the .app and activates an already-running instance, so this one verb covers both cold launch
    /// and "already running" clicks. The key is validated AGAIN here, immediately before the sink
    /// (bevel-be86 review / bevel-318a invariant): a path-shaped value must never reach
    /// IAppEnvironment.LaunchAsync — LSOpen/ShellExecute would open any rooted path or arbitrary
    /// string. Best-effort like every PAL fire-and-forget here, but a refusal/failure is logged
    /// visibly (not swallowed silently).</summary>
    internal async Task LaunchPinnedAppAsync(string bundleId)
    {
        if (_appEnv is null) return;
        if (TaskbarLaunchKeys.IsCatalog(bundleId))
        {
            // The persisted token cannot be passed to a launcher. Only this live catalog supplies the ID.
            if (ResolveCatalog(bundleId) is { } target) await _appEnv.LaunchAsync(target.AppId);
            return;
        }
        var key = TaskbarPins.NormalizeKey(bundleId);
        if (!TaskbarPins.IsValidBundleId(key))
        {
            TaskbarLog.Warn($"PinnedApp.Launch REFUSED non-bundle-id key '{bundleId}' (launch sink takes bundle ids only)");
            return;
        }
        // A legacy macOS key must never be treated as an executable name by ShellExecute.
        if (OperatingSystem.IsWindows() && ResolveCatalog(TaskbarLaunchKeys.Catalog(key!)) == null) return;
        try { await _appEnv.LaunchAsync(key!); }
        catch (Exception ex) { TaskbarLog.Warn($"PinnedApp.Launch failed for '{key}': {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>Loads a pinned button's app icon off-thread and assigns the bitmap on the UI thread.
    /// No path (app not installed / not yet learned) → the button stays label-only; retried whenever the
    /// installed-apps list changes (see <see cref="RetryPinnedIcons"/>).</summary>
    private void LoadPinnedIcon(TaskItemViewModel vm, string bundleId)
    {
        var path = PinnedIconPath(bundleId);
        if (path is null) return;
        _pinnedIconPaths[bundleId] = path;
        _ = Task.Run(async () =>
        {
            var bmp = await _icons.LoadAsync(path, 64).ConfigureAwait(false);
            if (bmp is null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && _pinnedIconPaths.GetValueOrDefault(bundleId) == path) vm.IconSource = bmp;
            });
        });
    }

    /// <summary>The path each pinned icon was last asked for, so an app that moved gets its new icon.</summary>
    private readonly Dictionary<string, string> _pinnedIconPaths = new(StringComparer.Ordinal);

    /// <summary>UI thread. Pushes a fresh badge snapshot onto every button (clearing apps that stopped
    /// badging) and remembers it for buttons created before the next poll.</summary>
    private void ApplyBadges(IReadOnlyDictionary<string, string> index)
    {
        if (_disposed) return;
        _badgeIndex = index;
        TaskBadges.Apply(Windows, index);
    }

    /// <summary>Refreshes a surviving button in place. Revive first: if this exact id reappeared
    /// while its button was animating out, cancel the pending exit and keep the VM/container.</summary>
    private void ApplyUpdate(TaskItemViewModel vm, ForeignWindow w)
    {
        LearnBundlePath(w);   // bevel-be86: a window that appears can teach a pinned sibling its path
        vm.Revive();
        var priorOwner = vm.Pid;
        vm.Update(w);
        RefreshAppName(vm);
        if (priorOwner != vm.Pid) Activity.RefreshTargets();
        Desktop.Refresh();
        // An app can set its icon after its window appears, and change it later. LoadWindowIcon ignores an
        // empty PNG (never blanks a good icon) and one the button already shows.
        LoadWindowIcon(vm, w.IconPng);
    }

    /// <summary>UI thread. Names the button's app: the installed app it belongs to, else what its program
    /// file calls itself (Windows), else a name derived from the app id.</summary>
    private void RefreshAppName(TaskItemViewModel vm)
    {
        if (OwnerOf(vm) is { } program) { vm.SetAppName(program.DisplayName); return; }
        if (!OperatingSystem.IsWindows() || vm.BundlePath is not { Length: > 0 } exe) { vm.SetAppName(null); return; }
        if (_fileNames.TryGetValue(exe, out var known)) { vm.SetAppName(known); return; }
        _fileNames[exe] = null;
        _ = Task.Run(() =>
        {
            string? name = null;
            try { name = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).FileDescription?.Trim(); }
            catch (Exception ex) { TaskbarLog.Swallowed("App name", ex); }
            if (string.IsNullOrEmpty(name)) return;
            Post(() =>
            {
                if (_disposed) return;
                _fileNames[exe] = name;
                foreach (var w in Windows)
                    if (string.Equals(w.BundlePath, exe, StringComparison.OrdinalIgnoreCase)) RefreshAppName(w);
            });
        });
    }

    private readonly Dictionary<string, string?> _fileNames = new(StringComparer.OrdinalIgnoreCase);

    private ProgramItemViewModel? OwnerOf(TaskItemViewModel window)
    {
        EnsureCatalog();
        foreach (var id in new[] { window.BundleId, window.BundlePath })
            if (!string.IsNullOrEmpty(id) && _owners.GetValueOrDefault(id) is { } key) return ResolveCatalog(key);
        return null;
    }

    /// <summary>
    /// The deferred-remove hook shared by the event path and the reconciler. XP-style exit: mark
    /// closing (the layout pass now skips it), animate Width/Opacity to 0 via the template
    /// transition, then run <paramref name="commit"/> after the animation. The button stays in the
    /// collection during the grace period so a reappearing native ID revives this exact VM/container
    /// instead of manufacturing a replacement. No-op if already animating out.
    /// </summary>
    private void BeginExit(TaskItemViewModel vm, Action commit)
    {
        if (vm.IsClosing) return; // already animating out — don't restart or double-schedule
        vm.IsClosing = true;
        vm.Width = 0;
        vm.Opacity = 0;
        var epoch = vm.BeginCloseEpoch();
        DispatcherTimer.RunOnce(() =>
        {
            // A Revive may have cancelled this pending exit — IsClosing cleared, or (for a
            // close -> revive -> close inside the grace window) a newer close epoch that this stale
            // timer must not act on. The commit removes by identity, so it can't hit the wrong VM.
            if (!vm.IsClosing || vm.CloseGeneration != epoch)
                return;
            commit();
        }, ExitAnimation);
    }

    private static readonly TimeSpan ExitAnimation = TimeSpan.FromMilliseconds(160);

    /// <summary>
    /// Decodes the window's PNG icon off the UI thread, then assigns it on the UI thread — but only
    /// once per distinct icon. Many windows of the same app carry byte-identical <c>IconPng</c>, so we
    /// key decoded bitmaps by a content hash of the PNG and reuse the result: N windows of an app now
    /// cost ONE decode and share one immutable image source (Avalonia bitmaps are safe to share across
    /// Image controls). A dedicated in-process cache — not the shared MMF icon pool — because window
    /// icons are process-local and transient, and the pool is single-writer (the taskbar is a reader in
    /// split mode, so writing window icons there would be a second writer). See bevel-gww.8.
    /// </summary>
    private void LoadWindowIcon(TaskItemViewModel vm, byte[]? png)
    {
        if (png is not { Length: > 0 }) return;

        var key = Bevel.Core.ContentHash.Fnv1a64(png);
        if (key == vm.IconKey) return;
        vm.IconKey = key;
        void Assign(Bitmap icon) => Post(() => { if (vm.IconKey == key) vm.IconSource = icon; });
        if (_windowIconCache.TryGetValue(key, out var cached))
        {
            Assign(cached); // already decoded — no thread hop needed
            return;
        }
        if (_windowIconCache.Count >= WindowIconCacheLimit) _windowIconCache.Clear();

        _ = Task.Run(() =>
        {
            try
            {
                var bmp = new Bitmap(new MemoryStream(png));
                // A near-simultaneous second window with the same icon may also be decoding; TryAdd keeps
                // the first published bitmap and the loser's copy is simply dropped — both assign a valid image.
                var winner = _windowIconCache.GetOrAdd(key, bmp);
                // If another decode won the race, our bitmap is now unreachable — dispose it so the
                // loser's unmanaged Skia memory is released immediately, not at finalization (ce-review).
                if (!ReferenceEquals(winner, bmp)) bmp.Dispose();
                Assign(winner);
            }
            catch (Exception ex) { TaskbarLog.Swallowed("LoadWindowIcon", ex); } // invalid PNG — icon-less
        });
    }

    // ── Programs ────────────────────────────────────────────────────────

    private ProgramItemViewModel CreateProgram(InstalledApp a)
    {
        _usage.MarkSeen(a.AppId, DateTime.UtcNow);   // records first-seen the first time this app appears
        var vm = new ProgramItemViewModel(a, _appEnv, _icons);
        vm.Launched += () => { _usage.RecordLaunch(a.AppId); RecomputeFrequent(); };
        return vm;
    }

    /// <summary>How recent (wall-clock) an install must be to still pin to the top as "newly added".
    /// After this it rejoins the frequency ranking, so months-old installs don't accumulate at the top and
    /// starve the frequently-used apps.</summary>
    private static readonly TimeSpan NewlyAddedWindow = TimeSpan.FromDays(14);

    /// <summary>Rebuilds the curated left column: genuinely-new installs go on top (newest first), then the
    /// rest ordered by launch frequency; capped to <see cref="FrequentCap"/>. UI-thread-owned (Programs is).
    /// Cheap — the source list is small and this is only called on change.</summary>
    private void RecomputeFrequent()
    {
        var now = DateTime.UtcNow;
        // "Newly added" needs BOTH: (a) first-seen well after the initial first-run baseline — so the whole
        // first-run set of apps ranks by frequency, not recency (they all get stamped at ~the same first-run
        // time); and (b) within the recent wall-clock window — so an install from months ago ages out of the
        // top and rejoins the frequency ranking instead of pinning there forever (bevel review).
        var baseline = Programs.Count == 0 ? now : Programs.Min(p => _usage.FirstSeen(p.AppId));
        var afterBaseline = baseline.AddDays(1);
        var recentCutoff = now - NewlyAddedWindow;
        bool IsNewly(ProgramItemViewModel p)
        {
            var seen = _usage.FirstSeen(p.AppId);
            return seen > afterBaseline && seen > recentCutoff;
        }

        var newly = Programs.Where(IsNewly)
            .OrderByDescending(p => _usage.FirstSeen(p.AppId))
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase);
        // bevel-xrx6: exclude-open filters the FREQUENT sequence (not the newly-added pins) BEFORE the
        // cap, so closing a window backfills the next-ranked app automatically. WindowAppId is what a window
        // reports (the program file on Windows, the bundle id on macOS). AppId and DisplayName cover apps
        // whose shortcut or bundle does not name one.
        var open = _openAppKeys ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var frequent = Programs.Where(p => !IsNewly(p))
            .Where(p => !_frequentExcludeOpen || !(open.Contains(p.AppId) || open.Contains(p.DisplayName) ||
                (p.WindowAppId is { } id && open.Contains(id))))
            .OrderByDescending(p => _usage.LaunchCount(p.AppId))
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase);

        var ranked = newly.Concat(frequent).Take(Math.Max(1, _frequentCap)).ToList();

        // The diff below keeps items by id, so first swap in the fresh item of an app that was updated.
        for (var i = 0; i < FrequentPrograms.Count; i++)
            if (ranked.Find(p => p.AppId == FrequentPrograms[i].AppId) is { } fresh && fresh != FrequentPrograms[i])
                FrequentPrograms[i] = fresh;

        // Diff in place (bevel-ujx8): survivors keep their view-model — and therefore their menu
        // container and loaded icon — instead of a Clear() that rebuilds the whole column.
        ObservableReconciler.Reconcile(
            FrequentPrograms, ranked,
            keyOf: vm => vm.AppId,
            sourceKeyOf: vm => vm.AppId,
            create: vm => vm);
    }

    private async Task LoadProgramsAsync()
    {
        // No app environment (e.g. tests/headless): nothing to enumerate, but still latch loaded so
        // the menu resolves "(Loading…)" to "(No programs found)". Runs on the caller's UI thread.
        if (_appEnv is null) { MarkProgramsLoaded(); return; }
        // Retry until apps arrive (bevel: split-taskbar fix). On a split taskbar EnumerateInstalledApps
        // is an IPC round-trip to the shell core, which may not be connected yet at startup — the first
        // call then throws or returns empty. Unlike the window reconcile loop (which retries every 2s and
        // recovers), this used to be one-shot, so a cold start left the Start menu's Programs empty for
        // the whole session. Retry with a short backoff until we get a non-empty set, then stop.
        for (var attempt = 0; attempt < 40 && !_disposed; attempt++)
        {
            try
            {
                // EnumerateInstalledAppsAsync walks /Applications (or RPCs the core) — off the UI thread.
                var apps = await Task.Run(() => _appEnv.EnumerateInstalledAppsAsync().AsTask()).ConfigureAwait(false);
                if (apps.Count > 0)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (_disposed) return;
                        ReconcilePrograms(apps);
                    });
                    break;
                }
            }
            catch (Exception ex) { TaskbarLog.Swallowed("LoadPrograms", ex); } // link not up yet — retry
            await Task.Delay(TimeSpan.FromMilliseconds(750)).ConfigureAwait(false);
        }
        // Latch loaded whether enumeration populated or gave up empty — the menu must stop showing
        // "(Loading…)" once the startup enumeration has run its course. The dispatcher may already be
        // shut down at teardown (this task is fire-and-forget), so don't let that fault escape as an
        // unobserved task exception (ce-review bevel-qf95).
        if (_disposed) return;
        try
        {
            await Dispatcher.UIThread.InvokeAsync(MarkProgramsLoaded);
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { } // dispatcher shut down mid-flight
    }

    private void MarkProgramsLoaded()
    {
        if (_disposed || ProgramsLoaded) return;
        ProgramsLoaded = true;
        ProgramsLoadedChanged?.Invoke();
        // bevel-be86: pins applied at startup may have found no icon path because the installed-apps
        // list had not landed yet — retry their icon loads now that it has.
        RetryPinnedIcons();
    }

    /// <summary>bevel-be86: refreshes the name and hint of every pinned button, and re-attempts the icon
    /// load for each one that still has no icon or whose app has moved.
    /// Called on the one-shot ProgramsLoaded latch AND on every InstalledAppsChanged (an app installed
    /// after startup heals its pin's icon). Safe to call repeatedly — a loaded icon is skipped, and
    /// IconLoader no longer caches null results, so a retry is never a permanent no-op.</summary>
    private void RetryPinnedIcons()
    {
        if (_disposed) return;
        foreach (var vm in _pinnedByBundle.Values)
        {
            if (vm.BundleId is not { } b) continue;
            vm.RefreshLauncher(LauncherTitle(b), LauncherHint(b));
            if (TaskbarLaunchKeys.IsCatalog(b) && ResolveCatalog(b) == null) vm.IconSource = null;
            if (vm.IconSource is null || PinnedIconPath(b) is { } path && path != _pinnedIconPaths.GetValueOrDefault(b))
                LoadPinnedIcon(vm, b);
        }
        foreach (var vm in Windows) RefreshAppName(vm);
        CatalogChanged?.Invoke();
    }

    internal event Action? CatalogChanged;
    private Dictionary<string, ProgramItemViewModel>? _catalog;
    private readonly Dictionary<string, string?> _owners = new(StringComparer.OrdinalIgnoreCase);
    private void EnsureCatalog()
    {
        if (_catalog != null) return;
        _catalog = new(StringComparer.Ordinal);
        _owners.Clear();
        foreach (var program in Programs)
        {
            _catalog.TryAdd(program.CatalogKey, program);
            Own(program.WindowAppId ?? program.AppId, program.CatalogKey);
            if (program.WindowAppId != null) Own(program.AppId, program.CatalogKey);
        }

        void Own(string owner, string key)
        {
            if (!_owners.TryAdd(owner, key) && _owners[owner] != key) _owners[owner] = null;
        }
    }

    internal ProgramItemViewModel? ResolveCatalog(string key)
    {
        EnsureCatalog();
        return _catalog!.GetValueOrDefault(key);
    }

    internal string LauncherTitle(string key) => PinnedProgram(key)?.DisplayName ??
        (!TaskbarLaunchKeys.IsCatalog(key) ? TaskbarGrouping.DisplayName(key)
            : ProgramsLoaded ? "App unavailable" : "Loading app…");

    /// <summary>What a click on the pin will do. Null while the app list is still loading.</summary>
    private string? LauncherHint(string key) =>
        !TaskbarLaunchKeys.IsCatalog(key) || ResolveCatalog(key) != null ? "Not running (click to open)"
        : ProgramsLoaded ? "Not installed (right-click to unpin)" : null;

    internal string? ResolvePin(TaskItemViewModel window)
    {
        if (window.IsLauncher) return window.BundleId;
        if (TaskbarPins.IsValidBundleId(window.BundleId)) return window.BundleId;
        // A shortcut's executable is evidence of ownership, never a launch command. Two profiles
        // backed by one executable are ambiguous. Keep both launchers independent in that case.
        var id = window.BundleId ?? window.BundlePath;
        if (string.IsNullOrEmpty(id)) return null;
        EnsureCatalog();
        return _owners.GetValueOrDefault(id);
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    /// <summary>Compact one-line metadata for a window event/mutation (BEVEL_DEBUG_TASKBAR trace).</summary>
    private static string Meta(ForeignWindow w) =>
        $"id={w.Id.Value} title='{w.Title}' app='{w.AppId}' min={w.IsMinimized} focus={w.IsFocused} earns={EarnsButton(w)}";

    private static void Post(Action action) => Dispatcher.UIThread.Post(action);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Desktop.Invalidate();
        Activity.Dispose();

        _cts?.Cancel();
        _cts?.Dispose();

        if (_windows is not null)
        {
            _windows.WindowOpened -= OnWindowOpened;
            _windows.WindowChanged -= OnWindowChanged;
            _windows.ForegroundChanged -= OnForegroundChanged;
            _windows.WindowClosed -= OnWindowClosed;
        }

        if (_appEnv is not null)
            _appEnv.InstalledAppsChanged -= OnInstalledAppsChanged;

        if (_connection is not null)
            _connection.ConnectionChanged -= OnConnectionChanged;
    }
}
