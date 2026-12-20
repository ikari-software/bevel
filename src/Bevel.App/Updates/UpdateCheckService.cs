using Bevel.App.Supervision;
using Bevel.Core;
using Bevel.Core.Updates;
using Microsoft.Extensions.Hosting;

namespace Bevel.App.Updates;

/// <summary>
/// Asks, on a schedule, whether a newer Bevel exists (bevel-rkxb).
///
/// Registered for the CORE role only. Core already owns settings.db and the helper and serves peers over
/// the shell-core IPC; if every peer polled its own feed, a five-process shell would make five times the
/// requests and five processes would each have to decide what to do about the answer.
///
/// It NEVER applies anything. UPD-01/UPD-03 is explicit that an update is not applied mid-session;
/// this checks AND (through <see cref="IUpdatePreparer"/>) downloads in the background, then the user
/// chooses "Restart to update" and the launcher applies it. It also never surfaces a failure: a feed
/// that is unreachable is indistinguishable, to the user, from being up to date.
/// </summary>
internal sealed class UpdateCheckService : BackgroundService
{
    private readonly ISettingsService _settings;
    private readonly IUpdateSource _source;
    private readonly IUpdatePreparer? _preparer;
    private readonly UpdateCheckState _state;
    private readonly TimeProvider _time;
    private readonly Func<double> _random;

    /// <summary>The most recent answer, or the locally pending package at startup, for anything that
    /// wants to surface it. Null until a check has run and there is no pending package.</summary>
    public UpdateAvailability? Latest { get; private set; }

    public UpdateCheckService(
        ISettingsService settings,
        IUpdateSource source,
        UpdateCheckState state,
        TimeProvider? time = null,
        Func<double>? random = null,
        IUpdatePreparer? preparer = null)
    {
        _settings = settings;
        _source = source;
        _state = state;
        _time = time ?? TimeProvider.System;
        _random = random ?? Random.Shared.NextDouble;
        _preparer = preparer;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var wakePoll = TimeSpan.FromMinutes(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            var settings = _settings.Current;
            var feed = settings.UpdateFeedUrl;
            var interval = settings.UpdateCheckIntervalMinutes;
            var wait = await CheckIfDueAsync(stoppingToken).ConfigureAwait(false);
            // A monotonic timer may pause while a laptop sleeps. Recheck the wall deadline and
            // live settings at least once a minute, without contacting the feed or reading disk.
            var deadline = _time.GetUtcNow() + wait;
            while (!stoppingToken.IsCancellationRequested && wait > TimeSpan.Zero
                && _settings.Current.UpdateFeedUrl == feed
                && _settings.Current.UpdateCheckIntervalMinutes == interval)
            {
                await Sleep(wait < wakePoll ? wait : wakePoll, stoppingToken).ConfigureAwait(false);
                var remaining = deadline - _time.GetUtcNow();
                if (remaining > wait) break; // wall clock jumped backwards
                wait = remaining;
            }
        }
    }

    /// <summary>One pass of the decision: check if a check is due, and report how long to wait before
    /// asking again. Separated from the loop so the glue is testable without controlling a timer — the
    /// cadence decisions themselves live in <see cref="UpdateCheckPolicy"/> and are tested there.</summary>
    internal async Task<TimeSpan> CheckIfDueAsync(CancellationToken ct)
    {
        var current = _settings.Current;
        var interval = UpdateCheckPolicy.ClampInterval(current.UpdateCheckIntervalMinutes);
        var feed = current.UpdateFeedUrl;
        if (!UpdateCheckPolicy.IsEnabled(feed) || _preparer is { CanApply: false })
        {
            Latest = UpdateAvailability.None;
            return interval;
        }

        // A verified, locally downloaded package survives core restarts and offline feed checks.
        var pending = _preparer?.Pending;
        if (pending is not null || Latest?.Ready == true)
            Latest = pending ?? UpdateAvailability.None;

        var lastCheck = _state.LastCheck;
        var wait = UpdateCheckPolicy.DelayUntilDue(_time.GetUtcNow(), lastCheck, interval);
        if (wait > TimeSpan.Zero) return wait;

        // Spread first launches, without adding jitter to every thirty-minute interval.
        if (lastCheck is null)
            await Sleep(UpdateCheckPolicy.Jitter(interval, _random()), ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested || _settings.Current.UpdateFeedUrl != feed) return interval;

        var started = _time.GetUtcNow();
        try
        {
            var availability = await _source
                .CheckAsync(feed, BuildStamp.VersionString(), ct)
                .ConfigureAwait(false);

            if (pending is null && availability.Available && _preparer is not null
                && _settings.Current.UpdateFeedUrl == feed
                && await _preparer.PrepareAsync(feed, ct).ConfigureAwait(false))
            {
                // A release can change between the metadata check and Velopack's download.
                // Advertise the actual package we can apply, never the unverified feed version.
                pending = _preparer.Pending;
            }
            Latest = pending ?? availability with { Ready = false };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return interval; }
        catch (Exception)
        {
            Latest = pending ?? UpdateAvailability.None;
        }

        if (_settings.Current.UpdateFeedUrl != feed) Latest = UpdateAvailability.None;
        // Count from request start, even on failure. A slow download should not drift the cadence.
        _state.Record(started);
        return UpdateCheckPolicy.DelayUntilDue(_time.GetUtcNow(), started, interval);
    }

    private async Task Sleep(TimeSpan delay, CancellationToken ct)
    {
        if (delay <= TimeSpan.Zero) return;
        try { await Task.Delay(delay, _time, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }
}
