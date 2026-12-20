using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;

namespace Bevel.Taskbar;

public partial class TaskbarView
{
    private bool _wheelCycle, _anchored;
    private sealed record PinDrag(IPointer Pointer, Point Start, string Key);
    private PinDrag? _pinDrag;

    private void ApplyNavigation(BevelSettings settings)
    {
        ApplyShortcuts(settings.TaskbarShortcuts);
        WindowOverviewButton.IsVisible = settings.TaskbarShowOverview;
        _wheelCycle = settings.TaskbarWheelCycle;
        _anchored = settings.TaskbarAnchorPins;
        if (_locked || !_anchored) CancelPinDrag();
        _vm?.SetAnchorPins(_anchored);
    }

    private void WirePinInput()
    {
        WindowButtonArea.AddHandler(PointerWheelChangedEvent, OnTaskWheel, RoutingStrategies.Tunnel);
        WindowButtonArea.AddHandler(PointerPressedEvent, OnPinPress, RoutingStrategies.Tunnel);
        WindowButtonArea.AddHandler(PointerMovedEvent, OnPinMove, RoutingStrategies.Tunnel);
        WindowButtonArea.AddHandler(PointerReleasedEvent, OnPinRelease, RoutingStrategies.Tunnel);
        WindowButtonArea.PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer.Captured != WindowButtonArea) _pinDrag = null;
        };
        DetachedFromVisualTree += (_, _) => CancelPinDrag();
    }

    private static TaskButton? TaskButtonAt(object? source) =>
        source is Visual v ? v.FindAncestorOfType<TaskButton>(includeSelf: true) : null;

    private void OnPinPress(object? sender, PointerPressedEventArgs e)
    {
        _pinDrag = null;
        if (_locked || !_anchored || _vm == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var key = _vm.PinKeyForItem(TaskButtonAt(e.Source)?.DataContext);
        if (key != null && _vm.IsAppPinned(key)) _pinDrag = new(e.Pointer, e.GetPosition(this), key);
    }

    private void OnPinMove(object? sender, PointerEventArgs e)
    {
        if (_pinDrag is not { } drag || e.Pointer != drag.Pointer || _locked) return;
        if (e.Pointer.Captured != WindowButtonArea && ((Vector)(drag.Start - e.GetPosition(this))).Length >= 6)
        {
            // Moving capture cancels the normal button press. A file drag never comes through here.
            e.Pointer.Capture(WindowButtonArea);
            WindowButtonArea.Cursor = new Cursor(StandardCursorType.SizeAll);
        }
    }

    private void CancelPinDrag()
    {
        var pointer = _pinDrag?.Pointer;
        _pinDrag = null;
        WindowButtonArea.Cursor = null;
        if (pointer?.Captured == WindowButtonArea) pointer.Capture(null);
    }

    private void OnPinRelease(object? sender, PointerReleasedEventArgs e)
    {
        if (_pinDrag is not { } drag || drag.Pointer != e.Pointer) return;
        bool moving = e.Pointer.Captured == WindowButtonArea;
        CancelPinDrag();
        if (!moving) return;
        e.Handled = true;
        if (_locked || !_anchored || _vm == null) return;
        foreach (var target in PinButtons())
        {
            var p = e.GetPosition(target);
            if (!new Rect(target.Bounds.Size).Contains(p)) continue;
            if (_vm.PinKeyForItem(target.DataContext) is not { } neighbor) return;
            bool after = IsVertical ? p.Y > target.Bounds.Height / 2 : p.X > target.Bounds.Width / 2;
            if (!IsVertical && FlowDirection == Avalonia.Media.FlowDirection.RightToLeft) after = !after;
            _ = EditPinAsync(drag.Key, () => _vm.MovePinAsync(drag.Key, neighbor, after));
            return;
        }
    }

    private IEnumerable<TaskButton> PinButtons() =>
        WindowButtonArea.GetRealizedContainers().Select(FindTaskButton).OfType<TaskButton>();

    private TaskButton? PinButton(string key) =>
        PinButtons().FirstOrDefault(b => _vm?.PinKeyForItem(b.DataContext) == key);

    private void ShiftPin(string key, int delta)
    {
        if (!_locked && _vm != null) _ = EditPinAsync(key, () => _vm.ShiftPinAsync(key, delta));
    }

    private async Task EditPinAsync(string key, Func<Task> edit)
    {
        try
        {
            await edit();
            Dispatcher.UIThread.Post(() =>
            {
                if (_keyboardActive && PinButton(key) is { } button) Reach(button);
            }, DispatcherPriority.Loaded);
        }
        catch (Exception ex) { TaskbarLog.Swallowed("Move pinned app", ex); }
    }

    private bool ActivatePin(int index, KeyModifiers modifiers)
    {
        if (_vm is not { IsDisconnected: false } vm || index >= vm.PinnedApps.Count ||
            modifiers is not (KeyModifiers.None or KeyModifiers.Control or KeyModifiers.Shift)) return false;
        string key = vm.PinnedApps[index];
        if (PinButton(key) is not { } button) return false;
        Reach(button);
        if (modifiers == KeyModifiers.Control) ShowTaskMenu(button);
        else if (modifiers == KeyModifiers.Shift)
        {
            EndKeyboard(activating: true);
            _ = LaunchAgainAsync(vm, key);
        }
        else if (modifiers != KeyModifiers.None) return false;
        else if (button.DataContext is TaskGroupViewModel group) CycleGroup(group, 1);
        else if (button.DataContext is TaskItemViewModel item)
        {
            EndKeyboard(activating: true);
            item.ActivateCommand.Execute(null);
        }
        return true;
    }

    private static async Task LaunchAgainAsync(TaskbarViewModel vm, string key)
    {
        try { await vm.Model.LaunchPinnedAppAsync(key); }
        catch (Exception ex) { TaskbarLog.Swallowed("Open another app instance", ex); }
    }

    private void OnTaskWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!_wheelCycle || e.KeyModifiers != KeyModifiers.None || e.Delta.Y == 0) return;
        if (TaskButtonAt(e.Source)?.DataContext is TaskGroupViewModel group)
            e.Handled = CycleGroup(group, e.Delta.Y < 0 ? 1 : -1);
    }

    private bool CycleGroup(TaskGroupViewModel group, int direction)
    {
        if (_vm is not { IsDisconnected: false } vm || !vm.Items.Contains(group)) return false;
        var items = group.Windows.Where(w => !w.IsClosing && !w.IsAppPresence).ToArray();
        if (items.Length == 0) return false;
        int focused = Array.FindIndex(items, w => w.IsFocused);
        if (focused == -1 && direction < 0) focused = 0;
        EndKeyboard(activating: true);
        _ = items[(focused + direction + items.Length) % items.Length].SelectWindowAsync();
        return true;
    }
}
