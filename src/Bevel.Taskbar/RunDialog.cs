using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Bevel.UI;

namespace Bevel.Taskbar;

/// <summary>Win2000-style <b>Run</b> dialog, reimagined on macOS (bevel-x6pv). "Type the name of a
/// program, folder, document, or Internet resource, and Bevel will open it." Everything routes through
/// the host's own opener (<see cref="SystemOpen"/>), so a path, a folder, a URL, or an app name all just
/// work. When nothing opens, the dialog stays and says so.</summary>
public sealed class RunDialog : BevelWindow
{
    private readonly TextBox _input;
    private readonly TextBlock _problem;
    private bool _starting;

    public RunDialog()
    {
        Title = "Run";
        Width = 400;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var prompt = new TextBlock
        {
            Text = "Type the name of a program, folder, document, or Internet resource, and Bevel will open it for you.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(16, 16, 16, 8),
        };

        _input = new TextBox { Margin = new Thickness(16, 0, 16, 0), Watermark = "Open:" };
        _input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { _ = LaunchAsync(); e.Handled = true; } };
        _problem = new TextBlock
        {
            Name = "RunProblem",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(16, 8, 16, 0),
            IsVisible = false,
        };
        Avalonia.Automation.AutomationProperties.SetLiveSetting(_problem,
            Avalonia.Automation.AutomationLiveSetting.Assertive);

        var ok = new Button { Content = "Open", MinWidth = 80, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        ok.Click += (_, _) => _ = LaunchAsync();
        cancel.Click += (_, _) => Close();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var buttonBar = new Border { Child = buttons, Margin = new Thickness(16, 8, 16, 12) };
        DockPanel.SetDock(prompt, Dock.Top);
        DockPanel.SetDock(_input, Dock.Top);
        DockPanel.SetDock(_problem, Dock.Top);
        DockPanel.SetDock(buttonBar, Dock.Bottom);

        var root = new DockPanel();
        root.Children.Add(prompt);
        root.Children.Add(buttonBar);
        root.Children.Add(_input);
        root.Children.Add(_problem);
        Content = root;

        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Opened += (_, _) => _input.Focus();
    }

    internal async Task LaunchAsync()
    {
        if (_starting) return;
        _starting = true;
        try
        {
            var text = _input.Text;
            // Looking a path up can wait on a sleeping or absent network drive.
            var problem = await Task.Run(async () => SystemOpen.Run(text) is { } what
                ? await SystemOpen.StartAsync(what, text!.Trim()).ConfigureAwait(false)
                : "");
            if (problem is null) { Close(); return; }
            _problem.Text = problem;
            _problem.IsVisible = problem.Length > 0;   // empty input: just keep the dialog open
            _input.Focus();
            _input.SelectAll();
        }
        finally { _starting = false; }
    }
}

/// <summary>Works out what a Run input string means. It launches nothing, so the routing can be
/// unit-tested.</summary>
public static class RunResolver
{
    /// <summary>A Run line for Windows and Linux: what to open, and the arguments after it.
    /// <paramref name="IsProgram"/> is false for a URL and for an existing file or folder.</summary>
    public readonly record struct Line(string Target, string Arguments, bool IsProgram);

    /// <summary>Splits "program arguments". A path with spaces is taken whole when it exists, so it needs
    /// no quotes. Null for empty input.</summary>
    public static Line? Split(string? input, bool windows)
    {
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (windows) text = Environment.ExpandEnvironmentVariables(text);

        bool drive = windows && text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':';
        if (drive && text.Length == 2) text += "\\";   // "C:" alone means its current folder, not its root
        if (!drive && !text.StartsWith('"') && (text.Contains("://", StringComparison.Ordinal) || SchemeLike(text)))
            return new Line(text, "", false);

        if (Existing(text) is { } whole) return whole;
        if (text[0] == '"' && text.IndexOf('"', 1) is > 1 and var end)
            return Existing(text[1..end]) is { } quoted
                ? quoted with { Arguments = text[(end + 1)..].Trim() }
                : new Line(text[1..end], text[(end + 1)..].Trim(), true);

        // The longest existing path at the start wins: C:\Program Files\App\app.exe /x
        for (int space = text.LastIndexOf(' '); space > 0; space = text.LastIndexOf(' ', space - 1))
            if (Existing(text[..space].TrimEnd()) is { } path)
                return path with { Arguments = text[(space + 1)..].Trim() };

        int first = text.IndexOf(' ');
        return first < 0 ? new Line(text, "", true) : new Line(text[..first], text[(first + 1)..].Trim(), true);

        Line? Existing(string path)
        {
            path = ExpandHome(path);
            // A bare name is a program, even if the current folder happens to hold a file called that.
            if (!Path.IsPathRooted(path)) return null;
            if (Directory.Exists(path)) return new Line(path, "", false);
            if (!File.Exists(path)) return null;
            bool program = !windows && !OperatingSystem.IsWindows() &&
                (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
            return new Line(path, "", program);
        }
    }

    /// <summary>Resolves the input to <c>open</c> arguments, or <c>null</c> for empty input.
    /// A URL opens as-is; an existing path (with <c>~</c> expanded) opens directly; anything else is
    /// treated as an application name (<c>open -a &lt;name&gt;</c>).</summary>
    public static string[]? Resolve(string? input)
    {
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text)) return null;

        // A URL / scheme (http://, https://, mailto:, x-apple.systempreferences:, …) opens verbatim.
        if (text.Contains("://", StringComparison.Ordinal) || SchemeLike(text))
            return new[] { text };

        var expanded = ExpandHome(text);
        if (File.Exists(expanded) || Directory.Exists(expanded))
            return new[] { expanded };

        // Otherwise it's an application name — `open -a TextEdit` launches the app by name.
        return new[] { "-a", text };
    }

    /// <summary>A leading scheme like <c>mailto:</c> or <c>x-apple.systempreferences:</c> (a colon before
    /// any slash), so single-slash-less URL schemes still open as URLs rather than app names.</summary>
    private static bool SchemeLike(string text)
    {
        var colon = text.IndexOf(':');
        if (colon <= 0) return false;
        var slash = text.IndexOf('/');
        // Windows-drive-style "C:" never happens on macOS paths; a scheme has letters before the colon.
        return (slash < 0 || colon < slash) && text[0] is not ('/' or '~' or '.');
    }

    private static string ExpandHome(string path)
        => path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Length <= 2 ? "" : path[2..])
            : path;
}
