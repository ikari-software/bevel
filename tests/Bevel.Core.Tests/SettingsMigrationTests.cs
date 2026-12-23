using System.Text.Json;
using Xunit;

namespace Bevel.Core.Tests;

/// <summary>bevel-4er2: the settings blob carries a schema version and is upgraded on load through an
/// ordered migration list. Migration 0→1 folds the legacy <c>taskbarGroupWindows</c> bool into the
/// <c>taskbarGrouping</c> enum. Uses the first-run legacy-settings.json import as the seeding seam.</summary>
public sealed class SettingsMigrationTests : IDisposable
{
    private readonly string _dir;

    public SettingsMigrationTests()
        => _dir = Path.Combine(Path.GetTempPath(), $"bevel-migrate-{Guid.NewGuid():N}");

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private void SeedLegacyJson(string json)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), json);
    }

    [Fact]
    public async Task A_stored_dock_shim_strategy_loads_as_nudge()
    {
        // The mode never existed, but Properties used to offer it.
        SeedLegacyJson("""{"workAreaStrategy":"DockShim"}""");
        using var settings = new SettingsService(_dir);
        await settings.LoadAsync();
        Assert.Equal(WorkAreaStrategy.Nudge, settings.Current.WorkAreaStrategy);
    }

    private string ExportedBlob() => File.ReadAllText(Path.Combine(_dir, "settings.json"));

    [Theory]
    [InlineData(true, TaskbarGroupingMode.Always)]
    [InlineData(false, TaskbarGroupingMode.Never)]
    public async Task Legacy_group_bool_migrates_into_the_grouping_enum(bool legacy, TaskbarGroupingMode expected)
    {
        SeedLegacyJson($"{{ \"taskbarGroupWindows\": {legacy.ToString().ToLowerInvariant()} }}");

        var service = new SettingsService(_dir);
        await service.LoadAsync();

        Assert.Equal(expected, service.Current.TaskbarGrouping);
    }

    [Fact]
    public async Task An_explicit_new_key_wins_over_the_legacy_bool()
    {
        // If a blob somehow carries both, the migration must not clobber the explicit new value.
        SeedLegacyJson("{ \"taskbarGroupWindows\": true, \"taskbarGrouping\": \"WhenFull\" }");

        var service = new SettingsService(_dir);
        await service.LoadAsync();

        Assert.Equal(TaskbarGroupingMode.WhenFull, service.Current.TaskbarGrouping);
    }

    [Fact]
    public async Task Save_stamps_the_current_schema_version_and_drops_the_legacy_key()
    {
        SeedLegacyJson("{ \"taskbarGroupWindows\": true }");
        var service = new SettingsService(_dir);
        await service.LoadAsync();
        await service.SaveAsync();

        using var doc = JsonDocument.Parse(ExportedBlob());
        var root = doc.RootElement;
        Assert.Equal(SettingsService.CurrentSchemaVersion, root.GetProperty("schemaVersion").GetInt32());
        Assert.False(root.TryGetProperty("taskbarGroupWindows", out _)); // legacy key removed by migration
        Assert.Equal("Always", root.GetProperty("taskbarGrouping").GetString());
    }

    [Theory]
    [InlineData(null, null, 30)]
    [InlineData(8, null, 30)]
    [InlineData(2, null, 120)]
    [InlineData(int.MaxValue, null, 10080)]
    [InlineData(1, 45, 45)]
    public async Task Updates_default_to_half_an_hour_and_keep_custom_cadence_and_opt_out(
        int? hours, int? minutes, int expected)
    {
        var old = new Dictionary<string, object> { ["schemaVersion"] = 2, ["updateFeedUrl"] = "" };
        if (hours.HasValue) old["updateCheckIntervalHours"] = hours.Value;
        if (minutes.HasValue) old["updateCheckIntervalMinutes"] = minutes.Value;
        SeedLegacyJson(JsonSerializer.Serialize(old));
        using var service = new SettingsService(_dir);
        await service.LoadAsync();
        Assert.Equal(expected, service.Current.UpdateCheckIntervalMinutes);
        Assert.Empty(service.Current.UpdateFeedUrl);
        await service.SaveAsync();

        using var doc = JsonDocument.Parse(ExportedBlob());
        Assert.False(doc.RootElement.TryGetProperty("updateCheckIntervalHours", out _));
        Assert.Equal(expected != 30, doc.RootElement.TryGetProperty("updateCheckIntervalMinutes", out _));
        Assert.Equal(expected, SettingsService.ProjectBlob(ExportedBlob()).Settings.UpdateCheckIntervalMinutes);
    }

    [Theory]
    [InlineData("""{"updateCheckIntervalHours":2}""", 120)]
    [InlineData("""{"updateCheckIntervalHours":null}""", 30)]
    [InlineData("""{"updateCheckIntervalHours":8}""", 30)]
    [InlineData("""{"updateCheckIntervalHours":2147483647}""", 10080)]
    [InlineData("""{"updateCheckIntervalHours":"2"}""", 45)]
    [InlineData("""{"updateCheckIntervalHours":2,"updateCheckIntervalMinutes":60}""", 60)]
    [InlineData("""{"updateCheckIntervalHours":2,"updateCheckIntervalMinutes":null}""", 30)]
    public async Task Older_peer_interval_patches_apply_after_the_store_has_migrated(string patch, int expected)
    {
        SeedLegacyJson("""{"schemaVersion":2,"updateCheckIntervalHours":1,"updateFeedUrl":""}""");
        using var service = new SettingsService(_dir);
        await service.LoadAsync();
        await service.UpdateAsync(s => s.UpdateCheckIntervalMinutes = 45);

        await service.ApplyPatchJsonAsync(patch);

        Assert.Equal(expected, service.Current.UpdateCheckIntervalMinutes);
        Assert.Empty(service.Current.UpdateFeedUrl);
        using var doc = JsonDocument.Parse(ExportedBlob());
        Assert.False(doc.RootElement.TryGetProperty("updateCheckIntervalHours", out _));
        Assert.Equal(expected, SettingsService.ProjectBlob(ExportedBlob()).Settings.UpdateCheckIntervalMinutes);
    }

    [Fact]
    public async Task Filer_folders_open_true_migrates_to_the_folders_bar()
    {
        SeedLegacyJson("{ \"filerFoldersOpen\": true }");

        var service = new SettingsService(_dir);
        await service.LoadAsync();
        await service.SaveAsync();

        Assert.Equal("Folders", service.Current.FilerBar);
        using var doc = JsonDocument.Parse(ExportedBlob());
        Assert.Equal(SettingsService.CurrentSchemaVersion, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Folders", doc.RootElement.GetProperty("filerBar").GetString());
        Assert.False(doc.RootElement.TryGetProperty("filerFoldersOpen", out _));
    }

    [Fact]
    public async Task A_missing_or_false_folders_flag_migrates_to_the_none_bar()
    {
        SeedLegacyJson("{ \"filerFoldersOpen\": false }");

        var service = new SettingsService(_dir);
        await service.LoadAsync();
        await service.SaveAsync();

        Assert.Equal("None", service.Current.FilerBar);
        using var doc = JsonDocument.Parse(ExportedBlob());
        // "None" is the default, so the pruned blob need not carry the key at all.
        Assert.False(doc.RootElement.TryGetProperty("filerFoldersOpen", out _));
    }

    [Fact]
    public async Task An_invalid_filerBar_does_not_shadow_a_legacy_folders_flag()
    {
        SeedLegacyJson("{ \"filerFoldersOpen\": true, \"filerBar\": \"bogus\" }");

        var service = new SettingsService(_dir);
        await service.LoadAsync();
        await service.SaveAsync();

        Assert.Equal("Folders", service.Current.FilerBar);
        using var doc = JsonDocument.Parse(ExportedBlob());
        Assert.Equal("Folders", doc.RootElement.GetProperty("filerBar").GetString());
        Assert.False(doc.RootElement.TryGetProperty("filerFoldersOpen", out _));
    }

    [Fact]
    public async Task An_invalid_filerBar_without_a_legacy_flag_falls_back_to_none()
    {
        SeedLegacyJson("{ \"filerBar\": \"bogus\" }");

        var service = new SettingsService(_dir);
        await service.LoadAsync();
        await service.SaveAsync();

        Assert.Equal("None", service.Current.FilerBar);
        using var doc = JsonDocument.Parse(ExportedBlob());
        Assert.False(doc.RootElement.TryGetProperty("filerBar", out _));  // default is pruned
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1.5)]
    public async Task A_malformed_schema_version_does_not_crash_the_migration(double stored)
    {
        SeedLegacyJson($"{{ \"schemaVersion\": {stored.ToString(System.Globalization.CultureInfo.InvariantCulture)} }}");

        var service = new SettingsService(_dir);
        await service.LoadAsync();
        await service.SaveAsync();

        using var doc = JsonDocument.Parse(ExportedBlob());
        Assert.Equal(SettingsService.CurrentSchemaVersion, doc.RootElement.GetProperty("schemaVersion").GetInt32());
    }

    [Fact]
    public async Task A_newer_schema_version_is_preserved_not_downgraded()
    {
        // A blob written by a hypothetical future app (version 99 + an unknown key) must survive an
        // older app's load+save untouched — no downgrade of the stamp, no loss of the unknown key.
        SeedLegacyJson("{ \"schemaVersion\": 99, \"futureKnob\": \"keep-me\" }");
        var service = new SettingsService(_dir);
        await service.LoadAsync();
        await service.SaveAsync();

        using var doc = JsonDocument.Parse(ExportedBlob());
        var root = doc.RootElement;
        Assert.Equal(99, root.GetProperty("schemaVersion").GetInt32());        // not downgraded to 1
        Assert.Equal("keep-me", root.GetProperty("futureKnob").GetString());   // unknown key preserved
    }
}
