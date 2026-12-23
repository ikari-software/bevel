using System.Runtime.CompilerServices;
using Bevel.Pal.Abstractions;

namespace Bevel.Core.Vfs;

/// <summary>
/// VFS provider for the user's Trash: <c>~/.Trash</c> on macOS, the Recycle Bin on Windows and the
/// desktop's shared trash on Linux (through <see cref="ITrashStore"/>). Scheme = "trash".
/// <para>
/// Items of a store appear as <c>trash://&lt;id&gt;/&lt;original name&gt;</c>, so that a path's file name
/// is the name the user knows, not the one the store made up. The id alone stands for the Trash itself.
/// With a store, <c>~/.Trash</c> is still listed: earlier versions of Bevel put deleted files there.
/// </para>
/// <para>
/// A thin virtual view over the real trash directory: the root is a virtual "Trash" folder and
/// every child maps to a native <c>~/.Trash/&lt;name&gt;</c> entry, so browsing INTO a trashed folder
/// just reads the local filesystem. Items expose only Copy / Properties / <b>permanent</b> Delete —
/// you can't rename in place, drop files INTO the Trash, or re-trash something already trashed.
/// </para>
/// <para>
/// Deletes here are PERMANENT (the item is already in the Trash). Restoring to the <i>original</i>
/// location ("Put Back") needs per-item metadata macOS does not expose for arbitrary trashed items
/// (only Finder's private <c>.DS_Store</c> holds it). A store does know it (<see cref="OriginalOf"/>); the mutator's
/// <see cref="TrashMutator.MoveAsync"/> already supports restoring to a chosen folder.
/// </para>
/// </summary>
public sealed class TrashProvider : IVfsProvider
{
    private readonly string _trashDirectory;
    private readonly ITrashStore? _store;

    /// <param name="trashDirectory">Overridable for tests; defaults to <c>~/.Trash</c>.</param>
    public TrashProvider(string? trashDirectory = null, ITrashStore? store = null)
    {
        _trashDirectory = trashDirectory ?? DefaultTrashDirectory();
        _store = store;
    }

    /// <summary>What this system calls it.</summary>
    public static string DisplayName => OperatingSystem.IsWindows() ? "Recycle Bin" : "Trash";

    public static VfsPath PathOf(TrashedItem item) => new("trash", $"{item.Id}/{item.Name}");

    /// <summary>Splits a path into a store's item and what lies below it. Null when it isn't in the store.</summary>
    private (TrashedItem Item, string Below)? InStore(VfsPath path)
    {
        if (_store is null || path.IsRoot) return null;
        var parts = path.Value.Split('/', 3);
        return parts.Length > 1 && _store.Find(parts[0]) is { } item && item.Name == parts[1]
            ? (item, parts.Length > 2 ? parts[2] : "") : null;
    }

    private bool IsTrashItself(VfsPath path) =>
        path.IsRoot || (_store is not null && !path.Value.Contains('/') && _store.Find(path.Value) is not null);

    /// <summary>Where an item was deleted from, or null when nobody recorded it.</summary>
    public VfsPath? OriginalOf(VfsPath path) =>
        InStore(path) is (var item, "") ? new VfsPath("file", item.OriginalPath) : null;

    /// <summary>Tells the store that an item's contents may have been moved out.</summary>
    public void Forget(VfsPath path)
    {
        if (_store is not null && path.Value.Split('/') is [var id, _]) _store.Forget(id);
    }

    /// <summary>The macOS user Trash, <c>~/.Trash</c>.</summary>
    public static string DefaultTrashDirectory()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");

    public string Scheme => "trash";

    /// <summary>Maps a trash VFS path to its native <c>~/.Trash/…</c> location. Root → the trash dir itself.</summary>
    private string NativePath(VfsPath path)
    {
        if (InStore(path) is var (item, below))
            return below.Length == 0 ? item.NativePath : Path.Combine(item.NativePath, below.Replace('/', Path.DirectorySeparatorChar));
        return path.IsRoot
            ? _trashDirectory
            : Path.Combine(_trashDirectory, path.Value.Replace('/', Path.DirectorySeparatorChar));
    }

    public async ValueTask<IVfsNode> ResolveAsync(VfsPath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // A store reads every drive's trash, so not on the caller's thread.
        return _store is null ? Resolve(path) : await Task.Run(() => Resolve(path), ct).ConfigureAwait(false);
    }

    private IVfsNode Resolve(VfsPath path)
    {
        if (IsTrashItself(path))
            return VirtualNode.VirtualRoot(path, DisplayName, IconKey.Trash(full: HasAnyItems()));

        var native = NativePath(path);
        if (!Directory.Exists(native) && !File.Exists(native))
            throw new FileNotFoundException($"'{path.FileName}' is no longer in the {DisplayName}.");

        return CreateNode(path, native);
    }

    public async IAsyncEnumerable<IVfsNode> EnumerateAsync(
        VfsPath folder,
        EnumerateOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var remaining = options.Limit;
        if (_store is not null && await Task.Run(() => IsTrashItself(folder), ct).ConfigureAwait(false))
        {
            var stored = await Task.Run(() => _store.List().OrderByDescending(i => i.DeletedAt)
                .Select(i => Node(PathOf(i), i.NativePath, options)).OfType<IVfsNode>().ToList(), ct).ConfigureAwait(false);
            foreach (var node in stored)
            {
                yield return node;
                if (remaining > 0 && --remaining <= 0) yield break;
            }
            folder = VfsPath.Root(Scheme);
        }

        var native = NativePath(folder);
        if (!Directory.Exists(native)) yield break;

        foreach (var entry in Directory.EnumerateFileSystemEntries(native))
        {
            ct.ThrowIfCancellationRequested();

            var name = Path.GetFileName(entry);
            // macOS drops these into every folder; they're noise in the Trash view, never real items.
            if (name is ".DS_Store" or ".localized") continue;

            if (Node(VfsPath.Combine(folder, name), entry, options) is not { } node) continue;

            yield return node;
            if (remaining > 0 && --remaining <= 0) yield break;
        }
    }

    /// <summary>The node for an entry, or null when the options leave it out.</summary>
    private static IVfsNode? Node(VfsPath path, string native, EnumerateOptions options)
    {
        // TOCTOU: the entry can vanish between enumeration and stat — skip it, don't abort.
        FileAttributes attrs;
        try { attrs = File.GetAttributes(native); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        var isHidden = attrs.HasFlag(FileAttributes.Hidden) || path.FileName.StartsWith('.');
        if (isHidden && !options.IncludeHidden) return null;

        var node = CreateNode(path, native, attrs);
        return options.Filter is not null && !options.Filter(node) ? null : node;
    }

    private static IVfsNode CreateNode(VfsPath path, string native, FileAttributes? knownAttrs = null)
    {
        var attrs = knownAttrs ?? File.GetAttributes(native);
        var isDir = attrs.HasFlag(FileAttributes.Directory);
        var name = path.FileName;

        long? size = null;
        DateTimeOffset? modified = null;
        try
        {
            if (isDir) modified = new DirectoryInfo(native).LastWriteTimeUtc;
            else { var fi = new FileInfo(native); size = fi.Length; modified = fi.LastWriteTimeUtc; }
        }
        catch { /* stat raced or was denied — leave metadata unknown */ }

        // Trash items: browse + copy-out + properties + PERMANENT delete. Deliberately NOT Rename,
        // Trash (can't re-trash), MoveTarget or CreateChild (nothing may be dropped into the Trash).
        var caps = VfsCapabilities.CopySource | VfsCapabilities.Properties | VfsCapabilities.Delete;

        return new VirtualNode
        {
            Path = path,
            DisplayName = name,
            Kind = isDir ? VfsNodeKind.Folder : VfsNodeKind.File,
            MightHaveChildren = isDir,
            Size = size,
            Modified = modified,
            TypeDescription = isDir ? "File folder" : FileTypeDescription.ForExtension(Path.GetExtension(name)),
            IconKey = isDir ? IconKey.Folder() : IconKey.File(Path.GetExtension(name)),
            Caps = caps,
        };
    }

    /// <summary>True when the Trash holds at least one real item (ignoring macOS bookkeeping files) —
    /// drives the full-vs-empty basket icon.</summary>
    private bool HasAnyItems()
    {
        if (_store?.List().Count > 0) return true;
        try
        {
            foreach (var e in Directory.EnumerateFileSystemEntries(_trashDirectory))
            {
                var n = Path.GetFileName(e);
                if (n is ".DS_Store" or ".localized") continue;
                return true;
            }
        }
        catch { /* no trash dir / denied → treat as empty */ }
        return false;
    }

    public ValueTask<Stream> OpenReadAsync(VfsPath file, CancellationToken ct)
    {
        var native = NativePath(file);
        ct.ThrowIfCancellationRequested();
        Stream stream = new FileStream(native, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        return ValueTask.FromResult(stream);
    }

    public ValueTask<IVfsMutator?> GetMutatorAsync(VfsPath folder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IVfsMutator?>(new TrashMutator(this, NativePath, _store));
    }

    // Browse-only: the view reloads after an op completes, so no live watcher is needed (yet).
    public IDirectoryWatcher? CreateWatcher(VfsPath folder) => null;

    public NameValidationResult ValidateName(VfsPath folder, string proposedName)
        => NameValidationResult.Fail("Cannot rename deleted items.");

    // ── Scheme-crossing helpers ──────────────────────────────────────────────

    /// <summary>Serialize trash write-ops on the SAME volume queue as the local filesystem they
    /// physically share, so a permanent-delete or restore can't race a same-disk file op.</summary>
    public string GetVolumeKey(VfsPath path)
        => $"file:{Path.GetPathRoot(NativePath(path)) ?? "/"}";

    /// <summary>Leaf items expose their real <c>~/.Trash</c> path so preview / open / copy-out just
    /// work through the existing effective-path plumbing; the ROOT returns <c>null</c> so selecting the
    /// Trash node stays in the <c>trash://</c> namespace instead of navigating to the raw folder (which
    /// would surface <c>.DS_Store</c> and lose the trash-specific capabilities).</summary>
    public string? ResolveEffectivePath(VfsPath path)
        => IsTrashItself(path) ? null : NativePath(path);

    /// <summary>bevel-j905: a restore (move trash:// → file://) is a native atomic rename when the
    /// destination is a local path on the same volume as the Trash itself — same path-root comparison
    /// as LocalFsProvider, except the source side resolves through the trash directory (a trash://
    /// path has no local meaning to GetFullPath). Without this, a same-disk restore took the
    /// copy+delete branch.</summary>
    public bool CanFastMoveWithin(VfsPath source, VfsPath destination)
    {
        if (destination.Scheme != "file") return false;
        var srcRoot = Path.GetPathRoot(NativePath(source));
        var dstRoot = Path.GetPathRoot(destination.Value);
        return string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Mutations on Trash items. Only permanent delete and restore-by-move are meaningful; everything
/// else in the <see cref="IVfsMutator"/> surface is nonsensical inside the Trash and throws.
/// </summary>
internal sealed class TrashMutator : IVfsMutator
{
    private readonly TrashProvider _provider;
    private readonly Func<VfsPath, string> _native;
    private readonly ITrashStore? _store;

    public TrashMutator(TrashProvider provider, Func<VfsPath, string> native, ITrashStore? store)
    {
        _provider = provider;
        _native = native;
        _store = store;
    }

    /// <summary>Always a PERMANENT delete — the item is already in the Trash, so <paramref name="toTrash"/>
    /// is ignored (there is nowhere further to trash it). Returns null (nothing to restore).</summary>
    public ValueTask<VfsPath?> DeleteAsync(VfsPath path, bool toTrash, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // The mutator can reach only what is inside: never the Trash itself, nor all of ~/.Trash.
        if (_provider.ResolveEffectivePath(path) is not { } native)
            throw new InvalidOperationException($"Cannot delete the {TrashProvider.DisplayName} itself.");
        if (_provider.OriginalOf(path) is not null && _store?.Find(path.ParentValue) is { } item) _store.Delete(item);
        else if (Directory.Exists(native) || File.Exists(native)) PermanentDelete.Run(native);
        return ValueTask.FromResult<VfsPath?>(null);
    }

    /// <summary>Restores an item OUT of the Trash by moving it into <paramref name="destinationParent"/>
    /// (a <c>file://</c> folder whose <see cref="VfsPath.Value"/> is the native path). Same-volume is an
    /// atomic rename; a cross-volume move (EXDEV) copies then deletes.</summary>
    public ValueTask<VfsPath> MoveAsync(VfsPath path, VfsPath destinationParent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var src = _native(path);
        var name = path.FileName;
        var destDir = destinationParent.Value;
        if (destDir.EndsWith(':')) destDir += Path.DirectorySeparatorChar;   // "C:" alone means its current folder
        Directory.CreateDirectory(destDir);
        var dest = Path.Combine(destDir, name);

        // Delegate to the shared relocate helper rather than a private copy: this restore path had
        // TWO bugs the helper already guards (ce-review bevel-lha4) — a same-volume NAME COLLISION
        // was misread as cross-volume EXDEV and "recovered" by copy-merge + source delete (silent
        // data loss), and its CopyDirectory FOLLOWED directory symlinks (copying the target's bytes,
        // or looping on an ancestor link). LocalTrash.MoveToTrash makes a collision an explicit
        // IOException and recreates symlinks as links.
        LocalTrash.MoveToTrash(src, dest);
        _provider.Forget(path);

        return ValueTask.FromResult(new VfsPath("file", dest));
    }

    public ValueTask<VfsPath> CreateFolderAsync(VfsPath parent, string name, CancellationToken ct)
        => throw new NotSupportedException("Cannot create folders in the Trash.");

    public ValueTask RenameAsync(VfsPath path, string newName, CancellationToken ct)
        => throw new NotSupportedException("Cannot rename deleted items.");

    public ValueTask SetAttributesAsync(VfsPath path, VfsNodeAttributes attributes, CancellationToken ct)
        => throw new NotSupportedException("Cannot change attributes of items in the Trash.");

    public ValueTask<Stream> OpenWriteAsync(VfsPath file, CancellationToken ct)
        => throw new NotSupportedException("Cannot write into the Trash.");
}
