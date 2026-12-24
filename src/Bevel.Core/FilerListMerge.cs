namespace Bevel.Core;

/// <summary>Several Filers can edit the same list from the same starting copy. The core combines each
/// edit with what the others saved in the meantime, so the last one to save does not undo the rest.</summary>
internal static class FilerListMerge
{
    /// <summary>In a patch, this prefix and a key carry the list the edit started from.</summary>
    public const string BasePrefix = "$base:";

    /// <summary>The settings keys this applies to, each with how to combine its lists.</summary>
    public static readonly IReadOnlyDictionary<string, Func<string[], string[], string[], string[]>> ByKey =
        new Dictionary<string, Func<string[], string[], string[], string[]>>
        {
            ["filerFavorites"] = (before, after, current) => Merge(before, after, current, e => e),
            ["filerHistory"] = (before, after, current) =>
                Merge(before, after, current, e => e).OrderBy(VisitTime).TakeLast(FilerHistory.DefaultCap).ToArray(),
            // "ViewMode|SortColumn|A or D|path": one entry for each folder.
            ["filerFolderViews"] = (before, after, current) =>
                Merge(before, after, current, e => e.Split('|', 4)[^1]).TakeLast(FolderViewStates.DefaultCap).ToArray(),
        };

    internal static string[] Merge(string[] before, string[] after, string[] current, Func<string, string> identity)
    {
        if (current.SequenceEqual(before)) return after;
        var old = ById(before);
        var theirs = ById(current);
        var mine = ById(after);
        var result = new List<string>();
        foreach (var (id, entry) in mine)
            if (!old.TryGetValue(id, out var was) || was != entry) result.Add(entry);   // added or changed here
            else if (theirs.TryGetValue(id, out var other)) result.Add(other);          // else theirs, unless they removed it
        foreach (var (id, entry) in theirs)
            if (!mine.ContainsKey(id) && (!old.TryGetValue(id, out var was) || was != entry)) result.Add(entry);
        return result.ToArray();

        // Later entries win. The order is that of the list.
        OrderedDictionary<string, string> ById(string[] list)
        {
            var map = new OrderedDictionary<string, string>();
            foreach (var entry in list) map[identity(entry)] = entry;
            return map;
        }
    }

    private static long VisitTime(string entry) => long.TryParse(entry.Split('|')[0], out var ms) ? ms : 0;
}
