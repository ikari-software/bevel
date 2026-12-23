namespace Bevel.Pal.Windows;

/// <summary>
/// The working directory for something the user launches. It is never left unset: the app would inherit
/// Bevel's own, and a running program locks its working directory, so an app left open could stop an
/// update from replacing the install folder.
/// </summary>
internal static class LaunchDirectory
{
    /// <summary>The kinds of file the Start menu folders hold: links, web and game links, ClickOnce apps.</summary>
    internal static readonly string[] ShortcutExtensions = { ".lnk", ".url", ".appref-ms" };

    internal static bool IsShortcut(string path) =>
        ShortcutExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>The folder holding <paramref name="target"/>, as Explorer does, or else the user's home.
    /// A shortcut gets home: its own "Start in" still wins, and the Start menu folder is no place to run.</summary>
    public static string For(string target)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(target) || IsShortcut(target))
            return home;
        var folder = Directory.Exists(target) ? target : Path.GetDirectoryName(target);
        return Directory.Exists(folder) ? folder : home;
    }
}
