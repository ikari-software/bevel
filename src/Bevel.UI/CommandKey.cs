using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;

namespace Bevel.UI;

/// <summary>The key that goes with a letter for a command: Cmd on macOS, Ctrl elsewhere. On macOS
/// Ctrl keeps working too.</summary>
public static class CommandKey
{
    public static bool IsDown(KeyModifiers modifiers) => IsDown(modifiers, OperatingSystem.IsMacOS());

    internal static bool IsDown(KeyModifiers modifiers, bool mac) =>
        modifiers.HasFlag(KeyModifiers.Control) || (mac && modifiers.HasFlag(KeyModifiers.Meta));

    /// <summary>A shortcut written for Ctrl, as this platform has it.</summary>
    public static KeyGesture Gesture(KeyGesture gesture) => Gesture(gesture, OperatingSystem.IsMacOS());

    internal static KeyGesture Gesture(KeyGesture gesture, bool mac) => (gesture.Key, gesture.KeyModifiers) switch
    {
        _ when !mac => gesture,
        (Key.F4, KeyModifiers.Alt) => new(Key.W, KeyModifiers.Meta),
        (Key.Delete, KeyModifiers.None) => new(Key.Back, KeyModifiers.Meta),
        var (key, mods) when mods.HasFlag(KeyModifiers.Control) => new(key, mods & ~KeyModifiers.Control | KeyModifiers.Meta),
        _ => gesture,
    };

    /// <summary>Text that mentions a Ctrl shortcut, as this platform has it.</summary>
    public static string Text(string text) => Text(text, OperatingSystem.IsMacOS());

    internal static string Text(string text, bool mac) => mac ? text.Replace("Ctrl+", "⌘", StringComparison.Ordinal) : text;

    /// <summary>Fixes the shortcuts shown by the menu items and tooltips in <paramref name="root"/>.</summary>
    public static void Localize(Control root) => Localize(root, OperatingSystem.IsMacOS());

    internal static void Localize(Control root, bool mac)
    {
        if (!mac) return;
        foreach (var control in root.GetLogicalDescendants().OfType<Control>())
        {
            if (control is MenuItem { InputGesture: { } gesture } item) item.InputGesture = Gesture(gesture, mac);
            if (ToolTip.GetTip(control) is string tip) ToolTip.SetTip(control, Text(tip, mac));
        }
    }
}
