using Bevel.Pal.Abstractions;

namespace Bevel.Core;

/// <summary>Lock, log off, restart and shut down on Linux through systemd-logind, and "launch at login"
/// through the autostart folder that all desktops share.</summary>
public sealed class LogindShellSession : IShellSession
{
    private readonly string _autostartFile;

    public LogindShellSession() : this(ConfigHome()) { }

    internal LogindShellSession(string configHome) => _autostartFile = AutostartIn(configHome);

    /// <summary>The "launch at login" entry of this user. The uninstaller removes it.</summary>
    public static string DefaultAutostartFile => AutostartIn(ConfigHome());

    private static string AutostartIn(string configHome) => Path.Combine(configHome, "autostart", "bevel.desktop");

    /// <summary>Not available where systemd does not run. The Shut Down window then offers only Bevel's own entries.</summary>
    public Capabilities Capabilities { get; } = Capabilities.None with { Available = Directory.Exists("/run/systemd/system") };

    public ValueTask<bool> IsRegisteredAsShellAsync(CancellationToken ct = default) => new(false);
    public Task RegisterAsShellAsync(CancellationToken ct = default) => throw new NotSupportedException("Bevel cannot be the desktop shell on Linux.");
    public Task UnregisterAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task LogOutAsync(LogoutKind kind, CancellationToken ct = default)
    {
        var command = Command(kind, Environment.GetEnvironmentVariable("XDG_SESSION_ID"));
        return XdgFileOpener.RunAsync(command[0], command.Skip(1), _ => "The system refused.", ct);
    }

    internal static string[] Command(LogoutKind kind, string? sessionId) => kind switch
    {
        LogoutKind.Restart => ["systemctl", "reboot"],
        LogoutKind.Shutdown => ["systemctl", "poweroff"],
        _ when string.IsNullOrEmpty(sessionId) => throw new InvalidOperationException("Bevel does not know which session it runs in."),
        LogoutKind.Lock => ["loginctl", "lock-session", sessionId],
        _ => ["loginctl", "terminate-session", sessionId],
    };

    public ValueTask<bool> IsRunAtLoginEnabledAsync(CancellationToken ct = default) => new(File.Exists(_autostartFile));

    public Task SetRunAtLoginAsync(bool enabled, CancellationToken ct = default) => Task.Run(() =>
    {
        if (!enabled) { File.Delete(_autostartFile); return; }
        // An AppImage runs from a temporary mount. APPIMAGE is the file that the user keeps.
        var program = Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 } image ? image : Environment.ProcessPath!;
        Directory.CreateDirectory(Path.GetDirectoryName(_autostartFile)!);
        File.WriteAllText(_autostartFile, AutostartEntry(program));
    }, ct);

    internal static string AutostartEntry(string program)
    {
        // The file format reads a backslash twice: once for the value and once inside the quotes.
        var quoted = program.Replace("%", "%%").Replace(@"\", @"\\\\").Replace("\"", "\\\\\"").Replace("$", @"\\$").Replace("`", @"\\`");
        return $"[Desktop Entry]\nType=Application\nName=Bevel\nExec=\"{quoted}\"\n";
    }

    private static string ConfigHome() =>
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } set && Path.IsPathRooted(set) ? set
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");

    public event EventHandler? SessionChanged { add { } remove { } }
}
