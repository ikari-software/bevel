namespace Bevel.App.Updates;

/// <summary>What a Velopack install on Windows allows this user to do.</summary>
internal static class InstallRoot
{
    /// <summary>The folder an update replaces (Update.exe sits beside <c>current</c>), or null when this
    /// is not a Windows Velopack install.</summary>
    internal static string? Find(string baseDirectory, bool windows)
    {
        if (!windows) return null;
        var root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)));
        return root is not null && File.Exists(Path.Combine(root, "Update.exe")) ? root : null;
    }

    /// <summary>True for an all-users install seen by a standard user: Windows asks for an administrator
    /// before the files can change. Writes a probe file, so keep it off the UI thread.</summary>
    internal static bool NeedsAdministrator(string baseDirectory, bool windows)
    {
        if (Find(baseDirectory, windows) is not { } root) return false;
        try
        {
            using var probe = new FileStream(Path.Combine(root, $".bevel-write-test-{Environment.ProcessId}"),
                FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    internal static bool NeedsAdministrator() =>
        NeedsAdministrator(AppContext.BaseDirectory, OperatingSystem.IsWindows());

    /// <summary>A pending update is applied at start only by the one launcher that owns the shell, and only
    /// when that needs no administrator prompt. Otherwise it waits for "Restart to update".</summary>
    internal static bool MayApplyAtStart(bool holdsInstanceLock, bool needsAdministrator) =>
        holdsInstanceLock && !needsAdministrator;
}
