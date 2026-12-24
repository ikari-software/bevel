namespace Bevel.Core.Vfs;

/// <summary>
/// Identifies a location in the virtual file system.
/// <para>
/// <see cref="Scheme"/> maps to an <see cref="IVfsProvider"/>; <see cref="Value"/> is the
/// provider-specific path within that scheme. The canonical separator is '/', and the
/// canonical string form is <c>vfs://{scheme}/{value}</c> (see <see cref="ToString"/> /
/// <see cref="Parse"/>).
/// </para>
/// <para>
/// Both '/' and '\' are accepted on input and normalized to '/', so native OS paths
/// (including Windows backslash paths) round-trip correctly through <see cref="Combine"/>,
/// <see cref="ParentValue"/> and <see cref="FileName"/>. All separator handling lives here
/// so no call site needs to re-implement path parsing.
/// </para>
/// </summary>
public readonly record struct VfsPath
{
    private const string UriPrefix = "vfs://";
    private static readonly char[] Separators = { '/', '\\' };

    public string Scheme { get; }

    /// <summary>Forward-slash canonical path within the scheme; empty for a scheme root.</summary>
    public string Value { get; }

    public VfsPath(string scheme, string value)
    {
        Scheme = scheme ?? throw new ArgumentNullException(nameof(scheme));
        Value = Normalize(value);
    }

    /// <summary>The root of a scheme (empty value).</summary>
    public static VfsPath Root(string scheme) => new(scheme, "");

    /// <summary>The user's home folder (<c>file:</c> scheme).</summary>
    public static VfsPath Home => new("file", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>True when this path is the root of its scheme.</summary>
    public bool IsRoot => Value.Length == 0 || Value == "/";

    /// <summary>
    /// Appends a single child segment. Leading/trailing separators on <paramref name="child"/>
    /// are ignored; an empty child returns <paramref name="parent"/> unchanged.
    /// </summary>
    public static VfsPath Combine(VfsPath parent, string child)
    {
        if (string.IsNullOrEmpty(child))
            return parent;

        var segment = child.Trim(Separators);
        if (segment.Length == 0)
            return parent;

        return parent.IsRoot
            ? new VfsPath(parent.Scheme, parent.Value == "/" ? "/" + segment : segment)
            : new VfsPath(parent.Scheme, parent.Value + "/" + segment);
    }

    /// <summary>The parent path's <see cref="Value"/>, or empty when this is a top-level entry.</summary>
    public string ParentValue
    {
        get
        {
            var sep = Value.LastIndexOf('/');
            return sep <= 0 ? "" : Value[..sep];
        }
    }

    /// <summary>This path's parent as a <see cref="VfsPath"/> in the same scheme.</summary>
    public VfsPath Parent => new(Scheme, ParentValue);

    /// <summary>The final segment of <see cref="Value"/> (the leaf name).</summary>
    public string FileName
    {
        get
        {
            var sep = Value.LastIndexOf('/');
            return sep < 0 ? Value : Value[(sep + 1)..];
        }
    }

    /// <summary>True when this path IS <paramref name="ancestor"/> or lies anywhere beneath it in the
    /// same scheme. Used to reject moving/copying a folder into itself or its own subtree (which would
    /// otherwise loop / destroy the source). Comparison is ordinal-case-insensitive to match the
    /// case-insensitive filesystems Bevel targets; a root ancestor (empty Value) contains its scheme.</summary>
    public bool IsAtOrUnder(VfsPath ancestor)
    {
        if (!string.Equals(Scheme, ancestor.Scheme, StringComparison.Ordinal)) return false;
        if (ancestor.Value.Length == 0) return true;   // scheme root contains everything
        if (Value.Length < ancestor.Value.Length) return false;
        if (!Value.StartsWith(ancestor.Value, StringComparison.OrdinalIgnoreCase)) return false;
        // Exact match, or a real path boundary follows (so "/a/bc" is NOT under "/a/b").
        return Value.Length == ancestor.Value.Length || Value[ancestor.Value.Length] == '/' || ancestor.Value[^1] == '/';   // "/" and "C:/"
    }

    public override string ToString() => $"{UriPrefix}{Scheme}/{Value}";

    /// <summary>
    /// Parses the canonical <c>vfs://{scheme}/{value}</c> form produced by <see cref="ToString"/>.
    /// The value part is taken verbatim (no URL-decoding), so it round-trips exactly.
    /// </summary>
    public static VfsPath Parse(string s)
        => TryParse(s, out var path)
            ? path
            : throw new FormatException($"'{s}' is not a canonical VFS path (expected '{UriPrefix}<scheme>/<value>').");

    /// <summary>Non-throwing variant of <see cref="Parse"/>.</summary>
    public static bool TryParse(string? s, out VfsPath path)
    {
        path = default;
        if (string.IsNullOrEmpty(s) || !s.StartsWith(UriPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var rest = s[UriPrefix.Length..];
        var slash = rest.IndexOf('/');
        if (slash < 0)
        {
            if (rest.Length == 0)
                return false; // "vfs://" with no scheme
            path = new VfsPath(rest, "");
            return true;
        }

        var scheme = rest[..slash];
        if (scheme.Length == 0)
            return false; // "vfs:///value" with no scheme

        path = new VfsPath(scheme, rest[(slash + 1)..]);
        return true;
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        var normalized = value.Replace('\\', '/');

        // Strip a trailing separator so "a/b/" and "a/b" compare equal, but preserve a
        // lone "/" (a rooted absolute path on POSIX) rather than collapsing it to root.
        if (normalized.Length > 1)
            normalized = normalized.TrimEnd('/');

        // Leading separators are NOT collapsed: "//server/share" is a Windows UNC path, and
        // collapsing it would silently turn it into a local "/server/share". Combine never
        // produces a doubled separator on its own (it special-cases the "/" root).
        return normalized;
    }
}
