using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace Bevel.FileManager.Components;

internal static class ClickGesture
{
    /// <summary>Runs <paramref name="onClick"/> when the left button goes down and up inside
    /// <paramref name="target"/>. Moving off before letting go cancels, as with a button.</summary>
    public static void Attach(Control target, Action onClick)
    {
        var pressed = false;
        target.PointerPressed += (_, e) => pressed = e.GetCurrentPoint(target).Properties.IsLeftButtonPressed;
        target.PointerReleased += (_, e) =>
        {
            var click = pressed && e.InitialPressMouseButton == MouseButton.Left
                && new Rect(target.Bounds.Size).Contains(e.GetPosition(target));
            pressed = false;
            if (click) onClick();
        };
    }
}
