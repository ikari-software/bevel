using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Bevel.FileManager.Components;

/// <summary>One folder in the Favorites or History bar. Click, Enter or Space opens it, the arrow keys move
/// between rows, Delete removes it and the menu key opens its context menu.</summary>
internal sealed class BarRow : DockPanel
{
    private readonly Action _open;
    private readonly Action _remove;

    public BarRow(string name, string fullPath, Action open, Action remove)
    {
        _open = open;
        _remove = remove;
        Margin = new Avalonia.Thickness(2, 1);
        Background = Brushes.Transparent;
        Focusable = true;
        FocusRing.Attach(this);
        AutomationProperties.SetName(this, name);
        AutomationProperties.SetHelpText(this, fullPath);
        ToolTip.SetTip(this, fullPath);
        ClickGesture.Attach(this, open);
    }

    /// <summary>A panel for rows: Tab enters and leaves it in one step.</summary>
    public static StackPanel CreateList(string name)
    {
        var list = new StackPanel { Spacing = 1, Margin = new Avalonia.Thickness(2) };
        KeyboardNavigation.SetTabNavigation(list, KeyboardNavigationMode.Once);
        AutomationProperties.SetName(list, name);
        AutomationProperties.SetControlTypeOverride(list, AutomationControlType.List);
        return list;
    }

    /// <summary>Empties <paramref name="list"/> and fills it again. The row for the same folder, or else the one in
    /// the same place, keeps the keyboard focus.</summary>
    public static void Rebuild(Panel list, Action fill)
    {
        var rows = list.Children.OfType<BarRow>().ToList();
        var focused = rows.FindIndex(r => r.IsFocused);
        list.Children.Clear();
        fill();
        if (focused < 0) return;
        var path = AutomationProperties.GetHelpText(rows[focused]);
        rows = list.Children.OfType<BarRow>().ToList();
        var next = rows.Find(r => AutomationProperties.GetHelpText(r) == path)
            ?? rows.ElementAtOrDefault(Math.Min(focused, rows.Count - 1));
        next?.Focus(NavigationMethod.Directional);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Source != this) return;   // an inline rename box has its own keys
        switch (e.Key)
        {
            case Key.Enter or Key.Space when e.KeyModifiers == KeyModifiers.None:
                _open();
                break;
            case Key.Delete:
            case Key.Back when OperatingSystem.IsMacOS() && e.KeyModifiers == KeyModifiers.Meta:
                _remove();
                break;
            case Key.Up or Key.Down or Key.Home or Key.End when e.KeyModifiers == KeyModifiers.None:
                MoveFocus(e.Key);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void MoveFocus(Key key)
    {
        if (Parent is not Panel panel) return;
        var rows = panel.Children.OfType<BarRow>().ToList();
        var at = rows.IndexOf(this);
        var next = key switch { Key.Up => at - 1, Key.Down => at + 1, Key.Home => 0, _ => rows.Count - 1 };
        rows[Math.Clamp(next, 0, rows.Count - 1)].Focus(NavigationMethod.Directional);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(BarRow owner) : ControlAutomationPeer(owner), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
        public void Invoke() => owner._open();
    }
}
