using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.UI;
using Bevel.UI.Native;
using Classic.Avalonia.Theme;

namespace Bevel.Taskbar;

/// <summary>
/// The taskbar window: a borderless, auto-hiding panel at the bottom of the primary
/// display. Per 02-macos-platform.md §3.1/3.2: macOS window level
/// kCGMainMenuWindowLevel-1 with canJoinAllSpaces | stationary | ignoresCycle |
/// fullScreenAuxiliary collection behavior.
/// </summary>
public sealed class TaskbarWindow : BevelWindow
{
    private readonly IDockController? _dockController;
    private readonly IDesktopEnvironment? _desktop;
    private int _rows;
    private Bevel.Taskbar.Components.BarGeometry _geometry = new(1);

    /// <summary>Current number of button rows (Win2000 drag-to-resize, bevel-0ml).</summary>
    public int Rows => _rows;

    /// <summary>This bar's own geometry. Rebuilt when rows or a component's contribution change.</summary>
    internal Bevel.Taskbar.Components.BarGeometry Geometry => _geometry;

    /// <summary>
    /// Records one component instance's height contribution, keyed by instance so a tier change
    /// can later SHRINK the bar (a monotonic max could not — the stale-value failure bevel-kclq
    /// records), and re-derives <see cref="Geometry"/> accordingly.
    ///
    /// This does NOT yet change the rendered bar: <see cref="ReapplyMetrics"/> still sizes
    /// <c>MinHeight</c>/<c>MaxHeight</c> from the <c>TaskbarTheme</c> facade, not from
    /// <see cref="Geometry"/>.<c>Height</c>, so today this call updates internal state with no
    /// observable effect on window size. That is intentional for this task — migrating
    /// <c>ReapplyMetrics</c> (and <c>SetRows</c>, <c>OnScreensChanged</c>,
    /// <c>PositionAtPrimaryDisplayBottom</c>) off the facade is follow-on work, deliberately
    /// deferred because the facade has ~98 call sites across 11 files, including five test files
    /// that drive size tiers through it — see <c>TaskbarTheme</c>'s own doc comment.
    /// </summary>
    internal void ContributeHeight(string instanceId, int heightDip)
    {
        _geometry.SetContribution(instanceId, heightDip);
        ReapplyMetrics();
    }

    /// <summary>Raised after the row count changes (drag-resize) so the view can re-flow
    /// buttons and the composition root can persist the new count.</summary>
    public event Action<int>? RowsChanged;

    /// <summary>Raised after a display reconfiguration (resolution/arrangement change) has
    /// re-anchored the bar and refreshed the work-area band, so the host can kick an immediate
    /// window re-nudge — a display change moves no window, so the mitigator's event stream would
    /// otherwise stay silent until its slow safety poll.</summary>
    public event Action? WorkAreaChanged;

    public TaskbarWindow(IDockController? dockController = null, int rows = 1,
        IDesktopEnvironment? desktop = null)
    {
        _dockController = dockController;
        _desktop = desktop;
        _rows = Math.Max(1, rows);
        Title = "Bevel Taskbar";
        WindowState = WindowState.Normal;
        SystemDecorations = SystemDecorations.None;
        ShowInTaskbar = false;

        // The taskbar is a chromeless special window: the Luna framed-window frame
        // (Bevel.Metric.WindowContentBorder — a blue border on the sides+bottom below the caption) must NOT
        // wrap it. Zero it in the window's own resource scope so the ClassicWindow template resolves 0 here
        // while framed dialogs still get their frame.
        Resources["Bevel.Metric.WindowContentBorder"] = new Avalonia.Thickness(0);

        // Let the background-opacity setting actually show through (bevel-cust.appearance): a transparent
        // window means RootGrid's translucent background composites over the desktop instead of an opaque
        // window fill (the root cause of "opacity did nothing"). At 100% opacity RootGrid is fully opaque,
        // so the default look is unchanged.
        Background = Avalonia.Media.Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome;

        // The inherited ClassicWindow template paints an OPAQUE ControlBrushKey (button-face grey) fill
        // behind the content (Classic's Window.axaml), independent of Window.Background — so a translucent
        // RootGrid composited over THAT, revealing grey, not the desktop (the "opacity fades back to the
        // button-face colour" report). The taskbar is chromeless and draws its own band, so give it a
        // minimal template: a transparent content host plus only the classic raised top bevel. Now the
        // RootGrid tint composites straight over the transparent window and the desktop shows through.
        // No ClassicBorderDecorator here: an AltRaised decorator draws a 4-sided win2k raised frame,
        // which now that the fill is translucent reads as a window border around the bar. The taskbar's
        // top edge is a theme concern (TaskbarView draws it via a token), not a window frame.
        Template = new FuncControlTemplate<TaskbarWindow>((parent, scope) =>
        {
            var presenter = new ContentPresenter
            {
                Name = "PART_ContentPresenter",
                [!ContentPresenter.ContentProperty] = parent[!ContentControl.ContentProperty],
                [!ContentPresenter.ContentTemplateProperty] = parent[!ContentControl.ContentTemplateProperty],
            };
            presenter.RegisterInNameScope(scope);
            // Wrap in a VisualLayerManager so the window still provides the overlay/adorner layers that
            // popups, tooltips and the window-preview flyout need (the stock ClassicWindow template had
            // one; a bare ContentPresenter does not → "no overlay layer" and dead tooltips).
            return new VisualLayerManager { Child = presenter };
        });

        // The ClassicWindow theme sets MinHeight=50; without overriding it the taskbar
        // window is clamped to 50px (leaving a gray gap above the content). Lock the window
        // to exactly the taskbar height for the current row count.
        var h = TaskbarTheme.HeightForRows(_rows);
        MinHeight = h;
        MaxHeight = h;

        // Position at the bottom of the primary display.
        PositionAtPrimaryDisplayBottom();
    }

    /// <summary>Largest row count that keeps the bar within ~40% of the display height.</summary>
    public int MaxRows
    {
        get
        {
            var primary = Screens?.Primary ?? Screens?.All?.FirstOrDefault();
            if (primary is null) return 4;
            var scale = primary.Scaling <= 0 ? 1.0 : primary.Scaling;
            var heightPts = primary.Bounds.Height / scale;
            var cap = (int)((heightPts * 0.4 - TaskbarTheme.TaskbarHeight) / TaskbarTheme.RowHeight) + 1;
            return Math.Clamp(cap, 1, 8);
        }
    }

    /// <summary>
    /// Sets the taskbar to <paramref name="rows"/> button rows (clamped to [1, <see cref="MaxRows"/>]),
    /// growing the bottom-anchored window upward, refreshing the work-area band, and raising
    /// <see cref="RowsChanged"/>. No-op if the count is unchanged.
    /// </summary>
    public void SetRows(int rows)
    {
        var clamped = Math.Clamp(rows, 1, MaxRows);
        TaskbarLog.Debug($"SetRows req={rows} clamped={clamped} MaxRows={MaxRows} cur={_rows}");
        rows = clamped;
        if (rows == _rows) return;
        _rows = rows;
        var rebuilt = new Bevel.Taskbar.Components.BarGeometry(_rows);
        foreach (var (id, hgt) in _geometry.Contributions) rebuilt.SetContribution(id, hgt);
        _geometry = rebuilt;
        var h = TaskbarTheme.HeightForRows(_rows);
        MinHeight = h;
        MaxHeight = h;
        PositionAtPrimaryDisplayBottom(); // re-anchors the bottom edge and sets Height
        RecomputeWorkAreaBand();
        RowsChanged?.Invoke(_rows);
    }

    /// <summary>Re-applies the window height/anchor + work-area band after a per-button METRIC change
    /// that isn't a row-count change — i.e. the button-size tier changed live (bevel-cust). Mirrors
    /// <see cref="SetRows"/>'s resize steps (height now derives from the new <see cref="TaskbarTheme.ButtonHeight"/>)
    /// and re-raises <see cref="RowsChanged"/> so the view re-runs its row layout at the new height.</summary>
    public void ReapplyMetrics()
    {
        var h = TaskbarTheme.HeightForRows(_rows);
        MinHeight = h;
        MaxHeight = h;
        PositionAtPrimaryDisplayBottom();
        RecomputeWorkAreaBand();
        RowsChanged?.Invoke(_rows);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        StripWindowChrome();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        StripWindowChrome();
        ApplyTaskbarBehaviors();
        // Screens are valid now (the ctor may have run with an empty list). Park on the
        // true bottom BEFORE claiming the native bar so we have a first-paint position.
        PositionAtPrimaryDisplayBottom();

        // Claim the bottom edge: auto-hide the Dock / hide Shell_TrayWnd. Re-anchor AFTER
        // that returns — hiding the native bar expands rcWork, and Windows will have
        // clamped us into the old inset if we don't move again (bevel-h0sr).
        //
        // Install the work-area → screen-refresh hook FIRST: the claim broadcasts
        // SPI_SETWORKAREA, and Avalonia only re-reads rcWork on WM_DISPLAYCHANGE, so without
        // this every popup keeps clamping to the pre-claim working area (bevel-897a).
        _screenRefreshHook?.Dispose();
        _screenRefreshHook = WindowsScreenRefresh.Install(this);
        ClaimDockAndReanchor();

        // Publish the taskbar band for WorkAreaMitigator (bevel-m2.13). Screen geometry is
        // only known once opened; recompute on move/scale so display reconfigs are picked up.
        RecomputeWorkAreaBand();
        PositionChanged += (_, _) => { TaskbarLog.Debug($"PositionChanged scaling={RenderScaling} bounds={(Screens?.Primary ?? Screens?.All?.FirstOrDefault())?.Bounds}"); RecomputeWorkAreaBand(); };
        ScalingChanged += (_, _) => { TaskbarLog.Debug($"ScalingChanged scaling={RenderScaling} MaxRows={MaxRows} rows={_rows}"); RecomputeWorkAreaBand(); };

        // A resolution/arrangement change (applicationDidChangeScreenParameters on macOS) moves
        // the bottom edge but neither Avalonia nor the OS re-anchors our borderless bar, and no
        // window emits a move event — so re-anchor the bar, refresh the band, and re-nudge here.
        // On Windows, Screens.Changed often misses work-area-only updates; also listen to the
        // PAL's WM_DISPLAYCHANGE watcher (bevel-h0sr). Work-area-only updates are delivered to
        // Screens.Changed by the Win32Properties hook installed above (bevel-897a).
        if (Screens is not null)
            Screens.Changed += OnScreensChanged;
        if (_desktop is not null)
            _desktop.MonitorsChanged += OnMonitorsChanged;

        // The zoom area also follows the screen's WORKING area, which moves with the menu bar's
        // auto-hide or a Dock appearing without any of the events above. A cheap UI-thread re-check
        // keeps it honest and re-nudges only when something really changed (bevel-u6ue).
        _workAreaTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _workAreaTimer.Tick += (_, _) => { if (RefreshWorkArea()) WorkAreaChanged?.Invoke(); };
        _workAreaTimer.Start();
    }

    private Avalonia.Threading.DispatcherTimer? _workAreaTimer;
    private IDisposable? _screenRefreshHook;

    protected override void OnClosed(EventArgs e)
    {
        _screenRefreshHook?.Dispose();
        _screenRefreshHook = null;
        _workAreaTimer?.Stop();
        if (Screens is not null)
            Screens.Changed -= OnScreensChanged;
        if (_desktop is not null)
            _desktop.MonitorsChanged -= OnMonitorsChanged;
        // Restore the native Dock / Shell_TrayWnd. Must run here, not only on host Dispose:
        // a graceful shutdown closes the window first (bevel-injy). Fire-and-forget — the
        // macOS path already hops off the UI thread internally.
        _ = _dockController?.SetAutoHideAsync(false);
        base.OnClosed(e);
    }

    /// <summary>Hide the host Dock / native taskbar, then re-park on the (possibly expanded)
    /// primary bottom so we are not left sitting on the old work-area inset.</summary>
    private async void ClaimDockAndReanchor()
    {
        try
        {
            if (_dockController is not null)
                await _dockController.SetAutoHideAsync(true);
        }
        catch { /* claim is best-effort; still re-anchor */ }

        void Reanchor()
        {
            PositionAtPrimaryDisplayBottom();
            ApplyTaskbarBehaviors();
            RecomputeWorkAreaBand();
            WorkAreaChanged?.Invoke();
        }

        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Reanchor();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Reanchor);
    }

    /// <summary>Re-anchors the bar to the (possibly resized) primary display, refreshes the
    /// work-area band, and signals the host to re-nudge windows onto the new work area.</summary>
    private void OnScreensChanged(object? sender, EventArgs e)
    {
        // Log the work area on every re-enumeration: this is the value Avalonia clamps popups to, and
        // the whole bevel-897a class is a stale one (pre-claim rcWork) surviving with no event.
        var primary = Screens?.Primary ?? Screens?.All?.FirstOrDefault();
        TaskbarLog.Debug($"OnScreensChanged bounds={primary?.Bounds} workArea={primary?.WorkingArea} rows={_rows}");

        // A shorter display may no longer fit the current row count; keep the bar within bounds.
        var previousRows = _rows;
        _rows = Math.Clamp(_rows, 1, MaxRows);
        var h = TaskbarTheme.HeightForRows(_rows);
        MinHeight = h;
        MaxHeight = h;

        PositionAtPrimaryDisplayBottom(); // re-anchor bottom edge + span the new full width
        RecomputeWorkAreaBand();          // refresh the band the mitigator reads
        // If the display forced fewer rows, the view's content height (RootGrid.Height, set only via
        // ApplyRowLayout on RowsChanged) and the persisted count would otherwise stay stale.
        if (_rows != previousRows)
            RowsChanged?.Invoke(_rows);
        WorkAreaChanged?.Invoke();         // kick an immediate re-nudge (no window moved on its own)
    }

    private void OnMonitorsChanged(object? sender, EventArgs e)
        => Avalonia.Threading.Dispatcher.UIThread.Post(() => OnScreensChanged(sender, e));

    private readonly object _bandLock = new();
    private PalRect? _workAreaBand;
    private PalRect? _zoomArea;

    /// <summary>
    /// The taskbar's occupied band in the window manager's coordinate space — top-left-origin
    /// global POINTS, matching the CGWindowList/AX bounds that <see cref="IWindowManager"/>
    /// reports. It is the bottom <see cref="TaskbarTheme.TaskbarHeight"/> strip of the primary
    /// display. Null until the window has opened and screen geometry is known.
    ///
    /// Thread-safe: the value is computed on the UI thread (screen access is UI-thread-only)
    /// and cached, so the WorkAreaMitigator's background loop can read it without touching
    /// Avalonia off-thread. Passed to the mitigator as a delegate (<c>GetWorkAreaBand</c>).
    /// </summary>
    public PalRect? GetWorkAreaBand()
    {
        lock (_bandLock) return _workAreaBand;
    }

    /// <summary>The area a zoom or tile fills on the bar's display (<see cref="TaskbarGeometry.ZoomArea"/>),
    /// refreshed with the band. The mitigator corrects only windows shaped like it (bevel-u6ue).</summary>
    public PalRect? GetZoomArea()
    {
        lock (_bandLock) return _zoomArea;
    }

    /// <summary>Re-reads the band and zoom area from the screen and reports whether either changed.
    /// Called on a timer as well as on the display events: a work-area-only change (menu bar auto-hide,
    /// a Dock appearing) raises none of those events, which left the zoom area stale (bevel-u6ue).
    /// <b>UI thread</b>: reads <c>Screens</c>.</summary>
    internal bool RefreshWorkArea()
    {
        PalRect? band0, zoom0;
        lock (_bandLock) { band0 = _workAreaBand; zoom0 = _zoomArea; }
        RecomputeWorkAreaBand();
        lock (_bandLock) return band0 != _workAreaBand || zoom0 != _zoomArea;
    }

    /// <summary>Test seam: makes the cached zoom area disagree with the screen.</summary>
    internal void StaleWorkAreaForTest()
    {
        lock (_bandLock) _zoomArea = new PalRect(-1, -1, 1, 1);
    }

    private void RecomputeWorkAreaBand()
    {
        PalRect? band = null, zoomArea = null;
        // bevel-n41t: re-read live geometry — a Dock shown/hidden changes WorkingArea with no
        // Screens.Changed on macOS, and bar-anchored popups anchored off a stale WorkingArea float
        // above the bar with a gap. No-op when nothing changed; never throws.
        ScreenRefresh.Invalidate(Screens);
        var primary = Screens?.Primary ?? Screens?.All?.FirstOrDefault();
        if (primary is not null)
        {
            // Screen.Bounds is device pixels. IWindowManager bounds are physical pixels on Windows
            // and points on macOS — TaskbarGeometry.WorkAreaBand converts so Overlaps() compares
            // like with like (PR #1 #2: a DIP band vs GetWindowRect at 200% scaling nudged windows
            // to a mid-screen boundary).
            var scale = primary.Scaling <= 0 ? 1.0 : primary.Scaling;
            var barH = TaskbarTheme.HeightForRows(_rows);
            band = TaskbarGeometry.WorkAreaBand(
                primary.Bounds, scale, barH, windowManagerUsesPhysicalPixels: OperatingSystem.IsWindows());
            zoomArea = TaskbarGeometry.ZoomArea(
                primary.Bounds, primary.WorkingArea, scale, windowManagerUsesPhysicalPixels: OperatingSystem.IsWindows());
        }
        lock (_bandLock) { _workAreaBand = band; _zoomArea = zoomArea; }
    }

    /// <summary>
    /// Flattens the ClassicWindow chrome for the taskbar. The template (Classic.Avalonia
    /// Styles/Window.axaml) wraps content in a caption (AutoAttachTitleBar) plus a
    /// DockPanel#RootLayout with a 4px all-round margin — for a control bar that must fill
    /// the strip edge-to-edge, both are removed. Without this the 4px top margin leaves a
    /// gray gap above the taskbar buttons and clips them. Parts are matched by runtime type
    /// name / template Name since the theme types are internal to that assembly.
    /// </summary>
    private void StripWindowChrome()
    {
        foreach (var child in this.GetVisualDescendants())
        {
            if (child is not Control c) continue;
            if (c.GetType().Name == "AutoAttachTitleBar")
            {
                c.IsVisible = false;
                c.Height = 0;
            }
            else if (c is ClassicBorderDecorator { Name: "Bd" } frame)
            {
                // The Classic Window template's outer frame border ("Bd") — an AltRaised 3D bevel drawn
                // from SystemColors (grey face + white highlight). For an edge-to-edge control bar it
                // shows as a Win2000 raised edge along the taskbar's top even under Luna, so flatten it:
                // the themed RootGrid then meets the desktop cleanly. The tray well is a separate,
                // unnamed Sunken decorator inside the content and is left alone.
                frame.BorderStyle = ClassicBorderStyle.None;
                frame.BorderThickness = new Thickness(0);
            }
            else if (c.Name == "RootLayout")
            {
                c.Margin = new Thickness(0);
            }
        }
    }

    /// <summary>Applies platform window-level / tool-window behaviors so the bar stays on the
    /// bottom edge and above ordinary windows.</summary>
    private void ApplyTaskbarBehaviors()
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsTaskbarNative.ApplyToolWindowStyles(this);
            return;
        }

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return;

        var handle = TryGetNativeHandle();
        if (handle == IntPtr.Zero) return;

        // kCGMainMenuWindowLevel = 24; taskbar sits just below the menu bar.
        TaskbarNative.SetWindowLevel(handle, TaskbarNative.CGMainMenuWindowLevel - 1);
        TaskbarNative.SetCanBecomeKeyWindow(handle, false);
        TaskbarNative.SetAcceptsMouseMovedEvents(handle, true);
        PopupHoverEnabler.Install();   // the bar's popups are separate NSWindows and need the same opt-in
        TaskbarNative.SetCollectionBehavior(handle,
            TaskbarNative.NSWindowCollectionBehaviorCanJoinAllSpaces |
            TaskbarNative.NSWindowCollectionBehaviorStationary |
            TaskbarNative.NSWindowCollectionBehaviorIgnoresCycle |
            TaskbarNative.NSWindowCollectionBehaviorFullScreenAuxiliary);
    }

    /// <summary>Toggles the taskbar's always-on-top level live (bevel-cust.behavior). On → just below
    /// the menu bar (the default set in <see cref="ApplyTaskbarBehaviors"/>); off → the normal window
    /// level, so ordinary windows can cover it.</summary>
    public void SetAlwaysOnTop(bool onTop)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsTaskbarNative.SetAlwaysOnTop(this, onTop);
            return;
        }
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return;
        var handle = TryGetNativeHandle();
        if (handle == IntPtr.Zero) return;
        TaskbarNative.SetWindowLevel(handle, onTop ? TaskbarNative.CGMainMenuWindowLevel - 1 : 0);
    }

    // ── Menu-scoped key focus (bevel-vk4n) ───────────────────────────────
    // The taskbar is a non-activating utility bar: at idle it must NEVER steal key focus from the user's
    // app (canBecomeKeyWindow stays false, set in ApplyTaskbarBehaviors). But a menu/popover (Start menu,
    // a task-button or tray context menu) needs live keystrokes — arrow navigation, Enter to activate,
    // Escape to dismiss — so for exactly the duration one is open we FLIP canBecomeKeyWindow true and make
    // the bar key, then flip it back and hand key focus BACK to the app that had it (macOS menu-bar-extra
    // popover behaviour). This is what makes the wired Ctrl+Esc / Escape handler and the menus' own arrow
    // keys actually reach the taskbar instead of being dead code.

    private int _priorAppPid;

    /// <summary>Whether the taskbar is currently permitted to become the key window. False at idle; true
    /// only while a menu/popover it owns is open. Drives the native <c>canBecomeKeyWindow</c> flip. Exposed
    /// (managed state, independent of the native NSWindow) so headless tests can assert the scope without a
    /// real window.</summary>
    public bool IsKeyFocusAllowed { get; private set; }

    /// <summary>True when a real native NSWindow backs this toplevel (i.e. not the headless test surface),
    /// so callers can gate process-global native hooks — e.g. the Start-menu hotkey monitor — off in tests
    /// where <see cref="TryGetNativeHandle"/> yields Zero.</summary>
    public bool HasNativeWindow =>
        RuntimeInformation.IsOSPlatform(OSPlatform.OSX) && TryGetNativeHandle() != IntPtr.Zero;

    /// <summary>Allows or forbids the taskbar becoming the key window, for the lifetime of an open menu.
    /// On allow: capture the frontmost app (to restore later), set <c>canBecomeKeyWindow</c> true, and make
    /// the bar key so its popups get keystrokes. On forbid: set it false again and re-activate the captured
    /// app, which returns key focus to where it was. The managed <see cref="IsKeyFocusAllowed"/> flag always
    /// tracks the request, even with no native window (headless), so the scope is observable in tests.</summary>
    public void SetKeyFocusAllowed(bool allowed)
    {
        if (IsKeyFocusAllowed == allowed) return;
        IsKeyFocusAllowed = allowed;

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return;
        var handle = TryGetNativeHandle();
        if (handle == IntPtr.Zero) return;

        if (allowed)
        {
            // Remember who was frontmost so we can hand key focus back on close (resigning alone can
            // leave focus nowhere on a non-activating window).
            _priorAppPid = TaskbarNative.FrontmostAppPid();
            TaskbarNative.SetCanBecomeKeyWindow(handle, true);
            TaskbarNative.MakeKey(handle);
        }
        else
        {
            TaskbarNative.SetCanBecomeKeyWindow(handle, false);
            // Re-activate the app that owned key focus when the menu opened — the reliable way to return
            // focus from a utility bar (macOS won't auto-pick a new key window for us). Gated on the LIVE
            // foreground (bevel-hx63): if a third app is frontmost now, something activated it while the
            // menu was open and handing back would stomp it.
            if (ShouldHandBackKeyFocus(_priorAppPid, TaskbarNative.FrontmostAppPid(), Environment.ProcessId))
                TaskbarNative.ActivateAppByPid(_priorAppPid);
            _priorAppPid = 0;
        }
    }

    /// <summary>Cancels the pending key-focus handback (bevel-nxic): forgets the captured prior app so the
    /// next <see cref="SetKeyFocusAllowed"/>(false) resigns key WITHOUT re-activating anyone. The handback
    /// exists to restore focus after a menu that took NO action (open, arrow, Escape); when the menu's own
    /// action was to activate a foreign window/app, re-raising the prior app would stomp that
    /// just-activated window below it (the regression this fixes). Callers invoke this the moment they
    /// drive a foreign activation/quit from an open taskbar menu. No-op when nothing was captured.</summary>
    public void CancelKeyFocusHandback() => _priorAppPid = 0;

    /// <summary>Decides whether the pending key-focus handback should actually run (bevel-hx63).
    ///
    /// The handback exists for a menu that took NO action: open, arrow around, Escape — focus must return
    /// to the app that had it. It must NOT run when the menu's action was to activate a foreign window,
    /// because re-raising the prior app would stomp the window the user just asked for (and it does so with
    /// <c>IgnoringOtherApps</c>, which outranks the helper's bare <c>activate()</c>, so it always wins).
    ///
    /// This used to be an opt-out: each call site that drove a foreign activation had to remember to call
    /// <see cref="CancelKeyFocusHandback"/> first. The group-flyout row remembered; the plain task-button
    /// <c>ActivateCommand</c> did not — so "Start menu open → click a task button" light-dismissed Start and
    /// handed focus straight back to the previously-frontmost app, which is the reported Arc/Terminal
    /// snap-back. Deciding from the live foreground instead makes it evidence-based and correct for every
    /// call site, present and future: a third app holding the foreground IS the proof that an activation we
    /// drove landed.</summary>
    /// <param name="priorAppPid">App captured as frontmost when the menu opened; 0 once cancelled/consumed.</param>
    /// <param name="frontmostPid">The frontmost app right now; 0 when it can't be determined.</param>
    /// <param name="ownPid">This process, which legitimately holds the foreground while its menu is key.</param>
    internal static bool ShouldHandBackKeyFocus(int priorAppPid, int frontmostPid, int ownPid)
    {
        if (priorAppPid <= 0) return false;              // nothing captured, or explicitly cancelled
        if (frontmostPid <= 0) return true;              // can't tell → keep the classic restore
        if (frontmostPid == priorAppPid) return true;    // prior app still front → handback is a no-op
        if (frontmostPid == ownPid) return true;         // only WE took front for the menu → restore it
        return false;                                    // a third app is front → we activated it; leave it
    }

    /// <summary>
    /// Positions the window at the bottom of the primary display, full-width,
    /// with the themed taskbar height (30 logical px).
    /// </summary>
    private void PositionAtPrimaryDisplayBottom()
    {
        // Use the primary screen from the platform abstraction.
        // On first open, the screen list is available via Screens.
        var screens = Screens;
        var primary = screens?.Primary ?? screens?.All?.FirstOrDefault();
        if (primary is null) return;

        var bounds = primary.Bounds;
        var scale = primary.Scaling <= 0 ? 1.0 : primary.Scaling;
        var taskbarHeight = TaskbarTheme.HeightForRows(_rows);

        // Bounds/Position are device pixels; Width/Height are DIP. Mixing them parks the bar
        // at the wrong Y on any scale ≠ 1 (bevel-h0sr).
        Position = TaskbarGeometry.BottomLeft(bounds, scale, taskbarHeight);
        Width = TaskbarGeometry.WidthDip(bounds, scale);
        Height = taskbarHeight;

        var heightPx = (int)Math.Round(taskbarHeight * scale);
        var widthPx = bounds.Width;
        WindowsTaskbarNative.PlaceAt(this, Position, widthPx, heightPx);
    }

    private IntPtr TryGetNativeHandle()
    {
        // Avalonia returns the content NSView on macOS; resolve its owning NSWindow so
        // setLevel:/setCollectionBehavior: land on the right object. The previous
        // INativePlatformHandleSurface cast failed (the macOS window handle doesn't
        // implement it), returned Zero, and left the taskbar at window level 0 — behind
        // ordinary windows and their drop shadows.
        var handle = ((TopLevel)this).TryGetPlatformHandle();
        return handle is null ? IntPtr.Zero : TaskbarNative.ResolveWindow(handle.Handle);
    }
}

/// <summary>
/// DEPRECATED process-wide taskbar metrics, retained as a facade over a default <see
/// cref="Bevel.Taskbar.Components.BarGeometry"/> so the 98 existing references keep working while
/// components migrate incrementally (bevel-aqr7). New code takes the geometry from its own bar —
/// <c>TaskbarWindow.Geometry</c> — because two displays may carry different components and a
/// static can only hold one value. Do not add members here.
/// </summary>
public static class TaskbarTheme
{
    private static Bevel.Taskbar.Components.BarGeometry _default = new(1);

    /// <summary>Window-button height in logical px for the active tier (default Normal = 24).</summary>
    public static int ButtonHeight => _default.ButtonHeight;

    /// <summary>Task-button icon edge in logical px for the active tier (bevel-c54t).</summary>
    public static int TaskIconSize => _default.TaskIconSize;

    /// <summary>Height per button row: the button plus its 4px (2+2) vertical margin.</summary>
    public static int RowHeight => _default.RowHeight;

    /// <summary>Single-row taskbar height in logical px: one row plus the 2px chrome inset.</summary>
    public static int TaskbarHeight => _default.TaskbarHeight;

    /// <summary>Total taskbar height (logical px) for <paramref name="rows"/> button rows.</summary>
    public static int HeightForRows(int rows)
    {
        var g = new Bevel.Taskbar.Components.BarGeometry(rows);
        g.Contribute(_default.ButtonHeight);
        return g.Height;
    }

    /// <summary>
    /// Selects the button-height tier. Still the live-apply entry point
    /// (<c>TaskbarView.axaml.cs</c> calls this on a settings change, then
    /// <c>ReapplyMetrics</c>), so it must keep working — it now rebuilds the default geometry
    /// rather than mutating statics in place.
    /// </summary>
    public static void Configure(TaskbarButtonSize size)
    {
        var g = new Bevel.Taskbar.Components.BarGeometry(1);
        g.Contribute(Bevel.Taskbar.Components.BarGeometry.ButtonHeightFor(size));
        _default = g;
    }
}

/// <summary>
/// Minimal P/Invoke helpers for taskbar-specific AppKit calls on macOS.
/// Mirrors Bevel.Desktop.NativeMac; U4/U5 centralize these into a shared
/// AppKitInterop.cs once both are stable.
/// </summary>
internal static class TaskbarNative
{
    public const int CGMainMenuWindowLevel = 24; // kCGMainMenuWindowLevel

    // NSWindowCollectionBehavior flags
    public const int NSWindowCollectionBehaviorCanJoinAllSpaces = 1 << 0;
    public const int NSWindowCollectionBehaviorStationary = 1 << 4;
    public const int NSWindowCollectionBehaviorIgnoresCycle = 1 << 5;
    public const int NSWindowCollectionBehaviorFullScreenAuxiliary = 1 << 17;


    private static readonly IntPtr sel_setLevel;
    private static readonly IntPtr sel_setCanBecomeKeyWindow;
    private static readonly IntPtr sel_setCollectionBehavior;
    private static readonly IntPtr sel_setAcceptsMouseMovedEvents;
    private static readonly IntPtr sel_window;
    private static readonly IntPtr sel_respondsToSelector;

    [DllImport(MacObjC.ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void_intptr_bool(IntPtr receiver, IntPtr selector, byte arg);

    static TaskbarNative()
    {
        // libobjc exists only on macOS; any P/Invoke here would make the TYPE INITIALIZER throw on
        // Windows/Linux and take down every caller (TypeInitializationException). All ObjC state
        // stays IntPtr.Zero off macOS and every use site already guards with IsMacOS().
        if (!OperatingSystem.IsMacOS()) return;
        sel_setLevel = MacObjC.Sel("setLevel:");
        sel_setCanBecomeKeyWindow = MacObjC.Sel("setCanBecomeKeyWindow:");
        sel_setCollectionBehavior = MacObjC.Sel("setCollectionBehavior:");
        sel_setAcceptsMouseMovedEvents = MacObjC.Sel("setAcceptsMouseMovedEvents:");
        sel_window = MacObjC.Sel("window");
        sel_respondsToSelector = MacObjC.Sel("respondsToSelector:");
    }

    /// <summary>
    /// Resolves the NSWindow for a native handle. Avalonia hands back the content NSView on
    /// macOS, but setLevel:/setCollectionBehavior: are NSWindow methods. If the object already
    /// responds to setLevel: it is the window; otherwise fetch <c>[nsView window]</c>. Checking
    /// respondsToSelector: first avoids "unrecognized selector" crashes across Avalonia versions
    /// that might hand back the window directly.
    /// </summary>
    public static IntPtr ResolveWindow(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return IntPtr.Zero;
        if (MacObjC.SendByte_IntPtr(handle, sel_respondsToSelector, sel_setLevel) != 0)
            return handle; // already an NSWindow
        if (MacObjC.SendByte_IntPtr(handle, sel_respondsToSelector, sel_window) != 0)
            return MacObjC.SendIntPtr(handle, sel_window); // NSView → its NSWindow
        return IntPtr.Zero;
    }

    public static void SetWindowLevel(IntPtr nsWindow, int level)
        => MacObjC.SendVoid_Int(nsWindow, sel_setLevel, level);

    public static void SetCanBecomeKeyWindow(IntPtr nsWindow, bool canBecomeKey)
    {
        if (MacObjC.SendByte_IntPtr(nsWindow, sel_respondsToSelector, sel_setCanBecomeKeyWindow) != 0)
            objc_msgSend_void_intptr_bool(nsWindow, sel_setCanBecomeKeyWindow, canBecomeKey ? (byte)1 : (byte)0);
    }

    /// <summary>macOS requires this for hover/pointer-enter on borderless utility windows.</summary>
    public static void SetAcceptsMouseMovedEvents(IntPtr nsWindow, bool accepts)
    {
        if (MacObjC.SendByte_IntPtr(nsWindow, sel_respondsToSelector, sel_setAcceptsMouseMovedEvents) != 0)
            objc_msgSend_void_intptr_bool(nsWindow, sel_setAcceptsMouseMovedEvents, accepts ? (byte)1 : (byte)0);
    }

    // ── Menu-scoped key focus helpers (bevel-vk4n) ───────────────────────
    [DllImport(MacObjC.ObjC, EntryPoint = "objc_msgSend")]
    private static extern int objc_msgSend_int(IntPtr receiver, IntPtr selector);
    [DllImport(MacObjC.ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_ret_int(IntPtr receiver, IntPtr selector, int arg);
    [DllImport(MacObjC.ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void_nuint(IntPtr receiver, IntPtr selector, nuint arg);

    private static readonly IntPtr cls_NSWorkspace = OperatingSystem.IsMacOS() ? objc_getClass("NSWorkspace") : IntPtr.Zero;
    private static readonly IntPtr cls_NSRunningApplication = OperatingSystem.IsMacOS() ? objc_getClass("NSRunningApplication") : IntPtr.Zero;
    private static readonly IntPtr sel_sharedWorkspace = OperatingSystem.IsMacOS() ? MacObjC.Sel("sharedWorkspace") : IntPtr.Zero;
    private static readonly IntPtr sel_frontmostApplication = OperatingSystem.IsMacOS() ? MacObjC.Sel("frontmostApplication") : IntPtr.Zero;
    private static readonly IntPtr sel_processIdentifier = (OperatingSystem.IsMacOS() ? MacObjC.Sel("processIdentifier") : IntPtr.Zero);
    private static readonly IntPtr sel_runningAppWithPid = (OperatingSystem.IsMacOS() ? MacObjC.Sel("runningApplicationWithProcessIdentifier:") : IntPtr.Zero);
    private static readonly IntPtr sel_activateWithOptions = (OperatingSystem.IsMacOS() ? MacObjC.Sel("activateWithOptions:") : IntPtr.Zero);
    private static readonly IntPtr sel_makeKeyAndOrderFront = (OperatingSystem.IsMacOS() ? MacObjC.Sel("makeKeyAndOrderFront:") : IntPtr.Zero);
    private static readonly IntPtr sel_keyCode = (OperatingSystem.IsMacOS() ? MacObjC.Sel("keyCode") : IntPtr.Zero);

    // NSApplicationActivateIgnoringOtherApps — bring the target app fully forward on restore.
    private const nuint NSApplicationActivateIgnoringOtherApps = 1 << 1;

    /// <summary>PID of the frontmost application right now, or 0 if unavailable — captured when a menu opens
    /// so focus can be returned to it on close.</summary>
    public static int FrontmostAppPid()
    {
        if (cls_NSWorkspace == IntPtr.Zero) return 0;
        var ws = MacObjC.SendIntPtr(cls_NSWorkspace, sel_sharedWorkspace);
        if (ws == IntPtr.Zero) return 0;
        var app = MacObjC.SendIntPtr(ws, sel_frontmostApplication);
        return app == IntPtr.Zero ? 0 : objc_msgSend_int(app, sel_processIdentifier);
    }

    /// <summary>Re-activates the running application with <paramref name="pid"/> — used to hand key focus
    /// back to the app that had it when a taskbar menu opened.</summary>
    public static void ActivateAppByPid(int pid)
    {
        if (cls_NSRunningApplication == IntPtr.Zero || pid <= 0) return;
        var app = objc_msgSend_ret_int(cls_NSRunningApplication, sel_runningAppWithPid, pid);
        if (app != IntPtr.Zero)
            objc_msgSend_void_nuint(app, sel_activateWithOptions, NSApplicationActivateIgnoringOtherApps);
    }

    /// <summary>Makes the window key + front, so its open popups receive keystrokes (only called after
    /// <see cref="SetCanBecomeKeyWindow"/> has been flipped true for the menu's lifetime).</summary>
    public static void MakeKey(IntPtr nsWindow)
        => objc_msgSend_void_ptr(nsWindow, sel_makeKeyAndOrderFront, IntPtr.Zero);

    // ── Live modifier state (bevel-ww71) ─────────────────────────────────────
    // The taskbar is non-activating, so keyboard events don't route to its popups and (verified) macOS
    // pointer events over the popup carry NO modifier flags. [NSEvent modifierFlags] returns the CURRENT
    // global modifier state on demand, independent of focus — poll it to drive the Quit ⇄ Force Quit swap.

    [DllImport(MacObjC.ObjC, EntryPoint = "objc_getClass")]
    private static extern IntPtr objc_getClass(string name);
    [DllImport(MacObjC.ObjC, EntryPoint = "objc_msgSend")]
    private static extern nuint objc_msgSend_nuint(IntPtr receiver, IntPtr selector);
    [DllImport(MacObjC.ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_ret_nuint_ptr(IntPtr receiver, IntPtr selector, nuint mask, IntPtr block);
    [DllImport(MacObjC.ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void_ptr(IntPtr receiver, IntPtr selector, IntPtr arg);

    private static readonly IntPtr cls_NSEvent = OperatingSystem.IsMacOS() ? objc_getClass("NSEvent") : IntPtr.Zero;
    private static readonly IntPtr sel_modifierFlags = (OperatingSystem.IsMacOS() ? MacObjC.Sel("modifierFlags") : IntPtr.Zero);
    private static readonly IntPtr sel_addGlobalMonitor = (OperatingSystem.IsMacOS() ? MacObjC.Sel("addGlobalMonitorForEventsMatchingMask:handler:") : IntPtr.Zero);
    private static readonly IntPtr sel_removeMonitor = (OperatingSystem.IsMacOS() ? MacObjC.Sel("removeMonitor:") : IntPtr.Zero);

    private static readonly nuint NSEventModifierFlagOption = (nuint)(1UL << 19);
    private static readonly nuint NSEventMaskLeftMouseDown = (nuint)(1UL << 1);
    private static readonly nuint NSEventMaskRightMouseDown = (nuint)(1UL << 3);
    private static readonly nuint NSEventMaskKeyDown = (nuint)(1UL << 10);

    /// <summary>True iff Option/Alt is held right now (queried from macOS, focus-independent).</summary>
    public static bool OptionKeyDown()
        => cls_NSEvent != IntPtr.Zero && (objc_msgSend_nuint(cls_NSEvent, sel_modifierFlags) & NSEventModifierFlagOption) != 0;

    private static readonly IntPtr sel_accessibilityDisplayShouldReduceMotion = (OperatingSystem.IsMacOS() ? MacObjC.Sel("accessibilityDisplayShouldReduceMotion") : IntPtr.Zero);

    /// <summary>True iff macOS Reduce Motion (com.apple.universalaccess reduceMotion) is on, via
    /// <c>[NSWorkspace sharedWorkspace] accessibilityDisplayShouldReduceMotion</c> (bevel-qb19: forces
    /// the taskbar attention animation to tint-only). Fails CLOSED (bevel-qb19 review): any failed
    /// lookup on macOS reports reduce-motion ON — animating when the flag is unknown is the
    /// accessibility harm, a spurious tint-only is only cosmetic. Non-macOS has no such OS setting
    /// and reports false (no lookup was attempted — that is not a failure).</summary>
    public static bool ReduceMotionOn()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        var classFound = cls_NSWorkspace != IntPtr.Zero;
        var ws = classFound ? MacObjC.SendIntPtr(cls_NSWorkspace, sel_sharedWorkspace) : IntPtr.Zero;
        var probe = ws != IntPtr.Zero ? MacObjC.SendByte(ws, sel_accessibilityDisplayShouldReduceMotion) : (byte)0;
        return EvaluateReduceMotion(isMacOS: true, nsWorkspaceClassFound: classFound,
            workspaceInstanceFound: ws != IntPtr.Zero, probeResult: probe);
    }

    /// <summary>Pure core of <see cref="ReduceMotionOn"/> — fail CLOSED: on macOS, any failed lookup
    /// (class or shared-workspace instance) means "assume reduce motion ON". Internal so tests drive
    /// every failure combination without touching ObjC.</summary>
    internal static bool EvaluateReduceMotion(bool isMacOS, bool nsWorkspaceClassFound, bool workspaceInstanceFound, byte probeResult)
    {
        if (!isMacOS) return false;   // no such OS setting off macOS — not a lookup failure
        if (!nsWorkspaceClassFound || !workspaceInstanceFound) return true;   // fail CLOSED
        return probeResult != 0;
    }

    // ── Global mouse-down monitor for click-outside dismiss (bevel-ww71) ──────
    // addGlobalMonitorForEventsMatchingMask: fires ONLY for events delivered to OTHER apps — exactly
    // "the user clicked away from us". No focus/coordinate assumptions. The handler is a GLOBAL ObjC
    // block whose Context field carries a GCHandle to THIS monitor's callback, so multiple monitors
    // can coexist — the callback is recovered from the block pointer, not a shared static.

    // Per-token pinned state. Keyed by the native monitor id so RemoveMonitor frees EXACTLY the
    // handles for the monitor being removed. The prior design kept a single set of statics, so
    // opening a second task menu overwrote the first's handles and a later RemoveMonitor freed the
    // WRONG (still-registered) monitor's block under AppKit — a native use-after-free (P0, ce-review).
    private sealed class MonitorState { public GCHandle Action; public GCHandle Block; public GCHandle Desc; }
    private static readonly Dictionary<IntPtr, MonitorState> _monitors = new();
    private static readonly object _monitorLock = new();

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void MonitorInvoke(IntPtr block, IntPtr nsEvent)
    {
        // The block pointer IS our pinned BlockLiteral; recover this monitor's own callback from its
        // Context field rather than a shared static, so the right flyout dismisses.
        try
        {
            var ctx = Marshal.PtrToStructure<BlockLiteral>(block).Context;
            if (ctx != IntPtr.Zero && GCHandle.FromIntPtr(ctx).Target is Action a) a();
        }
        catch { /* stale/freed handle — monitor is being torn down */ }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void KeyMonitorInvoke(IntPtr block, IntPtr nsEvent)
    {
        // Key variant: hand the NSEvent to the stored reader, which extracts keyCode + modifierFlags.
        try
        {
            var ctx = Marshal.PtrToStructure<BlockLiteral>(block).Context;
            if (ctx != IntPtr.Zero && GCHandle.FromIntPtr(ctx).Target is Action<IntPtr> a) a(nsEvent);
        }
        catch { /* stale/freed handle — monitor is being torn down */ }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlockLiteral { public IntPtr Isa; public int Flags; public int Reserved; public IntPtr Invoke; public IntPtr Descriptor; public IntPtr Context; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BlockDescriptor { public nuint Reserved; public nuint Size; }

    [DllImport(MacObjC.LibSystem, EntryPoint = "dlsym")]
    private static extern IntPtr dlsym(IntPtr handle, string symbol);
    private static readonly IntPtr RTLD_DEFAULT = new(-2);

    /// <summary>Install a global mouse-down monitor; <paramref name="onOutsideClick"/> runs (on the calling
    /// dispatcher's thread is the caller's job) when a click lands in another app. Returns a token to pass to
    /// <see cref="RemoveMonitor"/>, or Zero on failure (dismiss then falls back to Avalonia light-dismiss).</summary>
    public static unsafe IntPtr AddGlobalMouseDownMonitor(Action onOutsideClick)
    {
        try
        {
            var isa = dlsym(RTLD_DEFAULT, "_NSConcreteGlobalBlock");
            if (isa == IntPtr.Zero || cls_NSEvent == IntPtr.Zero) return IntPtr.Zero;

            var actionHandle = GCHandle.Alloc(onOutsideClick);   // keeps the callback alive; not pinned
            var descHandle = GCHandle.Alloc(
                new BlockDescriptor { Reserved = 0, Size = (nuint)Marshal.SizeOf<BlockLiteral>() },
                GCHandleType.Pinned);
            var block = new BlockLiteral
            {
                Isa = isa,
                Flags = 1 << 28,                 // BLOCK_IS_GLOBAL
                Reserved = 0,
                Invoke = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&MonitorInvoke,
                Descriptor = descHandle.AddrOfPinnedObject(),
                Context = GCHandle.ToIntPtr(actionHandle),
            };
            var blockHandle = GCHandle.Alloc(block, GCHandleType.Pinned);
            var mask = NSEventMaskLeftMouseDown | NSEventMaskRightMouseDown;
            var token = objc_msgSend_ret_nuint_ptr(cls_NSEvent, sel_addGlobalMonitor, mask, blockHandle.AddrOfPinnedObject());
            if (token == IntPtr.Zero)
            {
                actionHandle.Free(); blockHandle.Free(); descHandle.Free();
                return IntPtr.Zero;
            }
            lock (_monitorLock)
                _monitors[token] = new MonitorState { Action = actionHandle, Block = blockHandle, Desc = descHandle };
            return token;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>Install a global key-down monitor so Ctrl+Esc / Option+Esc can summon the Start menu even
    /// though the taskbar is a non-activating window that gets no keystrokes at idle (bevel-vk4n). Global
    /// monitors observe events delivered to OTHER apps (observe-only — they never consume), so this is the
    /// honest way to make the wired open-gesture live from anywhere. <paramref name="onKey"/> receives the
    /// event's keyCode and modifierFlags. Returns a token for <see cref="RemoveMonitor"/>, or Zero on
    /// failure. Mirrors the mouse monitor's block ABI; the callback reads the NSEvent on invoke.</summary>
    public static unsafe IntPtr AddGlobalKeyDownMonitor(Action<ulong, ulong> onKey)
    {
        try
        {
            var isa = dlsym(RTLD_DEFAULT, "_NSConcreteGlobalBlock");
            if (isa == IntPtr.Zero || cls_NSEvent == IntPtr.Zero) return IntPtr.Zero;

            // The reader runs on invoke: pull keyCode + modifierFlags off the NSEvent and forward them.
            Action<IntPtr> reader = nsEvent =>
            {
                var keyCode = (ulong)objc_msgSend_nuint(nsEvent, sel_keyCode);
                var flags = (ulong)objc_msgSend_nuint(nsEvent, sel_modifierFlags);
                onKey(keyCode, flags);
            };

            var actionHandle = GCHandle.Alloc(reader);
            var descHandle = GCHandle.Alloc(
                new BlockDescriptor { Reserved = 0, Size = (nuint)Marshal.SizeOf<BlockLiteral>() },
                GCHandleType.Pinned);
            var block = new BlockLiteral
            {
                Isa = isa,
                Flags = 1 << 28,                 // BLOCK_IS_GLOBAL
                Reserved = 0,
                Invoke = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&KeyMonitorInvoke,
                Descriptor = descHandle.AddrOfPinnedObject(),
                Context = GCHandle.ToIntPtr(actionHandle),
            };
            var blockHandle = GCHandle.Alloc(block, GCHandleType.Pinned);
            var token = objc_msgSend_ret_nuint_ptr(cls_NSEvent, sel_addGlobalMonitor, NSEventMaskKeyDown, blockHandle.AddrOfPinnedObject());
            if (token == IntPtr.Zero)
            {
                actionHandle.Free(); blockHandle.Free(); descHandle.Free();
                return IntPtr.Zero;
            }
            lock (_monitorLock)
                _monitors[token] = new MonitorState { Action = actionHandle, Block = blockHandle, Desc = descHandle };
            return token;
        }
        catch { return IntPtr.Zero; }
    }

    public static void RemoveMonitor(IntPtr token)
    {
        if (token == IntPtr.Zero) return;
        try { objc_msgSend_void_ptr(cls_NSEvent, sel_removeMonitor, token); } catch { }
        MonitorState? st;
        lock (_monitorLock) { _monitors.Remove(token, out st); }
        if (st is null) return;
        if (st.Action.IsAllocated) st.Action.Free();
        if (st.Block.IsAllocated) st.Block.Free();
        if (st.Desc.IsAllocated) st.Desc.Free();
    }

    public static void SetCollectionBehavior(IntPtr nsWindow, int behavior)
        => MacObjC.SendVoid_Int(nsWindow, sel_setCollectionBehavior, behavior);
}
