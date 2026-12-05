using Bevel.App.Updates;
using Bevel.Core;
using Bevel.Core.Updates;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// The glue between the update-check policy and the feed (bevel-rkxb). The cadence DECISIONS are pinned
/// in Bevel.Core.Tests.UpdateCheckTests; these cover the part that is not pure — whether the source is
/// actually consulted, and whether the timestamp is written.
///
/// Lives here because Bevel.App's internals are visible to this project.
/// </summary>
public class UpdateCheckServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "bevel-updsvc-" + Guid.NewGuid().ToString("N")[..10]);

    public UpdateCheckServiceTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private async Task<SettingsService> SettingsAsync(Action<BevelSettings> configure)
    {
        var s = new SettingsService(_dir);
        await s.LoadAsync();
        await s.UpdateAsync(configure);
        return s;
    }

    [Fact]
    public async Task The_default_shell_uses_the_github_release_feed()
    {
        using var settings = await SettingsAsync(_ => { });
        Assert.Equal(BevelSettings.DefaultUpdateFeedUrl, settings.Current.UpdateFeedUrl);

        var source = new CountingSource();
        var svc = new UpdateCheckService(settings, source, new UpdateCheckState(_dir), random: () => 0);

        var wait = await svc.CheckIfDueAsync(CancellationToken.None);

        Assert.Equal(1, source.Calls);   // default feed means check without configuration
        Assert.Equal(UpdateAvailability.None, svc.Latest);
        Assert.Equal(TimeSpan.FromHours(UpdateCheckPolicy.DefaultIntervalHours), wait);
    }

    [Fact]
    public async Task An_explicitly_empty_feed_url_disables_checks()
    {
        using var settings = await SettingsAsync(s => s.UpdateFeedUrl = "");
        var source = new CountingSource();
        var svc = new UpdateCheckService(settings, source, new UpdateCheckState(_dir));

        var wait = await svc.CheckIfDueAsync(CancellationToken.None);

        Assert.Equal(0, source.Calls);
        Assert.Equal(UpdateAvailability.None, svc.Latest);
        Assert.Equal(TimeSpan.FromHours(UpdateCheckPolicy.DefaultIntervalHours), wait);
    }

    [Fact]
    public async Task Disabling_the_feed_clears_a_previous_answer()
    {
        using var settings = await SettingsAsync(s => s.UpdateFeedUrl = "https://example.test/feed.json");
        var source = new CountingSource { Result = new UpdateAvailability(true, "9.9.9") };
        var svc = new UpdateCheckService(settings, source, new UpdateCheckState(_dir), random: () => 0);

        await svc.CheckIfDueAsync(CancellationToken.None);
        Assert.True(svc.Latest?.Available);

        await settings.UpdateAsync(s => s.UpdateFeedUrl = "");
        await svc.CheckIfDueAsync(CancellationToken.None);

        Assert.Equal(UpdateAvailability.None, svc.Latest);
    }

    [Fact]
    public async Task A_pending_package_is_reported_after_a_restart_without_asking_the_feed()
    {
        using var settings = await SettingsAsync(_ => { });
        var source = new CountingSource();
        var state = new UpdateCheckState(_dir);
        state.Record(DateTimeOffset.UtcNow);   // not due: the next check is hours away
        var preparer = new StubPreparer
        {
            CanApply = true,
            Pending = new UpdateAvailability(true, "9.9.9", Ready: true),
        };
        var svc = new UpdateCheckService(settings, source, state,
            random: () => 0, preparer: preparer);

        var wait = await svc.CheckIfDueAsync(CancellationToken.None);

        Assert.Equal(0, source.Calls);
        Assert.True(svc.Latest?.Available);
        Assert.True(svc.Latest?.Ready);
        Assert.Equal("9.9.9", svc.Latest?.Version);
        Assert.True(wait > TimeSpan.Zero);
    }

    [Fact]
    public async Task A_configured_shell_asks_once_and_records_when_it_asked()
    {
        using var settings = await SettingsAsync(s => s.UpdateFeedUrl = "https://example.test/feed.json");
        var source = new CountingSource { Result = new UpdateAvailability(true, "9.9.9") };
        var state = new UpdateCheckState(_dir);
        var svc = new UpdateCheckService(settings, source, state, random: () => 0);   // no jitter delay

        await svc.CheckIfDueAsync(CancellationToken.None);
        Assert.Equal(1, source.Calls);
        Assert.True(svc.Latest?.Available);
        Assert.Equal("9.9.9", svc.Latest?.Version);
        Assert.NotNull(state.LastCheck);

        // Immediately due again? No — the recorded timestamp is what stops a relaunch loop re-asking.
        await svc.CheckIfDueAsync(CancellationToken.None);
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task A_failing_feed_looks_like_no_update_and_still_backs_off()
    {
        // "We could not ask" must be indistinguishable from "nothing new" — never an error the user has
        // to act on — and it must NOT retry on every loop iteration against a server that is down.
        using var settings = await SettingsAsync(s => s.UpdateFeedUrl = "https://example.test/feed.json");
        var source = new CountingSource { Throw = true };
        var state = new UpdateCheckState(_dir);
        var svc = new UpdateCheckService(settings, source, state, random: () => 0);

        var wait = await svc.CheckIfDueAsync(CancellationToken.None);

        Assert.Equal(1, source.Calls);
        Assert.False(svc.Latest?.Available);
        Assert.NotNull(state.LastCheck);                                   // backed off
        Assert.Equal(TimeSpan.FromHours(UpdateCheckPolicy.DefaultIntervalHours), wait);
    }

    [Fact]
    public async Task The_configured_interval_is_honoured_and_clamped()
    {
        using var settings = await SettingsAsync(s =>
        {
            s.UpdateFeedUrl = "https://example.test/feed.json";
            s.UpdateCheckIntervalHours = 0;    // a mistyped 0 must not become a hot loop
        });
        var svc = new UpdateCheckService(settings, new CountingSource(), new UpdateCheckState(_dir),
            random: () => 0);

        await svc.CheckIfDueAsync(CancellationToken.None);
        var wait = await svc.CheckIfDueAsync(CancellationToken.None);

        // Close to an hour, not exactly: this path runs on the real clock, so the microseconds spent
        // between recording the check and computing the next wait legitimately come off the total.
        Assert.InRange(wait, TimeSpan.FromMinutes(59), TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task A_downloaded_update_is_reported_ready()
    {
        using var settings = await SettingsAsync(s => s.UpdateFeedUrl = "https://example.test/feed.json");
        var source = new CountingSource { Result = new UpdateAvailability(true, "9.9.9") };
        var preparer = new StubPreparer { CanApply = true, Prepared = true };
        var svc = new UpdateCheckService(settings, source, new UpdateCheckState(_dir),
            random: () => 0, preparer: preparer);

        await svc.CheckIfDueAsync(CancellationToken.None);

        Assert.True(svc.Latest?.Available);
        Assert.True(svc.Latest?.Ready);
        Assert.Equal(1, preparer.Calls);
    }

    [Fact]
    public async Task An_update_on_a_build_that_cannot_apply_is_hidden()
    {
        using var settings = await SettingsAsync(s => s.UpdateFeedUrl = "https://example.test/feed.json");
        var source = new CountingSource { Result = new UpdateAvailability(true, "9.9.9") };
        var preparer = new StubPreparer { CanApply = false };
        var svc = new UpdateCheckService(settings, source, new UpdateCheckState(_dir),
            random: () => 0, preparer: preparer);

        await svc.CheckIfDueAsync(CancellationToken.None);

        Assert.Equal(UpdateAvailability.None, svc.Latest);
        Assert.Equal(0, source.Calls);
        Assert.Equal(0, preparer.Calls);
    }

    private sealed class StubPreparer : IUpdatePreparer
    {
        public int Calls;
        public bool CanApply { get; init; }
        public bool Prepared { get; init; }
        public UpdateAvailability? Pending { get; init; }

        public ValueTask<bool> PrepareAsync(string feedUrl, CancellationToken ct)
        {
            Calls++;
            return ValueTask.FromResult(Prepared);
        }
    }

    private sealed class CountingSource : IUpdateSource
    {
        public int Calls;
        public bool Throw { get; init; }
        public UpdateAvailability Result { get; init; } = UpdateAvailability.None;

        public ValueTask<UpdateAvailability> CheckAsync(string feedUrl, string currentVersion, CancellationToken ct)
        {
            Calls++;
            if (Throw) throw new InvalidOperationException("feed unreachable");
            return ValueTask.FromResult(Result);
        }
    }
}
