using Bevel.Pal.Abstractions;

namespace Bevel.FileManager.FileOperations;

/// <summary>Creates shortcuts to files and folders, under names that are free in the destination.</summary>
internal static class ShortcutCreator
{
    public static Task CreateAsync(IFileOpener opener, IReadOnlyList<string> targets, string folder) => Task.Run(async () =>
    {
        foreach (var target in targets)
            await opener.CreateShortcutAsync(target, FreePath(folder, target, opener.ShortcutExtension));
    });

    /// <summary>"report.pdf - Shortcut.lnk", or "report - Shortcut.pdf" for a symlink, whose own name has to
    /// tell which program opens it.</summary>
    internal static string FreePath(string folder, string target, string shortcutExtension)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(target));
        if (name.Length == 0) name = target.TrimEnd('/', '\\', ':');   // a drive
        if (name.Length == 0) name = "Computer";                       // "/"
        var extension = shortcutExtension;
        if (extension.Length == 0 && !Directory.Exists(target))
        {
            extension = Path.GetExtension(name);
            name = Path.GetFileNameWithoutExtension(name);
        }

        var path = Path.Combine(folder, $"{name} - Shortcut{extension}");
        for (var n = 2; File.Exists(path) || Directory.Exists(path); n++)
            path = Path.Combine(folder, $"{name} - Shortcut ({n}){extension}");
        return path;
    }
}
