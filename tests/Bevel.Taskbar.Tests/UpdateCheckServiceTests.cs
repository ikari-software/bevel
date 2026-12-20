using System.Threading.Channels;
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
        Assert.InRange(wait, TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(30));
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
        Assert.InRange(wait, TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(30));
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
        state.Record(DateTimeOffset.UtcNow);   // not due: the next check is half an hour away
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
        Assert.InRange(wait, TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task The_configured_interval_is_honoured_and_clamped()
    {
        using var settings = await SettingsAsync(s =>
        {
            s.UpdateFeedUrl = "https://example.test/feed.json";
            s.UpdateCheckIntervalMinutes = 0;    // a mistyped 0 must not become a hot loop
        });
        var svc = new UpdateCheckService(settings, new CountingSource(), new UpdateCheckState(_dir),
            random: () => 0);

        await svc.CheckIfDueAsync(CancellationToken.None);
        var wait = await svc.CheckIfDueAsync(CancellationToken.None);

        // Close to 30 minutes: this path runs on the real clock, so the microseconds spent
        // between recording the check and computing the next wait legitimately come off the total.
        Assert.InRange(wait, TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(30));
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
    public async Task A_failed_download_cannot_offer_a_restart_from_feed_metadata_alone()
    {
        using var settings = await SettingsAsync(_ => { });
        var source = new CountingSource { Result = new UpdateAvailability(true, "9.9.9", Ready: true) };
        var preparer = new StubPreparer { CanApply = true, Prepared = false };
        var svc = new UpdateCheckService(settings, source, new UpdateCheckState(_dir),
            random: () => 0, preparer: preparer);

        await svc.CheckIfDueAsync(default);

        Assert.Equal(1, preparer.Calls);
        Assert.Equal(new UpdateAvailability(true, "9.9.9", Ready: false), svc.Latest);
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

    [Fact]
    public async Task Checks_every_thirty_minutes_across_a_restart_and_catches_up_once_after_sleep()
    {
        using var settings = await SettingsAsync(_ => { });
        var clock = new TestClock();
        var source = new CountingSource();
        var state = new UpdateCheckState(_dir);
        var first = new UpdateCheckService(settings, source, state, clock, random: () => 0);
        Assert.Equal(TimeSpan.FromMinutes(30), await first.CheckIfDueAsync(default));
        Assert.Equal(1, source.Calls);

        var restarted = new UpdateCheckService(settings, source, new UpdateCheckState(_dir),
            clock, random: () => throw new InvalidOperationException("Only initial checks may jitter"));
        clock.UtcNow += TimeSpan.FromSeconds(1799);
        Assert.Equal(TimeSpan.FromSeconds(1), await restarted.CheckIfDueAsync(default));
        Assert.Equal(1, source.Calls);
        clock.UtcNow += TimeSpan.FromSeconds(1);
        Assert.Equal(TimeSpan.FromMinutes(30), await restarted.CheckIfDueAsync(default));
        Assert.Equal(2, source.Calls);

        clock.UtcNow += TimeSpan.FromHours(10);
        await restarted.CheckIfDueAsync(default);
        await restarted.CheckIfDueAsync(default);
        Assert.Equal(3, source.Calls);
    }

    [Fact]
    public async Task Only_the_verified_local_version_is_advertised_even_when_the_feed_changes()
    {
        using var settings = await SettingsAsync(_ => { });
        var clock = new TestClock();
        var source = new CountingSource { Result = new UpdateAvailability(true, "9.9.8") };
        var preparer = new StubPreparer { CanApply = true, Prepared = true };
        var svc = new UpdateCheckService(settings, source, new UpdateCheckState(_dir), clock,
            random: () => 0, preparer: preparer);
        await svc.CheckIfDueAsync(default);
        Assert.Equal(new UpdateAvailability(true, "9.9.9", Ready: true), svc.Latest);

        source.Throw = true;
        clock.UtcNow += TimeSpan.FromMinutes(30);
        await svc.CheckIfDueAsync(default);
        Assert.Equal(2, source.Calls);
        Assert.Equal(1, preparer.Calls);
        Assert.Equal(new UpdateAvailability(true, "9.9.9", Ready: true), svc.Latest);

        preparer.Pending = null;
        await svc.CheckIfDueAsync(default);
        Assert.Equal(UpdateAvailability.None, svc.Latest);
    }

    [Fact]
    public async Task The_background_loop_checks_once_on_wake_then_waits_without_polling_the_feed()
    {
        using var settings = await SettingsAsync(_ => { });
        var clock = new TestClock();
        var source = new CountingSource();
        using var svc = new UpdateCheckService(settings, source, new UpdateCheckState(_dir),
            clock, random: () => 0);
        await svc.StartAsync(default);
        try
        {
            var first = await clock.NextTimerAsync();
            Assert.Equal(1, source.Calls);
            Assert.Equal(TimeSpan.FromMinutes(1), first.Due);

            // The first timer only just fired, but wall time advanced several hours in sleep.
            clock.UtcNow += TimeSpan.FromHours(4);
            first.Timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            var resumed = await clock.NextTimerAsync();
            Assert.Equal(2, source.Calls);
            clock.UtcNow += resumed.Due;
            resumed.Timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            await clock.NextTimerAsync();
            Assert.Equal(2, source.Calls);
        }
        finally { await svc.StopAsync(default); }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;

        // Advance the clock and fire each one-shot delay separately, with no real wait or sleep.
        private readonly Channel<(ITimer Timer, TimeSpan Due)> _timers =
            Channel.CreateUnbounded<(ITimer, TimeSpan)>();

        public Task<(ITimer Timer, TimeSpan Due)> NextTimerAsync() =>
            _timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            _timers.Writer.TryWrite((timer, dueTime));
            return timer;
        }
    }

    private sealed class StubPreparer : IUpdatePreparer
    {
        public int Calls;
        public bool CanApply { get; init; }
        public bool Prepared { get; init; }
        public UpdateAvailability? Pending { get; set; }

        public ValueTask<bool> PrepareAsync(string feedUrl, CancellationToken ct)
        {
            Calls++;
            if (Prepared) Pending = new UpdateAvailability(true, "9.9.9", Ready: true);
            return ValueTask.FromResult(Prepared);
        }
    }

    private sealed class CountingSource : IUpdateSource
    {
        public int Calls;
        public bool Throw { get; set; }
        public UpdateAvailability Result { get; init; } = UpdateAvailability.None;

        public ValueTask<UpdateAvailability> CheckAsync(string feedUrl, string currentVersion, CancellationToken ct)
        {
            Calls++;
            if (Throw) throw new InvalidOperationException("feed unreachable");
            return ValueTask.FromResult(Result);
        }
    }
}
