using System.Collections.Concurrent;
using Bevel.Core;
using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar;

/// <param name="Display">The bar's whole display. A window that covers it is treated as fullscreen
/// when the fullscreen option is on. An empty rect matches no window.</param>
/// <param name="Scale">Rect units per logical pixel: the display's scale on Windows, 1 where rects are points.</param>
public readonly record struct TaskbarReservation(PalRect Band, PalRect Zoom, TaskbarEdge Edge, PalRect Display, double Scale = 1);


/// <summary>
/// Work-area overlap mitigation engine (U12, Nudge strategy). Shrinks ZOOMED and TILED windows whose
/// bottom edge crosses into the taskbar band so they sit above it, via IWindowManager.RepositionAsync.
/// Any other overlap is the user's business and left alone (<see cref="IsZoomShaped"/>, bevel-u6ue),
/// and every correction is compare-and-set against the frame it was computed from (bevel-tm1n).
///
/// <para><b>This is a mitigation, not a reservation — by platform necessity.</b> macOS has no public
/// API to reserve screen work area (no <c>_NET_WM_STRUT</c> equivalent): <c>NSScreen.visibleFrame</c>
/// is computed by the system from the menu bar and the <i>Dock</i> only, never from an arbitrary
/// utility window like our bar. So every OS-driven "fill the screen" gesture — the green button /
/// <c>zoom:</c>, Window ▸ Zoom, double-clicking the title bar, AppKit's own
/// <c>constrainFrameRect:toScreen:</c> — targets a rect that INCLUDES our band, and always will.
/// The two ways out are both rejected for shipping builds: reserving via a visible Dock at the
/// measured Dock inset is the opt-in "Dock shim" strict mode (spec 02 Req 9.3), which is
/// measured-and-deferred (docs/spike/2026-07-12-dock-inset-measurement.md — the inset was not
/// measurable on reference hardware and it forces a visible Dock against the user's preference);
/// and private SkyLight work-area symbols are ruled out outright (spec 02 Req 9.5). Hence: we let
/// the zoom happen and correct the window afterwards, which is what Req 9.2 mandates and
/// documents as "best-effort and jittery".</para>
///
/// <para>Event-driven for snappiness: it reacts to window open/move/resize/focus events and mitigates
/// a short <see cref="SettleDelay"/> after activity stops — so a maximize/zoom is corrected in
/// a few hundred ms, not on a slow poll tick. A live drag keeps re-arming that debounce, so the
/// bar is never fought mid-gesture; we act once, after the window comes to rest. A slow safety
/// poll re-checks in case an app doesn't emit AX move/resize events.</para>
///
/// <para>Two properties exist specifically because a <i>zoom</i> is an animation into a rect that
/// covers the bar (bevel-yv2m):</para>
/// <list type="bullet">
///   <item><b>A verify pass</b> (<see cref="VerifyDelay"/>, chained at most
///   <see cref="MaxVerifyPasses"/> deep). AppKit animates <c>zoom:</c> into <c>visibleFrame</c>, so
///   the frame we corrected can be superseded by the animation's own final frame a beat later. One
///   cheap re-check after each correction catches that instead of leaving the window sitting over
///   the bar until the next safety tick.</item>
///   <item><b>Progress-aware back-off</b> instead of a blind per-window cooldown. Req 9.2 asks for
///   rate limiting so an app that re-asserts its own frame can't cause a reposition fight — that
///   is a fight only when the window comes back at the SAME frame we just corrected. A window that
///   turns up over the band at a <i>new</i> frame (the user zoomed again, dragged it down again)
///   has genuinely moved, and is corrected at once rather than being locked out for the cooldown.
///   A blind cooldown made a re-zoom right after a correction sit over the bar for seconds.</item>
/// </list>
/// </summary>
public sealed class WorkAreaMitigator : IDisposable
{
    /// <summary>Never shrink a window below this height — a squashed window is worse than an overlap.</summary>
    private const int MinUsableHeight = 100;

    /// <summary>How long window activity must be quiet before we mitigate. A live drag/resize
    /// emits a stream of events that keep re-arming this, so it only fires once motion stops —
    /// kept short so the correction feels immediate. If an app emits events too sparsely and
    /// this fires mid-animation, the animation's final event simply re-arms and corrects it.</summary>
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>Backstop for apps that don't emit AX move/resize events: re-check periodically.</summary>
    private static readonly TimeSpan SafetyPollInterval = TimeSpan.FromSeconds(3);

    /// <summary>How long after a correction we re-check the windows we touched. Sized to outlast a
    /// stock AppKit zoom animation (~0.2 s), which can land its final frame — the full
    /// <c>visibleFrame</c>, band included — after our correction (bevel-yv2m). Superseded by any real
    /// window activity in the meantime, which arms an ordinary settle pass instead.</summary>
    private static readonly TimeSpan VerifyDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>How many verify passes may chain off one another before we fall back to the safety
    /// poll. Bounds the loop with an app that keeps re-asserting new frames; an animation converges
    /// well inside this.</summary>
    private const int MaxVerifyPasses = 3;

    private readonly IWindowManager _windowManager;
    private readonly ISettingsService _settings;
    private readonly Func<IReadOnlyList<TaskbarReservation>> _reservations;
    private readonly TimeProvider _time;
    private readonly TimeSpan _rateLimit = TimeSpan.FromSeconds(2);
    // The last correction we attempted per window: the offending frame we saw (Source) and when.
    // Keyed by window id. Thread-safe: a settle pass already inside MitigateOnceAsync (awaiting slow
    // RepositionAsync IPC) is not reliably cancelled before a newly-armed pass starts, so two passes
    // can touch this concurrently on thread-pool threads. ConcurrentDictionary keeps that from
    // tearing the map.
    private readonly ConcurrentDictionary<string, Attempt> _attempts = new();

    /// <summary>One attempted correction: the overlapping frame we acted on, and when.</summary>
    private readonly record struct Attempt(PalRect Source, DateTime At);
    private readonly object _gate = new();
    private CancellationTokenSource? _settleCts;
    private CancellationTokenSource? _pollCts;
    private bool _started;
    private bool _disposed;

    /// <param name="taskbarBand">Supplies the taskbar's current screen rect in the window
    /// manager's coordinate space (top-left-origin global points), or null when unknown —
    /// mitigation is skipped until real geometry is available. A delegate, not a snapshot,
    /// so display reconfigurations are picked up live.</param>
    /// <param name="timeProvider">Clock for rate-limiting; defaults to the system clock.
    /// Injectable so tests can advance time deterministically.</param>
    /// <param name="zoomArea">The area a zoom or tile fills on the bar's display
    /// (<see cref="TaskbarGeometry.ZoomArea"/>); only windows shaped like it are corrected.</param>
    public WorkAreaMitigator(IWindowManager windowManager, ISettingsService settings,
        Func<PalRect?> taskbarBand, Func<PalRect?> zoomArea, TimeProvider? timeProvider = null)
        : this(windowManager, settings, () =>
            taskbarBand() is { } band && zoomArea() is { } area
                ? [new TaskbarReservation(band, area, TaskbarEdge.Bottom, Display: default)] : [], timeProvider) { }

    public WorkAreaMitigator(IWindowManager windowManager, ISettingsService settings,
        Func<IReadOnlyList<TaskbarReservation>> reservations, TimeProvider? timeProvider = null)
    {
        _reservations = reservations;
        _windowManager = windowManager;
        // Read geometry from the core's projection where there IS one (bevel-ougs). This engine runs a
        // 3s safety poll AND a pass 100ms after every window open/change/focus event AND a verify pass
        // after every correction; in the split shell each of those was a JSON round-trip to the core
        // and a fresh CG + AX enumeration in the Swift helper — the process that must also answer the
        // next Activate. It only ever reads bounds and flags, never icons, and it is driven by the very
        // deltas that build the projection, so the projection is the right source for it. A PAL that is
        // itself the window source doesn't implement the interface and we use the ordinary enumerate.
        _projected = windowManager as IProjectedWindowSource;
        _settings = settings;
        _time = timeProvider ?? TimeProvider.System;
    }

    private readonly IProjectedWindowSource? _projected;

    /// <summary>Count of window enumerations this engine has issued, split by source. Lets a test
    /// assert that the mitigator stops driving helper passes without reaching into the transport.</summary>
    internal int ProjectedEnumerations { get; private set; }
    internal int DirectEnumerations { get; private set; }

    private async ValueTask<IReadOnlyList<ForeignWindow>> ReadWindowsAsync(CancellationToken ct)
    {
        if (_projected is not null)
        {
            ProjectedEnumerations++;
            return await _projected.EnumerateProjectedAsync(ct).ConfigureAwait(false);
        }
        DirectEnumerations++;
        return await _windowManager.EnumerateAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Subscribes to window activity and starts the safety poll. Idempotent.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;
            // React the instant a window opens, moves, resizes, or focus changes — those are the
            // moments a window can slide under the taskbar. Bursts (a live drag) coalesce via the
            // settle debounce so we act once, after motion stops.
            _windowManager.WindowOpened += OnActivity;
            _windowManager.WindowChanged += OnActivity;
            _windowManager.ForegroundChanged += OnActivity;
            _pollCts = new CancellationTokenSource();
            _ = SafetyPollAsync(_pollCts.Token);
        }
    }

    private void OnActivity(object? sender, ForeignWindow w) => ArmSettle();

    /// <summary>
    /// Kicks an immediate (debounced) mitigation pass for a trigger outside the window event
    /// stream — chiefly a display reconfiguration, which moves the taskbar band without moving any
    /// window, so no WindowChanged/Opened event would otherwise fire. Routes through the same
    /// settle debounce, so it can't fight a live drag and coalesces with concurrent activity.
    /// </summary>
    public void RequestMitigation() => ArmSettle();

    /// <summary>(Re)arms the settle debounce: cancels any pending pass and schedules a fresh one
    /// <see cref="SettleDelay"/> from now. Repeated activity keeps pushing it out until the
    /// window comes to rest, which is the drag/resize suspension — we never nudge mid-gesture.</summary>
    /// <param name="delay">How long to wait before the pass. <see cref="SettleDelay"/> for real
    /// activity; <see cref="VerifyDelay"/> for a post-correction re-check.</param>
    /// <param name="verifyDepth">How many verify passes already chained into this one; 0 for a pass
    /// armed by real activity.</param>
    private void ArmSettle(TimeSpan? delay = null, int verifyDepth = 0)
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed) return;
            var prev = _settleCts;
            _settleCts = cts = new CancellationTokenSource();
            prev?.Cancel();
            prev?.Dispose();   // the superseded source was never disposed — one leaked per re-arm (ce-review)
        }
        _ = SettleAndMitigateAsync(delay ?? SettleDelay, verifyDepth, cts.Token);
    }

    private async Task SettleAndMitigateAsync(TimeSpan delay, int verifyDepth, CancellationToken ct)
    {
        try { await Task.Delay(delay, _time, ct); }
        catch (OperationCanceledException) { return; } // superseded by newer activity, or disposed
        // Gate here (not at wire-up): the user can switch strategy at runtime, and a PAL that
        // can't reposition must never be asked to.
        if (_settings.Current.WorkAreaStrategy != WorkAreaStrategy.Nudge) return;
        if (!_windowManager.Capabilities.SupportsReposition) return;
        try
        {
            var corrected = await MitigateOnceAsync(ct);
            // A zoom animates into NSScreen.visibleFrame — our band included — so the frame we just
            // corrected can be overwritten by the animation's own final frame moments later, and the
            // app may emit no further AX event for it. Re-check once after each correction so that
            // lands in ~half a second instead of waiting on the safety poll (bevel-yv2m). Skipped
            // when newer activity already superseded us: that pass covers the same ground.
            if (corrected > 0 && verifyDepth < MaxVerifyPasses && !ct.IsCancellationRequested)
                ArmSettle(VerifyDelay, verifyDepth + 1);
        }
        catch (OperationCanceledException) { }
        catch { /* best effort — the next event or safety tick retries */ }
    }

    private async Task SafetyPollAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(SafetyPollInterval, _time, ct); }
            catch (OperationCanceledException) { break; }
            ArmSettle(); // route through the same debounce so the poll never fights a live drag
        }
    }

    /// <summary>
    /// One mitigation pass. Nudges every non-minimized window that overlaps the taskbar band
    /// and isn't rate-limited. Returns the number of windows repositioned. Internal so the
    /// decision logic can be driven directly under test, free of the event/debounce timing
    /// (motion suspension lives in <see cref="ArmSettle"/>, verified live).
    /// </summary>
    internal async Task<int> MitigateOnceAsync(CancellationToken ct = default)
    {
        var bars = _reservations();
        if (bars.Count == 0) return 0;
        var areas = bars.Select(r => r.Zoom).ToArray();

        bool hideForFullscreen = _settings.Current.TaskbarHideForFullscreen;
        var windows = await ReadWindowsAsync(ct);
        var live = new HashSet<string>(windows.Count);
        var repositioned = 0;

        foreach (var w in windows)
        {
            var id = w.Id.Value;
            live.Add(id);

            var (band, zoomArea, edge, display, scale) = bars[TaskbarPlacement.DisplayFor(w.Bounds, areas)];
            // A borderless game can enter fullscreen before the bar has released its reservation, and
            // keeps its frame when another window on the display takes focus and the bar returns.
            bool borderlessFullscreen = hideForFullscreen &&
                TaskbarPlacement.CoversDisplay(w.Bounds, display);
            if (!IsCandidate(w) || borderlessFullscreen || !IsZoomShaped(w.Bounds, zoomArea, scale) || !Overlaps(w.Bounds, band))
            {
                // Clear of the band (or gone from view): whatever we last attempted for this window
                // took, so it can be corrected again immediately next time it crosses in — a
                // re-zoom must not inherit the previous correction's back-off.
                _attempts.TryRemove(id, out _);
                continue;
            }

            if (IsRepositionFight(id, w.Bounds)) continue;

            // Shrink the window so its bottom edge sits on the band's top edge.
            var corrected = TaskbarPlacement.Exclude(w.Bounds, band, edge);
            if (corrected.Height < MinUsableHeight || corrected.Width < 1 || corrected == w.Bounds) continue; // never squash a window into unusability

            // Record the attempt BEFORE the await, and keep going on failure (bevel-v9vr). One
            // window's reposition must not end the pass: the reposition RPC throws for windows AX
            // cannot address at all — the core surfaces a helper rejection as Ok=false, which
            // ShellCoreWindowManager.Send turns into an InvalidOperationException — and an uncaught
            // throw here skipped every window later in the enumeration. Worse, it latched: the
            // thrower never reached the line below, so the back-off never applied and the next pass
            // died at the same window, silently, behind the caller's empty catch.
            _attempts[id] = new Attempt(w.Bounds, _time.GetUtcNow().UtcDateTime);
            try
            {
                // Compare-and-set (bevel-tm1n): the target's x/y/width come from this snapshot, which can be
                // stale (a pre-warmed Filer is built hidden across the band, then shown centred). Passing
                // the snapshot's frame makes the move land only if the window is still there.
                await _windowManager.RepositionAsync(w.Id, corrected, w.Bounds, ct);
                repositioned++;
            }
            catch (OperationCanceledException) { throw; }  // our own cancellation — end the pass
            catch (Exception ex)
            {
                // Per-window and non-fatal. The attempt is already recorded, so an unreachable
                // window costs one try per rate-limit window rather than one per pass.
                Console.Error.WriteLine($"[workarea] reposition failed for {id}: {ex.Message}");
            }
        }

        Prune(live);
        return repositioned;
    }

    /// <summary>Drops attempt bookkeeping for windows that are no longer present.</summary>
    private void Prune(HashSet<string> live)
    {
        if (_attempts.Count > live.Count)
            foreach (var stale in _attempts.Keys.Where(k => !live.Contains(k)).ToList())
                _attempts.TryRemove(stale, out _);
    }

    /// <summary>
    /// Whether this window is eligible for nudging at all, independent of geometry (bevel-ex8n).
    /// Overlap alone is not evidence that a window is in the bar's way:
    /// <list type="bullet">
    ///   <item><b>Minimized</b> — off-screen; its last frame is stale.</item>
    ///   <item><b>Fullscreen</b> — a native-fullscreen window's rect IS the display, so it always
    ///   "overlaps" the band, yet it lives on its own Space where the bar is not even drawn. There
    ///   is nothing to mitigate, and shrinking it only mangles the user's window. (Option-zoom /
    ///   maximize stays on the user Space and is still corrected — that is the feature.)</item>
    ///   <item><b>On another Space</b> — enumeration uses CGWindowList <c>.optionAll</c>, so windows
    ///   parked on Spaces no display is showing are listed with their last-known rect. Their overlap
    ///   is an artefact of where they were, and AX cannot address them anyway.</item>
    /// </list>
    /// Both new flags are conservative at the source: unknown never claims fullscreen or other-Space,
    /// so a missing SkyLight symbol or an AX-less app degrades to exactly today's behaviour.
    /// </summary>
    private static bool IsCandidate(ForeignWindow w)
        => !w.IsMinimized && !w.IsFullscreen && !w.IsOnOtherSpace;

    /// <summary>Slack per edge for <see cref="IsZoomShaped"/>: Sequoia+ tiling can inset tiled windows by
    /// a margin, apps round their frames, and a maximized Windows window hangs over each edge by its
    /// border. In logical pixels: that border is 8 pixels at 100% but 13 at 200%.</summary>
    internal const int ZoomShapeTolerance = 12;

    /// <summary>
    /// bevel-u6ue: whether <paramref name="w"/> has the footprint of a zoom or a macOS tile, the only
    /// windows this engine exists for. The footprint is purely vertical: the top sits just under the
    /// menu bar (the top of <paramref name="zoomArea"/>), or at the middle of the zoom area for bottom
    /// halves and quarters, AND the bottom reaches the screen's bottom edge, which is where an
    /// un-mitigated zoom ends up because macOS doesn't know the taskbar is there. Width and x don't
    /// matter: apps zoom to content-fitting widths (Finder, Safari, TextEdit), and tiles come in every
    /// proportion.
    ///
    /// Acting on ANY overlap made the engine erratic: it shrank windows the user dragged partly under
    /// the bar on purpose, and windows still opening (a pre-warmed Filer, built hidden across the band,
    /// was snapped to 1920 wide). Neither spans the zoom height from one of those tops.
    /// </summary>
    internal static bool IsZoomShaped(PalRect w, PalRect zoomArea, double scale = 1)
    {
        var slack = ZoomShapeTolerance * Math.Max(1, scale);
        bool Near(int a, int b) => Math.Abs(a - b) <= slack;
        var top = Near(w.Y, zoomArea.Y) || Near(w.Y, zoomArea.Y + zoomArea.Height / 2);
        return top && Near(w.Y + w.Height, zoomArea.Y + zoomArea.Height);
    }

    private static bool Overlaps(PalRect w, PalRect band)
        => w.Y < band.Y + band.Height
        && w.Y + w.Height > band.Y
        && w.X < band.X + band.Width
        && w.X + w.Width > band.X;

    /// <summary>
    /// Rate limiting per 02 Req 9.2, scoped to what it is actually for: an app that re-asserts its
    /// own frame against us. True (back off) only when the window has come back over the band at the
    /// EXACT frame we already tried to correct, within <see cref="_rateLimit"/> — that is a
    /// reposition fight, and one attempt per limiter window is all it gets. A different frame means
    /// the window genuinely moved since (a fresh zoom, another drag down) and is corrected at once.
    /// </summary>
    private bool IsRepositionFight(string windowId, PalRect bounds)
        => _attempts.TryGetValue(windowId, out var last)
        && last.Source == bounds
        && _time.GetUtcNow().UtcDateTime - last.At <= _rateLimit;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_started)
            {
                _windowManager.WindowOpened -= OnActivity;
                _windowManager.WindowChanged -= OnActivity;
                _windowManager.ForegroundChanged -= OnActivity;
            }
            _settleCts?.Cancel();
            _settleCts?.Dispose();
            _pollCts?.Cancel();
            _pollCts?.Dispose();
        }
    }
}
