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
                return CreateManager(Bevel.Core.BevelSettings.DefaultUpdateFeedUrl).IsInstalled;
            }
            catch { return false; }
        }
    }

    public UpdateAvailability? Pending
    {
        get
        {
            try
            {
                var manager = CreateManager(Bevel.Core.BevelSettings.DefaultUpdateFeedUrl);
                if (!manager.IsInstalled) return null;
                var pending = VelopackUpdatePackage.Pending(manager);
                return pending is null
                    ? null
                    : new UpdateAvailability(true, pending.Version.ToNormalizedString(), Ready: true);
            }
            catch { return null; }
        }
    }

    public async ValueTask<bool> PrepareAsync(string feedUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(feedUrl) || !CanApply) return false;

        try
        {
            var manager = CreateManager(feedUrl);
            if (!manager.IsInstalled) return false;

            var pending = await VelopackUpdatePackage
                .EnsurePendingAsync(manager, ct)
                .ConfigureAwait(false);
            return pending is not null;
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

    private static UpdateManager CreateManager(string feedUrl) =>
        new(VelopackUpdateSource.CreateSourceFor(feedUrl), new UpdateOptions(), locator: null);
}
