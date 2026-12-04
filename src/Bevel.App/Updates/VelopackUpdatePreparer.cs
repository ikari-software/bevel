using Bevel.Core.Updates;
using Velopack;

namespace Bevel.App.Updates;

/// <summary>
/// Background download half of UPD-03 (bevel-ym0). The core checks the feed, then this fetches and
/// verifies the package so "Restart to update" can apply immediately.
///
/// Only a Velopack-installed app can be updated here. A dev run, a portable zip, or a mac DMG install
/// returns <see cref="CanApply"/> false, and <see cref="UpdateCheckService"/> suppresses the badge
/// rather than advertising an action that cannot work.
/// </summary>
internal sealed class VelopackUpdatePreparer : IUpdatePreparer
{
    public bool CanApply
    {
        get
        {
            try
            {
                // UpdateManager.IsInstalled is the authoritative "can download/check/apply" answer.
                // Use the real release source (no network for this property) rather than the Flow
                // constructor, which expects a Velopack Flow login.
                var manager = new UpdateManager(
                    VelopackUpdateSource.CreateSourceFor(Bevel.Core.BevelSettings.DefaultUpdateFeedUrl),
                    new UpdateOptions(), locator: null);
                return manager.IsInstalled;
            }
            catch { return false; }
        }
    }

    public async ValueTask<bool> PrepareAsync(string feedUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(feedUrl) || !CanApply) return false;

        try
        {
            var manager = new UpdateManager(
                VelopackUpdateSource.CreateSourceFor(feedUrl), new UpdateOptions(), locator: null);
            if (!manager.IsInstalled) return false;
            if (manager.UpdatePendingRestart is not null) return true;

            var info = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
            if (info is null) return false;

            await manager
                .DownloadUpdatesAsync(info, _ => { }, ct)
                .ConfigureAwait(false);
            return manager.UpdatePendingRestart is not null;
        }
        catch (OperationCanceledException)
        {
            throw; // the host is stopping; let the stopping token win
        }
        catch
        {
            // Not ready — the next scheduled check retries. Never surface a download failure as an
            // update error the user has to act on.
            return false;
        }
    }
}
