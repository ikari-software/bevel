using System.Runtime.Versioning;

namespace Bevel.Pal.Windows;

/// <summary>Undoes what Bevel leaves in Windows outside its own folders. Shared by the installer's
/// uninstall hook and <c>--uninstall</c>. Each step is independent, so one failure cannot keep the rest.</summary>
public static class WindowsUninstall
{
    /// <summary>The steps that failed, in words; empty when everything was undone.</summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<string> Cleanup()
    {
        var failed = new List<string>();
        void Try(string what, Action step)
        {
            try { step(); }
            catch (Exception ex) { failed.Add($"{what}: {ex.Message}"); }
        }

        if (Environment.ProcessPath is { Length: > 0 } exe)
            Try("sign-in entries", () => WindowsShellSession.ForgetRegistrationsOf(exe));
        Try("Start menu shortcut", WindowsRestoreShortcut.Remove);
        Try("Windows taskbar", RestoreTaskbar);
        return failed;
    }

    /// <summary>The controller's constructor puts back a taskbar an earlier session left hidden.</summary>
    public static void RestoreTaskbar() => new WindowsDockController().Dispose();

    /// <summary>True when a registry command line runs <paramref name="exe"/>, quoted or with arguments.
    /// Another copy of Bevel, or another program, does not match.</summary>
    internal static bool PointsAt(string? command, string exe)
    {
        var text = command?.Trim() ?? "";
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 0 && text[1..end].Equals(exe, StringComparison.OrdinalIgnoreCase);
        }
        return text.StartsWith(exe, StringComparison.OrdinalIgnoreCase)
            && (text.Length == exe.Length || text[exe.Length] == ' ');
    }
}
