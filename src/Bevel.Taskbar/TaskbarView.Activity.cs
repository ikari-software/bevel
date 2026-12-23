using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;

namespace Bevel.Taskbar;

public partial class TaskbarView
{
    private TaskbarFlyout? _activities;
    private Button? _activityButton;

    partial void RegisterActivity(TaskbarLayoutHost host)
    {
        host.RegisterLocal(TaskbarComponentTypes.Activity, _ =>
        {
            var button = ToolButton("Activity", "Activity and quiet mode");
            button.Click += OnActivities;
            button.AttachedToVisualTree += (_, _) => { _activityButton = button; OnActivity(); };
            button.DetachedFromVisualTree += (_, _) =>
            {
                if (_activityButton != button) return;
                _activityButton = null;
                OnActivity();
            };
            return button;
        });
    }

    private void OnActivity()
    {
        if (_vm?.Model.Activity is not { } center) return;
        bool reading = _activities != null;
        if (reading && center.Unread > 0) { center.MarkRead(); return; }
        var preview = center.Preview;
        var text = preview?.Message ?? (center.Unread > 0 ? $"Activity ({center.Unread})" :
            center.FocusUntil != null ? "Focus" : center.Quiet ? "Quiet" : "Activity");
        var description = preview?.Message ?? text + " · Activity and quiet mode";
        // When the permanent tool is off, keep failures and unread items reachable from the bar.
        ActivityAlert.IsVisible = _activityButton == null && (reading || preview != null || center.Unread > 0);
        ActivityAlert.MaxWidth = IsVertical ? 74 : 125;
        ActivityText.Text = text;
        ToolTip.SetTip(ActivityAlert, description);
        AutomationProperties.SetName(ActivityAlert, description);
        if (_activityButton != null)
        {
            _activityButton.Content = center.Unread > 0 ? $"Activity ({center.Unread})" : text;
            ToolTip.SetTip(_activityButton, description);
            AutomationProperties.SetName(_activityButton, description);
        }
    }

    private void OnActivities(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem) Dispatcher.UIThread.Post(() => ShowActivity(TrayArea));
        else ShowActivity(sender as Control ?? TrayArea);
    }

    internal void ShowActivity(Control anchor)
    {
        if (_vm == null || TopLevel.GetTopLevel(anchor) == null) return;
        if (_activities != null) { _activities.Hide(); return; }
        var view = new ActivityView(_vm);
        var popup = new TaskbarFlyout(view, view.FocusFirst);
        _activities = popup;
        view.Activated += () =>
        {
            OnPickerActivating();
            popup.Hide();
        };
        popup.Closed += () =>
        {
            view.Dispose();
            _activities = null;
            OnActivity();
        };
        _vm.Model.Activity.MarkRead();
        popup.Show(anchor, _keyboardActive);
    }
}
