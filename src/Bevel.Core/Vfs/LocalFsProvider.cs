using System.Reactive.Subjects;

namespace Bevel.Core.Vfs;

/// <summary>
/// VFS provider for the local filesystem. Scheme = "file".
/// Uses .NET System.IO with platform-specific attribute fetching.
/// </summary>
public sealed partial class LocalFsProvider : IVfsProvider
{
    private readonly string _trashDirectory;

    private readonly Bevel.Pal.Abstractions.ITrashStore? _trashStore;

    /// <param name="trashStore">The system's own trash. Without one, deleted items go to
    /// <paramref name="trashDirectory"/>.</param>
    public LocalFsProvider(string? trashDirectory = null, Bevel.Pal.Abstractions.ITrashStore? trashStore = null)
    {
        _trashDirectory = trashDirectory ?? TrashProvider.DefaultTrashDirectory();   // overridable for tests/other roots
        _trashStore = trashStore;
    }

    public string Scheme => "file";

    public ValueTask<IVfsNode> ResolveAsync(VfsPath path, CancellationToken ct)
    {
        var fullPath = GetFullPath(path);
        ct.ThrowIfCancellationRequested();

        if (!System.IO.Directory.Exists(fullPath) && !System.IO.File.Exists(fullPath))
            throw new FileNotFoundException($"Path not found: {fullPath}");

        return ValueTask.FromResult<IVfsNode>(CreateNode(path, fullPath));
    }

    public async IAsyncEnumerable<IVfsNode> EnumerateAsync(
        VfsPath folder,
        EnumerateOptions options,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var fullPath = GetFullPath(folder);
        ct.ThrowIfCancellationRequested();

        var remaining = options.Limit;

        // ONE PASS over the directory, carrying attributes and timestamps with it (bevel-so27).
        // This used to be EnumerateFileSystemEntries (names) + File.GetAttributes per entry, after
        // which LazyFsNode.Info paid Directory.Exists plus a fresh FileInfo on first touch — three
        // stats per entry for data the directory read already returned. Measured on this machine:
        // /usr/bin, 924 entries, 113.7 ms -> 56.6 ms (123 us -> 61 us per entry).
        //
        // SYNCHRONOUS ON THE CALLER'S THREAD, deliberately — the provider contract allows it and
        // non-UI callers (file ops, search, automation) are already off the UI thread. A UI consumer
        // must NOT iterate this directly: it reads through VfsBatchReader, which runs this walk (and
        // each entry's stat) on the pool and hands back batches (bevel-so27). The Filer's item list,
        // folder tree and Browse-For-Folder tree all do.
        foreach (var info in new DirectoryInfo(fullPath).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();

            if (BuildNode(info, folder, options) is not { } node) continue;

            yield return node;
            if (remaining > 0 && --remaining <= 0) yield break;
        }
    }

    /// <summary>Outside Windows a name with a leading dot is hidden too (.git, .DS_Store).</summary>
    internal static bool IsHidden(FileAttributes attributes, string name)
        => attributes.HasFlag(FileAttributes.Hidden) || (!OperatingSystem.IsWindows() && name.StartsWith('.'));

    /// <summary>Builds a node from an already-stat'd entry, or null when it is filtered out or
    /// unreadable. Pure CPU plus at most the attribute read, so it is safe to run on the pool.</summary>
    private static IVfsNode? BuildNode(FileSystemInfo info, VfsPath folder, EnumerateOptions options)
    {
        var entry = info.FullName;
        var name = info.Name;
        var childPath = VfsPath.Combine(folder, name);

        // The entry can vanish or become inaccessible between the directory read and here (TOCTOU) —
        // skip that single entry rather than aborting the whole listing.
        //
        // DELIBERATELY File.GetAttributes AND NOT info.Attributes. FileSystemInfo caches its attributes
        // from the directory read, and whether that cache is populated is PLATFORM-DEPENDENT: on
        // Windows FindFirstFile returns them, so reading info.Attributes for an entry deleted mid-walk
        // succeeds from cache and the entry is never skipped; on macOS/Linux the dirent lacks them, so
        // the same read stats and still throws. Using the cached value therefore passed every local
        // macOS run and failed only on windows-latest, where
        // LocalFsProviderResilienceTests.Enumerate_skips_entries_that_vanish_between_listing_and_stat
        // caught it. This call always stats, so the guard means the same thing everywhere.
        FileAttributes attrs;
        try
        {
            attrs = File.GetAttributes(entry);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var isHidden = IsHidden(attrs, name);
        var isDir = attrs.HasFlag(System.IO.FileAttributes.Directory);

        if (isHidden && !options.IncludeHidden) return null;
        // Like File Explorer: only what is both hidden and system is protected. C:\Windows\Fonts is just system.
        if (isHidden && attrs.HasFlag(System.IO.FileAttributes.System) && !options.IncludeSystem) return null;

        var kind = isDir ? VfsNodeKind.Folder : VfsNodeKind.File;
        var caps = VfsCapabilities.CopySource | VfsCapabilities.Properties | VfsCapabilities.Rename | VfsCapabilities.Delete;
        if (isDir) caps |= VfsCapabilities.CreateChild | VfsCapabilities.MoveTarget | VfsCapabilities.Watchable;
        else caps |= VfsCapabilities.Trash;

        var ext = Path.GetExtension(name);   // once per entry: this runs for every row of a 100k listing
        var iconKey = isDir ? IconKey.Folder() : IconKey.File(ext);
        // A bundle is a folder whose icon IS its identity (.app on macOS; .exe/.lnk for the Windows
        // PAL), so point the themes at the native image instead of a generic type glyph (bevel-ioxx).
        if (IsNativeIcon(ext)) iconKey = iconKey with { NativeRef = entry };

        var node = new LazyFsNode
        {
            Path = childPath, FullPath = entry,
            DisplayName = name, Kind = kind,
            MightHaveChildren = isDir,
            IsPackage = isDir && IsPackageName(name, OperatingSystem.IsMacOS()),
            TypeDescription = isDir && !IsPackageName(name, OperatingSystem.IsMacOS()) ? "File folder" : FileTypeDescription.ForExtension(ext),
            IconKey = iconKey, Caps = caps,
            // Hand over the FileSystemInfo the directory read already produced, so Size/Modified/
            // Created/Accessed/Attributes read from it instead of paying Directory.Exists + a fresh
            // FileInfo on first touch. This is the other half of the three-stats-per-entry fix.
            Info = info,
        };

        return options.Filter is not null && !options.Filter(node) ? null : node;
    }

    public ValueTask<Stream> OpenReadAsync(VfsPath file, CancellationToken ct)
    {
        var fullPath = GetFullPath(file);
        ct.ThrowIfCancellationRequested();

        // Shared for everything, so that a file another program is still writing can be read.
        Stream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 81920, useAsync: true);
        return ValueTask.FromResult(stream);
    }

    public ValueTask<IVfsMutator?> GetMutatorAsync(VfsPath folder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IVfsMutator?>(new LocalFsMutator(GetFullPath(folder), _trashDirectory, _trashStore));
    }

    public IDirectoryWatcher? CreateWatcher(VfsPath folder)
    {
        var fullPath = GetFullPath(folder);
        // On Windows a FileSystemWatcher keeps the folder open, and then nobody can rename or move the folders
        // above it or eject the disk. It also goes silent for good when the folder disappears.
        if (OperatingSystem.IsWindows())
            return new PollingWatcher(() => PollingWatcher.OfFolder(fullPath), TimeSpan.FromSeconds(1));
        if (!System.IO.Directory.Exists(fullPath)) return null;
        return new LocalDirectoryWatcher(fullPath);
    }

    public NameValidationResult ValidateName(VfsPath folder, string proposedName)
    {
        if (NameProblem(proposedName, OperatingSystem.IsWindows()) is { } problem)
            return NameValidationResult.Fail(problem);

        var fullPath = Path.Combine(GetFullPath(folder), proposedName);
        if (System.IO.File.Exists(fullPath) || System.IO.Directory.Exists(fullPath))
            return NameValidationResult.Fail("An item with this name already exists.");

        return NameValidationResult.Ok;
    }

    /// <summary>Why a file or folder can't have this name, or null when it can. A name with a separator would
    /// move the item to another folder, and on Windows "a:b" and "NUL" don't mean a file called that.</summary>
    internal static string? NameProblem(string name, bool windows)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Type a name.";
        if (name is "." or "..") return $"'{name}' can't be used as a name.";
        // VfsPath reads a backslash as a separator on every system.
        if (name.IndexOfAny(['/', '\\', '\0']) >= 0 || (windows && name.Any(c => c < ' ' || ":*?\"<>|".Contains(c))))
            return windows ? "A name can't contain any of these characters: \\ / : * ? \" < > |" : "A name can't contain / or \\.";
        if (windows && ReservedName().IsMatch(name)) return $"Windows reserves the name '{name}'.";
        return null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(con|prn|aux|nul|com[1-9]|lpt[1-9])\s*(\.|$)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ReservedName();

    private static string GetFullPath(VfsPath path)
    {
        if (path.IsRoot) return Path.GetPathRoot(Environment.CurrentDirectory) ?? "/";
        var value = path.Value;
        // VfsPath strips a drive root's trailing separator, so "C:\" arrives as "C:". On Windows
        // that is drive-relative (it would resolve against the current directory ON that drive),
        // not the drive root — volume navigation and address-bar completion both need the root.
        if (OperatingSystem.IsWindows() && value.Length == 2 && value[1] == ':' && char.IsAsciiLetter(value[0]))
            return value + Path.DirectorySeparatorChar;
        // Value should be absolute for the file scheme; resolve relative paths.
        if (!Path.IsPathRooted(value))
            value = Path.Combine(Path.GetPathRoot(Environment.CurrentDirectory) ?? "/", value);
        return value;
    }

    // ── Scheme-crossing helpers (review AD1) ──────────────────────────────────

    /// <summary>One write-queue per physical volume (path root), so moves/copies to the same
    /// disk run FIFO while different disks run in parallel.</summary>
    public string GetVolumeKey(VfsPath path)
        => $"file:{Path.GetPathRoot(GetFullPath(path)) ?? "/"}";

    /// <summary>The file scheme IS the local filesystem, so the effective path is the mapped
    /// native path.</summary>
    public string? ResolveEffectivePath(VfsPath path) => GetFullPath(path);

    /// <summary>A native <see cref="File.Move(string, string, bool)"/> is an atomic rename only
    /// within one volume; across volumes it silently copies, which the engine would rather do
    /// explicitly (with progress + undo). So claim the fast path only when the destination is
    /// also local and shares the source's path root.</summary>
    public bool CanFastMoveWithin(VfsPath source, VfsPath destination)
    {
        if (destination.Scheme != Scheme) return false;
        var srcRoot = Path.GetPathRoot(GetFullPath(source));
        var dstRoot = Path.GetPathRoot(GetFullPath(destination));
        return string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static IVfsNode CreateNode(VfsPath vfsPath, string fullPath, FileSystemInfo? info = null)
    {
        info ??= Directory.Exists(fullPath) ? new DirectoryInfo(fullPath) : new FileInfo(fullPath);
        var isDir = info.Attributes.HasFlag(FileAttributes.Directory);
        var kind = isDir ? VfsNodeKind.Folder : VfsNodeKind.File;
        var caps = VfsCapabilities.CopySource | VfsCapabilities.Properties | VfsCapabilities.Rename | VfsCapabilities.Delete;
        if (isDir) caps |= VfsCapabilities.CreateChild | VfsCapabilities.MoveTarget | VfsCapabilities.Watchable;
        else caps |= VfsCapabilities.Trash;
        var iconKey = isDir ? IconKey.Folder() : IconKey.File(info.Extension);
        if (IsNativeIcon(Path.GetExtension(info.Name))) iconKey = iconKey with { NativeRef = fullPath };
        return new LocalFsNode(vfsPath, info, kind, caps, iconKey);
    }

    /// <summary>Whether macOS shows a folder of this name as an application.</summary>
    internal static bool IsPackageName(string name, bool mac)
        => mac && name.Length > 4 && name.EndsWith(".app", StringComparison.OrdinalIgnoreCase);

    /// <summary>Kinds whose icon is the file's identity rather than its type: macOS app bundles (a
    /// directory with a .app name) and, for the Windows PAL, executables and shortcuts (bevel-ioxx).</summary>
    private static bool IsNativeIcon(string extension)
        => extension.Equals(".app", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Lazy-loading VFS node. Stat (size, modified) deferred to first access.</summary>
file sealed class LazyFsNode : IVfsNode
{
    public required VfsPath Path { get; init; }
    public required string FullPath { get; init; }
    public required string DisplayName { get; init; }
    public required VfsNodeKind Kind { get; init; }
    public required bool MightHaveChildren { get; init; }
    public required string TypeDescription { get; init; }
    public bool IsPackage { get; init; }
    public required IconKey IconKey { get; init; }
    public required VfsCapabilities Caps { get; init; }

    /// <summary>The entry's stat data. Normally handed in by the enumerator, which already has it from
    /// the directory read (bevel-so27); the lazy fallback stays for nodes built outside enumeration,
    /// and costs the old <c>Directory.Exists</c> + fresh-info pair only in that case.</summary>
    internal FileSystemInfo? Info { private get; init; }

    FileSystemInfo? _resolved;
    FileSystemInfo Resolved => _resolved ??= Info ?? (Directory.Exists(FullPath) ? new DirectoryInfo(FullPath) : new FileInfo(FullPath));

    // fi.Length throws if the file vanished between the FileInfo snapshot and this read — routine
    // when browsing a live directory. Return null rather than let it escape enumeration (ce-review;
    // mirrors LocalFsNode.Size's guard).
    public long? Size
    {
        get
        {
            if (Kind == VfsNodeKind.Folder || Resolved is not FileInfo fi) return null;
            try { return fi.Length; }
            catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException) { return null; }
        }
    }
    public DateTimeOffset? Modified => Resolved.LastWriteTimeUtc > DateTime.MinValue ? Resolved.LastWriteTimeUtc : null;
    public DateTimeOffset? Created => Resolved.CreationTimeUtc > DateTime.MinValue ? Resolved.CreationTimeUtc : null;
    public DateTimeOffset? Accessed => Resolved.LastAccessTimeUtc > DateTime.MinValue ? Resolved.LastAccessTimeUtc : null;
    public VfsNodeAttributes Attributes => FsAttr.Map(Resolved.Attributes);
}

/// <summary>Maps System.IO file attributes onto the VFS-level flag set.</summary>
file static class FsAttr
{
    public static VfsNodeAttributes Map(FileAttributes a)
    {
        var r = VfsNodeAttributes.None;
        if (a.HasFlag(FileAttributes.ReadOnly)) r |= VfsNodeAttributes.ReadOnly;
        if (a.HasFlag(FileAttributes.Hidden)) r |= VfsNodeAttributes.Hidden;
        if (a.HasFlag(FileAttributes.System)) r |= VfsNodeAttributes.System;
        return r;
    }
}

file sealed class LocalFsNode : IVfsNode
{
    private readonly FileSystemInfo _info;

    public LocalFsNode(VfsPath path, FileSystemInfo info, VfsNodeKind kind, VfsCapabilities caps, IconKey iconKey)
    {
        _info = info;
        Path = path;
        Kind = kind;
        Caps = caps;
        IconKey = iconKey;
        DisplayName = info.Name;
        MightHaveChildren = kind == VfsNodeKind.Folder;
        IsPackage = kind == VfsNodeKind.Folder && LocalFsProvider.IsPackageName(info.Name, OperatingSystem.IsMacOS());
        TypeDescription = kind == VfsNodeKind.Folder && !IsPackage ? "File folder" : FileTypeDescription.ForExtension(info.Extension);
    }

    public bool IsPackage { get; }

    public VfsPath Path { get; }
    public string DisplayName { get; }
    public VfsNodeKind Kind { get; }
    public bool MightHaveChildren { get; }
    public IconKey IconKey { get; }
    public VfsCapabilities Caps { get; }

    public long? Size
    {
        get
        {
            if (_info is FileInfo fi)
            {
                try { return fi.Length; }
                catch (FileNotFoundException) { return null; }
            }
            return null;
        }
    }

    public DateTimeOffset? Modified => _info.LastWriteTimeUtc > DateTime.MinValue
        ? _info.LastWriteTimeUtc
        : null;

    public DateTimeOffset? Created => _info.CreationTimeUtc > DateTime.MinValue ? _info.CreationTimeUtc : null;
    public DateTimeOffset? Accessed => _info.LastAccessTimeUtc > DateTime.MinValue ? _info.LastAccessTimeUtc : null;
    public VfsNodeAttributes Attributes => FsAttr.Map(_info.Attributes);

    public string TypeDescription { get; }
}

file sealed class LocalFsMutator : IVfsMutator
{
    private readonly string _directoryPath;
    private readonly string _trashDirectory;

    private readonly Bevel.Pal.Abstractions.ITrashStore? _trashStore;

    public LocalFsMutator(string directoryPath, string trashDirectory, Bevel.Pal.Abstractions.ITrashStore? trashStore)
    {
        _directoryPath = directoryPath;
        _trashDirectory = trashDirectory;
        _trashStore = trashStore;
    }

    public ValueTask<VfsPath> CreateFolderAsync(VfsPath parent, string name, CancellationToken ct)
    {
        var fullPath = Path.Combine(_directoryPath, name);
        System.IO.Directory.CreateDirectory(fullPath);
        return ValueTask.FromResult(VfsPath.Combine(parent, name));
    }

    public ValueTask RenameAsync(VfsPath path, string newName, CancellationToken ct)
    {
        if (LocalFsProvider.NameProblem(newName, OperatingSystem.IsWindows()) is { } problem)
            throw new IOException(problem);
        var fullPath = Path.Combine(_directoryPath, path.FileName);
        var newPath = Path.Combine(_directoryPath, newName);

        // A change of case only finds the item itself here; the move below sorts that out.
        if (!string.Equals(newName, path.FileName, StringComparison.OrdinalIgnoreCase)
            && (System.IO.File.Exists(newPath) || System.IO.Directory.Exists(newPath)))
            throw new IOException($"There is already an item named '{newName}' in this folder.");

        if (System.IO.Directory.Exists(fullPath))
            System.IO.Directory.Move(fullPath, newPath);
        else
            System.IO.File.Move(fullPath, newPath);   // says so when the item is gone

        return ValueTask.CompletedTask;
    }

    public ValueTask<VfsPath> MoveAsync(VfsPath path, VfsPath destinationParent, CancellationToken ct)
    {
        var sourceFull = Path.Combine(_directoryPath, path.FileName);
        var destFull = Path.Combine(destinationParent.Value, path.FileName);   // file-scheme value IS the real path
        LocalTrash.MoveToTrash(sourceFull, destFull);   // general relocate: file/dir + cross-volume fallback
        return ValueTask.FromResult(VfsPath.Combine(destinationParent, path.FileName));
    }

    public async ValueTask<VfsPath?> DeleteAsync(VfsPath path, bool toTrash, CancellationToken ct)
    {
        var fullPath = Path.Combine(_directoryPath, path.FileName);

        if (toTrash && _trashStore is not null)
            return TrashProvider.PathOf(await _trashStore.AddAsync(fullPath, ct).ConfigureAwait(false));

        if (toTrash)
        {
            // Move to the trash directory under a collision-free name and return the new
            // location so the operation can be undone (restored to its original path).
            System.IO.Directory.CreateDirectory(_trashDirectory);
            var trashPath = UniqueTrashPath(path.FileName);

            LocalTrash.MoveToTrash(fullPath, trashPath);

            return new VfsPath("file", trashPath);
        }

        Bevel.Pal.Abstractions.PermanentDelete.Run(fullPath);
        return null;
    }

    /// <summary>Returns a path in the trash for <paramref name="name"/> that does not collide.</summary>
    private string UniqueTrashPath(string name)
    {
        var candidate = Path.Combine(_trashDirectory, name);
        if (!System.IO.File.Exists(candidate) && !System.IO.Directory.Exists(candidate))
            return candidate;

        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 1; ; i++)
        {
            candidate = Path.Combine(_trashDirectory, $"{stem} {i}{ext}");
            if (!System.IO.File.Exists(candidate) && !System.IO.Directory.Exists(candidate))
                return candidate;
        }
    }

    public ValueTask SetAttributesAsync(VfsPath path, VfsNodeAttributes attributes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var fullPath = Path.Combine(_directoryPath, path.FileName);

        // File.GetAttributes/SetAttributes work for both files and directories, so no
        // File/DirectoryInfo split is needed here.
        var current = System.IO.File.GetAttributes(fullPath);

        // Clear only the bits we manage, then re-apply from the requested set — every other
        // bit (Directory, Archive, Compressed, ReparsePoint, ...) is preserved untouched.
        var updated = current & ~(System.IO.FileAttributes.ReadOnly
            | System.IO.FileAttributes.Hidden
            | System.IO.FileAttributes.System);

        if (attributes.HasFlag(VfsNodeAttributes.ReadOnly)) updated |= System.IO.FileAttributes.ReadOnly;
        // Best-effort on macOS: FileAttributes.Hidden maps to the UF_HIDDEN flag via .NET's
        // Unix attribute shim, which Finder does respect, but it is NOT the same as a
        // dot-prefixed name — some tools/views may still surface the item. Treat this as an
        // approximation, not a guarantee, on non-Windows platforms.
        if (attributes.HasFlag(VfsNodeAttributes.Hidden)) updated |= System.IO.FileAttributes.Hidden;
        if (attributes.HasFlag(VfsNodeAttributes.System)) updated |= System.IO.FileAttributes.System;

        System.IO.File.SetAttributes(fullPath, updated);
        return ValueTask.CompletedTask;
    }

    public ValueTask<Stream> OpenWriteAsync(VfsPath file, CancellationToken ct)
    {
        var fullPath = Path.Combine(_directoryPath, file.FileName);

        // Ensure the target directory exists so a write is self-sufficient. Folder jobs
        // are scanned depth-first (children before their parent), so a nested file can be
        // written before its folder job runs; without this, that write would throw
        // DirectoryNotFoundException.
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            System.IO.Directory.CreateDirectory(dir);

        Stream stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
        return ValueTask.FromResult(stream);
    }
}

/// <summary>
/// Relocates a file or directory into the trash. A same-volume move is an atomic rename; a
/// cross-volume directory rename fails (EXDEV) because <see cref="System.IO.Directory.Move"/>
/// cannot span filesystems, so we recreate the tree at the destination and delete the original
/// (bevel-bb0). <see cref="System.IO.File.Move"/> already copies across volumes internally, so a
/// single file needs no special handling.
/// </summary>
public static class LocalTrash
{
    public static void MoveToTrash(string source, string destination)
    {
        // A same-volume Directory.Move onto an existing directory throws IOException, which the
        // cross-volume fallback below would misread as EXDEV and "recover" by copy-merge + delete of
        // the source — silently destroying it. Trash always passes a unique destination, so this only
        // guards the general-relocate reuse (MoveAsync); make a collision an explicit error either way
        // (bevel-376 review).
        if (System.IO.Directory.Exists(destination) || System.IO.File.Exists(destination))
            throw new IOException($"Cannot move to '{destination}': an item with that name already exists.");

        if (System.IO.Directory.Exists(source))
            MoveDirectory(source, destination);
        else
            System.IO.File.Move(source, destination);
    }

    internal static void MoveDirectory(string source, string destination)
    {
        try
        {
            // Fast path: an atomic rename when source and trash share a volume.
            System.IO.Directory.Move(source, destination);
        }
        catch (DirectoryNotFoundException)
        {
            // A genuinely missing source — surface it rather than masking it with copy+delete.
            throw;
        }
        catch (IOException)
        {
            // Cross-volume (EXDEV) or a similar rename refusal: recreate the tree at the trash
            // location, then remove the original. The destination is a fresh, unique path (guarded
            // in MoveToTrash), so there is nothing to overwrite.
            try
            {
                CopyDirectory(source, destination);
            }
            catch
            {
                // The copy failed partway (disk full, permission, ...): delete the orphaned partial
                // destination and leave the SOURCE fully intact, then surface the failure — never
                // half-move (bevel-a3r). Safe to delete the whole destination: it was freshly created.
                try { System.IO.Directory.Delete(destination, recursive: true); } catch { }
                throw;
            }
            System.IO.Directory.Delete(source, recursive: true);
        }
    }

    /// <summary>Recursively copies every file and subdirectory of <paramref name="source"/> into
    /// <paramref name="destination"/> (which is created if needed). Symlinks are RECREATED as links,
    /// never followed: following a directory symlink would copy outside the tree — or recurse forever
    /// if it points at an ancestor (bevel-brax).</summary>
    public static void CopyDirectory(string source, string destination)
    {
        System.IO.Directory.CreateDirectory(destination);

        foreach (var file in System.IO.Directory.EnumerateFiles(source))
        {
            var dest = Path.Combine(destination, Path.GetFileName(file));
            var linkTarget = new System.IO.FileInfo(file).LinkTarget;
            if (linkTarget is not null)
                System.IO.File.CreateSymbolicLink(dest, linkTarget);   // recreate the link, don't copy its target's bytes
            else
                System.IO.File.Copy(file, dest);
        }

        foreach (var dir in System.IO.Directory.EnumerateDirectories(source))
        {
            var dest = Path.Combine(destination, Path.GetFileName(dir));
            var linkTarget = new System.IO.DirectoryInfo(dir).LinkTarget;
            if (linkTarget is not null)
                FolderLink.Create(dest, linkTarget);   // recreate the link; do NOT recurse into it
            else
                CopyDirectory(dir, dest);   // a real subdirectory — recurse
        }
    }
}

file sealed class LocalDirectoryWatcher : IDirectoryWatcher
{
    private readonly FileSystemWatcher _watcher;
    private readonly Subject<FsChangeBatch> _subject = new();

    // FileSystemWatcher raises events on threadpool threads and can deliver a queued
    // event even after EnableRaisingEvents is cleared. The gate serializes Notify against
    // Dispose so OnNext is never called on a disposed Subject.
    private readonly object _gate = new();
    private bool _disposed;

    public LocalDirectoryWatcher(string path)
    {
        _watcher = new FileSystemWatcher(path)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true,
        };

        _watcher.Created += (s, e) => Notify();
        _watcher.Deleted += (s, e) => Notify();
        _watcher.Changed += (s, e) => Notify();
        _watcher.Renamed += (s, e) => Notify();
        _watcher.Error += (s, e) => OnWatcherError();
    }

    public IObservable<FsChangeBatch> Changes => _subject;

    private void Notify()
    {
        // Batching via debounce is handled at the consumer level (FM-141).
        // For now, emit a rescan signal (empty paths = "rescan folder").
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                _subject.OnNext(new FsChangeBatch(
                    Array.Empty<VfsPath>(),
                    Array.Empty<VfsPath>(),
                    Array.Empty<VfsPath>(),
                    Array.Empty<(VfsPath, VfsPath)>()));
            }
            catch
            {
                // A subscriber throwing must not crash the FileSystemWatcher's thread-pool
                // callback and tear down watching (review R5).
            }
        }
    }

    private void OnWatcherError()
    {
        // A watcher error (typically InternalBufferOverflowException) drops events and can
        // stop the watcher raising further notifications. Emit one rescan so the consumer
        // refreshes, then try to resume watching (review #14).
        Notify();
        lock (_gate)
        {
            if (_disposed) return;
            try { _watcher.EnableRaisingEvents = true; }
            catch { /* watcher unrecoverable; the rescan above is the best-effort recovery */ }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        // Stop new events, then dispose. Any in-flight Notify has either already
        // completed under the gate or will observe _disposed and return.
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _subject.Dispose();
    }
}

internal static class FileTypeDescription
{
    /// <summary>Human-readable type label for a file extension (single source of truth).</summary>
    public static string ForExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".txt" => "Text Document",
        ".pdf" => "PDF Document",
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tiff" => "Image",
        ".zip" => "Compressed (zipped) Folder",
        ".exe" or ".app" => "Application",
        "" => "File",
        _ => $"{extension.TrimStart('.').ToUpperInvariant()} File",
    };
}
