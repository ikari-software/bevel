using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar;

/// <summary>Poll only while shown. A change targets the device the user actually saw. The display
/// always comes from a readback and remains usable without an audio or tray provider.</summary>
internal sealed class QuickSettingsView : ScrollViewer, IDisposable
{
    private readonly TaskbarViewModel _bar;
    private readonly CancellationTokenSource _life = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly Button _refresh = new() { Content = "Refresh" };
    private readonly Button _less = new() { Content = "−5" };
    private readonly Button _more = new() { Content = "+5" };
    private readonly Button _mute = new();
    private readonly StackPanel _icons = new() { Spacing = 3 };
    private readonly StackPanel _tray = new() { Spacing = 6 };
    private readonly TextBlock _error = Label();
    private readonly TextBlock _sound = Label(), _network = Label(), _power = Label(), _input = Label();
    private bool _busy, _closed;
    internal SystemStatus Status { get; private set; } = new();
    internal bool CanAdjust => _less.IsVisible;
    internal bool CanMute => _mute.IsVisible;
    internal bool ShowsTrayIcons => _tray.IsVisible;
    internal string? Error => _error.Text;

    public QuickSettingsView(TaskbarViewModel bar)
    {
        _bar = bar;
        Width = 328;
        MaxHeight = 462;
        _refresh.Click += async (_, _) => { await RefreshAsync(); ReloadTray(); };
        _less.Click += async (_, _) => await AdjustAsync(-5);
        _more.Click += async (_, _) => await AdjustAsync(5);
        _mute.Click += async (_, _) => await ToggleMuteAsync();
        AutomationProperties.SetName(_less, "Decrease volume by five percent");
        AutomationProperties.SetName(_more, "Increase volume by five percent");
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { _less, _more, _mute } };
        Content = new StackPanel
        {
            Margin = new Thickness(4), Spacing = 6, Children =
            {
                Row(_refresh, Heading("Quick settings")),
                _error,
                Section("Sound", _sound, "sound", "Sound"), commands,
                Section("Network", _network, "network-status", "Network"),
                Section("Power", _power, "powersleep", "Battery"),
                Section("Input", _input, "typing", "Keyboard"),
                _tray,
            }
        };
        _tray.Children.Add(Heading("Tray icons"));
        _tray.Children.Add(_icons);
        _timer.Tick += OnTick;
        Display();
        ReloadTray();
    }

    public void Start()
    {
        if (_bar.SystemControls == null) return;
        _timer.Start();
        _ = RefreshAsync();
    }

    public void FocusFirst() => _refresh.Focus();

    private async void OnTick(object? sender, EventArgs e) => await RefreshAsync();

    private static TextBlock Label() => new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private static TextBlock Heading(string title) => new() { Text = title, FontWeight = FontWeight.Bold,
        VerticalAlignment = VerticalAlignment.Center };
    private static DockPanel Row(Control action, Control label)
    {
        DockPanel.SetDock(action, Dock.Right);
        action.Margin = new Thickness(6, 0, 0, 0);
        return new DockPanel { Children = { action, label } };
    }

    private Control Section(string title, TextBlock detail, string windows, string mac)
    {
        var open = new Button { Content = "Settings…",
            IsVisible = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() };
        AutomationProperties.SetName(open, "Open " + title + " settings");
        open.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } top) return;
            try
            {
                var uri = OperatingSystem.IsMacOS()
                    ? "x-apple.systempreferences:com.apple." + mac + "-Settings.extension"
                    : "ms-settings:" + windows;
                if (await top.Launcher.LaunchUriAsync(new Uri(uri))) return;
            }
            catch (Exception) { }
            Message("Open " + title + (OperatingSystem.IsMacOS() ? " in System Settings." : " in Windows Settings."));
        };
        return Row(open, new StackPanel { Children = { Heading(title), detail } });
    }

    internal Task RefreshAsync() => ReadOrChangeAsync(null, null);
    internal Task AdjustAsync(int delta) => Status.Output is { CanAdjust: true, Volume: { } v }
        ? ReadOrChangeAsync(Math.Clamp(v + delta, 0, 100), null) : Task.CompletedTask;
    internal Task ToggleMuteAsync() => Status.Output is { CanMute: true, Muted: { } muted }
        ? ReadOrChangeAsync(null, !muted) : Task.CompletedTask;

    private async Task ReadOrChangeAsync(int? volume, bool? mute)
    {
        if (_busy || _closed || _bar.SystemControls is not { } controls) return;
        _busy = true;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var token = limit.Token;
            var expected = Status.Output?.DeviceKey;
            if (expected != null && (volume != null || mute != null))
            {
                var actual = await controls.SetOutputAsync(expected, volume, mute, token).WaitAsync(token);
                if (_closed) return;
                if (actual != null && actual.DeviceKey == expected)
                {
                    Status = Status with { Output = actual };
                    Message(volume != null && actual.Volume != volume || mute != null && actual.Muted != mute
                        ? "The device returned a different value." : null);
                    return;
                }
                Message("The output changed or the control is unavailable.");
            }
            else Message(null);

            var read = await controls.ReadAsync(token).WaitAsync(token);
            if (!_closed) Status = read;
        }
        catch (Exception)
        {
            if (_closed) return;
            Status = volume != null || mute != null ? Status with { Output = null } : new();
            Message("Couldn’t verify the device. Refresh or open Settings.");
        }
        finally
        {
            _busy = false;
            if (!_closed) Display();
        }
    }

    private void Message(string? text)
    {
        _error.Text = text;
        _error.IsVisible = !string.IsNullOrEmpty(text);
    }

    private void Display()
    {
        const string unknown = "Unavailable";
        var audio = Status.Output;
        _sound.Text = (audio?.Label ?? unknown) + (audio?.Volume is { } level ? $" · {level}%" : "")
                      + (audio?.Muted == true ? " · Muted" : "");
        _network.Text = Status.NetworkAvailable switch { true => "Network available", false => "Offline", _ => unknown };
        _power.Text = Status.Power ?? unknown;
        _input.Text = Status.Input ?? unknown;
        _less.IsVisible = _more.IsVisible = audio is { CanAdjust: true, Volume: not null };
        _mute.IsVisible = audio is { CanMute: true, Muted: not null };
        _mute.Content = audio?.Muted == true ? "Unmute" : "Mute";
        _error.IsVisible = !string.IsNullOrEmpty(_error.Text);
    }

    private void ReloadTray()
    {
        _icons.Children.Clear();
        var seen = new HashSet<string>();
        foreach (var item in _bar.Tray.Items)
        {
            if (item.Owner != null && !seen.Add(item.Owner)) continue;
            var label = item.OwnerName ?? item.Owner ?? item.Tooltip;
            AddRule(item, item.Owner, string.IsNullOrWhiteSpace(label) ? "Tray item" : label, _bar.Tray.Mode(item));
        }
        foreach (var (owner, rule) in _bar.Tray.Rules)
            if (seen.Add(owner)) AddRule(null, owner, owner + " (offline)", rule);
        // Where Bevel mirrors no icons (Windows keeps its own notification area) there is nothing to choose.
        _tray.IsVisible = _bar.Tray.MirrorsIcons || _icons.Children.Count != 0;
        var note = Label();
        note.Text = _icons.Children.Count == 0 ? "There are no menu bar icons to show."
            : "Priority icons get space first. A temporary choice lasts until the icon disappears.";
        _icons.Children.Add(note);
    }

    private void AddRule(TrayItemViewModel? item, string? owner, string title, TrayVisibility initial)
    {
        var label = Label();
        label.Text = title + (owner == null ? " (temporary)" : "");
        var select = new ComboBox { ItemsSource = Enum.GetValues<TrayVisibility>(), SelectedItem = initial, Width = 124 };
        AutomationProperties.SetName(select, title + " visibility");
        select.SelectionChanged += async (_, _) =>
        {
            if (_closed || select.SelectedItem is not TrayVisibility next || next == initial) return;
            select.IsEnabled = false;
            bool saved = false;
            try { saved = await _bar.SetTrayModeAsync(item, owner, next); }
            catch (Exception) { }
            if (_closed) return;
            if (saved) initial = next;
            else
            {
                select.SelectedItem = initial;
                Message("Couldn’t change this icon. Refresh and try again.");
            }
            select.IsEnabled = true;
        };
        _icons.Children.Add(Row(select, label));
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _life.Cancel();
        _life.Dispose();
    }
}
