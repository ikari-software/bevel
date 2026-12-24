using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Bevel.Core.Vfs;
using Bevel.Pal.Abstractions;

namespace Bevel.Core;

/// <summary>Opens files on Linux with the tools and the application list that its desktops share
/// (xdg-utils, .desktop files, and the FileManager1 D-Bus interface).</summary>
public sealed class XdgFileOpener : IFileOpener
{
    private readonly IReadOnlyList<string> _dataFolders;

    public XdgFileOpener() : this(DataFolders()) { }

    /// <param name="dataFolders">Folders with an <c>applications</c> folder, the most important first.</param>
    internal XdgFileOpener(IReadOnlyList<string> dataFolders) => _dataFolders = dataFolders;

    public string FileBrowserName => "File Manager";

    public Task OpenPathAsync(string path, CancellationToken ct = default) =>
        RunAsync("xdg-open", [path], code => code switch
        {
            2 => $"'{Path.GetFileName(path)}' no longer exists.",
            3 => $"No program is set up to open '{Path.GetFileName(path)}'.",
            _ => $"'{Path.GetFileName(path)}' could not be opened.",
        }, ct);

    /// <summary>Linux desktops share no preview tool, so there is none, as on Windows.</summary>
    public Task PreviewAsync(string path, CancellationToken ct = default) => Task.CompletedTask;

    public Task OpenWithAsync(string path, string appPath, CancellationToken ct = default)
    {
        var command = Read(appPath) is { } app ? Command(app.Exec, path) : [];
        if (command.Count == 0) throw new InvalidOperationException($"'{Path.GetFileName(appPath)}' cannot be started.");
        return RunAsync(command[0], command.Skip(1), _ => $"'{Path.GetFileName(path)}' could not be opened.", ct);
    }

    public async Task RevealAsync(string path, CancellationToken ct = default)
    {
        try
        {
            await RunAsync("dbus-send", ["--session", "--print-reply", "--dest=org.freedesktop.FileManager1",
                "/org/freedesktop/FileManager1", "org.freedesktop.FileManager1.ShowItems",
                // A comma would end the array item.
                $"array:string:{FileUri.FromPath(path).AbsoluteUri.Replace(",", "%2C")}", "string:"], _ => "", ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException)   // no file manager answers; its folder is the next best thing
        {
            await OpenPathAsync(Path.GetDirectoryName(path) ?? path, ct).ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyList<OpenWithHandler>> GetHandlersAsync(string path, CancellationToken ct = default)
    {
        var type = await AskAsync(["query", "filetype", path], ct).ConfigureAwait(false);
        if (type.Length == 0) return [];
        var preferred = await AskAsync(["query", "default", type], ct).ConfigureAwait(false);
        return await Task.Run(() => Handlers(type, preferred), ct).ConfigureAwait(false);
    }

    internal IReadOnlyList<OpenWithHandler> Handlers(string type, string preferred)
    {
        var ids = new List<string>();
        if (preferred.Length > 0) ids.Add(preferred);
        foreach (var folder in _dataFolders)
            foreach (var line in Lines(Path.Combine(folder, "applications", "mimeinfo.cache")))
                if (line.StartsWith(type + "=", StringComparison.Ordinal))
                    ids.AddRange(line[(type.Length + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        var found = new List<OpenWithHandler>();
        foreach (var id in ids.Distinct())
            if (_dataFolders.Select(f => Path.Combine(f, "applications", id)).FirstOrDefault(File.Exists) is { } file
                && Read(file) is { } app)
                found.Add(new(app.Name, file, id, id == preferred));
        return found;
    }

    /// <summary>The programs for a menu. A user's own file hides the system's file of the same name.</summary>
    internal IReadOnlyList<InstalledApp> InstalledApps() => _dataFolders
        .SelectMany(f => Files(Path.Combine(f, "applications")))
        .DistinctBy(Path.GetFileName)
        .Select(file => (Id: Path.GetFileName(file), App: Read(file)))
        .Where(e => e.App is { InMenu: true })
        .Select(e => new InstalledApp(e.Id, e.App!.Value.Name, null))
        .OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    internal Task LaunchAppAsync(string id, CancellationToken ct)
    {
        // Only a plain name: an id with folders in it could reach outside the application folders.
        var file = Path.GetFileName(id) == id
            ? _dataFolders.Select(f => Path.Combine(f, "applications", id)).FirstOrDefault(File.Exists) : null;
        var command = file is not null && Read(file) is { } app ? Command(app.Exec, null) : [];
        if (command.Count == 0) throw new InvalidOperationException($"'{id}' cannot be started.");
        return RunAsync(command[0], command.Skip(1), _ => $"'{id}' could not be started.", ct);
    }

    private static string[] Files(string folder)
    {
        try { return Directory.GetFiles(folder, "*.desktop"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>The name and command of an application. Null when it is hidden or needs a terminal.</summary>
    private static (string Name, string Exec, bool InMenu)? Read(string file)
    {
        string? name = null, exec = null;
        var inMenu = true;
        var inEntry = false;
        foreach (var line in Lines(file))
        {
            if (line.StartsWith('[')) { inEntry = line.Trim() == "[Desktop Entry]"; continue; }
            if (!inEntry || line.IndexOf('=') is var at && at < 1) continue;
            var value = line[(at + 1)..].Trim();
            switch (line[..at].Trim())
            {
                case "Name": name = value; break;
                case "Exec": exec = value; break;
                case "NoDisplay" when value == "true": inMenu = false; break;
                case "Hidden" or "Terminal" when value == "true": return null;
            }
        }
        return name is { Length: > 0 } && exec is { Length: > 0 } ? (name, exec, inMenu) : null;
    }

    /// <summary>Splits an <c>Exec</c> value into program and arguments, with the file, if any, in its place.</summary>
    internal static List<string> Command(string exec, string? path)
    {
        var parts = new List<string>();
        var part = new StringBuilder();
        bool quoted = false, any = false, placed = false;
        void End()
        {
            if (any) parts.Add(part.ToString());
            part.Clear();
            any = false;
        }
        for (var i = 0; i < exec.Length; i++)
        {
            var c = exec[i];
            if (c == '"') { quoted = !quoted; any = true; }
            else if (c == '\\' && quoted && i + 1 < exec.Length) part.Append(exec[++i]);
            else if (c == ' ' && !quoted) End();
            else if (c == '%' && i + 1 < exec.Length)
            {
                var code = exec[++i];
                if (code is '%') part.Append('%');
                else if (path is null) continue;
                else if (code is 'f' or 'F') part.Append(path);
                else if (code is 'u' or 'U') part.Append(FileUri.FromPath(path).AbsoluteUri);
                else continue;   // an icon, a caption or something obsolete: left out
                placed |= code is not '%';
                any = true;
            }
            else { part.Append(c); any = true; }
        }
        End();
        if (parts.Count > 0 && !placed && path is not null) parts.Add(path);
        return parts;
    }

    private static string[] Lines(string file)
    {
        try { return File.ReadAllLines(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string[] DataFolders()
    {
        static string? Set(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
        var home = Set("XDG_DATA_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return [home, .. (Set("XDG_DATA_DIRS") ?? "/usr/local/share:/usr/share").Split(':', StringSplitOptions.RemoveEmptyEntries)];
    }

    /// <summary>Starts a program and waits a moment for it to fail. One that keeps running is the
    /// application itself, so it is left alone.</summary>
    internal static async Task RunAsync(string program, IEnumerable<string> arguments, Func<int, string> problem, CancellationToken ct)
    {
        using var process = await Task.Run(() => Start(program, arguments, output: false), ct).ConfigureAwait(false);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        if (process.ExitCode != 0) throw new InvalidOperationException(problem(process.ExitCode));
    }

    private static async Task<string> AskAsync(string[] arguments, CancellationToken ct)
    {
        using var process = await Task.Run(() => Start("xdg-mime", arguments, output: true), ct).ConfigureAwait(false);
        return (await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false)).Trim();
    }

    private static Process Start(string program, IEnumerable<string> arguments, bool output)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = output };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        try { return Process.Start(info) ?? throw new InvalidOperationException($"'{program}' did not start."); }
        catch (Win32Exception) { throw new InvalidOperationException($"'{program}' is not installed, and Bevel needs it to do this."); }
    }
}
