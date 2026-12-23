namespace Bevel.Core.Vfs;

/// <summary>
/// Options for IVfsProvider.EnumerateAsync.
/// </summary>
public sealed record EnumerateOptions
{
    /// <summary>Include hidden files (and dot-files on macOS and Linux).</summary>
    public bool IncludeHidden { get; init; }

    /// <summary>Include protected system files: those that are both hidden and system.</summary>
    public bool IncludeSystem { get; init; }

    /// <summary>Optional filter predicate applied after enumeration.</summary>
    public Func<IVfsNode, bool>? Filter { get; init; }

    /// <summary>Maximum items to return (0 = unlimited).</summary>
    public int Limit { get; init; }
}
