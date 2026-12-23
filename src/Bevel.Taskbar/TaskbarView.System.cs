using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;

namespace Bevel.Taskbar;

public partial class TaskbarView
{
    private TaskbarFlyout? _quickSettings;
    partial void RegisterSystemTools(TaskbarLayoutHost host)
    {
        host.RegisterLocal(TaskbarComponentTypes.Status, _ =>
        {
            var button = ToolButton("System", _vm?.Tray.MirrorsIcons == true ? "Quick settings and tray icons" : "Quick settings");
            button.Click += OnQuickSettings;
            return button;
        });
        RegisterActivity(host);
    }
    partial void RegisterActivity(TaskbarLayoutHost host);

    private void OnQuickSettings(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem) Dispatcher.UIThread.Post(() => ShowQuickSettings(TrayArea));
        else ShowQuickSettings(sender as Control ?? TrayArea);
    }

    internal void ShowQuickSettings(Control anchor)
    {
        if (_vm == null || TopLevel.GetTopLevel(anchor) == null) return;
        if (_quickSettings != null) { _quickSettings.Hide(); return; }
        var view = new QuickSettingsView(_vm);
        var popup = new TaskbarFlyout(view, view.FocusFirst);
        _quickSettings = popup;
        popup.Closed += () => { view.Dispose(); _quickSettings = null; };
        view.Start();
        popup.Show(anchor, _keyboardActive);
    }
}
