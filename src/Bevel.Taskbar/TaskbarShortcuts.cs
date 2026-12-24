using Avalonia.Input;

namespace Bevel.Taskbar;

internal enum BarAction { Windows, Tray, Find, Desktop, Run, Settings, Activity, Calendar, Numbers }

/// <summary>Local gestures only. Keep the system modifier, editing keys, number slots and
/// keyboard navigation available to the OS, text fields and assistive technology.</summary>
internal sealed class TaskbarShortcuts
{
    internal static readonly (BarAction Action, string Name, KeyGesture Gesture)[] Defaults =
    [
        (BarAction.Windows, "Focus windows", new(Key.F6)),
        (BarAction.Tray, "Focus notification area", new(Key.F6, KeyModifiers.Shift)),
        (BarAction.Find, "Find or arrange windows", new(Key.F, KeyModifiers.Control)),
        (BarAction.Desktop, "Show or restore desktop", new(Key.D, KeyModifiers.Control)),
        (BarAction.Run, "Run…", new(Key.R, KeyModifiers.Control)),
        (BarAction.Settings, "Quick settings", new(Key.I, KeyModifiers.Control)),
        (BarAction.Activity, "Activity and quiet mode", new(Key.M, KeyModifiers.Control)),
        (BarAction.Calendar, "Calendar", new(Key.T, KeyModifiers.Control)),
        (BarAction.Numbers, "Show pin numbers", new(Key.P, KeyModifiers.Control))
    ];

    /// <summary>Held with an arrow to move a pin or cycle a group. macOS keeps Ctrl with an arrow for
    /// Mission Control and Spaces.</summary>
    internal static readonly (KeyModifiers Keys, string Name) Move = MoveFor(OperatingSystem.IsMacOS());
    internal static (KeyModifiers Keys, string Name) MoveFor(bool mac) =>
        mac ? (KeyModifiers.Alt, "Option") : (KeyModifiers.Control, "Ctrl");

    private Dictionary<BarAction, KeyGesture> _actions = Defaults.ToDictionary(d => d.Action, d => d.Gesture);
    internal KeyGesture this[BarAction action] => _actions[action];

    internal TaskbarShortcuts(string[]? saved = null)
    {
        if (saved == null || saved.Length == 0) return;
        var proposed = new Dictionary<BarAction, KeyGesture>(_actions);
        var seen = new HashSet<BarAction>();
        foreach (var value in saved)
        {
            if (value is not { Length: > 0 and <= 80 }) return;
            var parts = value.Split('=');
            if (parts.Length != 3 || !Enum.TryParse<BarAction>(parts[0], out var action) ||
                !Enum.IsDefined(action) || !seen.Add(action) || !Enum.TryParse<Key>(parts[1], out var key) ||
                !Enum.TryParse<KeyModifiers>(parts[2], out var mods) || !Supported(key, mods)) return;
            proposed[action] = new(key, mods);
        }
        if (proposed.Values.DistinctBy(k => (k.Key, k.KeyModifiers)).Count() == proposed.Count) _actions = proposed;
    }

    private static bool Supported(Key key, KeyModifiers mods)
    {
        if ((mods & ~(KeyModifiers.Control | KeyModifiers.Shift)) != 0) return false;
        if (key is >= Key.F1 and <= Key.F12 and not (Key.F4 or Key.F10)) return true;
        return mods.HasFlag(KeyModifiers.Control) && key is >= Key.A and <= Key.Z and not
            (Key.A or Key.C or Key.V or Key.X or Key.Z or Key.Y or Key.Q or Key.W);
    }

    internal BarAction? Match(Key key, KeyModifiers mods)
    {
        foreach (var (action, gesture) in _actions)
            if (key == gesture.Key && mods == gesture.KeyModifiers) return action;
        return null;
    }

    internal string? TryAssign(BarAction action, Key key, KeyModifiers mods)
    {
        if (!Supported(key, mods)) return "That shortcut is reserved. Try a function key or Ctrl with a letter.";
        if (Match(key, mods) is { } taken && taken != action)
            return "Already assigned to " + Defaults.First(d => d.Action == taken).Name + ".";
        _actions[action] = new(key, mods);
        return null;
    }

    internal string[] Save() => Defaults.Where(d => this[d.Action].Key != d.Gesture.Key ||
        this[d.Action].KeyModifiers != d.Gesture.KeyModifiers)
        .Select(d => $"{d.Action}={this[d.Action].Key}={this[d.Action].KeyModifiers}").ToArray();
}
