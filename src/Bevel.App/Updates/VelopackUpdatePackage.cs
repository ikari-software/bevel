using Velopack;

namespace Bevel.App.Updates;

/// <summary>
/// The one pending-package workflow shared by the background preparer and the launcher's
/// click-before-download fallback (bevel-ym0). Keeping it in one place means the two callers cannot
/// drift on what "ready" means: a package already pending is returned as-is, otherwise the feed is
/// checked and the newest package downloaded.
/// </summary>
internal static class VelopackUpdatePackage
{
    public static async ValueTask<VelopackAsset?> EnsurePendingAsync(
        UpdateManager manager, CancellationToken ct, Action<string>? log = null)
    {
        var pending = manager.UpdatePendingRestart;
        if (pending is not null) return pending;

        log?.Invoke("update: no pending package; checking the feed");
        var info = await manager.CheckForUpdatesAsync().WaitAsync(ct).ConfigureAwait(false);
        if (info is null)
        {
            log?.Invoke("update: feed reports nothing newer");
            return null;
        }

        await manager
            .DownloadUpdatesAsync(info, _ => { }, ct)
            .WaitAsync(ct)
            .ConfigureAwait(false);

        pending = manager.UpdatePendingRestart;
        if (pending is null)
            log?.Invoke("update: download finished but no package is pending");
        return pending;
    }
}
