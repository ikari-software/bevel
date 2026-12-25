using System.Collections.ObjectModel;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar;

/// <summary>
/// One bar’s projection over the shared ShellModel. Items includes live windows, groups and
/// launchers after filtering. Each realized TaskButton presents the resulting item at this bar's
/// own width and density. A second bar can independently group the same windows.
/// </summary>
public sealed class TaskbarViewModel : ObservableObject, IDisposable
{
    private readonly IShellConnectionStatus? _connection;
    private readonly TaskbarItemsProjector _projector;
    private readonly ISettingsService? _settings;
    private bool _isDisconnected;
    private bool _consolidated;
    private bool _disposed;
    /// <summary>bevel-be86: pinned app bundle ids in pin order, mirrored from
    /// <see cref="BevelSettings.TaskbarPinnedApps"/> (or kept locally when no settings service is
    /// wired, e.g. unit tests). Drives both the projector's synthetic pin buttons and the context
    /// menu's Pin/Unpin label.</summary>
    private readonly List<string> _pinnedApps = new();

    /// <param name="connection">Link health to the shell core (null in tests / all-in-one, treated
    /// as always connected). Drives the tray disconnected indicator.</param>
    /// <param name="openFolder">bevel-hsvx: forwarded to every stack, so a stack's "Open folder"
    /// opens a supervised Filer instead of the platform default. Resolved from DI in the app
    /// (CompositionRoot registers it next to IFilerSpawner); null in tests.</param>
    public TaskbarViewModel(ShellModel model, StartMenuViewModel startMenu,
        IShellConnectionStatus? connection = null, ISystemTrayHost? tray = null,
        ISettingsService? settings = null, IAppEnvironment? appEnv = null, IIconProvider? icons = null,
        IThumbnailProvider? thumbnails = null, Action<string>? openFolder = null, IFileOpener? files = null,
        ISystemControls? systemControls = null)
    {
        Model = model;
        Files = files;
        SystemControls = systemControls;
        Layouts = new WindowLayouts(this);
        ShowDesktopCommand = Model.Desktop.Command;
        CascadeCommand = new AsyncRelayCommand(() => Arrange(WindowArranger.Cascade));
        TileHorizontallyCommand = new AsyncRelayCommand(() => Arrange(WindowArranger.TileHorizontally));
        TileVerticallyCommand = new AsyncRelayCommand(() => Arrange(WindowArranger.TileVertically));
        StartMenu = startMenu;
        _connection = connection;
        _projector = new TaskbarItemsProjector(model.Windows) { ResolvePin = PinKeyFor };
        model.CatalogChanged += _projector.RefreshPins;
        startMenu.Taskbar = this;
        startMenu.WindowSource = () => _disposed || IsDisconnected ? [] : VisibleWindows();
        Tray = new TrayViewModel(tray, model.SharedTray(tray));
        Tray.Start();
        // EMPTY, deliberately (stacks-switchover Task 7): the taskbar's stacks are components now —
        // composed from BevelSettings.TaskbarComponents by TaskbarView.ApplyComponentRegion and
        // rendered from StackComponentManifest — so nothing binds Stacks any more, and seeding it
        // from settings.TaskbarStacks would build a second, invisible StackViewModel per folder,
        // each with its own FileSystemWatcher and icon/preview loaders. Kept rather than deleted
        // because bevel-3yf7 retires the whole legacy machinery (this property, StacksViewModel,
        // StackFlyoutView) as its own purely-subtractive change.
        Stacks = new StacksViewModel(Enumerable.Empty<string>(), appEnv, icons, thumbnails);
        if (connection is not null)
        {
            // Subscribe BEFORE reading IsConnected (same discipline as App.axaml.cs's settings.Changed
            // fix): a connection flip landing in the gap between the read and the subscribe would
            // otherwise never invoke OnConnectionChanged for that transition, leaving IsDisconnected
            // wrong until some LATER, unrelated flip corrects it. Subscribing first means such a flip
            // is always observed, even if it lands between these two lines.
            connection.ConnectionChanged += OnConnectionChanged;
            _isDisconnected = !connection.IsConnected;
        }

        // Strategy C (bevel-7hf4): drive menu-bar consolidation from settings — apply the current value
        // and re-apply whenever settings change (the 750ms poll raises Changed). Subscribe BEFORE the
        // first read for the same reason as above: a settings snapshot landing between the read and the
        // subscribe would otherwise be lost until the next unrelated settings change (or never, in a
        // session with no further edits) — matching the RemoteSettingsService/App.axaml.cs discipline.
        _settings = settings;
        if (settings is not null)
        {
            settings.Changed += OnSettingsChanged;
            var startup = settings.Current;   // one snapshot read for both startup applies (bevel-be86 keeps the guarded read count)
            Model.Activity.SetQuiet(startup.TaskbarQuiet);
            Tray.ApplyPolicies(startup.TaskbarTrayPolicies);
            ApplyConsolidation(startup.TaskbarConsolidateMenuBar);
            SetAnchorPins(startup.TaskbarAnchorPins);
            ApplyPins(TaskbarLaunchKeys.Read(startup));   // bevel-be86 (subscribe-before-read, as above)
        }
        else
        {
            ApplyPins(Enumerable.Empty<string>());
        }
    }

    // ── Pinned apps (bevel-be86) ────────────────────────────────────────

    /// <summary>The pinned app bundle ids in pin order.</summary>
    public IReadOnlyList<string> PinnedApps => _pinnedApps;

    /// <summary>Whether <paramref name="bundleId"/> is pinned — feeds the task-button context menu's
    /// Pin/Unpin label. False for a null/empty key (nothing to pin on). The key is normalized first, so
    /// an <c>app:</c>-prefixed window id and the bare bundle id name the same pin.</summary>
    internal string? PinKeyFor(TaskItemViewModel window)
    {
        var key = Model.ResolvePin(window);
        if (window.IsLauncher || key != null && _pinnedApps.Contains(key)) return key;
        if (window.BundlePath is { Length: > 0 } path)
        {
            var catalog = TaskbarLaunchKeys.Catalog(path);
            if (_pinnedApps.Contains(catalog) && Model.ResolveCatalog(catalog) != null) return catalog;
        }
        return key;
    }

    internal string? PinKeyForItem(object? item) => item switch
    {
        TaskItemViewModel w => PinKeyFor(w),
        TaskGroupViewModel g when g.Windows.Count > 0 => PinKeyFor(g.Windows[0]),
        _ => null
    };

    public bool IsAppPinned(string? bundleId)
    {
        var key = TaskbarPins.NormalizeKey(bundleId);
        return key is not null && _pinnedApps.Contains(key);
    }

    /// <summary>Pushes a pin set onto the projector (synthetic buttons for pinned apps with no window)
    /// and mirrors it locally. Idempotent — duplicate ids collapse, an unchanged set re-plans nothing
    /// new. The list is SANITIZED first (bevel-be86 review): path-shaped / over-length / non-bundle-id
    /// entries are dropped at this apply boundary too, so a crafted value arriving via a settings
    /// broadcast never reaches the projector or the launch sink. UI thread.</summary>
    private void ApplyPins(IEnumerable<string>? pins)
    {
        if (_disposed) return;   // guard posted applies (Changed can land during/after teardown)
        var list = TaskbarLaunchKeys.Sanitize(pins);
        _pinnedApps.Clear();
        _pinnedApps.AddRange(list);
        _projector.SetPinnedApps(_pinnedApps, Model.CreatePinnedItem);
    }

    internal void RefreshPinSettings(BevelSettings settings)
    {
        if (_disposed) return;
        SetAnchorPins(settings.TaskbarAnchorPins);
        ApplyPins(TaskbarLaunchKeys.Read(settings));
    }

    private readonly SemaphoreSlim _pinWriter = new(1, 1);
    public void SetAnchorPins(bool enabled) => _projector.SetAnchorPins(enabled);

    internal string KeyForProgram(ProgramItemViewModel app)
    {
        // If a running bundle already supplies an unambiguous macOS key, share its pin.
        if (_pinnedApps.Contains(app.CatalogKey)) return app.CatalogKey;
        var live = Windows.FirstOrDefault(w => w.BundlePath == app.AppId && TaskbarPins.IsValidBundleId(w.BundleId));
        return live?.BundleId ?? app.CatalogKey;
    }

    public Task TogglePinAsync(string? bundleId) => SetPinnedAsync(bundleId, !IsAppPinned(bundleId));

    internal Task SetPinnedAsync(string? id, bool pinned, Func<Action<BevelSettings>, Task>? save = null)
    {
        var key = TaskbarPins.NormalizeKey(id);
        if (!TaskbarLaunchKeys.Valid(key)) return Task.CompletedTask;
        bool remove = !pinned;
        if (!remove && TaskbarLaunchKeys.IsCatalog(key) && Model.ResolveCatalog(key!) == null)
            return Task.CompletedTask;
        return ChangePinsAsync(pins =>
        {
            if (remove) pins.Remove(key!);
            else if (!pins.Contains(key!)) pins.Add(key!);
        }, save: save);
    }

    internal Task MovePinAsync(string key, string neighbor, bool after, Func<Action<BevelSettings>, Task>? save = null)
    {
        if (key == neighbor || !IsAppPinned(key) || !IsAppPinned(neighbor)) return Task.CompletedTask;
        return ChangePinsAsync(pins =>
        {
            if (!pins.Contains(neighbor) || !pins.Remove(key)) return;
            pins.Insert(pins.IndexOf(neighbor) + (after ? 1 : 0), key);
        }, reorder: true, save: save);
    }

    internal Task ShiftPinAsync(string key, int direction)
    {
        int i = _pinnedApps.IndexOf(key);
        int next = i + direction;
        return i < 0 || next < 0 || next >= _pinnedApps.Count
            ? Task.CompletedTask : MovePinAsync(key, _pinnedApps[next], direction > 0);
    }

    private async Task ChangePinsAsync(Action<List<string>> edit, bool reorder = false,
        Func<Action<BevelSettings>, Task>? save = null)
    {
        await _pinWriter.WaitAsync();
        try
        {
            if (_disposed) return;
            if (_settings == null)
            {
                var local = new List<string>(_pinnedApps);
                edit(local);
                if (reorder) SetAnchorPins(true);
                ApplyPins(local);
                return;
            }
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    void Mutate(BevelSettings s)
                    {
                        if (reorder && s.TaskbarLocked) return;
                        var pins = TaskbarLaunchKeys.Read(s).ToList();
                        edit(pins);
                        TaskbarLaunchKeys.Write(s, pins);
                        if (reorder) s.TaskbarAnchorPins = true;
                    }
                    if (save == null) await _settings.UpdateAsync(Mutate);
                    else await save(Mutate);
                    if (!await _settings.ReloadIfChangedAsync()) break;
                }
                catch (InvalidOperationException ex) when (attempt == 0 && ex.Message.Contains("Taskbar pins changed"))
                {
                    await _settings.ReloadIfChangedAsync();
                }
            }
            if (_disposed) return;
            RefreshPinSettings(_settings.Current);
        }
        finally { _pinWriter.Release(); }
    }

    internal async Task<bool> SetTrayModeAsync(TrayItemViewModel? item, string? owner, TrayVisibility mode)
    {
        if (_disposed || !Enum.IsDefined(mode)) return false;
        if (owner == null)
        {
            if (item == null || item.Owner != null || !Tray.Items.Contains(item)) return false;
            Tray.SetTemporary(item.Id, mode);
            return Tray.Mode(item) == mode;
        }
        if (owner != TrayPolicy.Owner(owner)) return false;
        string[] Update(string[]? values)
        {
            var rules = TrayPolicy.Read(values);
            if (mode == TrayVisibility.Automatic) rules.Remove(owner);
            else if (rules.Count < 256 || rules.ContainsKey(owner)) rules[owner] = mode;
            return TrayPolicy.Write(rules);
        }
        if (_settings == null)
            Tray.ApplyPolicies(Update(TrayPolicy.Write(Tray.Rules)));
        else
        {
            try { await _settings.UpdateAsync(s => s.TaskbarTrayPolicies = Update(s.TaskbarTrayPolicies)); }
            catch (Exception)
            {
                await _settings.ReloadIfChangedAsync();
                return false;
            }
            if (_disposed) return false;
            Tray.ApplyPolicies(_settings.Current.TaskbarTrayPolicies);
        }
        return Tray.Rules.GetValueOrDefault(owner) == mode;
    }

    internal async Task<bool> SetQuietAsync(bool value)
    {
        if (_disposed) return false;
        if (_settings != null)
        {
            try { await _settings.UpdateAsync(s => s.TaskbarQuiet = value); }
            catch (Exception) { return false; }
            if (_disposed || _settings.Current.TaskbarQuiet != value) return false;
        }
        Model.Activity.SetQuiet(value);
        return true;
    }

    internal ISystemControls? SystemControls { get; }
    internal IFileOpener? Files { get; }
    public ShellModel Model { get; }
    public WindowLayouts Layouts { get; }

    /// <summary>Toggles the session restore set — bound by the far-right "Show desktop" sliver (bevel-cust).</summary>
    public System.Windows.Input.ICommand ShowDesktopCommand { get; }

    /// <summary>Work-area provider (primary display minus the taskbar band), wired by TaskbarView from
    /// its TaskbarWindow (bevel-apm); null in tests → the arrange commands no-op.</summary>
    public Func<PalRect?>? WorkArea { get; set; }

    /// <summary>Bar-menu window arrangement commands (bevel-apm): cascade, tile horizontally, tile
    /// vertically over the work area.</summary>
    public System.Windows.Input.ICommand CascadeCommand { get; }
    public System.Windows.Input.ICommand TileHorizontallyCommand { get; }
    public System.Windows.Input.ICommand TileVerticallyCommand { get; }

    private System.Threading.Tasks.Task Arrange(Func<PalRect, int, IReadOnlyList<PalRect>> layout)
    {
        return Layouts.ApplyAsync(VisibleWindows(), layout);
    }

    public StartMenuViewModel StartMenu { get; }

    /// <summary>The notification-area tray (mirrored menu-bar status items, bevel-m3.1).</summary>
    public TrayViewModel Tray { get; }

    /// <summary>The taskbar folder stacks (recent-contents flyouts, bevel-12g).</summary>
    public StacksViewModel Stacks { get; }

    /// <summary>The flat per-window collection (source of truth). Kept for callers/tests that want
    /// the raw windows; the strip binds <see cref="Items"/> instead.</summary>
    public ObservableCollection<TaskItemViewModel> Windows => Model.Windows;

    /// <summary>The displayed strip items — single-window buttons and, when grouping is on, app groups
    /// (bevel-m2.10.3). With grouping off this mirrors <see cref="Windows"/> 1:1.</summary>
    public ObservableCollection<ITaskbarItem> Items => _projector.Items;

    /// <summary>Live windows in this bar’s scope, including each member of a group exactly once.</summary>
    internal IEnumerable<TaskItemViewModel> VisibleWindows()
    {
        foreach (var item in Items)
        {
            if (item is TaskItemViewModel { IsClosing: false, IsAppPresence: false } window) yield return window;
            if (item is TaskGroupViewModel group)
                foreach (var child in group.Windows)
                    if (!child.IsClosing) yield return child;
        }
    }

    private IReadOnlyList<PalRect> _displays = [];

    internal string? DisplayLabel(TaskItemViewModel window) => _displays.Count > 1
        ? $"Display {TaskbarPlacement.DisplayFor(window.Bounds, _displays) + 1}"
        : null;

    internal void OnDisplay(IReadOnlyList<PalRect> displays, int index, TaskbarDisplayMode mode)
    {
        _displays = displays;
        bool local = mode == TaskbarDisplayMode.Local || (mode == TaskbarDisplayMode.PrimaryAndLocal && index != 0);
        _projector.OnDisplay(local && displays.Count > 1
            ? window => TaskbarPlacement.DisplayFor(window.Bounds, displays) == index
            : null);
    }

    public void SetCapacity(int capacity) => _projector.SetCapacity(capacity);

    public void SetGrouping(TaskbarGroupingMode mode) => _projector.SetGrouping(mode);

    public void SetSort(TaskbarWindowSort sort, bool windowlessLast) => _projector.SetSort(sort, windowlessLast);
    /// <summary>bevel-jt30: live toggle for listing windows on other Spaces.</summary>
    public void SetShowOtherSpaces(bool show) => _projector.SetShowOtherSpaces(show);

    /// <summary>True while the taskbar has lost its link to the shell core (commands fail and the
    /// strip is stale until it reconnects). Bound to the tray's disconnected indicator.</summary>
    public bool IsDisconnected
    {
        get => _isDisconnected;
        private set => SetProperty(ref _isDisconnected, value);
    }

    private int _linkVersion;
    internal int LinkVersion => Volatile.Read(ref _linkVersion);

    private void OnConnectionChanged(object? sender, bool connected)
    {
        Interlocked.Increment(ref _linkVersion);
        // ConnectionChanged fires on a transport/reconnect thread; hop to the UI thread before
        // touching the bound property.
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            IsDisconnected = !connected;
            if (!connected) Layouts.Invalidate();
        });
    }

    private void OnSettingsChanged()
    {
        var current = _settings?.Current;   // one snapshot read for both applies
        var quiet = current?.TaskbarQuiet == true;
        var trayRules = current?.TaskbarTrayPolicies;
        var consolidate = current?.TaskbarConsolidateMenuBar ?? false;
        // bevel-be86: pins changed (possibly pushed from another process) — re-project the strip.
        // Changed fires off the transport thread; the projector's collections are UI-thread-owned.
        var pins = current == null ? [] : TaskbarLaunchKeys.Read(current);
        var anchored = current?.TaskbarAnchorPins == true;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            Model.Activity.SetQuiet(quiet);
            Tray.ApplyPolicies(trayRules);
            ApplyConsolidation(consolidate);
            SetAnchorPins(anchored);
            ApplyPins(pins);
        });   // guard: disposed between post and run
    }

    /// <summary>Applies the consolidation setting via the tray host, skipping redundant RPCs when the
    /// state is unchanged (Changed can fire for unrelated setting edits).</summary>
    private void ApplyConsolidation(bool consolidated)
    {
        if (consolidated == _consolidated) return;
        _consolidated = consolidated;
        Tray.SetConsolidated(consolidated);
    }

    public void Dispose()
    {
        if (_disposed) return;
        Layouts.Invalidate();
        StartMenu.Dispose();
        _disposed = true;   // guards the posted ApplyPins/RePlan (bevel-be86 review)
        if (_connection is not null)
            _connection.ConnectionChanged -= OnConnectionChanged;
        if (_settings is not null)
            _settings.Changed -= OnSettingsChanged;
        Model.CatalogChanged -= _projector.RefreshPins;
        _projector.Dispose();
        Tray.Dispose();
        Stacks.Dispose();
    }
}
