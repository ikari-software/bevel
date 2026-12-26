using Avalonia;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar;

/// <summary>One coordinator per taskbar process. The primary window owns host integration for its
/// entire lifetime. Additional windows have their own presentation and borrow the same ShellModel.</summary>
public sealed class TaskbarDisplays : IDisposable
{
    private readonly TaskbarWindow _primary;
    private readonly ISettingsService _settings;
    private readonly Func<TaskbarDisplay, TaskbarWindow> _create;
    private readonly Dictionary<TaskbarDisplay, TaskbarWindow> _secondary = new();
    private TaskbarWindow[] _bars;
    private bool _disposed;
    private int _queued;
    private TaskbarDisplayMode _mode;
    private readonly DispatcherTimer _fullscreenTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private TaskbarDisplay[] _displays = [];
    private int[] _barDisplays = [];   // for each bar, the index of its display in _displays
    // The window that claimed each display. Keeps a borderless game's bar hidden after it loses focus.
    // Keyed by bounds: a Dock or menu bar change moves the work area, not the display.
    private Dictionary<PixelRect, string> _fullscreenOwners = new();
    /// <summary>Whether the process hid the app (Cmd-H). Its windows stay listed with their old frame.</summary>
    internal Func<int, bool> IsAppHidden { get; init; } = TaskbarNative.IsAppHidden;
    /// <summary>On macOS a fullscreen window is alone on its Space, so it needs no focus to own the display.
    /// On Windows it shares the desktop and other windows can cover it.</summary>
    internal bool FullscreenHasOwnSpace { get; init; } = OperatingSystem.IsMacOS();
    internal bool WatchesFullscreen => _fullscreenTimer.IsEnabled;
    public event Action? Changed;

    public TaskbarDisplays(TaskbarWindow primary, ISettingsService settings, Func<TaskbarDisplay, TaskbarWindow> create)
    {
        _primary = primary;
        _settings = settings;
        _create = create;
        _bars = [primary];
        primary.Closed += OnClosed;
        primary.WorkAreaChanged += OnWorkArea;
        primary.Screens.Changed += OnScreensChanged;
        settings.Changed += OnSettingsChanged;
        _fullscreenTimer.Tick += OnFullscreenTick;
        Refresh();
    }

    private void OnClosed(object? sender, EventArgs e) => Dispose();
    private void OnWorkArea() => Changed?.Invoke();
    private void OnScreensChanged(object? sender, EventArgs e) => Schedule();
    private void OnSettingsChanged() => Schedule();

    private void Schedule()
    {
        if (Interlocked.Exchange(ref _queued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _queued, 0);
            if (!_disposed) Refresh();
        }, DispatcherPriority.Background);
    }

    private void Refresh()
    {
        var screens = _primary.Screens;
        var displays = screens.All.Where(s => s.Bounds.Width > 0 && s.Bounds.Height > 0)
            .OrderByDescending(s => s.IsPrimary).ThenBy(s => s.Bounds.X).ThenBy(s => s.Bounds.Y)
            .Select(TaskbarDisplay.FromScreen).DistinctBy(d => d.Bounds).ToArray();
        Reconcile(displays, _settings.Current.TaskbarDisplayMode);
        RefreshFullscreenPolicy();
    }

    internal void Reconcile(TaskbarDisplay[] displays, TaskbarDisplayMode mode)
    {
        if (_disposed || displays.Length == 0 || (_mode == mode && _displays.SequenceEqual(displays))) return;
        if (!_displays.SequenceEqual(displays))
            foreach (var existing in _bars)
                if (existing.Content is TaskbarView { DataContext: TaskbarViewModel vm }) vm.Layouts.Invalidate();
        _mode = mode;
        _displays = displays;
        var targets = mode == TaskbarDisplayMode.Primary ? [] : displays.Skip(1).ToArray();
        foreach (var removed in _secondary.Keys.Except(targets).ToArray()) Remove(removed);
        foreach (var display in targets)
        {
            if (_secondary.ContainsKey(display)) continue;
            try
            {
                var bar = _create(display);
                _secondary.Add(display, bar);
                bar.WorkAreaChanged += OnWorkArea;
                bar.Show();
            }
            catch (Exception ex)
            {
                Remove(display);
                TaskbarLog.Swallowed("Open additional taskbar", ex);
            }
        }
        var active = displays.Where((d, i) => i == 0 || _secondary.ContainsKey(d)).ToArray();
        var bars = active.Select((d, i) => i == 0 ? _primary : _secondary[d]).ToArray();
        _barDisplays = active.Select(d => Array.IndexOf(displays, d)).ToArray();
        Volatile.Write(ref _bars, bars);
        var bounds = active.Select(d => d.ToWindowSpace(d.Bounds, OperatingSystem.IsWindows())).ToArray();
        for (int i = 0; i < bars.Length; i++)
            if (bars[i].Content is TaskbarView { DataContext: TaskbarViewModel vm } view)
            {
                vm.OnDisplay(bounds, i, mode);
                view.RouteStart = () => RouteStart(bounds);
                view.BroadcastSettings = BroadcastSettings;
            }
        Changed?.Invoke();
    }

    private void BroadcastSettings(BevelSettings settings)
    {
        if (_disposed) return;
        if (_mode != settings.TaskbarDisplayMode) Refresh();
        else RefreshFullscreenPolicy();
        foreach (var bar in _bars)
            if (bar.Content is TaskbarView view) view.ApplyLiveSettings(settings);
    }

    private void RefreshFullscreenPolicy()
    {
        bool enabled = _settings.Current.TaskbarHideForFullscreen;
        if (enabled && !_fullscreenTimer.IsEnabled) _fullscreenTimer.Start();
        else if (!enabled) _fullscreenTimer.Stop();
        UpdateFullscreenVisibility();
    }

    private void OnFullscreenTick(object? sender, EventArgs e) => UpdateFullscreenVisibility();

    internal void UpdateFullscreenVisibility()
    {
        if (_disposed || _primary.Content is not TaskbarView { DataContext: TaskbarViewModel vm }) return;
        bool enabled = _settings.Current.TaskbarHideForFullscreen && !vm.IsDisconnected;
        var visible = enabled
            ? vm.Model.Windows.Where(w => !w.IsClosing && !w.IsAppPresence && !w.IsMinimized && !w.IsOnOtherSpace).ToArray()
            : [];
        var focused = visible.FirstOrDefault(w => w.IsFocused);
        var screens = _displays.Select(d => d.ToWindowSpace(d.Bounds, OperatingSystem.IsWindows())).ToArray();
        var owners = new Dictionary<PixelRect, string>();
        for (int i = 0; i < _bars.Length && i < _barDisplays.Length; i++)
        {
            int screen = _barDisplays[i];
            _fullscreenOwners.TryGetValue(_displays[screen].Bounds, out var previous);
            var owner = visible.FirstOrDefault(w =>
                OwnsDisplay(w, screen, screens, focused, previous) && !IsAppHidden(w.Pid));
            if (owner != null) owners[_displays[screen].Bounds] = owner.Id.Value;
            _bars[i].SetFullscreenSuppressed(owner != null);
        }
        // A lost core shows every bar, but the claims must survive until the link is back.
        if (!vm.IsDisconnected) _fullscreenOwners = owners;
    }

    private bool OwnsDisplay(TaskItemViewModel window, int screen, PalRect[] screens,
        TaskItemViewModel? focused, string? previousOwner)
    {
        if (window.IsFullscreen && FullscreenHasOwnSpace)
            return TaskbarPlacement.DisplayFor(window.Bounds, screens) == screen &&
                TaskbarPlacement.FillsFullscreenSpace(window.Bounds, screens[screen]);
        if (!TaskbarPlacement.CoversDisplay(window.Bounds, screens[screen])) return false;
        // A borderless game claims the display while focused. Working on another display leaves it
        // covered, so the claim lasts until focus moves to a different window on this display.
        return window == focused || (window.Id.Value == previousOwner &&
            (focused == null || TaskbarPlacement.DisplayFor(focused.Bounds, screens) != screen));
    }

    // Only the primary owns a native monitor. Route its gesture to the display with the focused window.
    private void RouteStart(PalRect[] displays)
    {
        if (_disposed || _primary.Content is not TaskbarView { DataContext: TaskbarViewModel vm }) return;
        var focused = vm.Model.Windows.FirstOrDefault(w => w.IsFocused && !w.IsClosing);
        int target = focused == null ? 0 : TaskbarPlacement.DisplayFor(focused.Bounds, displays);
        if (target >= _bars.Length) target = 0;
        if (_bars[target] is { IsVisible: true, IsFullscreenSuppressed: false, Content: TaskbarView view }) view.ToggleStartMenu(fromKeyboard: true);
    }

    public IReadOnlyList<TaskbarReservation> Reservations() =>
        Volatile.Read(ref _bars).Select(b => b.Reservation()).OfType<TaskbarReservation>().ToArray();

    private void Remove(TaskbarDisplay display)
    {
        if (!_secondary.Remove(display, out var bar)) return;
        bar.WorkAreaChanged -= OnWorkArea;
        var view = bar.Content as TaskbarView;
        bar.Close();
        view?.Release();
        (view?.DataContext as TaskbarViewModel)?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        _fullscreenTimer.Stop();
        _fullscreenTimer.Tick -= OnFullscreenTick;
        _primary.Screens.Changed -= OnScreensChanged;
        _primary.Closed -= OnClosed;
        _primary.WorkAreaChanged -= OnWorkArea;
        Volatile.Write(ref _bars, []);
        foreach (var display in _secondary.Keys.ToArray()) Remove(display);
        if (_primary.Content is TaskbarView view) view.Release();
    }
}
