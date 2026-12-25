using System.ComponentModel;
using System.Diagnostics;

namespace Bevel.Taskbar;

/// <summary>Opens things with whatever the host uses for them: <c>open</c> on macOS, the shell on
/// Windows, <c>xdg-open</c> on Linux. Starting a program can take seconds, so it never runs on the
/// caller's thread.</summary>
internal static class SystemOpen
{
    internal enum Place { Settings, Network, Printers, DateTime, TaskManager }

    /// <summary>What opens an OS settings page, or null where no single command does it.</summary>
    internal static ProcessStartInfo? For(Place place)
    {
        if (OperatingSystem.IsWindows())
            return Shell(place switch
            {
                Place.Settings => "control.exe",
                Place.Network => "ms-settings:network",
                Place.DateTime => "ms-settings:dateandtime",
                Place.TaskManager => "taskmgr.exe",
                _ => "ms-settings:printers",
            });
        if (OperatingSystem.IsMacOS())
            return place switch
            {
                Place.Settings => Direct("/usr/bin/open", "-b", "com.apple.systempreferences"),
                Place.Network => Direct("/usr/bin/open", "x-apple.systempreferences:com.apple.Network-Settings.extension"),
                Place.DateTime => Direct("/usr/bin/open", "x-apple.systempreferences:com.apple.preference.datetime"),
                Place.TaskManager => Direct("/usr/bin/open", "-a", "Activity Monitor"),
                _ => Direct("/usr/bin/open", "x-apple.systempreferences:com.apple.Print-Scan-Settings.extension"),
            };
        return null;   // every Linux desktop has its own
    }

    internal static ProcessStartInfo Url(string url) =>
        OperatingSystem.IsWindows() ? Shell(url) : Direct(OperatingSystem.IsMacOS() ? "/usr/bin/open" : "xdg-open", url);

    /// <summary>What starts a line typed into Run, or null when it is empty.</summary>
    internal static ProcessStartInfo? Run(string? input)
    {
        if (OperatingSystem.IsMacOS())
            return RunResolver.Resolve(input) is { } args ? Direct("/usr/bin/open", args) : null;
        if (RunResolver.Split(input, OperatingSystem.IsWindows()) is not { } line) return null;
        if (OperatingSystem.IsWindows()) return Shell(line.Target, line.Arguments);
        if (line.IsProgram)
            return new ProcessStartInfo(line.Target, line.Arguments) { UseShellExecute = false, WorkingDirectory = Home };
        return Direct("xdg-open", line.Target);
    }

    /// <summary>Starts it off-thread. Returns null on success, or a sentence to show the user.</summary>
    internal static Task<string?> StartAsync(ProcessStartInfo what, string name) => Task.Run(() =>
    {
        try
        {
            using var process = Process.Start(what);
            // `open` starts nothing itself: it reports through its exit code whether it found the target.
            if (OperatingSystem.IsMacOS() && process is not null && process.WaitForExit(5000) && process.ExitCode != 0)
                return $"Bevel can't find '{name}'. Check the spelling and try again.";
            return null;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223 && OperatingSystem.IsWindows())
        {
            return null;   // the user said no to the administrator prompt
        }
        catch (Win32Exception e) when (e.NativeErrorCode is 2 or 3)
        {
            return $"Bevel can't find '{name}'. Check the spelling and try again.";
        }
        catch (Exception e)
        {
            TaskbarLog.Swallowed("Open", e);
            return $"Bevel can't open '{name}'. {e.Message}";
        }
    });

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static ProcessStartInfo Shell(string target, string arguments = "") =>
        // Home, not Bevel's own folder: a program left open would block the next update.
        new(target, arguments) { UseShellExecute = true, WorkingDirectory = Home };

    private static ProcessStartInfo Direct(string program, params string[] arguments)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }
}
