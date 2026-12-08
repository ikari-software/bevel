using Velopack;

namespace Bevel.App.Updates;

/// <summary>
/// The launcher side of UPD-03 (bevel-ym0): download if needed, tell Velopack's updater to wait for
/// this process to exit, then let the launcher's normal ordered teardown run.
///
/// This is deliberately called from the launcher, not a UI child: the launcher is the process whose
/// exit means the whole shell is down, and Update.exe's 60s wait is bounded against it. Starting the
/// updater from the taskbar would apply files while core/taskbar were still running.
/// </summary>
internal static class VelopackUpdateApplier
{
    /// <summary>How long the launcher will wait for the click-before-download fallback before giving up
    /// and restarting normally. A background feed request has no user waiting on it; this path does.</summary>
    internal static readonly TimeSpan DownloadDeadline = TimeSpan.FromMinutes(2);

    /// <summary>Returns true once the updater has been armed; the caller must then stop the shell and
    /// exit. False means "no applicable update" (dev/portable, no package, or a failure) and the caller
    /// should fall back to a normal restart.</summary>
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

            // The core normally pre-downloads. If it has not, the launcher is the last chance — but the
            // user is already waiting on a restart, so bound the fallback instead of hanging the shell.
            using var deadline = new CancellationTokenSource(DownloadDeadline);
            var pending = VelopackUpdatePackage
                .EnsurePendingAsync(manager, deadline.Token, log)
                .GetAwaiter().GetResult();
            if (pending is null)
            {
                log?.Invoke("update: click-before-download did not produce a package");
                return false;
            }

            // Arms Update.exe to wait up to 60s for this process to exit, apply, and relaunch the
            // shell with the same args. The launcher then tears its children down and returns.
            manager.WaitExitThenApplyUpdates(pending, silent: false, restart: true, restartArgs);
            log?.Invoke($"update: armed {pending.Version} for apply-on-exit");
            return true;
        }
        catch (OperationCanceledException)
        {
            log?.Invoke($"update: click-before-download exceeded {DownloadDeadline.TotalMinutes:0} min; restarting normally");
            return false;
        }
        catch (Exception ex)
        {
            log?.Invoke($"update: apply failed ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }
}
