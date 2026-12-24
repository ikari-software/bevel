namespace Bevel.App.Uninstall;

internal enum UninstallOs { MacOS, Windows, Linux }

internal enum UninstallActionKind
{
    StopShell,
    RestoreDock,
    DisableLoginItem,
    UnregisterBundle,
    ResetTcc,
    DeletePath,
    DeleteIfEmpty,
    PrintHint,
}

/// <summary>One uninstall step: what to do (<see cref="Kind"/>), what it applies to
/// (<see cref="Target"/> — a path, pid file, bundle id list, …) and a human-readable line.</summary>
internal sealed record UninstallAction(UninstallActionKind Kind, string Target, string Description);

/// <summary>
/// The machine paths the uninstaller touches, abstracted so tests root everything in a temp dir —
/// <c>BevelConfigDir.Path</c> resolves the developer's REAL config dir and throws in a test host.
/// </summary>
internal sealed class UninstallEnvironment
{
    public const string BundleId = Bevel.Core.AppInfo.BundleId;
    public const string HelperBundleId = "pl.ikari.bevel.helper";

    /// <summary><c>~/.config/bevel</c>: settings.db, shell.lock(+pid), sockets.</summary>
    public required string ConfigDir { get; init; }
    public UninstallOs Os { get; init; } = OperatingSystem.IsMacOS() ? UninstallOs.MacOS
        : OperatingSystem.IsWindows() ? UninstallOs.Windows : UninstallOs.Linux;
    /// <summary>What Bevel recorded before hiding the Dock (<c>~/.bevel/dock-claimed.json</c>) or the
    /// Windows taskbar (<c>%LOCALAPPDATA%\bevel\win-taskbar-claimed.json</c>).</summary>
    public required string DockMarkerFile { get; init; }
    /// <summary>Per-user runtime root (tmp on macOS/Linux): bevel-core/-filers/-health/-helper + logs.</summary>
    public required string RuntimeRoot { get; init; }
    /// <summary>Where <see cref="RestartDiag"/> writes: the temp folder, which on Windows is not the runtime root.</summary>
    public required string LogDir { get; init; }
    /// <summary>Linux: the "launch at login" entry in the autostart folder; empty elsewhere.</summary>
    public string AutostartFile { get; init; } = "";
    /// <summary>What Bevel leaves outside its own folders: downloaded updates, the updater's log, the libraries that
    /// the single-file programs unpack and, on a Mac, the preferences file that the system keeps for each app.</summary>
    public IReadOnlyList<string> CacheDirs { get; init; } = [];
    /// <summary>The running .app bundle (for <c>lsregister -u</c>); empty when run via dotnet.</summary>
    public required string AppBundlePath { get; init; }
    public bool KeepSettings { get; init; }

    /// <summary>Held for as long as a shell runs (<see cref="Supervision.ShellInstanceLock"/>); the
    /// launcher's pid is in <c>shell.lock.pid</c> beside it.</summary>
    public string LockFile => Path.Combine(ConfigDir, "shell.lock");

    public static UninstallEnvironment Production(bool keepSettings)
    {
        var exe = Environment.ProcessPath;
        // …/Bevel.app/Contents/MacOS/Bevel → the bundle is three levels up; anything else
        // (dotnet run, tests) has no bundle to unregister.
        var bundle = string.IsNullOrEmpty(exe) ? "" :
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(exe)!, "..", "..", ".."));
        if (!bundle.EndsWith(".app", StringComparison.Ordinal)) bundle = "";
        return new UninstallEnvironment
        {
            ConfigDir = Bevel.Core.BevelConfigDir.Path,
            DockMarkerFile = OperatingSystem.IsWindows()
                ? Path.Combine(BevelRuntimeDir.Root, "win-taskbar-claimed.json")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bevel", "dock-claimed.json"),
            RuntimeRoot = BevelRuntimeDir.Root,
            LogDir = Bevel.Core.Diagnostics.CrashLog.TraceDir,
            AppBundlePath = bundle,
            AutostartFile = OperatingSystem.IsLinux() ? Bevel.Core.LogindShellSession.DefaultAutostartFile : "",
            CacheDirs = OperatingSystem.IsWindows() ? UnpackedIn(Path.GetTempPath()) : CachesIn(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), OperatingSystem.IsMacOS()),
            KeepSettings = keepSettings,
        };
    }

    /// <summary>The update folder is Velopack's, named after our package id.</summary>
    internal static string[] CachesIn(string home, bool mac) => mac
        ?
        [
            Path.Combine(home, "Library", "Caches", "velopack", "BevelDesktop"),
            Path.Combine(home, "Library", "Logs", "velopack_BevelDesktop.log"),
            Path.Combine(home, "Library", "Preferences", BundleId + ".plist"),
            Path.Combine(home, "Library", "Preferences", HelperBundleId + ".plist"),
            .. UnpackedIn(home, "Bevel"),
        ]
        : ["/var/tmp/velopack/BevelDesktop", .. UnpackedIn(home)];

    /// <summary>.NET unpacks into a <c>.net</c> folder: in the temp folder on Windows, in the home folder elsewhere.</summary>
    internal static string[] UnpackedIn(string folder, string app = "Bevel.App") =>
        [Path.Combine(folder, ".net", app), Path.Combine(folder, ".net", "bevelctl")];
}

/// <summary>
/// Builds the ordered uninstall plan (ENG-040, bevel-q3l). PURE apart from reading which optional
/// markers exist (dock marker, bundle path) — every path comes from the
/// <see cref="UninstallEnvironment"/>, so tests run against a temp dir. Order: stop the running
/// shell first (so nothing re-writes state while we clean), then hand back machine-level
/// registrations, then delete what Bevel wrote, then the manual last step. The app never deletes
/// its own bundle.
/// </summary>
internal static class UninstallPlan
{
    public static IReadOnlyList<UninstallAction> Build(UninstallEnvironment env)
    {
        bool mac = env.Os == UninstallOs.MacOS, windows = env.Os == UninstallOs.Windows;
        var actions = new List<UninstallAction>
        {
            new(UninstallActionKind.StopShell, env.LockFile, "Ask the running shell to quit and wait for it"),
        };
        if (env.Os != UninstallOs.Linux && File.Exists(env.DockMarkerFile))
            actions.Add(new(UninstallActionKind.RestoreDock, env.DockMarkerFile, windows
                ? "Bring back the Windows taskbar if Bevel left it hidden"
                : "Restore the macOS Dock autohide value Bevel captured in the marker, then remove the marker"));
        if (mac)
        {
            actions.Add(new(UninstallActionKind.DisableLoginItem, "Bevel", "Remove Bevel from Login Items"));
            if (env.AppBundlePath.Length > 0)
                actions.Add(new(UninstallActionKind.UnregisterBundle, env.AppBundlePath,
                    "lsregister -u the bundle: drop the bevel:// and public.folder LaunchServices registration"));
            actions.Add(new(UninstallActionKind.ResetTcc,
                $"{UninstallEnvironment.BundleId} {UninstallEnvironment.HelperBundleId}",
                "tccutil reset All for both bundle ids: clear the Accessibility / Screen Recording grants"));
        }
        else if (windows)
            actions.Add(new(UninstallActionKind.DisableLoginItem, "Bevel",
                "Remove Bevel's sign-in entries and its restore shortcut in the Start menu"));

        void Delete(string path, string description) =>
            actions.Add(new(UninstallActionKind.DeletePath, path, description));

        if (env.AutostartFile.Length > 0)
            Delete(env.AutostartFile, "Stop starting Bevel at login (delete its autostart entry)");

        if (!env.KeepSettings)
            Delete(env.ConfigDir, "Delete the config dir (settings.db, shell.lock, sockets)");
        if (!windows && Path.GetDirectoryName(env.DockMarkerFile) is { Length: > 0 } bevelDir)
            Delete(bevelDir, "Delete ~/.bevel (dock-claimed marker)");
        foreach (var d in new[] { "bevel-core", "bevel-filers", "bevel-health", "bevel-surfaces", "bevel-helper" })
            if (d != "bevel-helper" || !windows)
                Delete(Path.Combine(env.RuntimeRoot, d), $"Delete the {d} runtime dir (sockets, token, heartbeats, icon pool)");
        if (windows)
            Delete(Path.Combine(env.RuntimeRoot, "logs"), "Delete the logs folder");
        if (env.Os == UninstallOs.Linux)
            Delete(env.LogDir, "Delete the logs folder");
        else
        {
            Delete(Path.Combine(env.LogDir, "bevel-restart.log"), "Delete the restart diag log");
            Delete(Path.Combine(env.LogDir, "bevel-filer-*.log"), "Delete per-filer stderr logs");
        }
        foreach (var cache in env.CacheDirs)
            Delete(cache, "Delete downloaded updates, unpacked libraries and other leftovers");
        // It can still hold the record of a hidden taskbar that could not be brought back.
        var parent = windows ? env.RuntimeRoot : env.Os == UninstallOs.Linux ? Path.GetDirectoryName(env.LogDir) : null;
        if (!string.IsNullOrEmpty(parent))
            actions.Add(new(UninstallActionKind.DeleteIfEmpty, parent, "Delete Bevel's data folder if nothing is left in it"));
        actions.Add(env.Os switch
        {
            UninstallOs.MacOS => new(UninstallActionKind.PrintHint, "Bevel.app",
                "Now move Bevel.app to the Trash — the app never deletes its own bundle"),
            UninstallOs.Windows => new(UninstallActionKind.PrintHint, "Settings > Apps",
                "Now uninstall Bevel Desktop in Settings > Apps, or delete the folder if you use the portable copy"),
            _ => new(UninstallActionKind.PrintHint, "Bevel",
                "Now delete the AppImage or the folder you unpacked"),
        });
        return actions;
    }
}
