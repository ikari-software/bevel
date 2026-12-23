using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Bevel.App.Uninstall;

/// <summary><c>Bevel.App.exe --restore-shell</c>: undoes the sign-in registrations and says so on screen,
/// because the Start-menu shortcut that runs it has no console.</summary>
internal static class RestoreShell
{
    internal const string Done =
        "Windows will use its own desktop at the next sign-in, and Bevel no longer starts when you sign in.";

    /// <param name="hasOutput">A caller is reading stdout, so print and never wait on a dialog.</param>
    /// <param name="show">Text, and whether to ask Yes/No. True = Yes.</param>
    /// <returns>The process exit code.</returns>
    internal static int Run(Action clear, bool hasOutput, Func<bool> explorerRunning,
        Func<string, bool, bool> show, Action startExplorer, Action<string> print)
    {
        try { clear(); }
        catch (Exception ex)
        {
            var failed = $"The Windows shell could not be restored: {ex.Message}";
            print(failed);
            if (!hasOutput) show(failed, false);
            return 1;
        }

        if (hasOutput)
        {
            print(Done + (explorerRunning() ? "" : " Run explorer.exe to get the Windows desktop back now."));
            return 0;
        }
        if (explorerRunning())
        {
            show(Done, false);
            return 0;
        }
        if (!show(Done + "\n\nThe Windows desktop is not running. Start it now?", true)) return 0;
        try { startExplorer(); }
        catch (Exception ex)
        {
            show($"The Windows desktop could not be started: {ex.Message}\n\n" +
                 "Press Ctrl+Alt+Del, open Task Manager and run explorer.exe.", false);
            return 1;
        }
        return 0;
    }

    internal static int RunOnWindows()
    {
        var session = new Bevel.Pal.Windows.WindowsShellSession();
        return Run(
            clear: () =>
            {
                session.UnregisterAsync().GetAwaiter().GetResult();
                session.SetRunAtLoginAsync(false).GetAwaiter().GetResult();
            },
            hasOutput: GetFileType(GetStdHandle(-11)) != 0,
            explorerRunning: () => GetShellWindow() != IntPtr.Zero,
            show: (text, ask) => MessageBoxW(IntPtr.Zero, text, "Restore Windows shell",
                (ask ? 0x4u : 0x0u) | 0x40u) == 6, // MB_YESNO or MB_OK, MB_ICONINFORMATION; IDYES
            startExplorer: () => Process.Start(new ProcessStartInfo(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            {
                UseShellExecute = false,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            })?.Dispose(),
            print: Console.WriteLine);
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(IntPtr handle);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr hwnd, string text, string caption, uint type);
}
