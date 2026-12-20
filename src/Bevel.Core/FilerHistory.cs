using Bevel.Core.Vfs;

namespace Bevel.Core;

/// <summary>Filer visit log math (bevel-o6cc, History bar). Pure string[] operations over the
/// persisted <see cref="BevelSettings.FilerHistory"/>. Each entry is
/// <c>"&lt;unix-milliseconds&gt;|&lt;VfsPath.ToString()&gt;"</c> — the timestamp comes first so a
/// path containing '|' still parses. The list is append-ordered and capped, so the settings blob
/// stays bounded (500 entries ≈ 60 KB worst case).</summary>
public static class FilerHistory
{
    public const int DefaultCap = 500;

    /// <summary>Append a visit, collapsing an immediate repeat of the same path (a reload or a
    /// settings fan-out must not duplicate it) and dropping the oldest entries past
    /// <paramref name="cap"/>. Malformed existing entries are preserved verbatim; only
    /// <see cref="Parse"/> decides whether they mean anything.</summary>
    public static string[] Add(string[] current, VfsPath path, DateTimeOffset when, int cap = DefaultCap)
    {
        var entry = Entry(path, when);
        var list = new List<string>(current);
        // Collapse an immediate re-landing on the same folder (F5, a refresh, a settings fan-out):
        // compare the path suffix, not the timestamp, and keep the original visit time.
        if (list.Count > 0 && list[^1].EndsWith("|" + path, StringComparison.Ordinal)) return current;
        list.Add(entry);
        if (list.Count > cap) list.RemoveRange(0, list.Count - cap);
        return list.ToArray();
    }

    public static string Entry(VfsPath path, DateTimeOffset when)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{when.ToUnixTimeMilliseconds()}|{path}");

    /// <summary>Parse the stored log, newest first. Malformed lines are skipped, never thrown on.</summary>
    public static IReadOnlyList<FilerVisit> Parse(IEnumerable<string> entries)
    {
        var visits = new List<FilerVisit>();
        foreach (var entry in entries)
        {
            var bar = entry.IndexOf('|');
            if (bar <= 0) continue;
            if (!long.TryParse(entry[..bar], System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var ms)) continue;
            if (ms < DateTimeOffset.MinValue.ToUnixTimeMilliseconds() ||
                ms > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) continue;
            if (!VfsPath.TryParse(entry[(bar + 1)..], out var path)) continue;
            visits.Add(new FilerVisit(DateTimeOffset.FromUnixTimeMilliseconds(ms), path));
        }
        visits.Reverse();
        return visits;
    }

    /// <summary>Group newest-first visits by LOCAL calendar day, newest day first. A History bar
    /// reads "Today/Yesterday/<date>"; the grouping itself is pure so it can be tested.</summary>
    public static IReadOnlyList<(DateOnly Day, IReadOnlyList<FilerVisit> Visits)> GroupByDay(
        IEnumerable<FilerVisit> newestFirst)
    {
        var days = new List<(DateOnly, IReadOnlyList<FilerVisit>)>();
        foreach (var group in newestFirst.GroupBy(v => DateOnly.FromDateTime(v.When.LocalDateTime)))
            days.Add((group.Key, group.ToList()));
        return days;
    }
}

/// <summary>One parsed entry of <see cref="FilerHistory"/>.</summary>
public readonly record struct FilerVisit(DateTimeOffset When, VfsPath Path);
