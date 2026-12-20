using Bevel.Core;
using Bevel.Core.Vfs;
using ActionRow = Bevel.Taskbar.TaskButtonMenu.TaskMenuAction;

namespace Bevel.Taskbar;

/// <summary>Bevel's own Filer jump list. Only typed folder destinations ever reach openFolder.
/// A removed folder stays removable from Favorites. No directory probes during menu layout.</summary>
internal static class FilerDestinations
{
    internal static IReadOnlyList<ActionRow> Actions(ISettingsService? store, Action<VfsPath> open)
    {
        var result = new List<ActionRow> { new("New _Window", () => open(VfsPath.Home)) };
        if (store == null) return result;
        var settings = store.Current;
        var favorites = settings.FilerFavorites
            .Select(s => VfsPath.TryParse(s, out var path) ? path : default)
            .Where(Eligible).Distinct().Take(12).ToArray();
        foreach (var path in favorites)
        {
            AddFolder(path, "_Favorites");
            result.Add(new(Caption(path), () => Save(s =>
                s.FilerFavorites = FilerFavorites.Remove(s.FilerFavorites, path.ToString())),
                "Remove from Favorites", path.Value));
        }
        if (settings.TaskbarRecentFolders && settings.FilerRememberHistory)
        {
            foreach (var path in FilerHistory.Parse(settings.FilerHistory.TakeLast(FilerHistory.DefaultCap))
                .Select(v => v.Path).Where(Eligible).Distinct().Except(favorites).Take(8))
            {
                AddFolder(path, "_Recent folders");
                result.Add(new(Caption(path), () => Save(s =>
                    s.FilerFavorites = FilerFavorites.Add(s.FilerFavorites, path.ToString())),
                    "Pin to Favorites", path.Value));
            }
        }
        bool show = settings.TaskbarRecentFolders, record = settings.FilerRememberHistory;
        if (record)
            result.Add(new(show ? "Hide recent folders on taskbar" : "Show recent folders on taskbar",
                () => Save(s => s.TaskbarRecentFolders = !show), "Filer _history"));
        result.Add(new(record ? "Stop recording Filer history" : "Record Filer history",
            () => Save(s => s.FilerRememberHistory = !record), "Filer _history"));
        if (settings.FilerHistory.Length > 0)
            result.Add(new("Clear Filer history", () => Save(s => s.FilerHistory = []), "Filer _history"));
        return result;

        void Save(Action<BevelSettings> change) => _ = SaveAsync(store, change);
        void AddFolder(VfsPath path, string group) => result.Add(new(Caption(path), () => _ = OpenAsync(path, open),
            group, path.Value));
    }

    private static string Caption(VfsPath path)
    {
        string name = path.FileName.Length == 0 ? path.Value : path.FileName;
        if (name.Length > 52) name = name[..49] + "…";
        return name.Replace("_", "__", StringComparison.Ordinal);
    }

    internal static bool Eligible(VfsPath path) =>
        path.Scheme == "file" && path.Value.Length <= 4096 && Path.IsPathFullyQualified(path.Value) &&
        !path.Value.StartsWith("//", StringComparison.Ordinal) && !path.Value.Any(char.IsControl);

    internal static async Task OpenAsync(VfsPath path, Action<VfsPath> open)
    {
        if (!Eligible(path)) return;
        try
        {
            // Never block the taskbar on a sleeping disk or a disconnected volume.
            if (await Task.Run(() => Directory.Exists(path.Value)).WaitAsync(TimeSpan.FromSeconds(2)))
                open(path);
        }
        catch (Exception ex) { TaskbarLog.Swallowed("Open Filer destination", ex); }
    }

    private static async Task SaveAsync(ISettingsService store, Action<BevelSettings> change)
    {
        try { await store.UpdateAsync(change); }
        catch (Exception ex) { TaskbarLog.Swallowed("Update Filer destinations", ex); }
    }
}
