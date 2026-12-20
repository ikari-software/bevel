using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Bevel.Core;

namespace Bevel.Taskbar;

/// <summary>One keyboard selection survives counter refreshes and bursts of notices. A terminal
/// item can be dismissed. Only a still-live operation can be raised.</summary>
internal sealed class ActivityView : StackPanel, IDisposable
{
    private readonly TaskbarViewModel _bar;
    private readonly ActivityCenter _center;
    private readonly Button _quiet = new(), _focus = new(), _clear = new() { Content = "Clear history" };
    private readonly Button _show = new() { Content = "Show operation" }, _dismiss = new() { Content = "Dismiss" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ListBox _list = new() { Height = 208 };
    private readonly TextBlock _none = new() { Text = "No recent activity." };
    private bool _busy, _closed;
    internal event Action? Activated;
    private sealed record Choice(FileActivityId? Operation, Guid? Notice);
    private Choice? Selected => (_list.SelectedItem as ListBoxItem)?.Tag as Choice;

    internal ActivityView(TaskbarViewModel bar)
    {
        _bar = bar;
        _center = bar.Model.Activity;
        Spacing = 7;
        Margin = new Thickness(4);
        Width = 342;
        Children.Add(new TextBlock { Text = "Bevel activity", FontWeight = FontWeight.Bold });
        Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _quiet, _focus } });
        Children.Add(_status);
        Children.Add(_none);
        Children.Add(_list);
        Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { _show, _dismiss, _clear } });
        AutomationProperties.SetName(_list, "Operations and recent Bevel notifications");
        _quiet.Click += async (_, _) =>
        {
            _quiet.IsEnabled = false;
            if (!await _bar.SetQuietAsync(!_center.Quiet)) _status.Text = "Couldn’t save quiet mode.";
            _quiet.IsEnabled = true;
        };
        _focus.Click += (_, _) => _center.SetFocus(_center.FocusUntil == null ? TimeSpan.FromMinutes(25) : null);
        _clear.Click += (_, _) => _center.Dismiss();
        _list.SelectionChanged += (_, _) => UpdateActions();
        _list.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && Selected?.Operation != null)
            {
                e.Handled = true;
                await ShowSelectedAsync();
            }
            else if (e.Key == Key.Delete && Selected?.Notice is { } notice)
            {
                e.Handled = true;
                _center.Dismiss(notice);
            }
        };
        _show.Click += async (_, _) => await ShowSelectedAsync();
        _dismiss.Click += (_, _) => { if (Selected?.Notice is { } notice) _center.Dismiss(notice); };
        _center.Changed += Refresh;
        Refresh();
    }

    public void FocusFirst()
    {
        if (_list.IsVisible && _list.SelectedItem is ListBoxItem row)
        {
            _list.ScrollIntoView(row);
            _list.UpdateLayout();
            row.Focus(NavigationMethod.Tab);
        }
        else _quiet.Focus(NavigationMethod.Tab);
    }

    private async Task ShowSelectedAsync()
    {
        if (_busy || Selected?.Operation is not { } key) return;
        _busy = true;
        var shown = await _center.ShowAsync(key);
        _busy = false;
        if (_closed) return;
        if (shown) Activated?.Invoke();
        else _status.Text = "This operation is no longer available.";
    }

    private void UpdateActions()
    {
        _show.IsVisible = Selected?.Operation != null;
        _dismiss.IsVisible = Selected?.Notice != null;
        _clear.IsEnabled = _center.History.Count != 0;
    }

    private void Refresh()
    {
        if (_closed) return;
        _quiet.Content = _center.Quiet ? "Turn quiet mode off" : "Turn quiet mode on";
        _focus.Content = _center.FocusUntil != null ? "End focus" : "Focus for 25 min";
        _status.Text = _center.FocusUntil is { } until
            ? $"Focusing until {until.ToLocalTime():t}. Previews and flashing are paused."
            : _center.Quiet ? "Quiet mode is on. Previews and flashing are paused." :
                "File operations and updates from this session.";
        var selected = Selected;
        var oldIndex = _list.SelectedIndex;
        var focused = _list.IsKeyboardFocusWithin;
        var rows = new List<(Choice Key, string Text)>();
        foreach (var item in _center.Running)
            rows.Add((new(item.Id, null), item.Kind + " · " +
                (item.Percent is { } pct ? $"{pct}%" : item.State == FileActivityState.Preparing ? "Preparing…" : "Running…")));
        foreach (var n in _center.History)
            rows.Add((new(null, n.Id), $"{n.When.ToLocalTime():t}  " + (n.Problem ? "Attention · " : "") + n.Message));
        _none.IsVisible = rows.Count == 0;
        _list.IsVisible = rows.Count > 0;
        var keys = _list.Items.Cast<ListBoxItem>().Select(row => (Choice)row.Tag!);
        if (!keys.SequenceEqual(rows.Select(r => r.Key)))
        {
            _list.Items.Clear();
            foreach (var row in rows)
                _list.Items.Add(new ListBoxItem { Tag = row.Key, Content = new TextBlock { TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 294 } });
            var index = rows.FindIndex(r => r.Key == selected);
            if (rows.Count > 0) _list.SelectedIndex = index >= 0 ? index : Math.Clamp(oldIndex, 0, rows.Count - 1);
            if (focused)
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (!_closed && TopLevel.GetTopLevel(this) != null) FocusFirst();
                }, Avalonia.Threading.DispatcherPriority.Input);
        }
        for (int i = 0; i < rows.Count; i++)
        {
            var row = (ListBoxItem)_list.Items[i]!;
            ((TextBlock)row.Content!).Text = rows[i].Text;
            AutomationProperties.SetName(row, rows[i].Text);
        }
        UpdateActions();
    }

    public void Dispose()
    {
        _closed = true;
        _center.Changed -= Refresh;
    }
}
