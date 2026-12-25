using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Bevel.UI;

/// <summary>
/// Moves and resizes a window by the title bar and frame that Bevel draws. Windows and macOS do that
/// themselves; on Linux an app must ask the window manager. Without this the system would have to draw its
/// own title bar above Bevel's.
/// </summary>
internal static class LinuxWindowFrame
{
    private const double Grip = 5;

    private static readonly AttachedProperty<PointerPressedEventArgs?> PressProperty =
        AvaloniaProperty.RegisterAttached<Window, Window, PointerPressedEventArgs?>("BevelFramePress");

    private static readonly AttachedProperty<StandardCursorType?> ShapeProperty =
        AvaloniaProperty.RegisterAttached<Window, Window, StandardCursorType?>("BevelFrameCursor");

    public static void Attach(Window window)
    {
        window.SystemDecorations = SystemDecorations.None;
        window.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        window.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
    }

    private static void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        var window = (Window)sender!;
        if (!e.GetCurrentPoint(window).Properties.IsLeftButtonPressed || Caption(window) is not { } caption) return;

        if (EdgeUnder(window, e) is { } edge)
            window.BeginResizeDrag(edge, e);
        else if (new Rect(caption.Bounds.Size).Contains(e.GetPosition(caption))
                 && (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is null)
        {
            if (e.ClickCount == 1) window.SetValue(PressProperty, e);   // moves once the pointer does, so a double click stays possible
            else if (window.CanResize)
                window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
        else return;
        e.Handled = true;
    }

    private static void OnMoved(object? sender, PointerEventArgs e)
    {
        var window = (Window)sender!;
        if (window.GetValue(PressProperty) is { } press)
        {
            var moved = e.GetPosition(window) - press.GetPosition(window);
            var held = e.GetCurrentPoint(window).Properties.IsLeftButtonPressed;
            if (held && Math.Abs(moved.X) < 4 && Math.Abs(moved.Y) < 4) return;
            window.SetValue(PressProperty, null);
            if (held) window.BeginMoveDrag(press);
            return;
        }
        var edge = EdgeUnder(window, e);
        if (edge is not null && Caption(window) is null) edge = null;
        var shape = edge switch
        {
            WindowEdge.North or WindowEdge.South => StandardCursorType.SizeNorthSouth,
            WindowEdge.West or WindowEdge.East => StandardCursorType.SizeWestEast,
            WindowEdge.NorthWest => StandardCursorType.TopLeftCorner,
            WindowEdge.NorthEast => StandardCursorType.TopRightCorner,
            WindowEdge.SouthWest => StandardCursorType.BottomLeftCorner,
            WindowEdge.SouthEast => StandardCursorType.BottomRightCorner,
            _ => (StandardCursorType?)null,
        };
        if (window.GetValue(ShapeProperty) == shape) return;
        window.SetValue(ShapeProperty, shape);
        window.Cursor = shape is { } s ? new Cursor(s) : null;
    }

    private static WindowEdge? EdgeUnder(Window window, PointerEventArgs e)
        => window.CanResize && window.WindowState == WindowState.Normal ? EdgeAt(e.GetPosition(window), window.Bounds.Size) : null;

    internal static WindowEdge? EdgeAt(Point p, Size size)
    {
        bool left = p.X < Grip, right = p.X >= size.Width - Grip, top = p.Y < Grip, bottom = p.Y >= size.Height - Grip;
        return (left, right, top, bottom) switch
        {
            (true, _, true, _) => WindowEdge.NorthWest,
            (_, true, true, _) => WindowEdge.NorthEast,
            (true, _, _, true) => WindowEdge.SouthWest,
            (_, true, _, true) => WindowEdge.SouthEast,
            (true, _, _, _) => WindowEdge.West,
            (_, true, _, _) => WindowEdge.East,
            (_, _, true, _) => WindowEdge.North,
            (_, _, _, true) => WindowEdge.South,
            _ => null,
        };
    }

    /// <summary>The title bar that the theme draws. The taskbar has none: it stays where it is.</summary>
    private static Visual? Caption(Window window)
        => window.GetVisualDescendants().FirstOrDefault(v => v.GetType().Name == "AutoAttachTitleBar" && v.IsEffectivelyVisible);
}
