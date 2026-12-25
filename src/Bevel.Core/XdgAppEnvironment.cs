using Bevel.Pal.Abstractions;

namespace Bevel.Core;

/// <summary>The installed programs on Linux, read from the .desktop files that every desktop uses. Bevel
/// cannot see running programs there yet, so that list is empty.</summary>
public sealed class XdgAppEnvironment(XdgFileOpener files) : IAppEnvironment
{
    public ValueTask<IReadOnlyList<RunningApp>> GetRunningAppsAsync(CancellationToken ct = default) => new([]);

    public async ValueTask<IReadOnlyList<InstalledApp>> EnumerateInstalledAppsAsync(CancellationToken ct = default)
        => await Task.Run(files.InstalledApps, ct).ConfigureAwait(false);

    /// <param name="appIdOrPath">The name of a .desktop file, or the path of any file or folder.</param>
    public Task LaunchAsync(string appIdOrPath, CancellationToken ct = default)
        => Path.IsPathRooted(appIdOrPath) ? files.OpenPathAsync(appIdOrPath, ct) : files.LaunchAppAsync(appIdOrPath, ct);

    // Nothing watches for changes yet.
    public event EventHandler<RunningApp>? AppLaunched { add { } remove { } }
    public event EventHandler<RunningApp>? AppTerminated { add { } remove { } }
    public event EventHandler<IReadOnlyList<InstalledApp>>? InstalledAppsChanged { add { } remove { } }
}
