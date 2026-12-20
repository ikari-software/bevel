using Velopack;

namespace Bevel.App.Updates;

/// <summary>Only a newer full build on the stable channel can be offered or applied.</summary>
internal static class VelopackUpdatePackage
{
    internal static bool IsNewerFullPackage(VelopackAsset? package, SemanticVersion? current) =>
        current is not null
        && package is { Type: VelopackAssetType.Full, Version.IsPrerelease: false }
        && package.Version > current;

    public static VelopackAsset? Pending(UpdateManager manager)
    {
        var pending = manager.UpdatePendingRestart;
        return IsNewerFullPackage(pending, manager.CurrentVersion) ? pending : null;
    }

    public static async ValueTask<VelopackAsset?> EnsurePendingAsync(
        UpdateManager manager, CancellationToken ct, Action<string>? log = null)
    {
        var pending = Pending(manager);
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

        pending = Pending(manager);
        if (pending is null)
            log?.Invoke("update: download finished but no package is pending");
        return pending;
    }
}
