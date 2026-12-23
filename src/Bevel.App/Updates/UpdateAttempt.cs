using Velopack;

namespace Bevel.App.Updates;

/// <summary>Remembers which version "Restart to update" was installing, so the next start can tell the
/// user when the old version came back instead.</summary>
internal sealed class UpdateAttempt(string configDir)
{
    private readonly string _path = Path.Combine(configDir, "update-attempt.txt");

    public void Record(string version)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* only costs the notice */ }
    }

    public void Clear()
    {
        try { File.Delete(_path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The version that failed to install, or null. Reports each attempt once.</summary>
    public string? TakeFailure(string runningVersion)
    {
        try
        {
            if (!File.Exists(_path)) return null;
            var target = File.ReadAllText(_path).Trim();
            Clear();
            return SemanticVersion.TryParse(target, out var wanted)
                && SemanticVersion.TryParse(runningVersion, out var running)
                && wanted > running ? target : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string FailedText(string target, string running, string log) =>
        $"Bevel couldn’t update to {target} and is still on {running}. To try again, choose Restart to update in Start. Details: {log}";

    internal static string NotStartedText(string log) =>
        $"The update couldn’t start. Bevel is still running. Details: {log}";

    /// <summary>Velopack's own log when there is one, since its updater does the file swap.</summary>
    internal static string LogPath(string velopackLogDir, string fallback)
    {
        try
        {
            return new DirectoryInfo(velopackLogDir).EnumerateFiles("velopack*.log")
                .MaxBy(f => f.LastWriteTimeUtc)?.FullName ?? fallback;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return fallback; }
    }

    internal static string LogPath() => LogPath(
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "velopack")
            : OperatingSystem.IsMacOS()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs")
                : Path.GetTempPath(),
        RestartDiag.LogPath);
}
