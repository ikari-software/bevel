using Velopack;

namespace Bevel.App.Updates;

/// <summary>
/// The launcher side of UPD-03 (bevel-ym0): tell Velopack's updater to wait for
/// this process to exit, then let the launcher's normal ordered teardown run.
///
/// This is deliberately called from the launcher, not a UI child: the launcher is the process whose
/// exit means the whole shell is down, and Update.exe's 60s wait is bounded against it. Starting the
/// updater from the taskbar would apply files while core/taskbar were still running.
/// </summary>
internal static class VelopackUpdateApplier
{
    /// <summary>Only stop the shell once the updater is armed. A stale offer or an apply failure
    /// leaves the current session running.</summary>
    public static bool TryApply(string feedUrl, string[] restartArgs, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(feedUrl))
        {
            log?.Invoke("update: no feed URL; cannot apply");
            return false;
        }

        try
        {
            var manager = new UpdateManager(
                VelopackUpdateSource.CreateSourceFor(feedUrl), new UpdateOptions(), locator: null);
            if (!manager.IsInstalled)
            {
                log?.Invoke("update: this build is not Velopack-installed; cannot apply");
                return false;
            }

            // Core must have verified the package before the UI can offer it. Recheck on disk
            // before stopping anything, without another network request or download on click.
            var pending = VelopackUpdatePackage.Pending(manager);
            if (pending is null)
            {
                log?.Invoke("update: no newer package pending");
                return false;
            }

            // Arms Update.exe to wait up to 60s for this process to exit, apply, and relaunch the
            // shell with the same args. The launcher then tears its children down and returns.
            manager.WaitExitThenApplyUpdates(pending, silent: false, restart: true, restartArgs);
            log?.Invoke($"update: armed {pending.Version} for apply-on-exit");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"update: apply failed ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }
}
