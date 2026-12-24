using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Bevel.Core;

namespace Bevel.Taskbar;

public partial class OnboardingWindow
{
    private TaskbarViewModel? _pinBar;
    private string[] _pins = [];
    private bool _changingPins;

    private static string AppTitle(ProgramItemViewModel app) =>
        app.DisplayName + (app.HasSubLabel ? " · " + app.SubLabel : "");

    private void WirePinEditor()
    {
        PinPrograms.SelectionChanged += (_, _) => UpdatePinButtons();
        PinsList.SelectionChanged += (_, _) => UpdatePinButtons();
        AddPin.Click += async (_, _) => await ChangePin(add: true);
        Unpin.Click += async (_, _) => await ChangePin();
        PinEarlier.Click += async (_, _) => await ChangePin(direction: -1);
        PinLater.Click += async (_, _) => await ChangePin(direction: 1);
        MoveWithKeys(PinsList, delta => ChangePin(direction: delta));
    }

    // Tunnel: the list itself takes Option with an arrow as a plain arrow.
    private static void MoveWithKeys(ListBox list, Func<int, Task> move) => list.AddHandler(KeyDownEvent, async (_, e) =>
    {
        if (e.KeyModifiers != TaskbarShortcuts.Move.Keys || e.Key is not (Key.Up or Key.Down)) return;
        e.Handled = true;
        await move(e.Key == Key.Up ? -1 : 1);
    }, RoutingStrategies.Tunnel);

    private void RefreshPinList(string? select = null)
    {
        if (_pinBar == null || _catalog == null) return;
        int previous = PinsList.SelectedIndex;
        select ??= _pins.ElementAtOrDefault(previous);
        var settings = _settings.Current;
        _pins = TaskbarLaunchKeys.Read(settings);
        if (!_syncingArrangement)
        {
            _syncingArrangement = true;
            try { AnchorPinsCheck.IsChecked = settings.TaskbarAnchorPins; }
            finally { _syncingArrangement = false; }
        }
        PinsList.ItemsSource = _pins.Select((key, index) =>
        {
            var name = _catalog.ResolveCatalog(key) is { } app ? AppTitle(app) : _catalog.LauncherTitle(key);
            return index < 10 ? $"{(index + 1) % 10}   {name}" : $"     {name}";
        }).ToArray();
        int match = Array.IndexOf(_pins, select);
        PinsList.SelectedIndex = match >= 0 ? match : Math.Clamp(previous, -1, _pins.Length - 1);
        UpdatePinButtons();
    }

    private void UpdatePinButtons()
    {
        if (_pinBar == null) return;
        int index = PinsList.SelectedIndex;
        bool unlocked = !_settings.Current.TaskbarLocked;
        bool full = _pins.Length >= TaskbarPins.MaxCount;
        AddPin.IsEnabled = !_changingPins && !full &&
            _programs.ElementAtOrDefault(PinPrograms.SelectedIndex) is { } app &&
            !_pins.Contains(_pinBar.KeyForProgram(app));
        Unpin.IsEnabled = !_changingPins && index >= 0;
        PinEarlier.IsEnabled = unlocked && !_changingPins && index > 0;
        PinLater.IsEnabled = unlocked && !_changingPins && index >= 0 && index < _pins.Length - 1;
        PinHint.Text = full ? "Unpin an app to make room." : unlocked ?
            $"Use {TaskbarShortcuts.Move.Name} with Up or Down to move a pin." : "Unlock the taskbar to move pins.";
    }

    private async Task ChangePin(bool add = false, int direction = 0)
    {
        if (_changingPins || _pinBar is not { } bar) return;
        var index = PinsList.SelectedIndex;
        var app = _programs.ElementAtOrDefault(PinPrograms.SelectedIndex);
        string? key = add && app != null ? bar.KeyForProgram(app) : _pins.ElementAtOrDefault(index);
        if (key == null || add && app == null) return;
        _changingPins = true;
        UpdatePinButtons();
        try
        {
            if (direction == 0)
                await bar.SetPinnedAsync(key, add, EditPropertiesAsync);
            else if (!_settings.Current.TaskbarLocked && _pins.ElementAtOrDefault(index + direction) is { } neighbor)
                await bar.MovePinAsync(key, neighbor, direction > 0, EditPropertiesAsync);
            ApplyLive?.Invoke(_settings.Current);
            SaveStatus.Text = "";
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed("Change pinned apps", ex);
            SaveStatus.Text = "Could not save pins. Try again.";
        }
        finally
        {
            _changingPins = false;
            RefreshPinList(key);
        }
    }
}
