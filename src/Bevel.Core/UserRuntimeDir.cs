namespace Bevel.Core;

/// <summary>The folder for this user's sockets, shared memory and other files of one session. Both the app and
/// the taskbar library need it, so it lives here.</summary>
public static class UserRuntimeDir
{
    /// <summary>Windows: <c>%LOCALAPPDATA%\bevel</c>. Linux: <c>$XDG_RUNTIME_DIR</c>, or a folder in the user's
    /// home without one, since all users share <c>/tmp</c>. macOS: the temp folder, which is per user.</summary>
    public static string Root { get; } =
        OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "bevel")
        : OperatingSystem.IsLinux() ? LinuxRoot(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Directory.Exists)
        : Path.GetTempPath();

    internal static string LinuxRoot(string? runtimeDir, string home, Func<string, bool> exists)
        => runtimeDir is { Length: > 0 } && runtimeDir[0] == '/' && exists(runtimeDir) ? runtimeDir : home + "/.cache/bevel";
}
