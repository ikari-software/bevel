namespace Bevel.Pal.Abstractions;

/// <summary>Something in the system's trash.</summary>
/// <param name="Id">Names the item within its store. It holds no path separators.</param>
/// <param name="NativePath">Where the contents are now.</param>
/// <param name="OriginalPath">Where the item was deleted from.</param>
public sealed record TrashedItem(string Id, string NativePath, string OriginalPath, DateTimeOffset DeletedAt)
{
    public string Name => Path.GetFileName(OriginalPath.TrimEnd(Path.DirectorySeparatorChar));
}

/// <summary>
/// The desktop's own trash, shared with its other programs: the Recycle Bin on Windows, the
/// freedesktop.org trash on Linux. All calls touch the disk, so none belongs on the UI thread. A
/// platform without a store (macOS, the fake PAL) uses a plain folder instead.
/// </summary>
public interface ITrashStore
{
    IReadOnlyList<TrashedItem> List();

    /// <summary>The item with this id, or null when it has left the trash.</summary>
    TrashedItem? Find(string id);

    /// <summary>Moves a file or folder to the trash. It never falls back to deleting for good: when the
    /// trash can't take the item, it throws and the item stays where it is.</summary>
    Task<TrashedItem> AddAsync(string path, CancellationToken ct = default);

    /// <summary>Deletes an item for good.</summary>
    void Delete(TrashedItem item);

    /// <summary>Drops the record of an item whose contents were moved out. Does nothing while they are
    /// still there.</summary>
    void Forget(string id);
}
