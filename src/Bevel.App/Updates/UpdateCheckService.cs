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
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = await CheckIfDueAsync(stoppingToken).ConfigureAwait(false);
            await Sleep(wait, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>One pass of the decision: check if a check is due, and report how long to wait before
    /// asking again. Separated from the loop so the glue is testable without controlling a timer — the
    /// cadence decisions themselves live in <see cref="UpdateCheckPolicy"/> and are tested there.</summary>
    internal async Task<TimeSpan> CheckIfDueAsync(CancellationToken ct)
    {
        var current = _settings.Current;
        var interval = UpdateCheckPolicy.ClampInterval(current.UpdateCheckIntervalHours);
        var feed = current.UpdateFeedUrl;

        // Re-read on the interval so switching the feed on/off does not require a restart — that is how
        // every other live setting behaves.
        if (!UpdateCheckPolicy.IsEnabled(feed))
        {
            Latest = UpdateAvailability.None;
            return interval;
        }

        // A dev/portable/DMG build cannot apply a package; do not phone home just to hide the answer.
        if (_preparer is { CanApply: false })
        {
            Latest = UpdateAvailability.None;
            return interval;
        }

        // The last answer is in-memory, but a downloaded package is on disk. After a core restart the
        // not-due branch below would otherwise hide a package that is already waiting for a restart.
        if (_preparer?.Pending is { } pending) Latest = pending;

        var now = _time.GetUtcNow();
        var wait = UpdateCheckPolicy.DelayUntilDue(now, _state.LastCheck, interval);
        if (wait > TimeSpan.Zero) return wait;

        // Jitter only before an actually-due check, so a fleet installed from one release does not arrive
        // at the feed together.
        await Sleep(UpdateCheckPolicy.Jitter(interval, _random()), ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return interval;

        try
        {
            var availability = await _source
                .CheckAsync(feed, BuildStamp.VersionString(), ct)
                .ConfigureAwait(false);

            if (availability.Available && _preparer is not null)
            {
                var ready = false;
                try
                {
                    ready = await _preparer.PrepareAsync(feed, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch { ready = false; /* not ready — the next check retries */ }
                availability = availability with { Ready = ready };
            }

            Latest = availability;
        }
        catch (OperationCanceledException) { return interval; }
        catch (Exception)
        {
            // Never surface a check failure: "we could not ask" must look like "nothing new", not like
            // something the user has to act on.
            Latest = UpdateAvailability.None;
        }

        // Recorded even on failure, so an unreachable feed is retried on the interval rather than on
        // every loop iteration.
        _state.Record(_time.GetUtcNow());
        return interval;
    }

    private async Task Sleep(TimeSpan delay, CancellationToken ct)
    {
        if (delay <= TimeSpan.Zero) return;
        try { await Task.Delay(delay, _time, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }
}
