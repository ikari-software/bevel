using Bevel.Core.Vfs;

namespace Bevel.FileManager.Navigation;

/// <summary>How the Filer names its locations to the user, and where they lead.</summary>
public static class FilerPaths
{
    /// <summary>A path as this system writes it: "C:\Users\me" on Windows.</summary>
    public static string Native(string value) => Native(value, Path.DirectorySeparatorChar);

    internal static string Native(string value, char separator)
    {
        if (separator == '/') return value;
        var native = value.Replace('/', separator);
        return IsDrive(value) ? native + separator : native;
    }

    /// <summary>The whole location, for titles and tooltips.</summary>
    public static string Full(VfsPath path)
        => path.Scheme == "file" && path.Value.Length > 0 ? Native(path.Value)
            : path.IsRoot ? HistoryEntry.LabelFor(path)
            : HistoryEntry.LabelFor(VfsPath.Root(path.Scheme)) + Path.DirectorySeparatorChar + Native(path.Value);

    /// <summary>The form the address bar navigates by: a disk path as this system writes it, else "vfs://trash/…".</summary>
    public static string Address(VfsPath path) => path.Scheme == "file" ? Native(path.Value) : path.ToString();

    /// <summary>What the address bar's text box shows for an <see cref="Address"/>: "My Computer", not "vfs://computer/".</summary>
    public static string AddressText(string address)
        => VfsPath.TryParse(address, out var path) && path.Scheme != "file" ? Full(path) : address;

    /// <summary>The <see cref="Address"/> for typed text, so the name of a top-level place leads there.</summary>
    public static string FromAddressText(string text)
    {
        foreach (var scheme in (string[])["computer", "net", "trash"])
        {
            var name = HistoryEntry.LabelFor(VfsPath.Root(scheme));
            if (!text.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = text[name.Length..].Replace(Path.DirectorySeparatorChar, '/');
            if (rest.Length == 0 || rest[0] == '/') return new VfsPath(scheme, rest.Trim('/')).ToString();
        }
        return text;
    }

    /// <summary>The place a location belongs to, for the status bar.</summary>
    public static string ZoneFor(VfsPath path) => path.Scheme switch
    {
        "file" when path.Value.StartsWith("//", StringComparison.Ordinal) => "Network",
        "file" => "My Computer",
        _ => HistoryEntry.LabelFor(VfsPath.Root(path.Scheme)),
    };

    /// <summary>Labels for a list of folders. A name used by two different folders gets its parent's name too.</summary>
    public static IReadOnlyList<string> LabelsFor(IReadOnlyList<VfsPath> paths)
    {
        var shared = paths.Distinct().GroupBy(HistoryEntry.LabelFor).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet();
        return paths.Select(p =>
        {
            var label = HistoryEntry.LabelFor(p);
            return shared.Contains(label) && Parent(p) is { } parent
                ? $"{label} ({HistoryEntry.LabelFor(parent)})" : label;
        }).ToArray();
    }

    /// <summary>The folder above, or null at the top. Above a drive or a network share is My Computer.</summary>
    public static VfsPath? Parent(VfsPath path)
    {
        if (path.IsRoot) return null;
        if (path.Scheme == "file")
        {
            if (IsDrive(path.Value) || IsShare(path.Value)) return VfsPath.Root("computer");
            if (path.Value.LastIndexOf('/') == 0) return new VfsPath("file", "/");
        }
        return path.Parent;
    }

    /// <summary>Where <paramref name="path"/> is after <paramref name="from"/> moved to <paramref name="to"/>.</summary>
    public static VfsPath Rebase(VfsPath path, VfsPath from, VfsPath to)
        => path.IsAtOrUnder(from) ? new VfsPath(to.Scheme, to.Value + path.Value[from.Value.Length..]) : path;

    /// <summary>My Documents. On macOS this is the home folder by design (docs/spec/06-file-manager.md).</summary>
    public static VfsPath Documents
    {
        get
        {
            var folder = OperatingSystem.IsMacOS() ? "" : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return folder.Length == 0 ? VfsPath.Home : new VfsPath("file", folder);
        }
    }

    private static bool IsDrive(string value) => value.Length == 2 && value[1] == ':' && char.IsAsciiLetter(value[0]);

    /// <summary>"//server/share", or just "//server".</summary>
    private static bool IsShare(string value)
        => value.StartsWith("//", StringComparison.Ordinal) && value.AsSpan(2).Count('/') <= 1;
}
