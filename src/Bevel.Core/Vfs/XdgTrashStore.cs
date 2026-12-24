using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Bevel.Pal.Abstractions;

namespace Bevel.Core.Vfs;

/// <summary>
/// The trash that Linux desktops share (freedesktop.org Trash specification 1.0): contents in
/// <c>files/</c>, and a <c>.trashinfo</c> record with the original path in <c>info/</c>. An item on
/// another disk goes to a trash folder on that disk, so deleting never copies it across.
/// </summary>
public sealed class XdgTrashStore : ITrashStore
{
    private readonly string _home;
    private readonly Func<IEnumerable<string>> _mounts;
    private readonly string _user;

    public XdgTrashStore() : this(
        Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } data && Path.IsPathRooted(data)
            ? data
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"), "Trash"),
        () => DriveInfo.GetDrives().Select(d => d.Name),
        OperatingSystem.IsWindows() ? "0" : geteuid().ToString(CultureInfo.InvariantCulture)) { }

    /// <param name="home">The home trash folder.</param>
    /// <param name="mounts">Mount points of the disks to look at.</param>
    /// <param name="user">The numeric user id, part of the folder name on other disks.</param>
    public XdgTrashStore(string home, Func<IEnumerable<string>> mounts, string user)
    {
        _home = home;
        _mounts = mounts;
        _user = user;
    }

    public IReadOnlyList<TrashedItem> List()
    {
        var items = new List<TrashedItem>();
        foreach (var trash in Folders())
        {
            string[] records;
            try { records = Directory.GetFiles(Path.Combine(trash, "info"), "*.trashinfo"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var record in records)
                if (Read(trash, Path.GetFileNameWithoutExtension(record)) is { } item) items.Add(item);
        }
        return items;
    }

    public TrashedItem? Find(string id) => Locate(id) is { } at ? Read(at.Trash, at.Name) : null;

    // An id is the escaped path of the contents. Only one directly inside a known trash counts.
    private (string Trash, string Name)? Locate(string id)
    {
        var native = Uri.UnescapeDataString(id);
        var name = Path.GetFileName(native);
        var trash = Path.GetDirectoryName(Path.GetDirectoryName(native));
        return name is not ("" or "." or "..") && trash is not null && Folders().Contains(trash) &&
            native == Path.Combine(trash, "files", name) ? (trash, name) : null;
    }

    public Task<TrashedItem> AddAsync(string path, CancellationToken ct = default) => Task.Run(() =>
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!File.Exists(path) && !Directory.Exists(path) && new FileInfo(path).LinkTarget is null)
            throw new FileNotFoundException($"'{Path.GetFileName(path)}' no longer exists.");
        var (trash, root) = FolderFor(path);

        // Claiming the record's name first keeps two programs from picking the same one.
        var (name, record) = Claim(trash, Path.GetFileName(path));
        var destination = Path.Combine(trash, "files", name);
        try
        {
            using (record)
            {
                var shown = root is null ? path : Path.GetRelativePath(root, path);
                var escaped = string.Join('/', shown.Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString));
                record.Write(Encoding.ASCII.GetBytes(
                    $"[Trash Info]\nPath={escaped}\nDeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n"));
            }
            LocalTrash.MoveToTrash(path, destination);
        }
        catch
        {
            File.Delete(RecordOf(trash, name));
            throw;
        }
        return Read(trash, name)!;
    }, ct);

    public void Delete(TrashedItem item)
    {
        PermanentDelete.Run(item.NativePath);
        Forget(item.Id);
    }

    public void Forget(string id)
    {
        if (Locate(id) is not { } at || Exists(Path.Combine(at.Trash, "files", at.Name))) return;
        File.Delete(RecordOf(at.Trash, at.Name));
    }

    private static string RecordOf(string trash, string name) => Path.Combine(trash, "info", name + ".trashinfo");

    // A link counts even when what it points to is gone.
    private static bool Exists(string path) =>
        File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private IEnumerable<string> Folders()
    {
        yield return _home;
        foreach (var mount in _mounts())
        {
            yield return Path.Combine(mount, $".Trash-{_user}");
            yield return Path.Combine(mount, ".Trash", _user);
        }
    }

    /// <summary>The trash for a path, and the disk its record is relative to (null for the home trash).</summary>
    private (string Trash, string? Root) FolderFor(string path)
    {
        var mount = MountOf(path);
        if (mount == MountOf(_home)) return (Prepare(_home), null);
        try { return (Prepare(Path.Combine(mount, $".Trash-{_user}")), mount); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (Prepare(_home), null);   // a disk that can't hold one: the spec allows the home trash
        }
    }

    private string MountOf(string path) =>
        _mounts().Where(m => path == m || path.StartsWith(Path.EndsInDirectorySeparator(m) ? m : m + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .OrderByDescending(m => m.Length).FirstOrDefault() ?? Path.GetPathRoot(path)!;

    private static string Prepare(string trash)
    {
        foreach (var folder in new[] { trash, Path.Combine(trash, "files"), Path.Combine(trash, "info") })
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
            else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return trash;
    }

    private static (string Name, FileStream Record) Claim(string trash, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (int n = 1; ; n++)
        {
            var candidate = n == 1 ? name : $"{stem}.{n}{extension}";
            if (Exists(Path.Combine(trash, "files", candidate))) continue;
            var record = RecordOf(trash, candidate);
            try { return (candidate, new FileStream(record, FileMode.CreateNew, FileAccess.Write)); }
            catch (IOException) when (File.Exists(record)) { }
        }
    }

    private static TrashedItem? Read(string trash, string name)
    {
        try
        {
            var native = Path.Combine(trash, "files", name);
            if (!Exists(native)) return null;
            string? original = null;
            var deleted = DateTimeOffset.MinValue;
            foreach (var line in File.ReadLines(RecordOf(trash, name)))
            {
                if (original is null && line.StartsWith("Path=", StringComparison.Ordinal))
                    original = Uri.UnescapeDataString(line[5..]).Replace('/', Path.DirectorySeparatorChar);
                else if (line.StartsWith("DeletionDate=", StringComparison.Ordinal))
                    DateTimeOffset.TryParse(line[13..], CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out deleted);
            }
            if (string.IsNullOrEmpty(original)) return null;
            if (!Path.IsPathRooted(original))
            {
                var parent = Path.GetDirectoryName(trash)!;   // /mnt/usb/.Trash-1000, or /mnt/usb/.Trash/1000
                original = Path.Combine(Path.GetFileName(parent) == ".Trash" ? Path.GetDirectoryName(parent)! : parent, original);
            }
            return new TrashedItem(Uri.EscapeDataString(native), native, original, deleted);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    [DllImport("libc")] private static extern uint geteuid();
}
