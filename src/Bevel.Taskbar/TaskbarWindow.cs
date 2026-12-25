using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.UI;
using Bevel.UI.Native;
using Classic.Avalonia.Theme;

namespace Bevel.Taskbar;

/// <summary>
/// A borderless taskbar on one screen. Only the primary owns host integration. Per 02-macos-platform.md §3.1/3.2: macOS window level
/// kCGMainMenuWindowLevel-1 with canJoinAllSpaces | stationary | ignoresCycle |
/// fullScreenAuxiliary collection behavior.
/// </summary>
public sealed class TaskbarWindow : BevelWindow
{
    private readonly IDockController? _dockController;
    private readonly IDesktopEnvironment? _desktop;
    private int _rows;
    private static readonly TimeSpan FullscreenSlideDuration = TimeSpan.FromMilliseconds(150);
    private static readonly CubicEaseOut FullscreenSlideEasing = new();
    private readonly TranslateTransform _fullscreenSlide = new();
    private readonly DispatcherTimer _fullscreenSlideTimer = new(DispatcherPriority.Render)
        { Interval = TimeSpan.FromMilliseconds(16) };
    private Vector _fullscreenSlideOrigin;
    private long _fullscreenSlideStarted;
    private Bevel.Taskbar.Components.BarGeometry _geometry = new(1);

    /// <summary>Current number of button rows (Win2000 drag-to-resize, bevel-0ml).</summary>
    public int Rows => _rows;

    /// <summary>This bar's own geometry. Rebuilt when rows or a component's contribution change.</summary>
    internal Bevel.Taskbar.Components.BarGeometry Geometry => _geometry;

    /// <summary>
    /// Store the latest height per component. Reapplying the resolved geometry lets the
    /// bar shrink when its tallest contributor switches to a smaller tier.
    /// </summary>
    internal void ContributeHeight(string instanceId, int heightDip)
    {
        _geometry.SetContribution(instanceId, heightDip);
        ReapplyMetrics();
    }

    /// <summary>Raised after the row count changes (drag-resize) so the view can re-flow
    /// buttons and the composition root can persist the new count.</summary>
    public event Action<int>? RowsChanged;
    public event Action<int>? UserResized;
    internal void ResizeFromGrip(PixelPoint pointer)
    {
        if (Display is not { } target) return;
        int initial = Rows;
        SetRows(Placement(target).RowsAt(pointer, Edge, target.Scale, FirstRowDip, RowStepDip));
        if (Rows != initial) UserResized?.Invoke(Rows);
    }

    /// <summary>Raised after a display reconfiguration (resolution/arrangement change) has
    /// re-anchored the bar and refreshed the work-area band, so the host can kick an immediate
    /// window re-nudge — a display change moves no window, so the mitigator's event stream would
    /// otherwise stay silent until its slow safety poll.</summary>
    public event Action? WorkAreaChanged;

    public TaskbarWindow(IDockController? dockController = null, int rows = 1,
        IDesktopEnvironment? desktop = null, TaskbarDisplay? secondary = null)
    {
        _fullscreenSlideTimer.Tick += AdvanceFullscreenSlide;
        _secondary = secondary;
        _dockController = secondary == null ? dockController : null;
        _desktop = desktop;
        _rows = Math.Max(1, rows);
        _geometry = new Components.BarGeometry(_rows);
        _geometry.SetContribution("tasks", TaskbarTheme.ButtonHeight);
        Title = "Bevel Taskbar";
        WindowState = WindowState.Normal;
        SystemDecorations = SystemDecorations.None;
        ShowInTaskbar = false;

        // The taskbar is a chromeless special window: the Luna framed-window frame
        // (Bevel.Metric.WindowContentBorder — a blue border on the sides+bottom below the caption) must NOT
        // wrap it. Zero it in the window's own resource scope so the ClassicWindow template resolves 0 here
        // while framed dialogs still get their frame.
        Resources[Bevel.UI.ThemeTokens.MetricWindowContentBorder] = new Avalonia.Thickness(0);

        // Let the background-opacity setting actually show through (bevel-cust.appearance): a transparent
        // window means RootGrid's translucent background composites over the desktop instead of an opaque
        // window fill (the root cause of "opacity did nothing"). At 100% opacity RootGrid is fully opaque,
        // so the default look is unchanged.
        Background = Avalonia.Media.Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome;
        // Linux: as a dock the bar takes the first click; as a normal window that click would only focus it.
        if (OperatingSystem.IsLinux())
            X11Properties.SetNetWmWindowType(this, Avalonia.Controls.Platform.X11NetWmWindowType.Dock);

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
                RenderTransform = _fullscreenSlide,
                [!ContentPresenter.ContentProperty] = parent[!ContentControl.ContentProperty],
                [!ContentPresenter.ContentTemplateProperty] = parent[!ContentControl.ContentTemplateProperty],
            };
            presenter.RegisterInNameScope(scope);
            // Wrap in a VisualLayerManager so the window still provides the overlay/adorner layers that
            // popups, tooltips and the window-preview flyout need (the stock ClassicWindow template had
            // one; a bare ContentPresenter does not → "no overlay layer" and dead tooltips).
            return new VisualLayerManager { Child = new Border { ClipToBounds = true, Child = presenter } };
        });

        // The ClassicWindow theme sets MinHeight=50; without overriding it the taskbar
        // window is clamped to 50px (leaving a gray gap above the content). Lock the window
        // to exactly the taskbar height for the current row count.

        // Apply the initial frame before the native window opens.
        PositionOnDisplay();
    }

    internal void ConfigureButtons(TaskbarButtonSize size)
    {
        int height = Components.BarGeometry.ButtonHeightFor(size);
        if (_geometry.Contributions.GetValueOrDefault("tasks") == height) return;
        ContributeHeight("tasks", height);
    }

    private int FirstRowDip => IsVertical ? Math.Max(88, _geometry.ButtonHeight + 58) : _geometry.TaskbarHeight;
    private int RowStepDip => IsVertical ? 40 : _geometry.RowHeight;

    /// <summary>Keep the bar within 40% of the usable extent perpendicular to its edge.</summary>
    public int MaxRows
    {
        get
        {
            if (Display is not { } target) return 4;
            var area = Placement(target).Zoom;
            double extent = IsVertical ? area.Width : area.Height;
            if (OperatingSystem.IsWindows()) extent /= Math.Max(1, target.Scale);
            return Math.Clamp(1 + (int)Math.Floor((extent * 0.4 - FirstRowDip) / RowStepDip), 1, 8);
        }
    }

    /// <summary>
    /// Sets the taskbar to <paramref name="rows"/> button rows (clamped to [1, <see cref="MaxRows"/>]),
    /// growing inwards from the selected edge, refreshing the work-area band, and raising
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
        ReapplyMetrics();   // re-lock the height, re-anchor the bottom edge, refresh the band, raise RowsChanged
    }

    /// <summary>Re-applies the window height/anchor + work-area band — after a row-count change (the tail
    /// of <see cref="SetRows"/>) or a per-button METRIC change, i.e. the button-size tier changed live
    /// (bevel-cust; height derives from this window’s geometry) — and re-raises
    /// <see cref="RowsChanged"/> so the view re-runs its row layout at the new height.</summary>
    public void ReapplyMetrics()
    {
        PositionOnDisplay();
        RecomputeWorkAreaBand();
        RowsChanged?.Invoke(_rows);
        WorkAreaChanged?.Invoke();
    }

    private readonly TaskbarDisplay? _secondary;
    private bool _replaceExplorer, _opened;
    private bool KeepNativeTray => OperatingSystem.IsWindows() && !_replaceExplorer;
    public bool IsSecondary => _secondary != null;
    /// <summary>A secondary bar finds its screen by its bounds each time: the rest of the captured record
    /// (work area, scale) goes stale when Explorer's taskbar or the menu bar changes.</summary>
    internal TaskbarDisplay? Display => _secondary is { } own
        ? Screens?.All.FirstOrDefault(s => s.Bounds == own.Bounds) is { } live ? TaskbarDisplay.FromScreen(live) : own
        : ((Screens?.Primary ?? Screens?.All.FirstOrDefault()) is { } primary ? TaskbarDisplay.FromScreen(primary) : null);
    internal TaskbarEdge Edge { get; private set; }
    internal bool IsVertical => TaskbarPlacement.Vertical(Edge);
    internal bool AutoHide { get; private set; }
    private bool _hidden;
    internal bool IsFullscreenSuppressed { get; private set; }
    internal bool IsConcealed => _hidden;
    internal int ThicknessDip => FirstRowDip + (_rows - 1) * RowStepDip;

    public void SetPlacement(TaskbarEdge edge, bool autoHide, bool replaceExplorer = false)
    {
        bool changeClaim = OperatingSystem.IsWindows() && _replaceExplorer != replaceExplorer;
        if (Edge == edge && AutoHide == autoHide && !changeClaim) return;
        _replaceExplorer = replaceExplorer;
        if (_opened && changeClaim) ClaimDockAndReanchor();
        Edge = edge;
        AutoHide = autoHide;
        SetConcealed(false);
        if (_rows > MaxRows) SetRows(_rows);
        else ReapplyMetrics();
    }

    internal void SetConcealed(bool hide)
    {
        if (_hidden == hide || (hide && !AutoHide)) return;
        _hidden = hide;
        if (Content is TaskbarView view) view.ShowRevealStrip(hide);
        PositionOnDisplay();
    }

    internal void SetFullscreenSuppressed(bool suppressed, bool? animate = null)
    {
        if (!_opened || IsFullscreenSuppressed == suppressed) return;
        IsFullscreenSuppressed = suppressed;
        RecomputeWorkAreaBand();
        IsHitTestVisible = !suppressed;
        _fullscreenSlideTimer.Stop();
        bool native = HasNativeWindow || TryGetPlatformHandle()?.HandleDescriptor == "HWND";
        bool slide = animate ?? (native && !TaskbarNative.ReduceMotionOn());

        if (suppressed)
        {
            if (Content is TaskbarView view) view.DismissForFullscreen();
        }
        else if (!IsVisible)
        {
            SetFullscreenSlideOffset(slide ? FullscreenSlideExtent() : default);
            bool activate = ShowActivated;
            ShowActivated = false;
            try { Show(); }
            finally { ShowActivated = activate; }
            PositionOnDisplay();
            if (OperatingSystem.IsWindows()) ApplyWindowsOrder();   // showing can raise it over the app
        }

        if (slide)
        {
            // Keep the native frame on this display. Slide its clipped contents from their
            // current offset so a quick fullscreen toggle can reverse the transition smoothly.
            _fullscreenSlideOrigin = new(_fullscreenSlide.X, _fullscreenSlide.Y);
            _fullscreenSlideStarted = Stopwatch.GetTimestamp();
            _fullscreenSlideTimer.Start();
        }
        else FinishFullscreenSlide();
        WorkAreaChanged?.Invoke();
    }

    private Vector FullscreenSlideExtent()
    {
        double thickness = IsConcealed ? 3 : ThicknessDip;
        return Edge switch
        {
            TaskbarEdge.Top => new(0, -thickness),
            TaskbarEdge.Left => new(-thickness, 0),
            TaskbarEdge.Right => new(thickness, 0),
            _ => new(0, thickness)
        };
    }

    private void AdvanceFullscreenSlide(object? sender, EventArgs e)
    {
        StepFullscreenSlide(Stopwatch.GetElapsedTime(_fullscreenSlideStarted) / FullscreenSlideDuration);
    }

    internal void StepFullscreenSlide(double progress)
    {
        if (progress >= 1)
        {
            FinishFullscreenSlide();
            return;
        }
        var target = IsFullscreenSuppressed ? FullscreenSlideExtent() : default;
        SetFullscreenSlideOffset(_fullscreenSlideOrigin +
            (target - _fullscreenSlideOrigin) * FullscreenSlideEasing.Ease(progress));
    }

    private void FinishFullscreenSlide()
    {
        _fullscreenSlideTimer.Stop();
        if (IsFullscreenSuppressed) Hide();
        SetFullscreenSlideOffset(default);
    }

    private void SetFullscreenSlideOffset(Vector offset)
    {
        _fullscreenSlide.X = offset.X;
        _fullscreenSlide.Y = offset.Y;
    }

    private TaskbarPlacement Placement(TaskbarDisplay target) =>
        // Linux takes the space that the bar itself reserves out of the work area. A top bar would follow it down.
        TaskbarPlacement.Compute(OperatingSystem.IsLinux() && Edge == TaskbarEdge.Top ? target with { Work = target.Bounds } : target, Edge, ThicknessDip, AutoHide || IsFullscreenSuppressed, OperatingSystem.IsWindows(), KeepNativeTray);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        StripWindowChrome();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_opened) return; // Hide/Show for fullscreen leaves host claims and subscriptions intact.
        _opened = true;
        StripWindowChrome();
        ApplyTaskbarBehaviors();
        // Screens are valid now (the ctor may have run with an empty list). Park on the
        // true bottom BEFORE claiming the native bar so we have a first-paint position.
        PositionOnDisplay();

        // A primary bar alone claims the Dock. Explorer keeps its own notification area and
        // working-area inset unless the user explicitly opts into replacement.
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
        // PAL's WM_DISPLAYCHANGE watcher (bevel-h0sr). The timer below catches work-area-only updates.
        if (Screens is not null)
            Screens.Changed += OnScreensChanged;
        if (_desktop is not null)
            _desktop.MonitorsChanged += OnMonitorsChanged;

        // The zoom area also follows the screen's WORKING area, which moves with the menu bar's
        // auto-hide or a Dock appearing without any of the events above. A cheap UI-thread re-check
        // keeps it honest and re-nudges only when something really changed (bevel-u6ue).
        _workAreaTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _workAreaTimer.Tick += (_, _) =>
        {
            if (Content is TaskbarView view) view.ClockControl.CatchUp();
            if (OperatingSystem.IsWindows() && _onTop && _fullscreenApp == IntPtr.Zero)
                WindowsTaskbarNative.KeepOnTop(WindowsTaskbarNative.HandleOf(this));
            if (!RefreshWorkArea()) return;
            PositionOnDisplay();
            WorkAreaChanged?.Invoke();
        };
        _workAreaTimer.Start();
    }

    private Avalonia.Threading.DispatcherTimer? _workAreaTimer;

    protected override void OnClosed(EventArgs e)
    {
        _fullscreen?.Dispose();
        _fullscreen = null;
        _opened = false;
        _fullscreenSlideTimer.Stop();
        _workAreaTimer?.Stop();
        if (Screens is not null)
            Screens.Changed -= OnScreensChanged;
        if (_desktop is not null)
            _desktop.MonitorsChanged -= OnMonitorsChanged;
        // Restore the native Dock / Shell_TrayWnd. Must run here, not only on host Dispose:
        // a graceful shutdown closes the window first (bevel-injy). Fire-and-forget — the
        // macOS path already hops off the UI thread internally.
        if (!KeepNativeTray) _ = _dockController?.SetAutoHideAsync(false);
        base.OnClosed(e);
    }

    /// <summary>Hide the host Dock / native taskbar, then re-park on the (possibly expanded)
    /// primary bottom so we are not left sitting on the old work-area inset.</summary>
    private async void ClaimDockAndReanchor()
    {
        try
        {
            if (_dockController is not null)
                await _dockController.SetAutoHideAsync(!KeepNativeTray);
        }
        catch { /* claim is best-effort; still re-anchor */ }

        void Reanchor()
        {
            if (!_opened) return;
            PositionOnDisplay();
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
        SetRows(_rows);

        PositionOnDisplay(); // re-anchor after a change in resolution or usable extent
        RecomputeWorkAreaBand();          // refresh the band the mitigator reads
        // If the display forced fewer rows, the view's content height (RootGrid.Height, set only via
        // ApplyRowLayout on RowsChanged) and the persisted count would otherwise stay stale.

        WorkAreaChanged?.Invoke();         // kick an immediate re-nudge (no window moved on its own)
    }

    private void OnMonitorsChanged(object? sender, EventArgs e)
        => Avalonia.Threading.Dispatcher.UIThread.Post(() => OnScreensChanged(sender, e));

    private readonly object _bandLock = new();
    private PalRect _displayBounds;
    private PalRect? _workAreaBand;
    private PalRect? _zoomArea, _available;
    private double _pixelScale = 1;
    public PalRect? AvailableArea()
    {
        lock (_bandLock) return _available;
    }

    public TaskbarReservation? Reservation()
    {
        lock (_bandLock)
            return _workAreaBand is { } band && _zoomArea is { } zoom
                ? new TaskbarReservation(band, zoom, Edge, _displayBounds, _pixelScale) : null;
    }

    /// <summary>
    /// The band in the host window manager’s coordinate system. Auto-hidden bars reserve no band.
    /// The UI thread caches this value for the background work-area mitigator.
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

    private int[] _strut = [];

    private void ReserveSpace(PixelRect frame)
    {
        var strut = AutoHide || IsFullscreenSuppressed ? new int[12] : LinuxTaskbarNative.Strut(frame, Edge, Screens.All.Select(s => s.Bounds).ToList());
        if (strut.AsSpan().SequenceEqual(_strut)) return;
        _strut = strut;
        LinuxTaskbarNative.Reserve(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero, strut);
    }

    private void RecomputeWorkAreaBand()
    {
        ScreenRefresh.Invalidate(Screens);
        if (Display is not { } target) return;
        var layout = Placement(target);
        lock (_bandLock)
        {
            _displayBounds = target.ToWindowSpace(target.Bounds, OperatingSystem.IsWindows());
            _workAreaBand = AutoHide || IsFullscreenSuppressed ? null : layout.Band;
            _zoomArea = layout.Zoom;
            _available = layout.Available;
            _pixelScale = OperatingSystem.IsWindows() ? target.Scale : 1;
        }
        if (OperatingSystem.IsLinux() && _opened) ReserveSpace(layout.Frame);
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
            ApplyWindowsOrder();
            if (_fullscreen is null && WindowsTaskbarNative.HandleOf(this) is var hwnd && hwnd != IntPtr.Zero)
                _fullscreen = new WindowsFullscreenWatcher(hwnd, cover => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (!_opened) return;
                    _fullscreenApp = cover;
                    ApplyWindowsOrder();
                }));
            return;
        }

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return;

        var handle = TryGetNativeHandle();
        if (handle == IntPtr.Zero) return;

        MacObjC.SetWindowLevel(handle, MacLevel(_onTop));
        TaskbarNative.SetCanBecomeKeyWindow(handle, false);
        TaskbarNative.SetAcceptsMouseMovedEvents(handle, true);
        PopupHoverEnabler.Install();   // the bar's popups are separate NSWindows and need the same opt-in
        MacObjC.SetCollectionBehavior(handle,
            MacObjC.NSWindowCollectionBehaviorCanJoinAllSpaces |
            MacObjC.NSWindowCollectionBehaviorStationary |
            MacObjC.NSWindowCollectionBehaviorIgnoresCycle |
            MacObjC.NSWindowCollectionBehaviorFullScreenAuxiliary);
    }

    private WindowsFullscreenWatcher? _fullscreen;
    private IntPtr _fullscreenApp;
    private bool _onTop = true;

    /// <summary>The one place that decides where the bar sits among other windows on Windows. It steps
    /// behind a full-screen app, but not while the user is in one of its menus.</summary>
    private void ApplyWindowsOrder() =>
        WindowsTaskbarNative.SetOrder(this, _onTop || IsKeyFocusAllowed,
            IsKeyFocusAllowed ? IntPtr.Zero : _fullscreenApp);

    /// <summary>On → just below the menu bar (kCGMainMenuWindowLevel); off → the normal window level, so
    /// ordinary windows can cover the bar.</summary>
    internal static int MacLevel(bool onTop) => onTop ? TaskbarNative.CGMainMenuWindowLevel - 1 : 0;

    /// <summary>Toggles the taskbar's always-on-top level live (bevel-cust.behavior). Remembered, because
    /// <see cref="ApplyTaskbarBehaviors"/> runs again after the Dock is claimed.</summary>
    public void SetAlwaysOnTop(bool onTop)
    {
        _onTop = onTop;
        if (OperatingSystem.IsWindows())
        {
            ApplyWindowsOrder();
            return;
        }
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return;
        var handle = TryGetNativeHandle();
        if (handle == IntPtr.Zero) return;
        MacObjC.SetWindowLevel(handle, MacLevel(onTop));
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
    private IntPtr _priorHwnd;
    public bool IsKeyFocusAllowed { get; private set; }

    /// <summary>True when a real native NSWindow backs this toplevel (i.e. not the headless test surface),
    /// so callers can gate process-global native hooks — e.g. the Start-menu hotkey monitor — off in tests
    /// where <see cref="TryGetNativeHandle"/> yields Zero.</summary>
    public bool HasNativeWindow =>
        RuntimeInformation.IsOSPlatform(OSPlatform.OSX) && TryGetNativeHandle() != IntPtr.Zero;

    /// <summary>The Windows twin of <see cref="HasNativeWindow"/>.</summary>
    internal bool HasWindowsHandle => WindowsTaskbarNative.HandleOf(this) != IntPtr.Zero;

    /// <summary>The user chose to have this bar instead of Explorer's, so Explorer's is hidden.</summary>
    internal bool ReplacesExplorer => _replaceExplorer;

    /// <summary>Allows or forbids the taskbar becoming the key window, for the lifetime of an open menu.
    /// On allow: capture the frontmost app (to restore later), set <c>canBecomeKeyWindow</c> true, and make
    /// the bar key so its popups get keystrokes. On forbid: set it false again and re-activate the captured
    /// app, which returns key focus to where it was. The managed <see cref="IsKeyFocusAllowed"/> flag always
    /// tracks the request, even with no native window (headless), so the scope is observable in tests.</summary>
    public void SetKeyFocusAllowed(bool allowed)
    {
        if (IsKeyFocusAllowed == allowed) return;
        IsKeyFocusAllowed = allowed;
        if (OperatingSystem.IsWindows())
        {
            if (_fullscreenApp != IntPtr.Zero || !_onTop) ApplyWindowsOrder();
            WindowsTaskbarNative.SetKeyFocus(this, allowed, ref _priorHwnd);
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            LinuxTaskbarNative.SetKeyFocus(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero, allowed);
            return;
        }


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
    public void CancelKeyFocusHandback() { _priorAppPid = 0; _priorHwnd = IntPtr.Zero; }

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
    /// Apply the edge, display scale and current thickness together, including the reveal strip.
    /// </summary>
    private void PositionOnDisplay()
    {
        if (Display is not { } target) return;
        var placement = Placement(target);
        var frame = placement.Frame;
        if (_hidden)
        {
            // Shrink in place, keeping a 3-DIP strip inside the owning screen. Sliding a full
            // window off-screen would cover an adjacent display or trigger OS clamping.
            int peek = Math.Max(1, (int)Math.Ceiling(3 * target.Scale));
            frame = Edge switch
            {
                TaskbarEdge.Top => new(frame.X, frame.Y, frame.Width, peek),
                TaskbarEdge.Bottom => new(frame.X, frame.Bottom - peek, frame.Width, peek),
                TaskbarEdge.Left => new(frame.X, frame.Y, peek, frame.Height),
                _ => new(frame.Right - peek, frame.Y, peek, frame.Height)
            };
        }
        var scale = target.Scale > 0 ? target.Scale : 1;
        double width = frame.Width / scale, height = frame.Height / scale;
        if (!IsVertical) height = _hidden ? 3 : ThicknessDip;
        else width = _hidden ? 3 : ThicknessDip;
        MinHeight = MinWidth = 0;
        MaxHeight = MaxWidth = double.PositiveInfinity;
        Width = width;
        Height = height;
        if (!IsVertical) MinHeight = MaxHeight = height;
        else MinWidth = MaxWidth = width;
        Position = frame.Position;
        if (!IsFullscreenSuppressed)
            WindowsTaskbarNative.PlaceAt(this, Position, frame.Width, frame.Height);
    }

    private IntPtr TryGetNativeHandle()
    {
        // Avalonia returns the content NSView on macOS; resolve its owning NSWindow so
        // setLevel:/setCollectionBehavior: land on the right object. The previous
        // INativePlatformHandleSurface cast failed (the macOS window handle doesn't
        // implement it), returned Zero, and left the taskbar at window level 0 — behind
        // ordinary windows and their drop shadows.
        var handle = ((TopLevel)this).TryGetPlatformHandle();
        return handle is null ? IntPtr.Zero : MacObjC.ResolveWindow(handle.Handle);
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
/// Minimal P/Invoke helpers for taskbar-specific AppKit calls on macOS. The window-level calls the
/// desktop window shares (resolve, level, collection behaviour) live in <see cref="MacObjC"/>.
/// </summary>
internal static class TaskbarNative
{
    public const int CGMainMenuWindowLevel = 24; // kCGMainMenuWindowLevel

    private static readonly IntPtr sel_setCanBecomeKeyWindow;
    private static readonly IntPtr sel_setAcceptsMouseMovedEvents;
    private static readonly IntPtr sel_respondsToSelector;

    [DllImport(MacObjC.ObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void_intptr_bool(IntPtr receiver, IntPtr selector, byte arg);

    static TaskbarNative()
    {
        // libobjc exists only on macOS; any P/Invoke here would make the TYPE INITIALIZER throw on
        // Windows/Linux and take down every caller (TypeInitializationException). All ObjC state
        // stays IntPtr.Zero off macOS and every use site already guards with IsMacOS().
        if (!OperatingSystem.IsMacOS()) return;
        sel_setCanBecomeKeyWindow = MacObjC.Sel("setCanBecomeKeyWindow:");
        sel_setAcceptsMouseMovedEvents = MacObjC.Sel("setAcceptsMouseMovedEvents:");
        sel_respondsToSelector = MacObjC.Sel("respondsToSelector:");
    }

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

    private static readonly IntPtr sel_isHidden = OperatingSystem.IsMacOS() ? MacObjC.Sel("isHidden") : IntPtr.Zero;

    /// <summary>True when macOS reports the app as hidden (Cmd-H). False when unknown, and on
    /// platforms that stop listing a hidden app's windows.</summary>
    public static bool IsAppHidden(int pid)
    {
        if (cls_NSRunningApplication == IntPtr.Zero || pid <= 0) return false;
        var app = objc_msgSend_ret_int(cls_NSRunningApplication, sel_runningAppWithPid, pid);
        return app != IntPtr.Zero && MacObjC.SendByte(app, sel_isHidden) != 0;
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
    /// accessibility harm, a spurious tint-only is only cosmetic. Windows has the same choice as
    /// "Animation effects". Linux desktops share no such setting, so it reports false there.</summary>
    public static bool ReduceMotionOn()
    {
        if (OperatingSystem.IsWindows()) return WindowsTaskbarNative.AnimationsOff();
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

}
