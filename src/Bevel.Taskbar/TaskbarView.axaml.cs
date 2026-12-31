using System.Collections.Specialized;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.Taskbar.Components;

namespace Bevel.Taskbar;

public partial class TaskbarView : UserControl
{
    private StartMenu? _startMenu;
    private ITabProvider? _tabProvider;
    private Action? _quit;
    private Action? _restart;
    private Func<Bevel.Pal.Abstractions.LogoutKind, Task>? _session;   // bevel-4vce
    private Func<Task<(bool Available, string? Version, bool Ready)>>? _queryUpdate;  // bevel-ij3n
    private Action? _applyUpdate;   // bevel-ym0: apply the pending package + restart
    private Func<bool>? _updateNeedsAdministrator;
    private DispatcherTimer? _updateBadgeTimer;
    /// Targeted repair for a lost core link: respawn only the shell-core process (the launcher owns it).
    /// Null when unsupervised — the repair menu then offers only the whole-shell restart.
    private Action? _restartCore;
    private Action? _openSettings;
    private Action<Bevel.Core.Vfs.VfsPath>? _openFolder;
    /// <summary>bevel-4nct: "Show in Filer" on a task-button menu — reveals the owning app's bundle
    /// path in a Filer window (parent open, the app selected). Wired like openFolder.</summary>
    private Action<string>? _revealInFiler;
    private Action? _openSearch;
    private Action? _toggleDesktop;
    private Func<bool?>? _desktopRunning;
    private Action? _toggleLock;
    private int _maxButtonWidth = 160;
    private int _minButtonWidth = 80;
    private TaskbarButtonWidthMode _widthMode = TaskbarButtonWidthMode.ShrinkToFit;
    // bevel-14yw: hover-preview size (logical px), live-applied from settings.
    private int _previewWidth = 248;
    private int _previewHeight = 168;
    private const int MinPreviewPx = 32;
    private const int MaxPreviewPx = 1024;
    private readonly BarGeometry _initialMetrics = new(1);
    private BarGeometry Metrics => _window?.Geometry ?? _initialMetrics;
    private TaskbarButtonSize _buttonSize = TaskbarButtonSize.Normal;
    private TaskbarGroupingMode _grouping = TaskbarGroupingMode.Never;
    private TaskbarWindowSort _sort = TaskbarWindowSort.OpenOrder;
    private bool _windowlessLast;
    private bool _showOtherSpaces = true;
    private TaskbarButtonLabels _buttonLabels = TaskbarButtonLabels.Auto;
    private bool _middleClickCloses = true;
    private int _trayOverflowCap = 8;
    private int _trayIconSize = 16;
    private bool _locked;
    private bool _alwaysOnTop = true;
    private bool _showDesktop;
    private int _fontSize;
    /// <summary>Start badge edge from the theme's <c>Bevel.Metric.StartBadgeSize</c> (live via resource observable).</summary>
    private double _startBadgeSize = StartLogo.DefaultSize;
    /// <summary>User option: the full glass-and-core mark even at small size (Appearance tab).</summary>
    private bool _startBadgeFullDetail;
    private string _bgColor = "";
    private int _opacity = 100;
    private TaskbarWindow? _window;
    private TaskbarViewModel? _vm;
    /// <summary>bevel-44vg dev flag (BEVEL_ENABLE_MOVE_TO_SPACE=1): adds the per-window
    /// "Move to Space ▶" submenu to the task-button context menu. The verb is private-SkyLight-only
    /// (SPIKE), so it stays hidden unless explicitly enabled.</summary>
    private static readonly bool MoveToSpaceEnabled =
        Environment.GetEnvironmentVariable("BEVEL_ENABLE_MOVE_TO_SPACE") == "1";
    /// <summary>Budget for the Space list fetch on right-click (bevel-44vg): an open MenuFlyout
    /// never repaints, so the list must exist before TryShow; a slow/missing helper must not stall
    /// the menu — no submenu beats a stalled one.</summary>
    private static readonly TimeSpan SpaceListBudget = TimeSpan.FromMilliseconds(1500);
    /// <summary>Composes the toolbar and notification regions from <see cref="BevelSettings.TaskbarComponents"/> (bevel-aqr7
    /// Task 14). Null until <see cref="InitComponentRegion"/> runs from <see cref="OnLoaded"/>.</summary>
    private IAppEnvironment? _appEnv;
    private IIconProvider? _iconProvider;
    private IThumbnailProvider? _thumbnailProvider;
    private ComponentBarHost? _componentHost;
    private TaskbarLayoutHost? _layoutHost;
    internal TaskbarLayoutHost? LayoutHost => _layoutHost;
    /// <summary>Last applied settings snapshot (bevel-5dn). Used to diff-guarded re-apply only changed sections.</summary>
    private BevelSettings? _applied;
    /// <summary>
    /// Test-only seam (bevel-aqr7 Task 14 fix round 2, Finding 1): lets <c>Bevel.Taskbar.Tests</c>
    /// (via the existing <c>InternalsVisibleTo</c>) drive <see cref="ApplyComponentRegion"/> directly
    /// and inspect the REAL resulting slots, rather than a test re-implementing the type filter
    /// inline and never exercising the production call site at all.
    /// </summary>
    internal ComponentBarHost? ComponentHost => _componentHost;
    /// <summary>
    /// The settings snapshot <see cref="Initialize"/> was called with, held only long enough to seed
    /// <see cref="InitComponentRegion"/> from <see cref="OnLoaded"/>. It cannot run at Initialize-time
    /// itself: <c>Initialize</c> is called BEFORE this view is parented into its owning
    /// <c>TaskbarWindow</c> (see <c>App.axaml.cs</c>'s <c>CreateTaskbarSurfaceCore</c>), so
    /// <see cref="_window"/> — and the real <c>BarGeometry</c> the host needs — isn't set until
    /// <c>OnLoaded</c> runs, exactly like the other attach-dependent seeding (<c>ApplyAppearance</c>)
    /// just below it.
    /// </summary>
    private Bevel.Core.BevelSettings? _initialSettings;
    private bool _resizing;
    private DispatcherTimer? _tooltipTimer;
    // bevel-14yw: previews must be reachable + clickable. Moving the pointer from the button onto
    // the preview must NOT dismiss it; hide only when the pointer leaves BOTH (deferred + cancellable).
    private DispatcherTimer? _hideTooltipTimer;
    private bool _pointerOverPreview;
    private Control? _tooltipAnchor;
    private int _previewGeneration;   // tags each hover-preview capture so a superseded/late one is discarded
    private bool _wired;
    private bool _layoutQueued;
    /// <summary>bevel-qb19 review: slow re-probe of the OS reduce-motion flag (see OnLoaded).</summary>
    private DispatcherTimer? _reduceMotionTimer;
    private static readonly TimeSpan ReduceMotionProbeInterval = TimeSpan.FromSeconds(5);

    /// <summary>bevel-qb19 review: re-reads the OS reduce-motion flag and, when it flipped, pushes it
    /// into the shared attention policy and re-resolves every button's overlay visual. Cheap ObjC
    /// call; called from ApplyLiveSettings and the slow OnLoaded timer.</summary>
    private void ReprobeReduceMotion()
    {
        var reduceMotion = TaskbarNative.ReduceMotionOn();
        if (reduceMotion == TaskAttentionPolicy.Shared.ReduceMotion) return;
        TaskAttentionPolicy.Shared.ReduceMotion = reduceMotion;
        RefreshAttentionVisuals();
    }

    /// <summary>Re-resolves every button's attention overlay against the shared policy.</summary>
    private void RefreshAttentionVisuals()
    {
        if (_vm is null) return;
        foreach (var item in _vm.Windows)
            item.RefreshAttentionVisual();
    }

    // Menu-scoped key focus (bevel-vk4n): the taskbar becomes key ONLY while a menu/popover it owns is
    // open. A depth counter lets nested/overlapping menus (Start menu + a task menu) coexist without one
    // closing dropping key focus the other still needs. Flyouts are wired once each (deduped).
    private int _menuScopeDepth;
    /// <summary>
    /// Flyouts already wired into the menu scope, so each is subscribed exactly once.
    ///
    /// <para>WEAK keys (Task 7 fix round 1; justification corrected in fix round 2). This used to be
    /// a strongly-referencing <see cref="HashSet{T}"/>, which was harmless while every entry was one
    /// of the handful of flyouts built with the view and living as long as it. Component slots
    /// changed that: <see cref="ScopeComponentFlyouts"/> runs on every apply, and every apply
    /// REPLACES each slot's controls, so a settings change or a live component-list edit retires the
    /// flyout the old slot owned.</para>
    ///
    /// <para>The direction of the reference is the whole point, and the first version of this comment
    /// had it backwards. The <c>Opened</c>/<c>Closed</c> handlers live ON the flyout and capture
    /// <c>this</c>, so they keep the VIEW alive from the flyout — never the flyout alive from the
    /// view. Once a retired slot is dropped, therefore, NOTHING pins its flyout except this table,
    /// which made the strong set the sole leak: it accumulated one dead flyout, and the control tree
    /// each anchors, per apply for the life of the bar. Weak keys remove that last reference while
    /// still answering "have I wired this one?" for the live ones. (The value is a shared static
    /// sentinel for the same reason — a value that referenced its own key would resurrect it.)</para>
    /// </summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        Avalonia.Controls.Primitives.FlyoutBase, object> _scopedFlyouts = new();
    /// <summary>The value for every <see cref="_scopedFlyouts"/> entry — the table is a set, and
    /// only its keys carry meaning.</summary>
    private static readonly object Sentinel = new();
    // bevel-psro: type-ahead on the task-button strip (menu-scoped key focus only).
    private readonly Stopwatch _stripTypeClock = Stopwatch.StartNew();
    private Bevel.Core.Input.TypeToFind _stripTypeToFind = null!;
    private WindowsStartKeys? _startKeys;
    private IntPtr _startHotkeyMonitor;   // native global Ctrl+Esc / Option+Esc monitor token (macOS)

    public TaskbarView()
    {
        InitializeComponent();
        WirePinInput();
        WireReveal();
        PreviewFrame.PointerPressed += OnPreviewPointerPressed;   // bevel-14yw
        PreviewFrame.PointerEntered += OnPreviewPointerEntered;  // bevel-14yw: keep open over preview
        PreviewFrame.PointerExited += OnPreviewPointerExited;
        ApplyTaskIconMetric();   // seed the glyph token from the tier App already Configure()d
        MenuTaskManager.IsVisible = SystemOpen.For(SystemOpen.Place.TaskManager) is not null;
        StartButton.PropertyChanged += (_, e) => { if (e.Property == FontSizeProperty) SizeStartLabel(); };
    }

    /// <summary>
    /// Republishes <see cref="Metrics.TaskIconSize"/> as the <c>Bevel.Metric.TaskbarIconSize</c>
    /// resource the task-button templates bind their Image Width/Height to (bevel-c54t). Assigning the
    /// resource is what makes a live tier change re-size already-realized buttons: the templates use
    /// DynamicResource, so every bound Image (and anything else keyed off the token, e.g. a badge)
    /// re-measures without rebuilding the strip. Cheap, UI-thread-only, no icon work.
    /// </summary>
    private void ApplyTaskIconMetric() =>
        Resources["Bevel.Metric.TaskbarIconSize"] = (double)Metrics.TaskIconSize;

    public Button StartButtonControl => StartButton;
    public ItemsControl WindowButtonAreaControl => WindowButtonArea;
    public ClockWidget ClockControl => Clock;
    internal PlacementMode PopupDirection => TaskbarPlacement.Popup(_edge);

    /// <summary>
    /// Click on the pulsing disconnected indicator — opens the repair menu (bevel-corepulse). The
    /// indicator is the only affordance the user has while the core is unreachable: the Start menu's
    /// own restart path routes through shell state that may itself be stale, so the repairs are offered
    /// right here, on the thing that is already demanding attention.
    /// </summary>
    private void OnDisconnectedIndicatorPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control control)
            FlyoutBase.ShowAttachedFlyout(control);
        e.Handled = true;
    }

    /// <summary>Respawn just the shell core — the targeted fix, and the one that repairs an unlinked
    /// core socket without disturbing open Filer windows.</summary>
    /// <summary>Asks before an action that stops file operations which are still running. Tests replace it.</summary>
    internal Func<string, string, Task<bool>> ConfirmStopping { get; set; } = (action, message) =>
        new Bevel.UI.ConfirmDialog(action, message, action, destructive: true).ConfirmAsync(null);

    /// <summary>Quitting, restarting and updating all close Filer, and with it any copy in progress.</summary>
    internal Action? AfterCopying(string action, Action? run) => run is null ? null : async () =>
    {
        var running = _vm?.Model.Activity.Running.Length ?? 0;
        if (running > 0 && !await ConfirmStopping(action,
            (running == 1 ? "A file operation is still running." : $"{running} file operations are still running.") +
            " If you go on now, some files may not be copied, moved or deleted.")) return;
        run();
    };

    private void OnRepairRestartCore(object? sender, RoutedEventArgs e) => _restartCore?.Invoke();

    /// <summary>Restart every shell process — the heavier fallback when a core respawn doesn't take.</summary>
    private void OnRepairRestartShell(object? sender, RoutedEventArgs e) => _restart?.Invoke();

    /// <summary>
    /// Supplies the initial settings and the shell-command callbacks. The window-button list itself
    /// comes from the bound <see cref="TaskbarViewModel"/> (DataContext) via the background
    /// <see cref="ShellModel"/> — the taskbar no longer subscribes to window events or builds/mutates
    /// buttons by hand (bevel-d2z).
    /// </summary>
    public void Initialize(
        Bevel.Core.BevelSettings settings,
        IAppEnvironment? appEnv = null,
        IIconProvider? iconProvider = null,
        IThumbnailProvider? thumbnailProvider = null,
        Action? quit = null,
        Action? restart = null,
        Action? restartCore = null,
        Action? openSettings = null,
        Action? toggleLock = null,
        Action<Bevel.Core.Vfs.VfsPath>? openFolder = null,
        Action<string>? revealInFiler = null,
        Action? openSearch = null,
        Action? toggleDesktop = null,
        Func<bool?>? desktopRunning = null,
        ITabProvider? tabProvider = null,
        Bevel.Core.ISettingsService? settingsService = null,
        Func<Bevel.Pal.Abstractions.LogoutKind, Task>? session = null,   // bevel-4vce
        // bevel-ij3n: pull the core's update-availability answer for the Start-menu badge/relabel.
        Func<Task<(bool Available, string? Version, bool Ready)>>? queryUpdate = null,
        // bevel-ym0: apply the pending package and restart the shell.
        Action? applyUpdate = null,
        Func<bool>? updateNeedsAdministrator = null)
    {
        _updateNeedsAdministrator = updateNeedsAdministrator;
        // Non-settings wiring (PAL services + the shell-command callbacks).
        _appEnv = appEnv;
        _iconProvider = iconProvider;
        _thumbnailProvider = thumbnailProvider;
        _tabProvider = tabProvider;
        _quit = AfterCopying("Quit Bevel", quit);
        _restart = AfterCopying("Restart Bevel", restart);
        _session = session;
        _queryUpdate = queryUpdate;   // bevel-ij3n
        _applyUpdate = AfterCopying("Update Bevel", applyUpdate);   // bevel-ym0
        _restartCore = restartCore;
        // Only offer a repair that can actually run: an unsupervised taskbar has no launcher to ask.
        if (RepairRestartCoreItem is not null) RepairRestartCoreItem.IsEnabled = restartCore is not null;
        if (RepairRestartShellItem is not null) RepairRestartShellItem.IsEnabled = restart is not null;
        _openSettings = openSettings;
        _openFolder = openFolder;
        _revealInFiler = revealInFiler;
        _openSearch = openSearch;
        _toggleDesktop = toggleDesktop;
        _desktopRunning = desktopRunning;
        _toggleLock = toggleLock;

        // Every persisted setting flows from the one BevelSettings (bevel-ccs) — no more 25-param call.
        // These mirror ApplyLiveSettings; startup can't diverge from a live change because both read the
        // same fields. (Appearance is deferred to OnLoaded, since it reads theme resources that don't
        // resolve until the view is attached — so it's stored here, not applied.)
        _maxButtonWidth = settings.TaskbarButtonWidth;
        _widthMode = settings.TaskbarButtonWidthMode;
        _buttonSize = settings.TaskbarButtonSize;
        _initialMetrics.SetContribution("tasks", BarGeometry.ButtonHeightFor(_buttonSize));
        _minButtonWidth = Math.Clamp(settings.TaskbarMinButtonWidth, IconOnlyFloorFor(Metrics.TaskIconSize), settings.TaskbarButtonWidth);
        _grouping = settings.TaskbarGrouping;
        _buttonLabels = settings.TaskbarButtonLabels;
        _middleClickCloses = settings.TaskbarMiddleClickCloses;
        // Click semantics live in the shared policy, not a field here: buttons created later by ShellModel
        // (which has no settings) read the same object, so a live change reaches them too (bevel-au94).
        TaskButtonClickPolicy.Shared.Mode = settings.TaskbarReclickMinimize;
        // Attention display (bevel-qb19) lives in the shared policy too: settings + the OS
        // reduced-motion probe (which forces tint-only).
        TaskAttentionPolicy.Shared.Animation = settings.TaskbarAttentionAnimation;
        TaskAttentionPolicy.Shared.Duration = settings.TaskbarAttentionDuration;
        TaskAttentionPolicy.Shared.ReduceMotion = TaskbarNative.ReduceMotionOn();
        _sort = settings.TaskbarWindowSort;
        _windowlessLast = settings.WindowlessAppsLast;
        _showOtherSpaces = settings.TaskbarShowOtherSpaceWindows;
        _trayOverflowCap = settings.TaskbarTrayOverflowCap;
        _trayIconSize = settings.TaskbarTrayIconSize;
        _edge = settings.TaskbarEdge;
        _alignment = settings.TaskbarAlignment;
        _startBeside = settings.TaskbarStartBesideButtons;
        _locked = settings.TaskbarLocked;
        ApplyNavigation(settings);
        _alwaysOnTop = settings.TaskbarAlwaysOnTop;
        _showDesktop = settings.TaskbarShowDesktopButton;
        Clock.ConfigureZones(settings.TaskbarClockTimeZones);
        Clock.Configure(settings.TaskbarShowClock, settings.TaskbarClock24Hour, settings.TaskbarClockShowSeconds, settings.TaskbarClockShowDate);
        ApplyStart(settings.TaskbarShowStart, settings.TaskbarStartLabel);
        ApplyPreviewSize(settings);
        _startBadgeFullDetail = settings.StartBadgeFullDetail;   // the OnLoaded size observable does the first build
        _fontSize = settings.TaskbarFontSize;
        _bgColor = settings.TaskbarBackgroundColor;
        _opacity = settings.TaskbarOpacity;

        // Composes the toolbar and notification regions from the component list (bevel-aqr7 Task 14). Stored rather than
        // applied here: InitComponentRegion needs _window (not yet set — see _initialSettings's doc),
        // so it runs from OnLoaded, mirroring every other field this method seeds for later use there.
        _initialSettings = settings;

        // Peer-settings arrival race (bevel-kclq regression, 2026-09-29): a split-process taskbar's
        // ISettingsService (RemoteSettingsService) can paint its FIRST snapshot — the one every field
        // above was just read from — before the persisted values actually land (a stale/cold on-disk
        // cache, or a core connect that is still in flight). When the real snapshot then arrives, it
        // fires only ISettingsService.Changed; nothing upstream (App.OnFrameworkInitializationCompleted's
        // generic Changed handler applies theme/folder-options only) was pushing a LATE correction into
        // an already-built TaskbarWindow/TaskbarView. Concretely: TaskbarWindow gets constructed with the
        // stale TaskbarRows, OnLoaded computes StartButton.MaxHeight from that stale row count, and the
        // Start menu (anchored above the button) stays parked at the WRONG row's height for the rest of
        // the session — restarting is the only thing that picks up a by-then-warm cache. Wiring the
        // correction here — the same call ApplyLiveSettings already gets from the two LOCAL apply paths
        // (ToggleTaskbarLock, the Properties dialog) — closes the race generally, for every field this
        // method seeds, not just rows. Idempotent: TaskbarWindow.SetRows is a no-op when unchanged.
        _settingsService = settingsService;
        if (_settingsService is not null && !_settingsServiceWired)
        {
            _settingsServiceWired = true;
            _settingsService.Changed += OnSettingsServiceChanged;
        }
    }

    private Bevel.Core.ISettingsService? _settingsService;
    private bool _settingsServiceWired;

    private bool _released;
    private void OnAllWindowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess()) RefreshRunningTabBundleIds();
        else Dispatcher.UIThread.Post(() => RefreshRunningTabBundleIds());
    }

    internal void Release()
    {
        if (_released) return;
        _released = true;
        RouteStart = null;
        BroadcastSettings = null;
        _concealTimer.Stop();
        _startMenu?.Release();
        _layoutHost?.ApplyLocal([], IsVertical);
        _openTaskMenu?.Hide();
        _overview?.Hide();
        _quickSettings?.Hide();
        _activities?.Hide();
        if (_vm != null) _vm.Model.Activity.Changed -= OnActivity;
        HideTaskbarTooltip();
        _previewCache.Clear();
        if (_settingsService != null) _settingsService.Changed -= OnSettingsServiceChanged;
        if (_vm != null)
        {
            _vm.Items.CollectionChanged -= OnWindowsChanged;
            _vm.Model.Windows.CollectionChanged -= OnAllWindowsChanged;
            _vm.WorkArea = null;
        }
        if (Application.Current?.TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime life)
            life.Deactivated -= OnAppDeactivated;
    }

    private void OnSettingsServiceChanged()
    {
        var service = _settingsService;
        if (service is null) return;
        Dispatcher.UIThread.Post(() => { if (!_released) ApplyLiveSettings(service.Current); });
    }

    /// <summary>Rebuilds the Start badge from the current theme size + the user's detail option. Cheap (a
    /// handful of vector paths), so theme switches and the Appearance checkbox just call it.</summary>
    private void RebuildStartBadge()
        => StartLogoHost.Content = StartLogo.For(_startBadgeSize, _startBadgeFullDetail);

    // Both first paint and live changes must size the capture, image and tooltip together.
    private void ApplyPreviewSize(BevelSettings settings)
    {
        if (settings.TaskbarPreviewWidth > 0)
            _previewWidth = Math.Clamp(settings.TaskbarPreviewWidth, MinPreviewPx, MaxPreviewPx);
        if (settings.TaskbarPreviewHeight > 0)
            _previewHeight = Math.Clamp(settings.TaskbarPreviewHeight, MinPreviewPx, MaxPreviewPx);
        PreviewImage.MaxWidth = _previewWidth;
        PreviewImage.MaxHeight = _previewHeight;
        TooltipCard.MaxWidth = Math.Max(280, _previewWidth + 32);
    }

    /// <summary>Sets the Start button's visibility and caption (empty caption = logo only).</summary>
    private void ApplyStart(bool show, string label)
    {
        StartButton.IsVisible = show;
        StartLabelText.Text = label;
        PlaceStartCaption(IsVertical);
        // A logo-only button still needs a spoken name, so the caption can't be the only source
        // (an empty AutomationProperties.Name reads as an unlabelled button).
        AutomationProperties.SetName(StartButton, string.IsNullOrEmpty(label) ? "Start menu" : label);
        PlaceStart();
    }

    /// <summary>Shows the caption where it fits. A logo on its own sits in the middle of the button.</summary>
    private void PlaceStartCaption(bool side)
    {
        bool caption = !side && !string.IsNullOrEmpty(StartLabelText.Text);
        StartLabelText.IsVisible = caption;
        StartButton.HorizontalContentAlignment = caption
            ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Center;
    }

    /// <summary>
    /// Keeps the divider glued to the Start button's right edge. The button auto-sizes to its caption
    /// (bevel-6x9z), so the old hardcoded <c>Margin="76,1,0,1"</c> — which encoded the former fixed
    /// 74px button plus its margin — detaches the moment the caption changes. Driven from the button's
    /// live <c>Bounds</c> rather than from the label text, because the real width also depends on the
    /// badge size, padding and the theme's minimum.
    /// </summary>
    private void SyncStartDivider()
    {
        if (StartDivider is null || StartButton is null) return;

        // Nothing to divide when the button is hidden (the strip starts at the bar's left edge). Beside the
        // window buttons it only fades: giving up its 2px would resize the strip that decides where Start goes.
        StartDivider.IsVisible = StartButton.IsVisible && !IsVertical;
        StartDivider.Opacity = StartButton.Classes.Contains("floating") ? 0 : 1;
        if (!StartButton.IsVisible) return;

        var margin = StartButton.Margin;
        StartDivider.Margin = new Thickness(
            StartButton.Bounds.Width + margin.Left + margin.Right, 1, 0, 1);
    }

    /// <summary>Applies font size + background tint/opacity to the running bar (bevel-cust.appearance).
    /// Font size falls back to (and is clamped around) the 11pt theme baseline. On reset (opaque, no
    /// tint) it CLEARS the local Background so the XAML DynamicResource re-applies — the bar keeps
    /// following later theme switches, unlike caching a concrete brush (review: correctness/adversarial).
    /// Reads the theme colour live rather than caching it, so it must run attached (called from OnLoaded
    /// and ApplyLiveSettings, never pre-attach where resource lookup fails).</summary>
    private void ApplyAppearance(int fontSize, string bgColor, int opacity)
    {
        ApplyFontSize(fontSize > 0 ? Math.Clamp(fontSize, 8, 32) : ThemeFontSize);

        // Opacity is the ALPHA of the taskbar fill (RGBA/HSVA): scale the whole themed background LAYER's
        // alpha uniformly, so the theme's real fill — Luna's purple GRADIENT, Win2000's grey — is kept
        // (never flattened to the button-face colour) and the desktop shows through it (bevel-cust.appearance).
        TaskbarBg.Opacity = FillOpacity(opacity);

        if (!string.IsNullOrWhiteSpace(bgColor) && Avalonia.Media.Color.TryParse(bgColor, out var custom))
            // A user-picked flat colour overrides the theme fill (its alpha still comes from Opacity above).
            TaskbarBg.Background = new Avalonia.Media.SolidColorBrush(custom);
        else
            // Re-establish the theme-token binding — NOT ClearValue. The fill is set in XAML as
            // {DynamicResource Bevel.Brush.TaskbarBackground}; ClearValue would drop the DynamicResource
            // subscription and freeze the fill on the current token, blind to later theme swaps. Re-applying
            // the DynamicResource keeps the layer live-tracking the token across theme changes (bevel-dob).
            TaskbarBg[!Avalonia.Controls.Border.BackgroundProperty] =
                new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Bevel.Brush.TaskbarBackground");
    }

    private const int ThemeFontSize = 11;

    private void ApplyFontSize(int size)
    {
        FontSize = size;
        Resources["Bevel.Metric.TaskbarFontSize"] = (double)size;
        Clock.SetFontSize(size);
        SizeStartLabel();
        int height = MinButtonHeightFor(size);
        if (Metrics.Contributions.GetValueOrDefault("text") == height) return;
        _initialMetrics.SetContribution("text", height);
        _window?.ContributeHeight("text", height);
        RefreshMetrics();
    }

    /// <summary>The button height larger text needs, or 0 when every button size already fits it.</summary>
    internal static int MinButtonHeightFor(int fontSize) =>
        fontSize <= ThemeFontSize ? 0 : 18 + (int)Math.Ceiling((fontSize - ThemeFontSize) * 1.4);

    /// <summary>The Start caption grows with the bar's text but keeps the theme's own size as its base. A
    /// theme that sets none inherits the bar's size already.</summary>
    private void SizeStartLabel()
    {
        if (FontSize == ThemeFontSize || !StartButton.IsSet(FontSizeProperty)) StartLabelText.ClearValue(FontSizeProperty);
        else StartLabelText.FontSize = StartButton.FontSize + FontSize - ThemeFontSize;
    }

    /// <summary>Everything that follows the button height, after it changed.</summary>
    private void RefreshMetrics()
    {
        _vm?.Tray.SetGeometry(Metrics);
        StartButton.MaxHeight = StartButtonMaxHeight();
        ReapplyButtonHeights();
        ApplyTaskIconMetric();
    }

    /// <summary>The taskbar fill's alpha as a 0–1 opacity (bevel-cust.appearance). Pure + testable.
    /// The stored percentage is clamped to 20–100 so the bar never vanishes entirely.</summary>
    internal static double FillOpacity(int opacity) => Math.Clamp(opacity, 20, 100) / 100.0;

    /// <summary>Pushes every live-applicable setting onto the running taskbar in one shot (clock, Start,
    /// grouping, label mode). Called by the Properties dialog's ApplyLive hook — same process, so the
    /// change is visible immediately without a restart.</summary>
    public void ApplyLiveSettings(Bevel.Core.BevelSettings s)
    {
        // Keep the OnLoaded seed current too: a settings snapshot can legitimately arrive before
        // OnLoaded ever runs (the same peer-settings race _settingsServiceWired's comment describes),
        // and InitComponentRegion must not build the host from a stale snapshot once it does.
        _initialSettings = s;

        var applied = _applied;

        if (applied is null || !s.TaskbarClockTimeZones.SequenceEqual(applied.TaskbarClockTimeZones))
            Clock.ConfigureZones(s.TaskbarClockTimeZones);
        if (applied is null ||
            s.TaskbarShowClock != applied.TaskbarShowClock ||
            s.TaskbarClock24Hour != applied.TaskbarClock24Hour ||
            s.TaskbarClockShowSeconds != applied.TaskbarClockShowSeconds ||
            s.TaskbarClockShowDate != applied.TaskbarClockShowDate)
        {
            Clock.Configure(s.TaskbarShowClock, s.TaskbarClock24Hour, s.TaskbarClockShowSeconds, s.TaskbarClockShowDate);
        }

        // Start section: 2 fields (bevel-5dn)
        if (applied is null ||
            s.TaskbarShowStart != applied.TaskbarShowStart ||
            s.TaskbarStartLabel != applied.TaskbarStartLabel)
        {
            ApplyStart(s.TaskbarShowStart, s.TaskbarStartLabel);
        }
        if (_startBadgeFullDetail != s.StartBadgeFullDetail)
        {
            _startBadgeFullDetail = s.StartBadgeFullDetail;
            RebuildStartBadge();
        }

        // Grouping/sort/label/middle-click/reclick (bevel-5dn) - these affect button layout
        bool layoutFieldsChanged = applied is null ||
            s.TaskbarGrouping != applied.TaskbarGrouping ||
            s.TaskbarWindowSort != applied.TaskbarWindowSort ||
            s.WindowlessAppsLast != applied.WindowlessAppsLast ||
            s.TaskbarShowOtherSpaceWindows != applied.TaskbarShowOtherSpaceWindows ||
            s.TaskbarButtonLabels != applied.TaskbarButtonLabels ||
            s.TaskbarMiddleClickCloses != applied.TaskbarMiddleClickCloses ||
            s.TaskbarReclickMinimize != applied.TaskbarReclickMinimize;

        if (layoutFieldsChanged)
        {
            _grouping = s.TaskbarGrouping;
            _vm?.SetGrouping(_grouping);
            _sort = s.TaskbarWindowSort;
            _windowlessLast = s.WindowlessAppsLast;
            _showOtherSpaces = s.TaskbarShowOtherSpaceWindows;
            _vm?.SetSort(_sort, _windowlessLast);
            _vm?.SetShowOtherSpaces(_showOtherSpaces);
            _buttonLabels = s.TaskbarButtonLabels;
            _middleClickCloses = s.TaskbarMiddleClickCloses;
            TaskButtonClickPolicy.Shared.Mode = s.TaskbarReclickMinimize;   // bevel-au94: live, no restart
        }

        if (applied is null ||
            s.TaskbarPreviewWidth != applied.TaskbarPreviewWidth ||
            s.TaskbarPreviewHeight != applied.TaskbarPreviewHeight)
            ApplyPreviewSize(s);

        // Attention display (bevel-qb19): animation + duration from settings. Live — re-resolve
        // every existing button's overlay visual when they change.
        var attentionSettingsChanged = applied is null ||
            s.TaskbarAttentionAnimation != applied.TaskbarAttentionAnimation ||
            s.TaskbarAttentionDuration != applied.TaskbarAttentionDuration;
        if (attentionSettingsChanged)
        {
            TaskAttentionPolicy.Shared.Animation = s.TaskbarAttentionAnimation;
            TaskAttentionPolicy.Shared.Duration = s.TaskbarAttentionDuration;
        }
        // bevel-qb19 review: the OS reduce-motion flag can flip in System Settings with NO Bevel
        // settings change reaching this method, so the probe re-runs on EVERY apply (a cheap ObjC
        // call) and again on the slow timer below — not only when the two attention settings change.
        var reduceMotion = TaskbarNative.ReduceMotionOn();
        var reduceMotionChanged = reduceMotion != TaskAttentionPolicy.Shared.ReduceMotion;
        TaskAttentionPolicy.Shared.ReduceMotion = reduceMotion;
        if (attentionSettingsChanged || reduceMotionChanged)
            RefreshAttentionVisuals();

        // Appearance section: 3 fields (bevel-5dn)
        if (applied is null ||
            s.TaskbarFontSize != applied.TaskbarFontSize ||
            s.TaskbarBackgroundColor != applied.TaskbarBackgroundColor ||
            s.TaskbarOpacity != applied.TaskbarOpacity)
        {
            _fontSize = s.TaskbarFontSize;
            _bgColor = s.TaskbarBackgroundColor;
            _opacity = s.TaskbarOpacity;
            ApplyAppearance(_fontSize, _bgColor, _opacity);
        }

        // Tray section: 3 fields (bevel-5dn)
        if (applied is null ||
            s.TaskbarTrayOverflowCap != applied.TaskbarTrayOverflowCap ||
            s.TaskbarTrayIconSize != applied.TaskbarTrayIconSize ||
            s.TaskbarConsolidateMenuBar != applied.TaskbarConsolidateMenuBar)
        {
            _trayOverflowCap = s.TaskbarTrayOverflowCap;
            _trayIconSize = s.TaskbarTrayIconSize;
            _vm?.Tray.Configure(IsVertical ? 1 : s.TaskbarTrayOverflowCap, s.TaskbarTrayIconSize);
            _vm?.Tray.SetConsolidated(s.TaskbarConsolidateMenuBar);   // Strategy C (bevel-7hf4): in-process apply path
        }


        // Lock/always-on-top/desktop button (bevel-5dn)
        _locked = s.TaskbarLocked;
        ApplyNavigation(s);
        ResizeGrip.IsVisible = !_locked;
        LockMenuItem.IsChecked = _locked;   // reflect lock state as the context-menu check mark
        // Only re-issue the native window-level set when it actually changed — every dialog toggle
        // funnels through here, and re-stacking the NSWindow on unrelated changes can flicker z-order.
        if (_alwaysOnTop != s.TaskbarAlwaysOnTop)
        {
            _alwaysOnTop = s.TaskbarAlwaysOnTop;
            _window?.SetAlwaysOnTop(_alwaysOnTop);
        }
        _showDesktop = s.TaskbarShowDesktopButton;
        ShowDesktopButton.IsVisible = _showDesktop;

        // Button width/size — apply live, no restart (bevel-cust). Button SIZE changes the bar height,
        // so it's guarded to a real change. Width fields drive LayoutButtons (bevel-5dn).
        bool widthFieldsChanged = applied is null ||
            s.TaskbarButtonWidth != applied.TaskbarButtonWidth ||
            s.TaskbarButtonWidthMode != applied.TaskbarButtonWidthMode ||
            s.TaskbarMinButtonWidth != applied.TaskbarMinButtonWidth ||
            s.TaskbarButtonSize != applied.TaskbarButtonSize;

        _maxButtonWidth = s.TaskbarButtonWidth;
        _widthMode = s.TaskbarButtonWidthMode;
        _minButtonWidth = Math.Clamp(s.TaskbarMinButtonWidth, IconOnlyFloorFor(Metrics.TaskIconSize), s.TaskbarButtonWidth);

        if (widthFieldsChanged)
        {
            if (_buttonSize != s.TaskbarButtonSize)
            {
                _buttonSize = s.TaskbarButtonSize;
                _initialMetrics.SetContribution("tasks", BarGeometry.ButtonHeightFor(_buttonSize));
                _window?.ConfigureButtons(_buttonSize);   // resize + re-anchor + refresh band; raises RowsChanged → ApplyRowLayout
                RefreshMetrics();
            }
        }
        // Width fields or the row count (applied is non-null whenever widthFieldsChanged is false). Row
        // count from the settings slider — the same knob as dragging the resize grip. SetRows is a no-op
        // when unchanged and clamps to the screen-derived MaxRows.
        if (widthFieldsChanged || layoutFieldsChanged || s.TaskbarRows != applied!.TaskbarRows)
        {
            if (_window != null && _window.Rows != s.TaskbarRows)
                _window.SetRows(s.TaskbarRows);
            LayoutButtons();
        }

        // Update the applied snapshot (bevel-5dn)
        if (applied == null || applied.TaskbarEdge != s.TaskbarEdge ||
            applied.TaskbarAlignment != s.TaskbarAlignment || applied.TaskbarStartBesideButtons != s.TaskbarStartBesideButtons || applied.TaskbarAutoHide != s.TaskbarAutoHide ||
            applied.TaskbarReplaceExplorer != s.TaskbarReplaceExplorer ||
            s.TaskbarTrayOverflowCap != applied.TaskbarTrayOverflowCap || s.TaskbarTrayIconSize != applied.TaskbarTrayIconSize)
            ApplyPlacement(s);
        // LAST: a component's glyph size and popup side are read when the region is applied, so the
        // button tier and the edge above have to be settled first or they lag one change behind.
        ApplyComponentRegion(s);
        _applied = s.Clone();
    }

    /// <summary>
    /// Traces where the Start menu's popup actually landed against the bar it was anchored to
    /// (bevel-kclq: the menu can open a whole row-height above the taskbar).
    ///
    /// Kept because that bug is STATEFUL, not static — the geometry measures correct at steady state
    /// in both a headless repro and a live session, and a restart clears it. It only appears after the
    /// bar's geometry changes under a menu that has already been built, so catching it needs the
    /// numbers at the moment of opening, in the session where it went wrong. Debug-gated, so it costs
    /// nothing unless BEVEL_DEBUG_TASKBAR is set. Remove once the placement is fixed and covered.
    /// </summary>
    private void TraceMenuPlacement()
    {
        if (!TaskbarLog.IsEnabled || _startMenu is null) return;
        var host = _startMenu.MenuPopupControl.Host as Avalonia.Controls.Primitives.PopupRoot;
        TaskbarLog.Debug(
            $"kclq placement popupTop={(host is null ? null : (Point?)host.PointToScreen(default).ToPoint(1.0))} " +
            $"popupSize={host?.Bounds.Size} startBtnTop={StartButton.PointToScreen(default).ToPoint(1.0)} " +
            $"barH={_window?.Height} rows={_window?.Rows} heightForRows={Metrics.HeightForRows(_window?.Rows ?? 1)} " +
            $"band={_window?.GetWorkAreaBand()} scaling={_window?.RenderScaling}");
    }

    /// <summary>
    /// The Start button's height cap: it grows with the bar, but never past <see cref="StartMaxRows"/>
    /// rows — and never past the bar it actually sits in.
    ///
    /// The second clamp is the bevel-kclq fix. This used to be a flat HeightForRows(StartMaxRows), i.e.
    /// 86 for a 3-row cap, which looks harmless on a 2-row bar because 86 &gt; 58 so the cap never binds
    /// on HEIGHT. It binds on PLACEMENT: the Start menu's popup is anchored above the Start button, so a
    /// button the layout treats as 86 tall puts the anchor at the 3-row position and the menu floats one
    /// RowHeight above the bar. Measured on device at rows=2: the popup's bottom landed at y=1355, which
    /// is exactly HeightForRows(3)=86 off the screen bottom plus the Win2000 skin's 1px button margin,
    /// where the bar's own top is 1383.
    /// </summary>
    private double StartButtonMaxHeight()
        => Metrics.HeightForRows(Math.Min(_window?.Rows ?? 1, StartMaxRows));

    /// <summary>Re-applies the current button-height tier to every realized window button (bevel-cust).
    /// <see cref="WireTaskButton"/> only sets Height when a container is first realized, so a live size
    /// change needs this sweep over the existing buttons.</summary>
    private void ReapplyButtonHeights()
    {
        foreach (var container in WindowButtonArea.GetRealizedContainers())
            if (FindTaskButton(container) is { } button)
                button.Height = Metrics.ButtonHeight;
    }

    /// <summary>Middle-click a window button to close that window (bevel-cust.buttons). Tunnels so it
    /// fires before the button's own click handling; only single-window buttons act (groups are left
    /// alone). No-op when the setting is off or the press isn't the middle button.</summary>
    private void OnWindowButtonMiddleClick(object? sender, PointerPressedEventArgs e)
    {
        if (!_middleClickCloses) return;
        if (!e.GetCurrentPoint(this).Properties.IsMiddleButtonPressed) return;
        // Guard against IsClosing so a rapid double middle-click (or middle-button auto-repeat) can't
        // fire CloseAsync twice on the same — possibly already-recycled — window id (review: adversarial).
        if ((e.Source as Control)?.DataContext is TaskItemViewModel item && !item.IsClosing)
        {
            item.CloseCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>Taskbar right-click → Task Manager (Activity Monitor on macOS, bevel-cust.ctxmenu).</summary>
    private async void OnTaskManagerClick(object? sender, RoutedEventArgs e)
    {
        if (SystemOpen.For(SystemOpen.Place.TaskManager) is not { } what) return;
        _window?.CancelKeyFocusHandback();
        if (await SystemOpen.StartAsync(what, "Task Manager") is { } problem) TaskbarLog.Info(problem);
    }

    private void OnLockTaskbarClick(object? sender, RoutedEventArgs e) => _toggleLock?.Invoke();

    private void OnPropertiesClick(object? sender, RoutedEventArgs e) => _openSettings?.Invoke();

    // The stacks region has no click handler here any more (stacks-switchover Task 7). Tapping a
    // stack is now a ComponentInput the bar forwards to StackComponent, which does its own "mark
    // seen + refresh" — exactly what OnStackButtonClick used to do with StackViewModel.Refresh() —
    // and the flyout's key-focus scoping moved to ScopeComponentFlyouts, which runs per apply
    // instead of per click. Cell gestures already lived in StackFlyoutView (bevel-9elh); the
    // component's own cells are painted pixels, so their gestures are positions it resolves itself.

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);

        _vm = DataContext as TaskbarViewModel;
        _window = TopLevel.GetTopLevel(this) as TaskbarWindow;
        if (_initialSettings != null)
        {
            _window?.ConfigureButtons(_buttonSize);
            _window?.SetPlacement(_edge, _initialSettings.TaskbarAutoHide, _initialSettings.TaskbarReplaceExplorer);
            if (_window is { } bar && bar.Rows > bar.MaxRows) bar.SetRows(bar.Rows);
        }
        _vm?.Tray.SetGeometry(Metrics);
        ReapplyButtonHeights();
        // bevel-apm: the Cascade/Tile commands arrange over the bar's display minus the taskbar band.
        if (_vm is not null && _window is not null)
            _vm.WorkArea = () => _window.AvailableArea();
        if (_vm != null)
        {
            _vm.PropertyChanged += OnBarStateChanged;
            _vm.Model.Activity.Changed += OnActivity;
            OnActivity();
            MenuQuick.Header = _vm.Tray.MirrorsIcons ? "_Quick settings and tray icons…" : "_Quick settings…";
        }

        // Apply the grouping mode before the first layout so Items is already in its final shape
        // (bevel-m2.10.3). Re-plans in place, so it's safe on a re-attach too.
        _vm?.SetGrouping(_grouping);
        _vm?.SetSort(_sort, _windowlessLast);
        _vm?.SetShowOtherSpaces(_showOtherSpaces);
        _vm?.Tray.Configure(_trayOverflowCap, _trayIconSize);
        _window?.SetAlwaysOnTop(_alwaysOnTop);
        ResizeGrip.IsVisible = !_locked;
        ShowDesktopButton.IsVisible = _showDesktop;
        ApplyTaskIconMetric();   // re-seed in case the tier was Configure()d after construction
        ApplyAppearance(_fontSize, _bgColor, _opacity);   // now attached — theme resources resolve

        // Compose the toolbar and notification regions from the component list (bevel-aqr7 Task 14), now that _window —
        // and the real BarGeometry it owns — exists. Guarded like the Start menu just below: OnLoaded
        // re-runs on every re-attach, and the host must be built exactly once.
        if (_layoutHost is null)
            InitComponentRegion(_initialSettings ?? new BevelSettings { TaskbarStacks = [] });

        // Fix round 1, F2: re-arm the theme listener on EVERY OnLoaded (including a re-attach of an
        // ALREADY-BUILT host), not just the first build above. AttachThemeListener is idempotent, so
        // this is a no-op on the very first load (the host was just built with no listener yet) and
        // the thing that actually restores the push after OnUnloaded's matching Detach below.
        _componentHost?.AttachThemeListener();

        // Hand the Start menu the reconciled Programs projection (bevel-d2z) so its cascade binds
        // the off-thread collection instead of enumerating + rendering icons on the UI thread.
        // bevel-vtc6: also hand it the tab plumbing so the search's Tabs section is fed by the SAME
        // TabPrefetch cache the context menu uses (EnsureTabPrefetch) over the running apps' bundle ids.
        if (_vm != null) _vm.StartMenu.OnSelectWindow = OnPickerActivating;
        _startMenu ??= new StartMenu(_quit, _restart, _vm?.StartMenu, _openSettings, _openFolder, _openSearch, _toggleDesktop, _desktopRunning, _session,
            runningTabBundleIds: RunningTabBundleIds,
            warmTabs: EnsureTabPrefetch,
            tabProvider: _tabProvider,
            queryUpdate: _queryUpdate,
            applyUpdate: _applyUpdate,
            updateBadgeChanged: ShowStartUpdateBadge,
            updateNeedsAdministrator: _updateNeedsAdministrator);
        // The menu hosts its content in a Popup, which only opens once attached to a visual tree
        // (it needs a TopLevel). It contributes no layout size, so parenting it in the taskbar
        // grid is invisible but is what lets the Start menu appear on screen.
        if (_startMenu.Parent is null)
            RootGrid.Children.Add(_startMenu);

        StartUpdatePoll();

        // A fullscreen hide can detach and reattach this view. The global key hooks follow
        // attachment, while event handlers below are wired once for the view's lifetime.
        // Only a real native window gets one, so headless tests register nothing process-wide.
        if (_startHotkeyMonitor == IntPtr.Zero && _window is { HasNativeWindow: true, IsSecondary: false })
            _startHotkeyMonitor = TaskbarNative.AddGlobalKeyDownMonitor(OnGlobalStartHotkey);
        else if (_startKeys is null && _window is { HasWindowsHandle: true, IsSecondary: false } bar)
            _startKeys = new WindowsStartKeys(() => bar.ReplacesExplorer, OnStartKey);

        // Subscribe exactly once. OnLoaded runs again on every re-attach to the visual tree; without
        // this guard a reparent would double-wire every handler (double tooltips, double reflows).
        // DataContext is assigned at construction (App.axaml.cs) so _vm is already live here.
        if (!_wired)
        {
            _wired = true;

            // Adaptive tray ink (bevel-m3, macOS template model): re-tint mirrored template glyphs to the
            // bar's contrast colour whenever a theme/variant switch changes Bevel.Brush.TrayText — dark on
            // bright bars (Silver/grey), light on dark (Luna blue). Colourful / self-contained icons are
            // left alone by TrayIconTint. A resource observable fires the initial value + every change.
            this.GetResourceObservable("Bevel.Brush.TrayText").Subscribe(
                new Avalonia.Reactive.AnonymousObserver<object?>(v =>
                {
                    if (v is Avalonia.Media.ISolidColorBrush b) _vm?.Tray.SetInk(b.Color);
                }));

            // Start-button badge: the Bevel mark (Tux on Linux), sized by the theme's StartBadgeSize metric.
            // A resource observable fires the initial value and every theme switch, so the badge rebuilds at
            // the new size (and detail level) live.
            this.GetResourceObservable("Bevel.Metric.StartBadgeSize").Subscribe(
                new Avalonia.Reactive.AnonymousObserver<object?>(v =>
                {
                    _startBadgeSize = v is double d and > 0 ? d : StartLogo.DefaultSize;
                    RebuildStartBadge();
                }));
            // The divider chases the Start button's REAL width (bevel-6x9z). ApplyStart alone is not
            // enough: it runs before layout, so the Bounds it would read are the previous caption's.
            // Badge-size and theme changes resize the button too, and this catches those for free.
            StartButton.GetObservable(Visual.BoundsProperty).Subscribe(
                new Avalonia.Reactive.AnonymousObserver<Rect>(_ => SyncStartDivider()));
            // Start can sit beside the buttons, so it follows them as windows open, close and resize.
            foreach (Visual part in new Visual[] { WindowButtonArea, WindowButtonScroller })
                part.GetObservable(Visual.BoundsProperty).Subscribe(
                    new Avalonia.Reactive.AnonymousObserver<Rect>(_ => PlaceStart()));

            StartButton.Click += OnStartButtonClick;
            AddHandler(KeyDownEvent, OnTaskbarKeyDown, RoutingStrategies.Tunnel);
            _stripTypeToFind = new Bevel.Core.Input.TypeToFind(() => _stripTypeClock.ElapsedMilliseconds);
            AddHandler(InputElement.TextInputEvent, OnStripTextInput, RoutingStrategies.Bubble);

            // Menu-scoped key focus (bevel-vk4n): the Start menu's popup opening/closing drives the
            // become-key flip, so its arrow-key navigation and Escape actually reach the bar. The menu
            // also focuses its first item on open (StartMenu.OpenAsync).
            if (_startMenu is not null)
            {
                _startMenu.MenuPopupControl.Opened += (_, _) =>
                {
                    EnterMenuScope();
                    TraceMenuPlacement();
                };
                _startMenu.MenuPopupControl.Closed += (_, _) => ExitMenuScope();
            }

            WireFlyoutScope(TrayOverflowButton.Flyout);   // the "show hidden icons" tray overflow popover

            AddHandler(PointerPressedEvent, OnWindowButtonMiddleClick, RoutingStrategies.Tunnel);

            // Re-flow button widths when the strip resizes, the row count changes, or the window
            // list changes. Every trigger routes through QueueLayout so a burst (e.g. K buttons
            // realized at once) collapses to a single Background-priority reflow instead of K+1.
            WindowButtonScroller.SizeChanged += (_, _) => QueueLayout();
            if (_vm is not null)
            {
                _vm.Items.CollectionChanged += OnWindowsChanged;   // grouped/ungrouped display set
                // bevel-vtc6 review: keep the cached running-bundle-id snapshot (served to thread-pool
                // search queries) in step with the real window list.
                _vm.Model.Windows.CollectionChanged += OnAllWindowsChanged;
            }
            // Re-run the width pass when a button's container is realized, so a newly-opened
            // window's button — created at Width 0 — animates up to the target AFTER it has rendered
            // at 0 (the XP grow-in), rather than being snapped to the target before it ever draws.
            WindowButtonArea.ContainerPrepared += OnButtonContainerPrepared;
            WindowButtonArea.ContainerClearing += OnButtonContainerClearing;
            // Bubble-phase handlers catch hovers even if a future template change leaves inner
            // content hit-testable; per-button direct handlers remain for redundancy.
            WindowButtonArea.AddHandler(InputElement.PointerEnteredEvent, OnTaskButtonPointerEntered, RoutingStrategies.Bubble);
            WindowButtonArea.AddHandler(InputElement.PointerExitedEvent, OnTaskButtonPointerExited, RoutingStrategies.Bubble);
            // Dismiss a hover preview once the cursor strays >30px from its anchor button — PointerExited
            // only fires at the button edge, so this closes the preview when the pointer drifts across the
            // strip's gaps without landing on another button (user request).
            WindowButtonArea.AddHandler(InputElement.PointerMovedEvent, OnTaskbarPointerMoved, RoutingStrategies.Bubble);

            // Close the transient hover surfaces — the window preview and the Start menu (with its
            // submenus) — when the whole app loses focus. The taskbar window is deliberately
            // non-activating (SetCanBecomeKeyWindow=false), so Window.Deactivated never fires reliably;
            // IActivatableLifetime raises Background on the app-level resign-active, which is the signal
            // we actually want and which does NOT fire when our own in-app popup opens (user request).
            if (Application.Current?.TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime life)
                life.Deactivated += OnAppDeactivated;

            if (_window is not null) WatchFocus(_window);

            // Drag-to-resize the bar in whole button-row steps (bevel-0ml).
            if (_window is not null)
                _window.RowsChanged += _ => ApplyRowLayout();

            // Stacks-switchover Task 4, fix round 1, item 1: the EXISTING signal — TaskbarWindow's
            // own ScalingChanged, which already drives its work-area recompute (RecomputeWorkAreaBand,
            // see TaskbarWindow.cs) and logging — now also reaches the component host, the same way a
            // theme switch does. Not a second path: ApplyScale is the SAME method InitComponentRegion
            // calls at first paint. Wired once here (inside the `_wired` guard), same as RowsChanged
            // immediately above, since _window is stable for this view's life once set.
            if (_window is not null)
                _window.ScalingChanged += (_, _) => ApplyScale(_window!.RenderScaling);

            // Fix round 1, F2: genuine end-of-life for the component host is the OWNING WINDOW'S
            // Closed event, not this view's OnUnloaded — OnUnloaded fires on every re-attach too
            // (see the comment on the Subscribe-exactly-once guard just above), so disposing there
            // would tear down and reconnect every live component on a routine reparent. Closed is
            // the real final hook: TaskbarWindow.OnClosed's own comment notes "a graceful shutdown
            // closes the window first," and this view is not DI-registered as a singleton, so a
            // fresh TaskbarView/TaskbarWindow pair is what the next launch gets anyway — there is no
            // "reopen this same window" path to protect against. Wired once here (inside the
            // `_wired` guard), same as RowsChanged just above, since _window is stable for this
            // view's life once set.
            if (_window is not null)
                _window.Closed += (_, _) => DisposeComponentHostOnWindowClosed();
            ResizeGrip.PointerPressed += OnGripPressed;
            ResizeGrip.PointerMoved += OnGripMoved;
            ResizeGrip.PointerReleased += OnGripReleased;

            // Overflow chevrons (bevel-m2.10.2): scroll the wrapped button rows a row at a time, and
            // keep their visible/enabled state in sync as the strip scrolls.
            ScrollUpBtn.Click += (_, _) => ScrollRows(-1);
            ScrollDownBtn.Click += (_, _) => ScrollRows(1);
            WindowButtonScroller.ScrollChanged += (_, _) => UpdateOverflowChevrons();

            // bevel-qb19 review: re-probe the OS reduce-motion flag on a slow timer — it can change
            // in System Settings without any settings event, and a running attention animation must
            // drop to tint-only (or resume) when it does.
            _reduceMotionTimer = new DispatcherTimer { Interval = ReduceMotionProbeInterval };
            _reduceMotionTimer.Tick += (_, _) => ReprobeReduceMotion();
            _reduceMotionTimer.Start();
        }

        if (_initialSettings != null) ApplyPlacement(_initialSettings);
        StartButton.MaxHeight = StartButtonMaxHeight();
        ApplyRowLayout();
        // A posted pass after the scroller has real bounds, so the initially-seeded buttons get a
        // width (they start at 0) even if their SizeChanged fired before we subscribed. Also wires
        // pointer handlers for containers realized before ContainerPrepared was subscribed.
        QueueLayout();
    }

    /// <summary>Poll the local core cache, never the network. The menu also refreshes on open.</summary>
    private void StartUpdatePoll()
    {
        if (_queryUpdate is null) return;
        _ = _startMenu?.RefreshUpdateBadgeAsync();
        _updateBadgeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        if (!_updateBadgeTimer.IsEnabled)
        {
            _updateBadgeTimer.Tick += OnUpdateBadgeTick;
            _updateBadgeTimer.Start();
        }
    }

    private void OnUpdateBadgeTick(object? sender, EventArgs e) => _ = _startMenu?.RefreshUpdateBadgeAsync();

    private void ShowStartUpdateBadge(string? version)
    {
        _vm?.Model.Activity.UpdateReady(version);
        StartUpdateBadge.IsVisible = version is not null;
        UpdateTip.Set(StartButton, version, PopupDirection, _updateNeedsAdministrator?.Invoke() == true);
    }

    internal void DismissForFullscreen()
    {
        _startMenu?.Close();
        RootGrid.ContextFlyout?.Hide();
        StartButton.ContextFlyout?.Hide();
        _openTaskMenu?.Hide();
        _overview?.Hide();
        _quickSettings?.Hide();
        _activities?.Hide();
        HideTaskbarTooltip();
        EndKeyboard();
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        _concealTimer.Stop();
        EndKeyboard();
        _overview?.Hide();
        _quickSettings?.Hide();
        _activities?.Hide();
        if (_vm != null) _vm.Model.Activity.Changed -= OnActivity;
        if (_vm != null) _vm.PropertyChanged -= OnBarStateChanged;
        // Release the process-global hotkey monitor with the view (bevel-vk4n) so a torn-down taskbar
        // doesn't leave a dangling AppKit monitor pointing at freed managed state.
        if (_startHotkeyMonitor != IntPtr.Zero)
        {
            TaskbarNative.RemoveMonitor(_startHotkeyMonitor);
            _startHotkeyMonitor = IntPtr.Zero;
        }
        _startKeys?.Dispose();
        _startKeys = null;
        _reduceMotionTimer?.Stop();   // bevel-qb19: no reduce-motion re-probe timer on a dead view
        _reduceMotionTimer = null;
        if (_updateBadgeTimer is not null)
        {
            _updateBadgeTimer.Tick -= OnUpdateBadgeTick;
            _updateBadgeTimer.Stop();
            _updateBadgeTimer = null;
        }
        // Favicon bitmaps are Skia-backed unmanaged memory the GC cannot see (bevel-1fy8): the cache
        // outlives individual menus on purpose, so the view is what has to free it.
        lock (_tabPrefetchGate)
        {
            _tabs?.Dispose();
            _tabs = null;
        }

        // Fix round 1, F2: OnUnloaded is a DETACH hook, not end-of-life — it fires on every
        // re-attach to the visual tree too (see the Subscribe-exactly-once comment in OnLoaded,
        // which predates this task). Disposing the whole host (and its possibly IPC-backed
        // channels) here would turn a routine reparent into a full teardown/reconnect of every live
        // component. Only the cheap, symmetric half of the lifecycle belongs here: stop the STATIC
        // Glyphs.ThemeCacheInvalidated push. The matching Attach happens in OnLoaded, every time.
        // Full disposal is wired to the owning window's Closed event instead — see
        // DisposeComponentHostOnWindowClosed and the `_wired` block in OnLoaded.
        _componentHost?.DetachThemeListener();

        base.OnUnloaded(e);
    }

    /// <summary>
    /// The component host's genuine end-of-life, wired to <see cref="TaskbarWindow.Closed"/> (see
    /// the `_wired` block in <see cref="OnLoaded"/>) rather than to this view's <see
    /// cref="OnUnloaded"/>, which is only a detach hook (fix round 1, F2). Nulls <see
    /// cref="_componentHost"/> first so nothing can observe a disposed-but-still-referenced host;
    /// fire-and-forget because this runs from an event handler that must not await, with faults
    /// routed through <see cref="TaskbarLog.Swallowed"/> (a component misbehaving on teardown is its
    /// own problem, not this view's — same reasoning as <c>ApplyCoreAsync</c>'s channel-teardown
    /// loop).
    /// </summary>
    private void DisposeComponentHostOnWindowClosed()
    {
        var host = _componentHost;
        _componentHost = null;
        if (host is null) return;

        _ = host.DisposeAsync().AsTask()
            .ContinueWith(t => TaskbarLog.Swallowed("component bar host dispose", t.Exception!),
                          TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>
    /// Collapses the many layout triggers (strip resize, collection change, each container
    /// realization) into one Background-priority reflow. <see cref="LayoutButtons"/> is an O(n)
    /// pass that also allocates, so running it once per burst instead of once per trigger matters
    /// when a window-open realizes several buttons in the same dispatcher frame.
    /// </summary>
    private void QueueLayout()
    {
        if (_layoutQueued) return;
        _layoutQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _layoutQueued = false;
            TaskbarLog.Debug($"LAYOUT reflow: {_vm?.Windows.Count ?? 0} buttons");
            LayoutButtons();
            WireAllTaskButtons();
            UpdateOverflowChevrons();
        }, DispatcherPriority.Background);
    }

    private void OnWindowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        TaskbarLog.Debug($"Windows.CollectionChanged action={e.Action} " +
            $"new=[{Titles(e.NewItems)}] old=[{Titles(e.OldItems)}] -> HideTooltip + QueueLayout");
        HideTaskbarTooltip();
        // Clear stale previews for removed windows so app-presence buttons don't show old thumbnails
        // (bevel-ma6f follow-up: Calendar/Keychain Access have no windows but kept old preview).
        if (e.Action == NotifyCollectionChangedAction.Reset)
            _previewCache.Clear();
        else if (e.Action == NotifyCollectionChangedAction.Remove || e.Action == NotifyCollectionChangedAction.Replace)
            foreach (var item in e.OldItems ?? Array.Empty<object>())
                if (item is TaskItemViewModel vm)
                    _previewCache.Remove(vm.Id.Value);
        QueueLayout();
        if (_keyboardActive)
            Dispatcher.UIThread.Post(() =>
            {
                if (_keyboardActive && !IsKeyboardFocusWithin && _menuScopeDepth == 1) BeginKeyboard();
            }, DispatcherPriority.Input);
    }

    private static string Titles(System.Collections.IList? items)
    {
        if (items is null) return "";
        var names = new System.Collections.Generic.List<string>();
        foreach (var it in items)
            names.Add(it is TaskItemViewModel vm ? $"'{vm.Title}'" : it?.ToString() ?? "null");
        return string.Join(", ", names);
    }

    /// <summary>Win2000 hover delay (SPI_GETMOUSEHOVERTIME default).</summary>
    private static readonly TimeSpan TooltipShowDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan TooltipHideDelay = TimeSpan.FromMilliseconds(200);
    /// <summary>Stale-then-refresh hover previews (bevel-c04q). Shared across buttons — capacity-bounded.</summary>
    private readonly WindowPreviewCache _previewCache = new();

    private void OnButtonContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is Control container)
            WireTaskButton(container);
        QueueLayout();
    }

    private void OnButtonContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (e.Container is Control container && FindTaskButton(container) is { } button)
        {
            button.Flyout?.Hide();
            button.PointerEntered -= OnTaskButtonPointerEntered;
            button.PointerExited -= OnTaskButtonPointerExited;
            if (ReferenceEquals(_tooltipAnchor, button))
                HideTaskbarTooltip();
        }
    }

    private void WireAllTaskButtons()
    {
        foreach (var container in WindowButtonArea.GetRealizedContainers())
        {
            if (container is Control control)
                WireTaskButton(control);
        }
    }

    private void WireTaskButton(Control container)
    {
        if (FindTaskButton(container) is not { } button) return;
        // Apply the active button-height tier (bevel-m2.10.1); the template's 24 is the Normal default.
        button.Height = Metrics.ButtonHeight;
        button.PointerEntered -= OnTaskButtonPointerEntered;
        button.PointerExited -= OnTaskButtonPointerExited;
        FileDragReveal.Wire(button,
            item => _vm is { IsDisconnected: false } && _vm.VisibleWindows().Contains(item), OnPickerActivating,
            () => _vm?.LinkVersion ?? -1);
        button.PointerEntered += OnTaskButtonPointerEntered;
        button.PointerExited += OnTaskButtonPointerExited;
        // The pressed (sunken) state needs no wiring: TaskButton never self-toggles, so IsChecked stays
        // the OneWay projection of IsFocused the template binds (bevel-zk4a).
        // A grouped-app button carries a windows-list Flyout; bind its open/close to the key-focus scope
        // so keyboard users can arrow through the group's windows (bevel-vk4n). Idempotent per flyout.
        if (button.Flyout is Flyout { Content: WindowPicker picker } popup && !_scopedFlyouts.TryGetValue(popup, out _))
        {
            popup.Opening += (_, _) =>
            {
                popup.Placement = PopupDirection;
                if (_vm != null && button.DataContext is TaskGroupViewModel group)
                    picker.Start(_vm, group, popup.Hide, OnPickerActivating, ShowTaskMenu);
            };
            popup.Opened += (_, _) => picker.FocusSearch();
            popup.Closed += (_, _) => picker.Stop();
        }
        WireFlyoutScope(button.Flyout);
    }

    /// <summary>Clicking a mirrored tray icon forwards the click (with its button + modifiers) to the
    /// real menu-bar status item, so the owning app reveals its menu (spec §5.5, bevel-m3.3).</summary>
    private void OnTrayIconPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control c || c.DataContext is not TrayItemViewModel item || _vm is null) return;
        var props = e.GetCurrentPoint(c).Properties;
        var button = props.IsRightButtonPressed ? TrayButton.Right : TrayButton.Left;
        e.Handled = true;
        // Release the implicit pointer capture: the consolidated reveal (bevel-6fin) is a slow async
        // round-trip (self-addressed move + press in the helper), and if this handler held the press
        // gesture, every later click funnelled back to THIS image (observed: all clicks routing to the
        // first-pressed icon). Fire-and-forget so the press gesture ends immediately.
        e.Pointer.Capture(null);
        _ = _vm.Tray.Forward(item.Id, button, ToTrayModifiers(e.KeyModifiers));
    }

    /// <summary>Keyboard operability for a mirrored tray icon (bevel-vk4n): Enter/Space forwards a left
    /// activation (Shift/Ctrl/Alt/Cmd carried through), the same as a left-click on the icon. Tray icons
    /// are plain Images, so without this a keyboard/AT user could never operate the notification area.</summary>
    private async void OnTrayIconKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space)) return;
        if (sender is not Control c || c.DataContext is not TrayItemViewModel item || _vm is null) return;
        e.Handled = true;
        try { await _vm.Tray.Forward(item.Id, TrayButton.Left, ToTrayModifiers(e.KeyModifiers)); }
        catch (Exception ex) { TaskbarLog.Swallowed("Tray icon key", ex); }   // async void: an escape ends the taskbar
    }

    private static TrayModifiers ToTrayModifiers(KeyModifiers mods)
    {
        var result = TrayModifiers.None;
        if (mods.HasFlag(KeyModifiers.Shift)) result |= TrayModifiers.Shift;
        if (mods.HasFlag(KeyModifiers.Control)) result |= TrayModifiers.Control;
        if (mods.HasFlag(KeyModifiers.Alt)) result |= TrayModifiers.Option;
        if (mods.HasFlag(KeyModifiers.Meta)) result |= TrayModifiers.Command;
        return result;
    }

    private static ToggleButton? FindTaskButton(Control container) =>
        container as ToggleButton ?? container.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault();

    private void OnTaskButtonPointerEntered(object? sender, PointerEventArgs e)
    {
        var anchor = (e.Source as Control)?.FindAncestorOfType<ToggleButton>()
                     ?? sender as ToggleButton;
        // Warm the tab list for this app while the pointer sits on its button (bevel-1fy8). A
        // right-click is always preceded by the pointer arriving here, so this is the only moment
        // where the ~100-650ms of osascript can be spent off the critical path. Fire-and-forget: the
        // result lands in _tabPrefetch and the context handler picks it up (or waits out the
        // remainder). Apps with no tab dialect never start a fetch — EnsureTabPrefetch gates first.
        _ = EnsureTabPrefetch(TabBundleIdOf(anchor?.DataContext));
        // bevel-44vg review: warm the Space list on pointer-enter too (like the tab prefetch) —
        // a right-click is always preceded by the pointer arriving here, so the list is usually
        // ready by click time and the menu opens without waiting on the core round-trip.
        _ = EnsureSpacePrefetch(SpaceWindowIdOf(anchor?.DataContext));

        if (anchor?.DataContext is not TaskItemViewModel vm)
            return;

        _tooltipAnchor = anchor;
        _hideTooltipTimer?.Stop();   // re-entering a button cancels a pending hide (bevel-14yw)
        _tooltipTimer?.Stop();
        _tooltipTimer = new DispatcherTimer { Interval = TooltipShowDelay };
        _tooltipTimer.Tick += (_, _) =>
        {
            _tooltipTimer?.Stop();
            if (ReferenceEquals(_tooltipAnchor, anchor))
                ShowTaskbarTooltip(anchor, vm);
        };
        _tooltipTimer.Start();
    }

    private void OnTaskButtonPointerExited(object? sender, PointerEventArgs e)
    {
        var anchor = (e.Source as Control)?.FindAncestorOfType<ToggleButton>()
                     ?? sender as ToggleButton;
        _tooltipTimer?.Stop();
        if (anchor is null || !ReferenceEquals(_tooltipAnchor, anchor)) return;
        ScheduleHideTooltip();   // bevel-14yw: defer; don't dismiss if the pointer moves onto the preview
    }

    private void ScheduleHideTooltip()
    {
        _hideTooltipTimer?.Stop();
        _hideTooltipTimer = new DispatcherTimer { Interval = TooltipHideDelay };
        _hideTooltipTimer.Tick += (_, _) =>
        {
            _hideTooltipTimer?.Stop();
            if (_pointerOverPreview) return;   // moved onto the preview — keep it open + clickable
            HideTaskbarTooltip();
        };
        _hideTooltipTimer.Start();
    }

    private void OnPreviewPointerEntered(object? sender, PointerEventArgs e)
    {
        _pointerOverPreview = true;
        _hideTooltipTimer?.Stop();   // reaching the preview cancels the pending hide (bevel-14yw)
    }

    private void OnPreviewPointerExited(object? sender, PointerEventArgs e)
    {
        _pointerOverPreview = false;
        ArmConceal();
        ScheduleHideTooltip();       // leaving the preview (and not re-entering a button) hides it
    }

    private async void ShowTaskbarTooltip(Control anchor, TaskItemViewModel vm)
    {
        if (anchor is not ToggleButton button) return;
        TaskbarTooltipText.Text = vm.StatusText;
        PreviewFrame.IsVisible = false;
        PreviewImage.Source = null;
        PreviewImage.MaxWidth = _previewWidth;     // bevel-14yw: live-applied size
        PreviewImage.MaxHeight = _previewHeight;
        PreviewFrame.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);  // bevel-14yw: clickable
        TooltipPopup.Placement = PopupDirection;
        TooltipPopup.VerticalOffset = _edge == TaskbarEdge.Bottom ? -2 : _edge == TaskbarEdge.Top ? 2 : 0;
        TooltipPopup.PlacementTarget = button;
        // bevel-n41t: re-read live screen geometry so the popup above the bar isn't slid up
        // against a stale WorkingArea (e.g. macOS Dock hidden after a cached read).
        ScreenRefresh.Invalidate(TopLevel.GetTopLevel(this)?.Screens);
        TooltipPopup.IsOpen = true;

        // App-presence entries (running apps with no window) have no window to preview (bevel-ma6f).
        if (vm.IsAppPresence)
            return;

        // Stale-then-update (bevel-c04q): paint a cached PNG immediately so hover feels instant;
        // refresh from CaptureWindow in the background and swap when a fresher frame arrives.
        var gen = ++_previewGeneration;
        var windowKey = vm.Id.Value;
        if (_previewCache.TryGet(windowKey, out var stale) && stale.Length > 0)
            TryApplyPreviewPng(stale, gen, anchor, button, vm);

        byte[]? png = null;
        if (_vm?.Model is { } model)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { png = await model.CaptureWindowAsync(vm.Id, _previewWidth, _previewHeight, cts.Token); }
            catch { png = null; }   // timeout / transport / capture failure → keep stale (if any)
        }
        if (gen != _previewGeneration) return;
        if (png is null || png.Length == 0) return;
        if (!ReferenceEquals(_tooltipAnchor, anchor) || !TooltipPopup.IsOpen
            || !ReferenceEquals(button.DataContext, vm)) return;
        _previewCache.Set(windowKey, png);
        TryApplyPreviewPng(png, gen, anchor, button, vm);
    }

    private void TryApplyPreviewPng(byte[] png, int gen, Control anchor, ToggleButton button, TaskItemViewModel vm)
    {
        if (gen != _previewGeneration) return;
        if (!ReferenceEquals(_tooltipAnchor, anchor) || !TooltipPopup.IsOpen
            || !ReferenceEquals(button.DataContext, vm)) return;
        try
        {
            using var ms = new System.IO.MemoryStream(png);
            (PreviewImage.Source as IDisposable)?.Dispose();
            PreviewImage.Source = new Avalonia.Media.Imaging.Bitmap(ms);
            PreviewFrame.IsVisible = true;
        }
        catch { /* undecodable png → title only */ }
    }

    /// <summary>bevel-14yw: clicking the hover preview activates its window, same as clicking the taskbar button.</summary>
    private void OnPreviewPointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (!PreviewFrame.IsVisible) return;   // title-only tooltip: nothing to activate
        if (!e.GetCurrentPoint(PreviewFrame).Properties.IsLeftButtonPressed) return;
        var vm = _tooltipAnchor?.DataContext as TaskItemViewModel;
        e.Handled = true;
        HideTaskbarTooltip();
        vm?.ActivateCommand.Execute(null);
    }

    private void HideTaskbarTooltip()
    {
        if (TooltipPopup.IsOpen)
            TaskbarLog.Debug("TOOLTIP hide (open=true->false)");
        _hideTooltipTimer?.Stop();
        if (_pointerOverPreview) ArmConceal();   // closed under the pointer, so no exit event will come
        _pointerOverPreview = false;
        _tooltipTimer?.Stop();
        _tooltipAnchor = null;
        TooltipPopup.IsOpen = false;
        TooltipPopup.PlacementTarget = null;
        _previewGeneration++;   // discard any in-flight capture for the button we're leaving
        (PreviewImage.Source as IDisposable)?.Dispose();
        PreviewImage.Source = null;
        PreviewFrame.IsVisible = false;
    }

    /// <summary>How far (logical px) the cursor may drift from the preview's anchor button before the
    /// preview is dismissed.</summary>
    private const double PreviewDismissDistance = 30;

    /// <summary>Closes the hover preview (or cancels a pending one) once the cursor is more than
    /// <see cref="PreviewDismissDistance"/> px outside the anchor button's bounds.</summary>
    private void OnTaskbarPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_tooltipAnchor is null) return;   // nothing shown or pending
        var p = e.GetPosition(_tooltipAnchor);
        // Distance from the pointer to the anchor's local rect (0,0 .. W,H); 0 while inside it.
        var dx = Math.Max(0, Math.Max(-p.X, p.X - _tooltipAnchor.Bounds.Width));
        var dy = Math.Max(0, Math.Max(-p.Y, p.Y - _tooltipAnchor.Bounds.Height));
        if (dx * dx + dy * dy > PreviewDismissDistance * PreviewDismissDistance)
            HideTaskbarTooltip();
    }

    /// <summary>The app moved to the background (user clicked another application). Dismiss the
    /// transient surfaces so they don't linger over whatever now has focus.</summary>
    private void OnAppDeactivated(object? sender, ActivatedEventArgs e)
    {
        if (e.Kind != ActivationKind.Background) return;
        HideTaskbarTooltip();
        _startMenu?.Close();
        _openTaskMenu?.Hide();   // the app-centric task-button menu (bevel-ww71) — same non-activating reason
        EndKeyboard(activating: true);
    }

    /// <summary>Start button height cap, in button rows (user: "cap start at 2x-3x row height").</summary>
    private const int StartMaxRows = 3;

    /// <summary>Open the app-centric taskbar-button menu (bevel-ww71) — app header, per-window submenu,
    /// Quit/Force-Quit — built in code so the Alt swap + nesting stay simple.</summary>
    private Avalonia.Controls.MenuFlyout? _openTaskMenu;

    /// <summary>Serializes OnTaskButtonContextRequested: a second right-click landing inside the
    /// prefetch window would otherwise open a second flyout and orphan the first's global monitor.</summary>
    private bool _taskMenuOpenInFlight;

    private void OnTaskButtonContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control c || !TaskButtonMenu.Recognizes(c.DataContext)) return;
        e.Handled = true;   // decided synchronously — must precede the first await

        ShowTaskMenu(c);
    }

    private async void ShowTaskMenu(Control c)
    {
        if (_taskMenuOpenInFlight) return;
        _taskMenuOpenInFlight = true;
        try
        {
            // Tab prefetch (bevel-a40b): an open MenuFlyout never repaints, so tabs must exist BEFORE
            // TryShow. The await keeps the UI thread free; the budget caps how long the menu can lag
            // behind the right-click when the target app answers slowly (no tabs beats a stalled menu).
            //
            // The fetch normally started on POINTER-ENTER (bevel-1fy8) — a right-click is always
            // preceded by the pointer arriving on the button, so by now it has usually finished and
            // this handler runs to completion without ever yielding: the menu appears on the click
            // rather than 100-300ms later (~0.65s on a 100-tab Arc). If it is still running we await
            // the REMAINDER instead of a whole fresh enumeration, so the slow case is also shorter.
            var dc = c.DataContext;
            var work = EnsureTabPrefetch(TabBundleIdOf(dc));
            IReadOnlyList<TaskButtonMenu.TabMenuRow>? tabs =
                work is null ? null
                : work.IsCompletedSuccessfully ? work.Result
                : await work;

            // The projector mutates the strip in place during the await (remove/move/insert on the
            // very events a right-click races with — target app quitting, windows re-ordering). A
            // rebound container would show app B's menu with app A's tabs; a detached one would
            // ShowAt a control with no visual root. Both invalidate this click — drop it.
            if (!ReferenceEquals(c.DataContext, dc) || c.GetVisualRoot() is null)
                return;

            // bevel-44vg (dev flag): the Space list comes from the prefetch started on POINTER-ENTER
            // (like the tabs above) — here we only await the REMAINDER, so a warmed list opens the
            // menu on the click itself. An open MenuFlyout never repaints, so the "Move to Space ▶"
            // rows must exist up front; bounded — a wedged helper yields no submenu, not a stalled
            // menu. The row matching the WINDOW's own Space (WindowSpaceId) is the disabled one.
            IReadOnlyList<TaskButtonMenu.SpaceMenuRow>? spaces = null;
            if (MoveToSpaceEnabled && _vm is not null)
            {
                var spaceWork = EnsureSpacePrefetch(SpaceWindowIdOf(dc));
                var list = spaceWork is null
                    ? new SpaceList(Array.Empty<SpaceInfo>())
                    : spaceWork.IsCompletedSuccessfully ? spaceWork.Result : await spaceWork;
                if (list.Spaces.Count > 0)
                    spaces = list.Spaces.Select(s => new TaskButtonMenu.SpaceMenuRow(
                        s.Id, string.IsNullOrEmpty(s.Name) ? $"Space {s.Id}" : s.Name!,
                        list.WindowSpaceId is { } windowSpace && s.Id == windowSpace)).ToList();
            }

            // The spaces await above is a second async gap after the tab one, and the projector may
            // have rebound or detached the button inside it. Re-run the DataContext/visual-root guard
            // NOW, immediately before TryShow (bevel-44vg review): a menu built from a stale dc would
            // show one app's rows on another app's button.
            if (_window is { IsFullscreenSuppressed: true } or { IsVisible: false } ||
                !ReferenceEquals(c.DataContext, dc) || c.GetVisualRoot() is null)
                return;

            // Dismiss any still-open prior menu BEFORE opening the new one, so its Closed handler
            // (which removes its global mouse monitor) runs first. The monitors are now per-token
            // (ce-review P0 fix in TaskbarWindow), but keeping the ordering clean avoids two
            // monitors briefly both firing on the same outside click.
            _openTaskMenu?.Hide();
            _openTaskMenu = null;

            if (TaskButtonMenu.TryShow(c, dc, tabs, _tabProvider,
                    onActivateForeign: () => _window?.CancelKeyFocusHandback(),
                    onActivationFailed: () => _tabs?.Invalidate(TabBundleIdOf(dc)),
                    appActions: bundleId => AppActionsFor(bundleId, _vm?.PinKeyForItem(dc)),
                    onShowInFiler: _revealInFiler,
                    // bevel-be86: Pin/Unpin, keyed on the bundle id; the toggle persists through the
                    // settings store (TaskbarViewModel.TogglePinAsync) and the strip re-projects on change.
                    // Fire-and-forget is wrapped so a settings failure can't surface as an unobserved
                    // task exception (bevel-be86 review).
                    isPinned: bid => _vm?.IsAppPinned(bid) ?? false,
                    onTogglePin: bid => _ = TogglePinSafeAsync(bid),
                    spaces: spaces, launchKey: _vm?.PinKeyForItem(dc),
                    shiftPin: _locked ? null : ShiftPin, pinOrder: _vm?.PinnedApps) is { } menu)
            {
                _openTaskMenu = menu;
                // The menu is already shown (TryShow → ShowAt); enter the key-focus scope now and exit on
                // close, so its arrow/Enter/Escape navigation reaches the bar (bevel-vk4n).
                EnterMenuScope();
                menu.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_openTaskMenu, menu)) _openTaskMenu = null;
                    ExitMenuScope();
                    // The favicon bitmaps are NOT disposed here any more (bevel-1fy8): TabPrefetch
                    // owns them for the life of the view, so the next menu can reuse the same
                    // prefetched rows. Disposing per-menu is what made a reusable prefetch impossible.
                };
            }
        }
        catch (Exception ex)
        {
            // async void has no other backstop — an escape here is an unhandled dispatcher
            // exception, i.e. a dead taskbar over a context menu.
            TaskbarLog.Debug($"TASKMENU open failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _taskMenuOpenInFlight = false;
        }
    }

    internal static string? TabBundleIdOf(object? dc) => dc switch
    {
        TaskGroupViewModel g => g.BundleId,
        TaskItemViewModel t => t.BundleId,
        _ => null,
    };

    /// <summary>bevel-be86 review: fire-and-forget wrapper for the context menu's Pin/Unpin verb —
    /// a settings-store failure must be logged (swallowed), never surface as an unobserved task
    /// exception from the discarded task.</summary>
    private async Task TogglePinSafeAsync(string? bundleId)
    {
        try
        {
            if (_vm is not null) await _vm.TogglePinAsync(bundleId);
        }
        catch (Exception ex) { TaskbarLog.Swallowed("TaskbarView.TogglePin", ex); }
    }

    private IReadOnlyList<TaskButtonMenu.TaskMenuAction> AppActionsFor(string? bundleId, string? launchKey)
    {
        if (_vm == null) return [];
        var vm = _vm;
        var app = TaskbarLaunchKeys.IsCatalog(launchKey) ? vm.Model.ResolveCatalog(launchKey!) : null;
        var process = Environment.ProcessPath;
        bool filer = bundleId == Bevel.Core.AppInfo.BundleId || app?.WindowAppId == Bevel.Core.AppInfo.BundleId ||
            (OperatingSystem.IsWindows() && process != null &&
                string.Equals(app?.WindowAppId ?? bundleId, process, StringComparison.OrdinalIgnoreCase));
        if (filer && _openFolder != null)
            return FilerDestinations.Actions(_settingsService, path =>
            {
                if (_vm != vm || vm.IsDisconnected) return;
                _window?.CancelKeyFocusHandback();
                _openFolder(path);
            });
        if (app == null || launchKey == null) return [];
        return [new("Open a_new", () =>
        {
            if (_vm != vm || vm.IsDisconnected || vm.Model.ResolveCatalog(launchKey) == null) return;
            _window?.CancelKeyFocusHandback();
            _ = LaunchAgainAsync(vm, launchKey);
        })];
    }

    /// <summary>Tab lists warmed on hover so the context menu can open without waiting on osascript
    /// (bevel-1fy8). Created lazily because the provider is injected after construction; the lazy
    /// create is locked because the Start menu's search warms through this delegate from thread-pool
    /// queries (bevel-vtc6) while the UI thread warms on pointer-enter — an unlocked ??= could mint
    /// two instances and split the cache.</summary>
    private readonly object _tabPrefetchGate = new();
    private TabPrefetch? _tabs;

    /// <summary>Starts a tab enumeration for this app, or returns the one already running/just done.
    /// Null when the app has no tab dialect. Thread-safe.</summary>
    private Task<IReadOnlyList<TaskButtonMenu.TabMenuRow>>? EnsureTabPrefetch(string? bundleId)
    {
        if (_tabProvider is null) return null;
        TabPrefetch tabs;
        lock (_tabPrefetchGate) tabs = _tabs ??= new TabPrefetch(_tabProvider, TabPrefetchBudget, TabPrefetchFreshness);
        return tabs.Warm(bundleId);
    }

    /// <summary>bevel-vtc6: the distinct bundle ids of the running apps, for the Start menu's Tabs search
    /// section (<see cref="ShellModel.Windows"/> → <see cref="TaskItemViewModel.BundleId"/>). The search
    /// queries this from the thread pool, and the Windows collection is owned by the UI thread — a
    /// blocking <c>Dispatcher.UIThread.Invoke</c> per keystroke from a pool thread is a deadlock/stall
    /// hazard, so pool callers get the cached snapshot instead. The cache is refreshed on the UI thread
    /// whenever Windows changes (CollectionChanged below) and on every Start-menu open.</summary>
    private readonly object _runningTabIdsGate = new();
    private IReadOnlyList<string> _runningTabBundleIds = Array.Empty<string>();

    private IReadOnlyList<string> RunningTabBundleIds()
    {
        // UI thread: read the live collection directly (and keep the cache hot for pool callers).
        if (Dispatcher.UIThread.CheckAccess()) return RefreshRunningTabBundleIds();
        lock (_runningTabIdsGate) return _runningTabBundleIds;
    }

    /// <summary>Recomputes the running-bundle-id snapshot. UI thread only — it enumerates
    /// <see cref="ShellModel.Windows"/>, which the UI thread owns.</summary>
    private IReadOnlyList<string> RefreshRunningTabBundleIds()
    {
        if (_vm is null) return Array.Empty<string>();
        var snapshot = _vm.Model.Windows
            .Select(w => w.BundleId)
            .Where(b => !string.IsNullOrEmpty(b))
            .Distinct(StringComparer.Ordinal)
            .Select(b => b!)
            .ToArray();
        lock (_runningTabIdsGate) _runningTabBundleIds = snapshot;
        return snapshot;
    }

    /// <summary>bevel-44vg review: the window whose Space the prefetch/menu asks about — the button's
    /// own window for a single-window VM, the group's first window for a group.</summary>
    internal static ForeignWindowId? SpaceWindowIdOf(object? dc) => dc switch
    {
        TaskItemViewModel t => t.Id,
        TaskGroupViewModel g => g.Windows.FirstOrDefault()?.Id,
        _ => null,
    };

    /// <summary>Space list warmed on hover (bevel-44vg review — mirrors the tab prefetch bevel-1fy8):
    /// the in-flight/just-done fetch, keyed by the window id it was started for. Null when the dev
    /// flag is off, no model is wired, or there is no window to ask about.</summary>
    private Task<SpaceList>? _spaceFetch;
    private ForeignWindowId? _spaceFetchWindowId;
    private long _spaceFetchTick;

    /// <summary>How old a prefetched Space list may be and still open a menu — same reasoning as
    /// <see cref="TabPrefetchFreshness"/>: the list is rebuilt on every hover of a different button,
    /// and a stale one only costs a wrong disabled row, not a wrong action.</summary>
    private static readonly TimeSpan SpacePrefetchFreshness = TimeSpan.FromSeconds(10);

    /// <summary>Starts a Space-list fetch for <paramref name="windowId"/>, or returns the one already
    /// running/just done for that same window. Fire-and-forget safe: the click handler awaits the
    /// remainder. UI thread.</summary>
    private Task<SpaceList>? EnsureSpacePrefetch(ForeignWindowId? windowId)
    {
        if (!MoveToSpaceEnabled || _vm is null || windowId is not { } wid) return null;
        var now = Environment.TickCount64;
        if (_spaceFetch is not null && _spaceFetchWindowId == windowId
            && now - _spaceFetchTick <= (long)SpacePrefetchFreshness.TotalMilliseconds)
            return _spaceFetch;
        _spaceFetchWindowId = windowId;
        _spaceFetchTick = now;
        _spaceFetch = FetchSpacesAsync(wid);
        return _spaceFetch;
    }

    /// <summary>One bounded Space-list round-trip to the core (bevel-44vg); a failure degrades to an
    /// empty list, which makes the menu omit the submenu rather than stall.</summary>
    private async Task<SpaceList> FetchSpacesAsync(ForeignWindowId windowId)
    {
        try
        {
            using var cts = new CancellationTokenSource(SpaceListBudget);
            return await _vm!.Model.ListSpacesAsync(windowId, cts.Token);
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed("MoveToSpace space list", ex);
            return new SpaceList(Array.Empty<SpaceInfo>());
        }
    }

    /// <summary>How long a right-click may wait for the target app's tab list before the menu opens
    /// without one. Sized to the slowest live measurement: a batched enumeration of Arc's ~100-tab
    /// sidebar takes ~0.65 s of Apple Events alone (plus osascript spawn), so 700 ms starved it and
    /// the menu permanently lost its Tabs section on big browsers. iTerm-sized apps answer in
    /// 100–300 ms regardless.</summary>
    private static readonly TimeSpan TabPrefetchBudget = TimeSpan.FromMilliseconds(1500);

    /// <summary>How old a prefetched tab list may be and still open a menu (bevel-1fy8, widened by
    /// bevel-8zx2 to 10 s).
    ///
    /// <para>Wider than <see cref="TabPrefetchBudget"/> is now SAFE, not just tolerable: activation
    /// re-resolves the row by identity and reports its outcome (bevel-6asm/bw1v), so a stale row
    /// reports NotFound and invalidates this cache instead of pressing whatever tab now sits at the
    /// remembered index. A fetch started at right-click may take the full budget, so the first rows
    /// enumerated are already up to 1.5 s old when shown — reusing a result up to 10 s old adds no
    /// risk the verified-activation path does not already cover, and makes the hover-warmed list
    /// reusable across several menu opens.</para></summary>
    private static readonly TimeSpan TabPrefetchFreshness = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Pins the content height to the current row count and re-flows the buttons. The window's
    /// content presenter doesn't reliably stretch to a runtime height change, so without an
    /// explicit height the RootGrid sizes to its content and the full-height Start button and tray
    /// don't track the taller bar's real edges (bevel-0ml).
    /// </summary>
    private void ApplyRowLayout()
    {
        RootGrid.Height = IsVertical ? double.NaN : Metrics.HeightForRows(_window?.Rows ?? 1);
        RootGrid.Width = IsVertical ? _window?.ThicknessDip ?? 88 : double.NaN;
        // Track the row count here too (bevel-kclq): the Start button's cap feeds the Start menu's popup
        // anchor, so a cap left at a taller row count parks the menu above the bar.
        StartButton.MaxHeight = StartButtonMaxHeight();
        var rows = _window?.Rows ?? 1;
        // Log the WINDOW's own geometry, not just the row count. Every popup anchored inside the bar —
        // the Start menu, task-button tooltips, the tray flyouts — derives its position from this, so if
        // the window's Position or size disagrees with where it is drawn, they are ALL offset by the same
        // amount. The Start-menu gap reproduced on tooltips too, which is what rules out anything
        // specific to the Start button and points here (bevel-kclq follow-up).
        var screen = _window?.Display;
        TaskbarLog.Debug(
            $"ApplyRowLayout rows={rows} rootHeight={RootGrid.Height} scaling={_window?.RenderScaling} " +
            $"winPos={_window?.Position} winSize={_window?.Bounds.Size} winH={_window?.Height} " +
            $"expectedH={Metrics.HeightForRows(rows)} screen={screen?.Bounds} workArea={screen?.Work} " +
            $"band={_window?.GetWorkAreaBand()}");
        _vm?.Tray.SetRows(IsVertical ? 1 : rows);   // tray visible cap is PER ROW, and it lays out that many rows (bevel-m3)
        Clock.SetRows(IsVertical ? Math.Max(2, rows) : rows);   // date drops under the time on a multi-row or side bar
        LayoutButtons();
    }

    // ── Drag-to-resize (bevel-0ml) ──────────────────────────────────────

    private void OnGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_locked) return;   // locked taskbar can't be resized (bevel-cust.behavior)
        HideTaskbarTooltip();
        _resizing = true;
        e.Pointer.Capture(ResizeGrip);
        e.Handled = true;
    }

    private void OnGripMoved(object? sender, PointerEventArgs e)
    {
        if (!_resizing || _window is null) return;
        _window.ResizeFromGrip(ResizeGrip.PointToScreen(e.GetPosition(ResizeGrip)));
    }

    private void OnGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_resizing) return;
        _resizing = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    // ── Window-button sizing (U11) ──────────────────────────────────────

    // Icon-only tier (bevel-m2.10): the narrowest a shrinking button goes, and the width at/above
    // which it still shows its text label. Below the label-hide threshold the label is dropped and only
    // a centred icon remains (the hover tooltip still carries the full title).
    //
    // All three are derived from the tier's glyph edge (bevel-c54t) rather than hardcoded around 16px:
    // a 32px Big-tier icon needs a ≥40px button, and the pre-c54t constants (24/34/40) fall out exactly
    // at the 16px default, so Small/Normal behaviour is bit-identical.
    private const int BaseTaskIconSize = 16;

    /// <summary>Narrowest an icon-only button goes: the glyph plus its 8px horizontal padding.</summary>
    private static int IconOnlyFloorFor(int iconSize) => iconSize + 8;

    /// <summary>At/above this width a shrinking button still earns its text label.</summary>
    private static double LabelHideThresholdFor(int iconSize) => iconSize + 18;

    /// <summary>
    /// Sizes the live window buttons per the configured display mode (bevel-m2.10):
    /// <list type="bullet">
    /// <item><b>Fixed</b> — every button stays at the max width and the strip scrolls when it overflows.</item>
    /// <item><b>ShrinkToFit</b> (default) — buttons share the strip (available / perRow). They keep
    /// their label down to the text floor (<see cref="_minButtonWidth"/>); when even that won't fit
    /// they drop to icon-only and shrink to the icon-only floor.</item>
    /// </list>
    /// Give each realized button its size for this bar. TaskButton owns the transitions so another
    /// display can show the same window at a different width, including while it closes.
    /// </summary>
    private void LayoutButtons()
    {
        if (_vm is null) return;
        if (_window?.IsConcealed == true) return;
        if (_showNumbers) ShowNumbers(true);
        foreach (var b in PinButtons())
            b.RunningPin = _anchored && b.DataContext is not TaskItemViewModel { IsLauncher: true } &&
                _vm.IsAppPinned(_vm.PinKeyForItem(b.DataContext));
        // Group against the whole strip. Reserving room for navigation must never change this
        // input or the chevrons could keep themselves visible after the last row disappears.
        var available = TaskStrip.Bounds.Width;
        if (IsVertical)
        {
            LayoutVertical(available);
            return;
        }
        if (available <= 0) return;
        int rows = _window?.Rows ?? 1;
        int icon = Metrics.TaskIconSize;
        _vm.SetCapacity(ButtonCapacity(_widthMode, available, rows, _maxButtonWidth, _minButtonWidth, _buttonLabels, icon));
        var live = _vm.Items.Where(w => !w.IsClosing).ToList();
        if (live.Count == 0)
        {
            ReserveOverflow(false);
            AlignStrip(double.NaN, null);
            SetStripFull(false);
            return;
        }
        var (width, showLabel) = ComputeButtonLayout(
            _widthMode, available, live.Count, _window?.Rows ?? 1, _maxButtonWidth, _minButtonWidth, _buttonLabels,
            Metrics.TaskIconSize);

        // A WrapPanel rounds each child's desired width individually. Rounding just the sum
        // can lose a pixel and wrap the last button onto a spurious overflow row.
        double used = Math.Ceiling(width + 1) * (int)Math.Ceiling(live.Count / (double)rows);
        double space = available - ReserveOverflow(used > available + .5);
        // Keep even a fixed-width button usable on a very narrow display.
        width = Math.Min(width, Math.Max(1, space - 1));
        // One row that fits takes the width of its buttons, including while they animate. A fixed target width
        // would be too narrow for buttons that are still shrinking, and wrap the last one out of sight.
        AlignStrip(rows == 1 && used <= space ? double.NaN : Math.Max(1, Math.Min(used, space)), null);
        double widest = _buttonLabels == TaskbarButtonLabels.IconOnly ? IconOnlyMaxFor(icon) : _maxButtonWidth;
        SetStripFull(used > space || width < widest);
        foreach (var button in PinButtons())
            button.Present(width, showLabel);
    }

    /// <summary>How many visible slots fit before losing labels. Margins match ComputeButtonLayout.</summary>
    internal static int ButtonCapacity(TaskbarButtonWidthMode mode, double available, int rows, double max,
        int min, TaskbarButtonLabels labels, int iconSize = BaseTaskIconSize)
    {
        var fixedSize = mode == TaskbarButtonWidthMode.Fixed;
        double floor = labels == TaskbarButtonLabels.IconOnly
            ? fixedSize ? IconOnlyMaxFor(iconSize) : IconOnlyFloorFor(iconSize)
            : fixedSize ? max : Math.Clamp((double)min, IconOnlyFloorFor(iconSize), max);
        return (int)Math.Max(0, Math.Floor(available / (floor + 2))) * Math.Max(1, rows);
    }

    /// <summary>Icon-only buttons never grow past this — a square-ish hit target, not a wide empty button.
    /// Scales with the tier's glyph so a 32px Big icon gets a 56px slot, not a 40px one (bevel-c54t).</summary>
    private static double IconOnlyMaxFor(int iconSize) => iconSize + 24;

    /// <summary>
    /// Pure width/label policy for the window buttons (bevel-m2.10) — extracted so the mode logic is
    /// unit-testable without a visual tree. <b>Fixed</b> → every button at <paramref name="max"/>.
    /// <b>ShrinkToFit</b> → each button gets an equal share of the row (<paramref name="available"/> ÷
    /// buttons-per-row); labelled down to the text floor (<paramref name="minButtonWidth"/>), then
    /// icon-only down to the icon-only floor, dropping the label below
    /// the label-hide threshold.
    /// </summary>
    internal static (double Width, bool ShowLabel) ComputeButtonLayout(
        TaskbarButtonWidthMode mode, double available, int count, int rows, double max, int minButtonWidth,
        TaskbarButtonLabels labels = TaskbarButtonLabels.Auto, int iconSize = BaseTaskIconSize)
    {
        var iconOnlyFloor = IconOnlyFloorFor(iconSize);
        var iconOnlyMax = IconOnlyMaxFor(iconSize);

        // IconOnly (macOS-Dock / KDE icons-only): always icon-sized, never labelled, in any width mode.
        if (labels == TaskbarButtonLabels.IconOnly)
        {
            if (mode == TaskbarButtonWidthMode.Fixed || count <= 0)
                return (iconOnlyMax, false);
            var perRowIo = (int)Math.Ceiling(count / (double)Math.Max(1, rows));
            var idealIo = (available / Math.Max(1, perRowIo)) - 2;
            return (Math.Clamp(idealIo, iconOnlyFloor, iconOnlyMax), false);
        }

        if (mode == TaskbarButtonWidthMode.Fixed || count <= 0)
            return (max, true);

        var perRow = (int)Math.Ceiling(count / (double)Math.Max(1, rows));
        const double perButtonMargin = 2;   // Margin(1,·) => 2px horizontal
        var ideal = (available / Math.Max(1, perRow)) - perButtonMargin;
        var floor = Math.Clamp((double)minButtonWidth, iconOnlyFloor, max);

        // Always-labels: keep the label and never fall below the text floor. If that overflows the row,
        // the wrap/scroll chevrons handle it — we don't drop to icon-only.
        if (labels == TaskbarButtonLabels.Always)
            return (Math.Clamp(ideal, floor, max), true);

        if (ideal >= floor)
            return (Math.Min(ideal, max), true);   // roomy: labelled, up to the max

        // Crowded past the text floor: shrink further, dropping the label once too narrow.
        var width = Math.Clamp(ideal, iconOnlyFloor, floor);
        return (width, width >= LabelHideThresholdFor(iconSize));
    }

    /// <summary>
    /// Shows the up/down overflow chevrons only when the wrapped button rows are taller than the bar,
    /// and disables whichever arrow can't move further (bevel-m2.10.2). When everything fits again the
    /// scroll offset is reset so buttons never stay parked out of view.
    /// </summary>
    private void UpdateOverflowChevrons()
    {
        var sv = WindowButtonScroller;
        var overflow = sv.Extent.Height - sv.Viewport.Height > 0.5;
        OverflowChevrons.IsVisible = overflow;
        OverflowList.IsVisible = overflow;

        if (!overflow)
        {
            if (sv.Offset.Y > 0.5)
                sv.Offset = sv.Offset.WithY(0);
            return;
        }

        var maxY = sv.Extent.Height - sv.Viewport.Height;
        ScrollUpBtn.IsEnabled = sv.Offset.Y > 0.5;
        ScrollDownBtn.IsEnabled = sv.Offset.Y < maxY - 0.5;
    }

    /// <summary>Scrolls the button strip by one button-row in <paramref name="direction"/> (-1 up, +1 down).</summary>
    private void ScrollRows(int direction)
    {
        var sv = WindowButtonScroller;
        var maxY = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
        var y = Math.Clamp(sv.Offset.Y + direction * Metrics.RowHeight, 0, maxY);
        sv.Offset = sv.Offset.WithY(y);   // ScrollChanged re-runs UpdateOverflowChevrons for enabled state
    }

    // ── Start menu ──────────────────────────────────────────────────────

    private void OnStartButtonClick(object? sender, RoutedEventArgs e) => ToggleStartMenu();

    /// <summary>Opens the Start menu if closed, closes it if open. Shared by the Start button click, the
    /// in-window Ctrl+Esc handler, and the native global hotkey (bevel-vk4n).</summary>
    /// <param name="fromKeyboard">True for Ctrl+Esc / the global hotkey. Threads through to
    /// <see cref="StartMenu.OpenAsync"/>, which only paints the opening selection for a keyboard
    /// summons — a mouse open highlights nothing until the pointer picks a row.</param>
    internal Action? RouteStart { get; set; }
    internal Action<BevelSettings>? BroadcastSettings { get; set; }
    public void ApplyLocalSettings(BevelSettings settings)
    {
        if (BroadcastSettings is { } notify) notify(settings);
        else if (!_released) ApplyLiveSettings(settings);
    }
    internal void ToggleStartMenu(bool fromKeyboard = false)
    {
        if (_startMenu is null) return;
        Reveal();
        if (_startMenu.IsOpen) _startMenu.Close();
        else
        {
            RefreshRunningTabBundleIds();   // the Tabs search reads the cached snapshot — refresh it on open
            // bevel-n41t: re-read live screen geometry so the bar-anchored menu isn't laid out
            // against a stale WorkingArea (Dock shown/hidden changes it with no Screens.Changed).
            ScreenRefresh.Invalidate(TopLevel.GetTopLevel(this)?.Screens);
            _ = _startMenu.OpenAsync(StartAnchor, fromKeyboard);
        }
    }

    private void OnTaskbarKeyDown(object? sender, KeyEventArgs e)
    {
        if (HandleBarKey(e)) { e.Handled = true; return; }
        // Ctrl+Esc (Win2000 standard) or Option+Esc (macOS-friendly) opens the menu. This handler is now
        // genuinely reachable: a menu open makes the taskbar key (SetKeyFocusAllowed), and the native
        // global monitor summons the menu from idle when the bar isn't key yet (bevel-vk4n).
        if (e.Key == Key.Escape && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt)))
        {
            if (_startMenu is not null && !_startMenu.IsOpen)
            {
                RefreshRunningTabBundleIds();   // cached snapshot the Tabs search reads — refresh on open
                _ = _startMenu.OpenAsync(StartAnchor, fromKeyboard: true);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Escape && _startMenu is { IsOpen: true })
        {
            // While a type-to-search query is live, the first Escape clears the filter and the NEXT one
            // closes the menu (bevel-cezo) — the same two-step Escape a search field anywhere else gives.
            if (!_startMenu.ClearSearchIfActive())
                _startMenu.Close();
            e.Handled = true;
        }
    }

    // ── Menu-scoped key focus (bevel-vk4n) ───────────────────────────────

    /// <summary>
    /// bevel-psro: typing while the bar holds menu-scoped key focus jumps to the matching task button.
    /// Ignored while the Start menu is open — its search filter owns typing then. Real text input only,
    /// never a Key-enum decode.
    /// </summary>
    private void OnStripTextInput(object? sender, TextInputEventArgs e)
    {
        if (_menuScopeDepth != 1 || _startMenu is { IsOpen: true } || e.Source is TextBox ||
            !WindowButtonArea.IsKeyboardFocusWithin && !_keyboardActive) return;
        var text = e.Text;
        if (string.IsNullOrEmpty(text) || text.Any(char.IsControl)) return;

        var buttons = WindowButtonAreaControl.GetRealizedContainers()
            .Select(FindTaskButton).OfType<ToggleButton>().ToList();
        if (buttons.Count == 0) return;

        var current = buttons.FindIndex(b => b.IsFocused);
        var idx = _stripTypeToFind.Match(text, buttons,
            static b => (b.DataContext as TaskItemViewModel)?.Title ?? (b.DataContext as TaskGroupViewModel)?.DisplayName ?? "",
            current);
        if (idx < 0) return;
        Reach(buttons[idx]);
        e.Handled = true;
    }

    /// <summary>Marks a menu/popover the taskbar owns as open: on the first one, flip the window to allow
    /// key focus so its keystrokes (arrows / Enter / Escape) land on the bar.</summary>
    internal void EnterMenuScope()
    {
        Reveal();
        if (_menuScopeDepth++ == 0)
            _window?.SetKeyFocusAllowed(true);
    }

    /// <summary>Marks one owned menu/popover as closed: on the last one, flip the window back to non-key so
    /// focus returns to the app that had it.</summary>
    internal void ExitMenuScope()
    {
        if (_menuScopeDepth > 0 && --_menuScopeDepth == 0)
            _window?.SetKeyFocusAllowed(false);
        QueueEndIfFocusLost();
        ArmConceal();
    }

    // Closing a context menu normally hands focus back to the prior app. Borrow its focus
    // through the next dispatcher turn so that opening the selected panel does not compete
    // with an in-flight native reactivation of that app.
    private void ShowAfterTaskbarMenu(Action show)
    {
        EnterMenuScope();
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (!_released && _window is { IsVisible: true, IsFullscreenSuppressed: false } && this.IsAttachedToVisualTree()) show();
            }
            finally { ExitMenuScope(); }
        }, DispatcherPriority.Input);
    }

    /// <summary>Idempotently binds a flyout's open/close to the key-focus scope, so a task/tray/stack/group
    /// popover drives the become-key flip just like the Start menu does.</summary>
    private void WireFlyoutScope(Avalonia.Controls.Primitives.FlyoutBase? flyout)
    {
        if (flyout is null) return;
        // TryAdd is the dedupe: false means this flyout is already wired. The handlers below keep
        // the flyout alive through their closures either way, so the weak key buys nothing until
        // the flyout itself is dropped — which is exactly the case that used to leak.
        if (!_scopedFlyouts.TryAdd(flyout, Sentinel)) return;
        flyout.Opened += (_, _) => EnterMenuScope();
        flyout.Closed += (_, _) => ExitMenuScope();
    }

    /// <summary>Handles the native global Ctrl+Esc / Option+Esc summon (bevel-vk4n). Called off the AppKit
    /// monitor thread, so it marshals the toggle back to the UI thread. Escape's macOS virtual key is 53;
    /// Control = 1&lt;&lt;18, Option = 1&lt;&lt;19 in NSEvent.modifierFlags.</summary>
    private void OnGlobalStartHotkey(ulong keyCode, ulong modifierFlags)
    {
        const ulong escKeyCode = 53;
        const ulong controlFlag = 1UL << 18;
        const ulong optionFlag = 1UL << 19;
        if (keyCode != escKeyCode) return;
        if ((modifierFlags & (controlFlag | optionFlag)) == 0) return;
        OnStartKey(StartKey.Start);
    }

    /// <summary>A system-wide key asked for the shell. Called on a native hook's thread.</summary>
    private void OnStartKey(StartKey key) => Dispatcher.UIThread.Post(() =>
    {
        if (_released) return;
        if (key == StartKey.Taskbar)
        {
            if (_window is { IsFullscreenSuppressed: true }) return;   // no bar to focus, and the app keeps its keys
            Reveal();
            BeginKeyboard();
        }
        else if (RouteStart != null) RouteStart();
        else ToggleStartMenu(fromKeyboard: true);
    }, DispatcherPriority.Input);
}
