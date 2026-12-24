using Xunit;

namespace Bevel.Core.Tests;

/// <summary>
/// SQLite-backed SettingsService (bevel-gww.5): proves the store is shared across independent
/// SettingsService instances on the SAME DB (i.e. across "processes"), that every write bumps a
/// monotonic <c>version</c>, that external writes are DETECTABLE via <see cref="SettingsService.ReloadIfChangedAsync"/>,
/// that concurrent readers/writers don't hit "database is locked" (WAL + busy timeout), and that a
/// legacy settings.json is imported once. Each test gets a throwaway temp dir (its own settings.db).
///
/// <para>Under core-owns-settings (bevel-6nve) the DB now has a SINGLE writer (the shell core), so the
/// cross-process compare-and-swap merge (beads y7r4/ha3x) is dissolved. The delta-merge that survives —
/// and that peers rely on through the core — is the SINGLE-WRITER one: an <c>UpdateAsync</c> delta merges
/// onto the current in-memory state without dropping other explicit keys (asserted below). The WAL /
/// busy-timeout robustness test is kept as a lower-level guard on the storage layer.</para>
/// </summary>
public sealed class SettingsServiceSqliteTests : IDisposable
{
    private readonly string _dir;

    public SettingsServiceSqliteTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"bevel-settings-db-{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task Settings_round_trip_across_instances_on_the_same_db()
    {
        using (var writer = new SettingsService(_dir))
        {
            await writer.LoadAsync();
            await writer.UpdateAsync(s =>
            {
                s.ThemeId = ThemeIds.Blue2001;
                s.ShowHiddenFiles = true;
                s.TaskbarRows = 3;
                s.WorkAreaStrategy = WorkAreaStrategy.None;
            });
            await writer.UpdateThemeOverridesAsync(ThemeIds.Blue2001, o => o.CrispBevels = true);
        }

        // A brand-new instance (a stand-in for a different process) reads it all back identically.
        using var reader = new SettingsService(_dir);
        await reader.LoadAsync();

        Assert.Equal(ThemeIds.Blue2001, reader.Current.ThemeId);
        Assert.True(reader.Current.ShowHiddenFiles);
        Assert.Equal(3, reader.Current.TaskbarRows);
        Assert.Equal(WorkAreaStrategy.None, reader.Current.WorkAreaStrategy);
        Assert.True(reader.ThemeOverridesFor(ThemeIds.Blue2001).CrispBevels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // Windows cannot rename it then
    public async Task Corrupt_blob_is_recovered_from_the_export_instead_of_crashing(bool heldOpen)
    {
        // A torn write or a hand-edited settings.db must NOT throw JsonException out of LoadAsync
        // (called via GetResult() before the UI starts) and hard-crash every process at boot
        // (ce-review).
        using (var writer = new SettingsService(_dir))
        {
            await writer.LoadAsync();
            await writer.UpdateAsync(s => s.TaskbarRows = 4);   // creates the row
        }

        // Corrupt the single JSON blob directly.
        await using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={System.IO.Path.Combine(_dir, "settings.db")};Pooling=False");
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE settings SET json = '{ this is not valid json ' WHERE id = 1;";
            await cmd.ExecuteNonQueryAsync();
        }
        if (!heldOpen) await conn.CloseAsync();

        using var reader = new SettingsService(_dir);
        await reader.LoadAsync();   // must not throw
        Assert.Equal(4, reader.Current.TaskbarRows);
        if (!heldOpen) Assert.Single(Directory.GetFiles(_dir, "settings.db.damaged-*"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Damaged_database_is_kept_aside_and_replaced(bool goodExport)
    {
        using (var writer = new SettingsService(_dir))
        {
            await writer.LoadAsync();
            await writer.UpdateAsync(s => s.TaskbarRows = 4);
        }
        var db = Path.Combine(_dir, "settings.db");
        var damaged = "this is not a database, but it is the user's file"u8.ToArray();
        File.WriteAllBytes(db, damaged);
        if (!goodExport) File.WriteAllText(Path.Combine(_dir, "settings.json"), "{ torn");
        // A peer that is still running has seen version 7 and would ignore anything lower.
        Assert.True(new SettingsSnapshotCache(_dir).TryWrite(7, "{}"));

        using var service = new SettingsService(_dir);
        await service.LoadAsync();
        Assert.Equal(goodExport ? 4 : new BevelSettings().TaskbarRows, service.Current.TaskbarRows);
        Assert.Equal(8, service.Version);
        await service.UpdateAsync(s => s.TaskbarOpacity = 70);

        Assert.Equal(damaged, File.ReadAllBytes(Assert.Single(Directory.GetFiles(_dir, "settings.db.damaged-*"))));
        using var again = new SettingsService(_dir);
        await again.LoadAsync();
        Assert.Equal(70, again.Current.TaskbarOpacity);
    }

    [Fact]
    public async Task A_change_that_could_not_be_saved_does_not_return_with_the_next_one()
    {
        using var service = new SettingsService(_dir);
        await service.LoadAsync();
        await using (var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_dir, "settings.db")};Pooling=False"))
        {
            await other.OpenAsync();
            var cmd = other.CreateCommand();
            cmd.CommandText = "BEGIN IMMEDIATE;";   // as a backup tool would
            await cmd.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
                service.ApplyPatchJsonAsync("""{"taskbarRows":3,"theme:blue2001":{"CrispBevels":true},"later":1}"""));
        }

        Assert.Equal(1, service.Current.TaskbarRows);
        await service.UpdateAsync(s => s.TaskbarOpacity = 70);
        Assert.Equal(1, service.Current.TaskbarRows);
        Assert.Null(service.ThemeOverridesFor(ThemeIds.Blue2001).CrispBevels);
        Assert.DoesNotContain("later", service.SnapshotJson());
    }

    [Fact]
    public async Task A_snapshot_during_a_save_sees_the_last_saved_state_and_does_not_undo_the_change()
    {
        using var service = new SettingsService(_dir);
        await service.LoadAsync();
        var before = service.Snapshot;
        await service.UpdateAsync(s =>
        {
            s.TaskbarRows = 3;
            Assert.Equal(before, service.Snapshot);
        });
        Assert.Contains("taskbarRows", service.Snapshot.Json);
        Assert.Equal(before.Version + 1, service.Snapshot.Version);
    }

    [Fact]
    public async Task Filers_that_start_from_the_same_copy_keep_each_others_entries()
    {
        using var core = new SettingsService(_dir);
        await core.LoadAsync();
        await core.UpdateAsync(s =>
        {
            s.FilerHistory = ["100|file:///old"];
            s.FilerFavorites = ["file:///a", "file:///b"];
            s.FilerFolderViews = ["List|Name|A|/a", "List|Name|A|/b"];
        });
        var start = core.Current.Clone();
        string Patch(Action<BevelSettings> edit)
        {
            var after = start.Clone();
            edit(after);
            var none = new Dictionary<string, ThemeOverrides>();
            return SettingsService.ComputeMergePatch(SettingsService.SerializeBlob(start, none), SettingsService.SerializeBlob(after, none));
        }

        await core.ApplyPatchJsonAsync(Patch(s =>
        {
            s.FilerHistory = [.. s.FilerHistory, "300|file:///second"];
            s.FilerFavorites = ["file:///b", "file:///new"];
            s.FilerFolderViews = ["List|Name|A|/a", "Details|Name|A|/b"];
        }));
        await core.ApplyPatchJsonAsync(Patch(s =>
        {
            s.FilerHistory = [.. s.FilerHistory, "200|file:///first"];
            s.FilerFavorites = ["file:///b", "file:///a", "file:///other"];
            s.FilerFolderViews = ["List|Name|A|/b", "Icons|Name|D|/a"];
        }));

        Assert.Equal(["100|file:///old", "200|file:///first", "300|file:///second"], core.Current.FilerHistory);
        Assert.Equal(["file:///b", "file:///other", "file:///new"], core.Current.FilerFavorites);
        Assert.Equal(["Details|Name|A|/b", "Icons|Name|D|/a"], core.Current.FilerFolderViews);
        Assert.DoesNotContain("$base", core.SnapshotJson());

        // Clearing removes what the user saw, and still works when nobody else saved.
        start = core.Current.Clone();
        await core.ApplyPatchJsonAsync(Patch(s => s.FilerHistory = []));
        Assert.Empty(core.Current.FilerHistory);
    }

    [Fact]
    public void Downloads_folder_is_read_from_user_dirs_and_old_stacks_follow_it()
    {
        Assert.Equal("/home/a/Pobrane", DownloadsFolder.FromUserDirs("# x\nXDG_DOWNLOAD_DIR=\"$HOME/Pobrane\"\n", "/home/a"));
        Assert.Equal("/data/dl", DownloadsFolder.FromUserDirs("XDG_DOWNLOAD_DIR=\"/data/dl\"", "/home/a"));
        Assert.Null(DownloadsFolder.FromUserDirs("XDG_DOWNLOAD_DIR=\"$HOME/\"", "/home/a"));
        Assert.Null(DownloadsFolder.FromUserDirs("XDG_DESKTOP_DIR=\"$HOME/Pulpit\"", "/home/a"));

        var s = new BevelSettings { TaskbarStacks = ["/home/a/Downloads", "/work"] };
        Components.TaskbarLayout.Upgrade(s);
        DownloadsFolder.RepairStacks(s, "/home/a/Downloads", "/home/a/Pobrane");
        Assert.Equal(["/home/a/Pobrane", "/work"], s.TaskbarStacks);
        Assert.Equal(["/home/a/Pobrane", "/work"], Components.TaskbarLayout.Folders(s));
    }

    [Fact]
    public async Task InfoPaneStyle_Auto_default_survives_a_reload_despite_default_pruning()
    {
        // Regression (bevel-robr, Fable review): the default value is pruned from the blob because it equals
        // the code default (now Auto), so the absent-key fallback in ApplyRaw must ALSO be Auto — otherwise
        // Auto reads back as Win2000 and the "match the active theme" default (and any explicit Auto pick)
        // silently reverts within one reload cycle.
        using (var writer = new SettingsService(_dir))
        {
            await writer.LoadAsync();
            Assert.Equal(InfoPaneStyle.Auto, writer.Current.InfoPaneStyle);          // code default
            await writer.UpdateAsync(s => s.InfoPaneStyle = InfoPaneStyle.Auto);     // explicit pick → pruned
        }

        using var reader = new SettingsService(_dir);
        await reader.LoadAsync();
        Assert.Equal(InfoPaneStyle.Auto, reader.Current.InfoPaneStyle);              // must NOT revert to Win2000
    }

    [Fact]
    public async Task InfoPaneStyle_unknown_persisted_value_falls_back_to_Auto()
    {
        // bevel-zvo0: the enum members are renamed by era, so a persisted OLD name ("WinXP") no
        // longer parses — the read must fall back to Auto, never crash.
        using (var writer = new SettingsService(_dir))
        {
            await writer.LoadAsync();
            await writer.UpdateAsync(s => s.TaskbarRows = 4);   // creates the row
        }

        await using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={System.IO.Path.Combine(_dir, "settings.db")}"))
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE settings SET json = '{\"infoPaneStyle\":\"WinXP\"}' WHERE id = 1;";
            await cmd.ExecuteNonQueryAsync();
        }

        using var reader = new SettingsService(_dir);
        await reader.LoadAsync();
        Assert.Equal(InfoPaneStyle.Auto, reader.Current.InfoPaneStyle);
    }

    [Fact]
    public async Task InfoPaneStyle_Modern_round_trips_across_instances()
    {
        using (var writer = new SettingsService(_dir))
        {
            await writer.LoadAsync();
            await writer.UpdateAsync(s => s.InfoPaneStyle = InfoPaneStyle.Navigation2006);
        }

        using var reader = new SettingsService(_dir);
        await reader.LoadAsync();
        Assert.Equal(InfoPaneStyle.Navigation2006, reader.Current.InfoPaneStyle);
    }

    [Fact]
    public async Task Filer_left_pane_width_and_folders_toggle_round_trip()
    {
        // bevel-xw12: the left pane's width (splitter) and Folders-vs-InfoPane toggle survive a reload.
        using (var writer = new SettingsService(_dir))
        {
            await writer.LoadAsync();
            await writer.UpdateAsync(s => { s.FilerLeftPaneWidth = 260; s.FilerBar = "Folders"; });
        }

        using var reader = new SettingsService(_dir);
        await reader.LoadAsync();
        Assert.Equal(260, reader.Current.FilerLeftPaneWidth);
        Assert.Equal("Folders", reader.Current.FilerBar);
    }

    [Fact]
    public async Task Only_non_default_values_are_persisted_so_defaults_stay_live()
    {
        using (var w = new SettingsService(_dir))
        {
            await w.LoadAsync();
            await w.UpdateAsync(s => s.TaskbarStartLabel = "Menu");   // the ONLY deliberate, non-default change
        }

        var json = await File.ReadAllTextAsync(Path.Combine(_dir, "settings.json"));
        // The deliberate change is written...
        Assert.Contains("taskbarStartLabel", json);
        Assert.Contains("Menu", json);
        // ...but settings left at their defaults are PRUNED, not frozen into the blob — so a corrected
        // default (e.g. the tray size) later reaches them instead of a stale saved value winning.
        Assert.DoesNotContain("taskbarTrayIconSize", json);   // == default 16
        Assert.DoesNotContain("\"taskbarRows\"", json);       // == default 1
        Assert.DoesNotContain("\"themeId\"", json);           // == default win2000

        // Lossless: the pruned defaults still load as the code default; the explicit value round-trips.
        using var r = new SettingsService(_dir);
        await r.LoadAsync();
        Assert.Equal("Menu", r.Current.TaskbarStartLabel);
        Assert.Equal(16, r.Current.TaskbarTrayIconSize);
        Assert.Equal(ThemeIds.Industrial1999, r.Current.ThemeId);
    }

    [Fact]
    public async Task Version_increments_on_every_write()
    {
        using var svc = new SettingsService(_dir);
        await svc.LoadAsync();
        var seeded = svc.Version; // 1 after first-run seed

        await svc.SaveAsync();
        Assert.Equal(seeded + 1, svc.Version);

        await svc.UpdateAsync(s => s.TaskbarRows = 2);
        Assert.Equal(seeded + 2, svc.Version);
    }

    [Fact]
    public async Task ReloadIfChanged_is_false_when_unchanged_and_true_after_an_external_write()
    {
        using var a = new SettingsService(_dir);
        using var b = new SettingsService(_dir);
        await a.LoadAsync();
        await b.LoadAsync();

        // Nothing changed since a loaded → no reload.
        Assert.False(await a.ReloadIfChangedAsync());

        // b (a separate instance = separate "process") writes, bumping the DB version.
        var changed = false;
        a.Changed += () => changed = true;
        await b.UpdateAsync(s => s.ThemeId = "royale");

        // a now detects the external write, refreshes Current, and raises Changed.
        Assert.True(await a.ReloadIfChangedAsync());
        Assert.Equal("royale", a.Current.ThemeId);
        Assert.True(changed);
        Assert.Equal(b.Version, a.Version);

        // Idempotent: a second poll with no further writes returns false.
        Assert.False(await a.ReloadIfChangedAsync());
    }

    [Fact]
    public async Task Concurrent_readers_and_writers_never_hit_database_is_locked()
    {
        // Two instances open the same WAL DB and both write while a third reads — the busy timeout
        // serialises writers instead of throwing. 50 writes each ⇒ deterministic final version.
        using var a = new SettingsService(_dir);
        using var b = new SettingsService(_dir);
        using var r = new SettingsService(_dir);
        await a.LoadAsync();
        await b.LoadAsync();
        await r.LoadAsync();
        var start = a.Version; // 1 (seed)

        const int writesEach = 50;
        var writerA = Task.Run(async () => { for (var i = 0; i < writesEach; i++) await a.SaveAsync(); });
        var writerB = Task.Run(async () => { for (var i = 0; i < writesEach; i++) await b.SaveAsync(); });
        var reader = Task.Run(async () => { for (var i = 0; i < writesEach * 2; i++) await r.ReloadIfChangedAsync(); });

        await Task.WhenAll(writerA, writerB, reader); // must not throw "database is locked"

        // Every atomic increment landed — no writes lost or rejected.
        using var final = new SettingsService(_dir);
        await final.LoadAsync();
        Assert.Equal(start + writesEach * 2, final.Version);
    }

    [Fact]
    public async Task Delta_updates_to_different_keys_merge_onto_current_state()
    {
        // bevel-ha3x dissolved: the cross-process CAS-merge is gone now the shell core is the SOLE writer
        // (core-owns-settings, bevel-6nve). The guarantee that survives — and that every peer relies on
        // through the core — is the SINGLE-WRITER delta-merge: an UpdateAsync delta merges onto the CURRENT
        // in-memory state, so changing key Y must NOT drop an earlier explicit key X. Two sequential deltas
        // to different keys on the one writer; both survive a reload.
        using var writer = new SettingsService(_dir);
        await writer.LoadAsync();
        var seeded = writer.Version;

        await writer.UpdateAsync(s => s.TaskbarStartLabel = "Menu"); // key X
        await writer.UpdateAsync(s => s.ShowHiddenFiles = true);     // key Y — must not clobber X

        // Each write advanced the version monotonically (no write lost).
        Assert.Equal(seeded + 2, writer.Version);

        // A fresh instance (a stand-in for a reader process) sees BOTH keys.
        using var reader = new SettingsService(_dir);
        await reader.LoadAsync();
        Assert.Equal("Menu", reader.Current.TaskbarStartLabel); // key X survived the key-Y write (the merge)
        Assert.True(reader.Current.ShowHiddenFiles);            // key Y is present too
    }

    [Fact]
    public async Task Setting_and_theme_override_deltas_merge_onto_current_state()
    {
        // The other delta path (UpdateThemeOverridesAsync) merges onto current in-memory state the same way:
        // a plain-setting write followed by a per-theme-override write keeps both, under the single writer.
        using var writer = new SettingsService(_dir);
        await writer.LoadAsync();

        await writer.UpdateAsync(s => s.ThemeId = ThemeIds.Blue2001);
        await writer.UpdateThemeOverridesAsync(ThemeIds.Blue2001, o => o.CrispBevels = true); // must not drop themeId

        using var reader = new SettingsService(_dir);
        await reader.LoadAsync();
        Assert.Equal(ThemeIds.Blue2001, reader.Current.ThemeId);              // the plain setting survived
        Assert.True(reader.ThemeOverridesFor(ThemeIds.Blue2001).CrispBevels); // the override survived
    }

    [Fact]
    public async Task Legacy_settings_json_is_imported_once_into_the_db()
    {
        // A pre-P5 settings.json exists but no DB yet.
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(
            Path.Combine(_dir, "settings.json"),
            """{ "themeId": "classic", "taskbarRows": 2, "futureKnob": { "x": 1 } }""");

        using var svc = new SettingsService(_dir);
        await svc.LoadAsync(); // first-run import seeds the DB from the legacy file

        Assert.Equal("classic", svc.Current.ThemeId);
        Assert.Equal(2, svc.Current.TaskbarRows);
        Assert.Equal(1, svc.Version); // seeded at version 1

        // The DB is now the source of truth: a fresh instance reads the imported values back.
        using var reader = new SettingsService(_dir);
        await reader.LoadAsync();
        Assert.Equal("classic", reader.Current.ThemeId);
    }
}
