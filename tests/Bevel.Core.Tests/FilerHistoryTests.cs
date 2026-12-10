using Bevel.Core;
using Bevel.Core.Vfs;
using Xunit;

namespace Bevel.Core.Tests;

public sealed class FilerHistoryTests
{
    private static readonly VfsPath A = new("file", "/a");
    private static readonly VfsPath B = new("file", "/b");

    [Fact]
    public void Add_is_chronological_and_collapses_an_immediate_repeat()
    {
        var t = new DateTimeOffset(2026, 11, 18, 10, 0, 0, TimeSpan.Zero);
        var log = FilerHistory.Add(Array.Empty<string>(), A, t);
        log = FilerHistory.Add(log, A, t.AddMinutes(1));       // reload of the same folder
        log = FilerHistory.Add(log, B, t.AddMinutes(2));
        log = FilerHistory.Add(log, A, t.AddMinutes(3));         // left and came back: a new visit

        var visits = FilerHistory.Parse(log);
        Assert.Equal(new[] { A, B, A }, visits.Select(v => v.Path));
        Assert.Equal(t, visits[2].When);                        // original time kept for the collapsed entry
    }

    [Fact]
    public void Add_caps_the_log_and_drops_the_oldest()
    {
        var t = new DateTimeOffset(2026, 11, 18, 10, 0, 0, TimeSpan.Zero);
        var log = Array.Empty<string>();
        for (var i = 0; i < 10; i++)
            log = FilerHistory.Add(log, new VfsPath("file", $"/f{i}"), t.AddMinutes(i), cap: 5);

        Assert.Equal(5, log.Length);
        Assert.Equal(new[] { "/f5", "/f6", "/f7", "/f8", "/f9" },
            FilerHistory.Parse(log).Reverse().Select(v => v.Path.Value));
    }

    [Fact]
    public void Parse_skips_malformed_entries_and_keeps_paths_containing_a_bar()
    {
        var path = new VfsPath("file", "/tmp/a|b");
        var log = new[]
        {
            "not-a-timestamp|vfs://file//x",
            "no-bar",
            "123|garbage",
            FilerHistory.Entry(path, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)),
        };

        var visit = Assert.Single(FilerHistory.Parse(log));
        Assert.Equal(path, visit.Path);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), visit.When);
    }

    [Fact]
    public void GroupByDay_is_newest_day_first_and_preserves_visit_order()
    {
        var day1 = new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero);
        var day2 = new DateTimeOffset(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);
        var visits = new[]
        {
            new FilerVisit(day2.AddHours(2), B),
            new FilerVisit(day2, A),
            new FilerVisit(day1.AddHours(3), A),
        };

        var groups = FilerHistory.GroupByDay(visits);
        Assert.Equal(2, groups.Count);
        Assert.Equal(day2.LocalDateTime.Date, groups[0].Day.ToDateTime(TimeOnly.MinValue));
        Assert.Equal(new[] { B, A }, groups[0].Visits.Select(v => v.Path));
        Assert.Equal(new[] { A }, groups[1].Visits.Select(v => v.Path));
    }
}
