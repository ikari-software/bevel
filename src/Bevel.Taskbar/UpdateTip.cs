using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Bevel.Taskbar;

/// <summary>The update offer is useful even when its label fits. Native pointer tips on the
/// whole row (and Start button) also open on keyboard navigation.</summary>
internal static class UpdateTip
{
    internal static void Set(Control target, string? version, PlacementMode placement = PlacementMode.BottomEdgeAlignedLeft,
        bool needsAdministrator = false)
    {
        target.GotFocus -= ShowOnKeyboardFocus;
        target.LostFocus -= Hide;
        ToolTip.SetIsOpen(target, false);
        var tip = version is null ? null : $"Restart to update Bevel from v{BevelVersion.Display} to v{version}"
            + (needsAdministrator ? ". Windows will ask for an administrator." : "");
        ToolTip.SetTip(target, tip);
        AutomationProperties.SetHelpText(target, tip);
        if (tip is null) return;
        ToolTip.SetPlacement(target, placement);
        ToolTip.SetShowDelay(target, 350);
        target.GotFocus += ShowOnKeyboardFocus;
        target.LostFocus += Hide;
    }

    private static void ShowOnKeyboardFocus(object? sender, GotFocusEventArgs e)
    {
        if (sender is Control target && e.NavigationMethod is NavigationMethod.Directional or NavigationMethod.Tab)
            ToolTip.SetIsOpen(target, true);
    }

    private static void Hide(object? sender, RoutedEventArgs e)
    {
        if (sender is Control target) ToolTip.SetIsOpen(target, false);
    }
}
