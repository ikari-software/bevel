using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Bevel.Taskbar;

public partial class TaskbarView
{
    private TaskbarFlyout? _overview;
    private Control StartAnchor => StartButton.IsEffectivelyVisible ? StartButton : RootGrid;
    private TaskbarShortcuts _shortcuts = new();
    private bool _showNumbers;

    private void ApplyShortcuts(string[] saved)
    {
        _shortcuts = new(saved);
        MenuWindows.InputGesture = _shortcuts[BarAction.Windows];
        MenuTray.InputGesture = _shortcuts[BarAction.Tray];
        MenuOverview.InputGesture = _shortcuts[BarAction.Find];
        MenuDesktop.InputGesture = _shortcuts[BarAction.Desktop];
        MenuQuick.InputGesture = _shortcuts[BarAction.Settings];
        MenuActivities.InputGesture = _shortcuts[BarAction.Activity];
        ToolTip.SetTip(WindowOverviewButton, $"Find a window ({_shortcuts[BarAction.Find]} on the taskbar)");
    }

    private void ShowNumbers(bool show)
    {
        _showNumbers = show;
        var hints = new Dictionary<TaskButton, string>();
        if (show && _vm != null)
            for (int i = 0; i < Math.Min(10, _vm.PinnedApps.Count); i++)
                if (PinButton(_vm.PinnedApps[i]) is { } button) hints[button] = ((i + 1) % 10).ToString();
        foreach (var button in PinButtons()) button.SlotNumber = hints.GetValueOrDefault(button);
    }

    private bool ExecuteShortcut(BarAction action)
    {
        switch (action)
        {
            case BarAction.Find: ShowWindowOverview(StartAnchor); return true;
            case BarAction.Settings: ShowQuickSettings(TrayArea); return true;
            case BarAction.Activity: ShowActivity(TrayArea); return true;
            case BarAction.Calendar:
                if (!Clock.IsEffectivelyVisible || TopLevel.GetTopLevel(Clock) == null) return false;
                Clock.ToggleCalendar(true);
                return true;
            case BarAction.Numbers: ShowNumbers(!_showNumbers); return true;
            case BarAction.Desktop:
                if (_vm is not { IsDisconnected: false } vm || !vm.ShowDesktopCommand.CanExecute(null)) return false;
                EndKeyboard(activating: true);
                vm.ShowDesktopCommand.Execute(null);
                return true;
            case BarAction.Run:
                EndKeyboard(activating: true);
                new RunDialog().Show();
                return true;
            default: return false;
        }
    }

    private void OnPickerActivating()
    {
        _window?.CancelKeyFocusHandback();
        EndKeyboard(activating: true);
    }

    private void OnRecallLayout(object? sender, RoutedEventArgs e)
    {
        if (_vm?.Layouts.CanReverse != true) return;
        OnPickerActivating();
        _vm.Layouts.RecallCommand.Execute(null);
    }

    private void OnWindowOverview(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem)
            Dispatcher.UIThread.Post(() => ShowWindowOverview(StartAnchor));
        else ShowWindowOverview(sender as Button ?? StartAnchor);
    }

    internal void ShowWindowOverview(Control anchor)
    {
        if (_vm == null || TopLevel.GetTopLevel(anchor) == null) return;
        if (_overview != null) { _overview.Hide(); return; }
        var picker = new WindowPicker();
        var flyout = new TaskbarFlyout(picker, picker.FocusSearch);
        _overview = flyout;
        picker.Start(_vm, null, flyout.Hide, OnPickerActivating, ShowTaskMenu);
        flyout.Closed += () => { picker.Stop(); _overview = null; };
        flyout.Show(anchor, _keyboardActive);
    }

    private bool _keyboardActive;
    private void OnFocusWindows(object? sender, RoutedEventArgs e) =>
        Dispatcher.UIThread.Post(() => BeginKeyboard(), DispatcherPriority.Input);
    private void OnFocusTray(object? sender, RoutedEventArgs e) =>
        Dispatcher.UIThread.Post(() => BeginKeyboard(true), DispatcherPriority.Input);

    private void OnBarStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskbarViewModel.IsDisconnected) && _vm?.IsDisconnected == true)
        {
            EndKeyboard();
            FileDragReveal.CancelPending();
            _previewCache.Clear();
            _openTaskMenu?.Hide();
        }
    }

    private static bool CanReach(Control control) =>
        control.Focusable && control.IsEffectivelyVisible && control.IsEffectivelyEnabled;

    private List<Control[]> KeyboardZones()
    {
        var buttons = WindowButtonArea.GetRealizedContainers().Select(FindTaskButton)
            .OfType<Control>().Where(CanReach).ToArray();
        Control[] overflow = [OverflowList, ScrollUpBtn, ScrollDownBtn];
        Control[] tools = [ActivityAlert, WindowOverviewButton,
            .. ComponentRegionHost.GetVisualDescendants().OfType<Button>(), MoreTools];
        var tray = TrayContents.GetVisualDescendants().OfType<Control>()
            .Where(c => c is TrayIconCell or Button or ClockWidget).Where(CanReach).ToArray();
        Control[][] zones = [CanReach(StartButton) ? [StartButton] : [], buttons,
            overflow.Where(CanReach).ToArray(), tools.Where(CanReach).ToArray(), tray];
        return zones.Where(zone => zone.Length > 0).ToList();
    }

    private static void Reach(Control target)
    {
        target.Focus(NavigationMethod.Tab);
        target.BringIntoView();
    }

    internal void BeginKeyboard(bool notificationArea = false)
    {
        if (TopLevel.GetTopLevel(this) == null) return;
        if (!_keyboardActive)
        {
            EnterMenuScope();
            _keyboardActive = true;
        }
        _lostFocus = false;
        _startMenu?.Close();
        var zones = KeyboardZones();
        if (zones.Count == 0) { EndKeyboard(); return; }
        var selection = notificationArea ? zones[^1] : zones.FirstOrDefault(z => z[0] is TaskButton) ?? zones[0];
        Reach(selection.FirstOrDefault(x => x.DataContext is TaskItemViewModel { IsFocused: true }
            or TaskGroupViewModel { IsFocused: true }) ?? selection[0]);
    }

    internal void EndKeyboard(bool activating = false)
    {
        if (!_keyboardActive) return;
        _keyboardActive = false;
        if (_showNumbers) ShowNumbers(false);
        if (activating) _window?.CancelKeyFocusHandback();
        ExitMenuScope();
    }

    private bool _lostFocus;

    private void WatchFocus(TaskbarWindow window)
    {
        window.Activated += (_, _) => _lostFocus = false;
        window.Deactivated += (_, _) =>
        {
            _lostFocus = true;
            QueueEndIfFocusLost();
        };
    }

    /// <summary>Clicking another app ends keyboard mode. Posted, because one of the bar's own flyouts may
    /// be what took the focus, and it gives the focus back when it closes.</summary>
    private void QueueEndIfFocusLost()
    {
        if (!_keyboardActive || !_lostFocus) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_lostFocus && _menuScopeDepth <= 1) EndKeyboard(activating: true);
        }, DispatcherPriority.Background);
    }

    // Only the explicit session owns traversal. Start search and nested flyouts retain their keys.
    private bool HandleBarKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) FileDragReveal.CancelPending();
        if (e.Key == Key.Escape && _pinDrag != null) { CancelPinDrag(); return true; }
        var action = _shortcuts.Match(e.Key, e.KeyModifiers);
        if ((!_keyboardActive || _startMenu?.IsOpen == true) && action is BarAction.Windows or BarAction.Tray)
        {
            BeginKeyboard(action == BarAction.Tray);
            return true;
        }
        if (!_keyboardActive || _menuScopeDepth > 1 || _startMenu?.IsOpen == true) return false;
        if (e.Key == Key.Escape) { EndKeyboard(); return true; }
        if (action is { } shortcut && shortcut is not (BarAction.Windows or BarAction.Tray))
            return ExecuteShortcut(shortcut);
        var zones = KeyboardZones();
        if (zones.Count == 0) { EndKeyboard(); return false; }
        int zone = zones.FindIndex(z => z.Any(c => c.IsKeyboardFocusWithin));
        if (zone < 0) zone = 0;
        var controls = zones[zone];
        int index = Math.Max(0, Array.FindIndex(controls, c => c.IsKeyboardFocusWithin));
        var target = controls[index];
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (e.Key is >= Key.D0 and <= Key.D9)
            return ActivatePin(((int)e.Key - (int)Key.D0 + 9) % 10, e.KeyModifiers);
        if (target is TaskButton && e.KeyModifiers == TaskbarShortcuts.Move.Keys)
        {
            if (e.Key is Key.Left or Key.Right && !_locked &&
                _vm?.PinKeyForItem(target.DataContext) is { } key && _vm.IsAppPinned(key))
            {
                ShiftPin(key, e.Key == Key.Left ? -1 : 1);
                return true;
            }
            if (target.DataContext is TaskGroupViewModel group && e.Key is Key.Up or Key.Down)
                return CycleGroup(group, e.Key == Key.Up ? -1 : 1);
        }
        if (action is BarAction.Windows or BarAction.Tray || e.Key == Key.Tab)
        {
            bool back = action == BarAction.Tray || e.Key == Key.Tab && shift;
            Reach(zones[(zone + (back ? -1 : 1) + zones.Count) % zones.Count][0]);
            return true;
        }
        if (e.Key is Key.Apps || e.Key == Key.F10 && shift)
        {
            if (target is TaskButton) ShowTaskMenu(target);
            else if (target is TrayIconCell { DataContext: TrayItemViewModel tray } && _vm != null)
                _ = _vm.Tray.Forward(tray.Id, Bevel.Pal.Abstractions.TrayButton.Right, default);
            else if (target.ContextFlyout is { } menu) menu.ShowAt(target);
            else return false;
            return true;
        }
        if (e.Key is Key.Enter or Key.Space && target is TaskButton { DataContext: TaskItemViewModel task })
        {
            EndKeyboard(activating: true);
            task.ActivateCommand.Execute(null);
            return true;
        }

        int right = FlowDirection == Avalonia.Media.FlowDirection.RightToLeft ? -1 : 1;
        int next = e.Key switch
        {
            Key.Up => index - 1, Key.Down => index + 1,
            Key.Left => index - right, Key.Right => index + right,
            Key.Home => 0, Key.End => controls.Length - 1, _ => int.MinValue
        };
        if (next == int.MinValue) return false;
        Reach(controls[(next + controls.Length) % controls.Length]);
        return true;
    }
}
