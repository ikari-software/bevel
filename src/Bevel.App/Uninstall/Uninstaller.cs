using System.Diagnostics;
using System.Text.Json;
using Bevel.App.Supervision;

namespace Bevel.App.Uninstall;

/// <summary>
/// Executes an <see cref="UninstallPlan"/> (bevel-q3l). Prints one line per action and never throws:
/// an uninstall is best-effort, so a failing step is reported and the rest still run. The exception is a
/// shell that will not stop: deleting its settings under it would only bring half of them back. With
/// <paramref name="dryRun"/> nothing is executed — only printed. Runs BEFORE any UI/DI exists, so it
/// works when the shell is dead; that also makes blocking waits fine here.
/// </summary>
internal static class Uninstaller
{
    // The launcher gives its monitor 8 s and its gate 5 s before it stops the children.
    private static readonly TimeSpan StopShellTimeout = TimeSpan.FromSeconds(25);

    /// <returns>False when a step failed.</returns>
    public static async Task<bool> RunAsync(IReadOnlyList<UninstallAction> plan, bool dryRun, CancellationToken ct = default,
        Func<UninstallAction, Task>? execute = null)
    {
        execute ??= action => ExecuteAsync(action, ct);
        var ok = true;
        foreach (var action in plan)
        {
            var line = $"{(dryRun ? "[dry-run] " : "")}{action.Description}  ->  {action.Target}";
            try
            {
                if (!dryRun)
                    await execute(action).ConfigureAwait(false);
                Console.WriteLine($"{line}  ok");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{line}  FAILED: {ex.Message}");
                ok = false;
                if (action.Kind != UninstallActionKind.StopShell) continue;
                Console.WriteLine("Bevel is still running, so nothing was removed. Quit it from Start, then try again.");
                break;
            }
        }
        return ok;
    }

    private static async Task ExecuteAsync(UninstallAction action, CancellationToken ct)
    {
        switch (action.Kind)
        {
            case UninstallActionKind.StopShell:
                await StopShellAsync(action.Target, ct).ConfigureAwait(false);
                break;
            case UninstallActionKind.RestoreDock:
                RestoreDock(action.Target);
                break;
            case UninstallActionKind.DisableLoginItem:
                DisableLoginItem();
                break;
            case UninstallActionKind.UnregisterBundle:
                await RunAsync(LsRegister, $"-u \"{action.Target}\"", ct).ConfigureAwait(false);
                break;
            case UninstallActionKind.ResetTcc:
                foreach (var id in action.Target.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    await RunAsync("tccutil", $"reset All \"{id}\"", ct).ConfigureAwait(false);
                break;
            case UninstallActionKind.DeletePath:
                DeletePath(action.Target);
                break;
            case UninstallActionKind.DeleteIfEmpty:
                DeleteIfEmpty(action.Target);
                break;
            case UninstallActionKind.PrintHint:
                break; // printed by the caller line
        }
    }

    /// <summary>Not on PATH, so it needs its full path.</summary>
    internal const string LsRegister = "/System/Library/Frameworks/CoreServices.framework/Frameworks/" +
        "LaunchServices.framework/Support/lsregister";

    /// <summary>Never kills: only a launcher that stops by itself brings back the Dock or the Windows
    /// taskbar and saves its settings. On Unix SIGTERM reaches it. Windows has no such signal, so the quit
    /// marker its supervisor watches asks instead.</summary>
    private static async Task StopShellAsync(string lockFile, CancellationToken ct)
    {
        try
        {
            await StopShellAsync(() => ShellInstanceLock.IsHeld(lockFile), async () =>
            {
                var pid = OperatingSystem.IsWindows() ? 0 : ShellInstanceLock.ReadIncumbentPid(lockFile);
                if (pid > 0) await RunAsync("kill", $"-TERM {pid}", ct).ConfigureAwait(false);
                else QuitRequest.Write();
            }, StopShellTimeout, ct).ConfigureAwait(false);
        }
        finally { QuitRequest.Clear(); }
    }

    /// <summary>The lock, not the pid, says whether a shell runs: a pid left by a crash can belong to
    /// another program by now.</summary>
    internal static async Task StopShellAsync(Func<bool> running, Func<Task> askToQuit, TimeSpan timeout, CancellationToken ct)
    {
        if (!running()) return;
        await askToQuit().ConfigureAwait(false);
        var waited = Stopwatch.StartNew();
        while (running())
        {
            if (waited.Elapsed > timeout) throw new TimeoutException("Bevel did not quit in time");
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Port of the marker-read in <c>packaging/macos/bevel-recover.sh</c>: the marker holds
    /// the autohide value Bevel captured BEFORE hiding the Dock — honour it rather than assuming the
    /// user wants the Dock visible.</summary>
    private static void RestoreDock(string markerFile)
    {
        // The shell that just quit has usually restored it. Without the marker the user's own value is unknown.
        if (!File.Exists(markerFile)) return;
        if (OperatingSystem.IsWindows()) Bevel.Pal.Windows.WindowsUninstall.RestoreTaskbar();
        if (!OperatingSystem.IsMacOS()) return;
        var want = "false";
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(markerFile));
            want = doc.RootElement.TryGetProperty("autohide", out var a) && a.ValueKind == JsonValueKind.True
                ? "true" : "false";
        }
        catch { /* unreadable marker — fall back to visible */ }
        RunSync("defaults", $"write com.apple.dock autohide -bool {want}");
        RunSync("killall", "Dock");
        try { File.Delete(markerFile); } catch { }
    }

    private static void DisableLoginItem()
    {
        if (OperatingSystem.IsMacOS())
            RunSync("osascript", "-e 'tell application \"System Events\" to delete login item \"Bevel\"'");
        else if (OperatingSystem.IsWindows()
                 && Bevel.Pal.Windows.WindowsUninstall.Cleanup() is { Count: > 0 } failed)
            throw new InvalidOperationException(string.Join("; ", failed));
    }

    internal static void DeleteIfEmpty(string folder)
    {
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    /// <summary>For the uninstaller in Windows Settings, which keeps the user's settings but not these.</summary>
    public static void DeleteTemporaryFiles()
    {
        var temp = Path.GetTempPath();
        foreach (var path in (string[])[.. UninstallEnvironment.UnpackedIn(temp),
                     Path.Combine(temp, "bevel-restart.log"), Path.Combine(temp, "bevel-filer-*.log")])
        {
            try { DeletePath(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a temp file in use */ }
        }
    }

    private static void DeletePath(string target)
    {
        // A trailing glob (bevel-filer-*.log) expands against its directory; everything else is a
        // literal file or directory. Missing targets are fine — nothing to remove.
        var dir = Path.GetDirectoryName(target);
        var pattern = Path.GetFileName(target);
        if (!string.IsNullOrEmpty(dir) && pattern.IndexOfAny(new[] { '*', '?' }) >= 0)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.GetFiles(dir, pattern))
                File.Delete(f);
            return;
        }
        if (File.Exists(target)) File.Delete(target);
        else if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
    }

    private static void RunSync(string file, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (p is null) throw new InvalidOperationException($"could not start {file}");
        p.WaitForExit();
    }

    private static async Task RunAsync(string file, string args, CancellationToken ct)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (p is null) throw new InvalidOperationException($"could not start {file}");
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
    }
}
