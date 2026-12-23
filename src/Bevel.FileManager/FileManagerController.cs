using Bevel.Core.Vfs;
using Bevel.FileManager.FileOperations;
using Bevel.FileManager.Navigation;

namespace Bevel.FileManager;

/// <summary>
/// The command seam between the file-manager UI and <see cref="FileOperationService"/>
/// (bevel-o2t). Owns navigation history, the current directory, the active selection, and a
/// cut/copy clipboard; translates high-level actions (copy/cut/paste/delete/rename/new-folder)
/// into <see cref="FileOperationService"/> requests or VFS mutations.
///
/// Both the window (today) and the future M4 Apple-Events dispatcher drive the manager through
/// this one object, so any action a user can take an agent can take too. It has no Avalonia
/// dependency and is unit-testable in isolation — the view pushes selection into it and reacts
/// to <see cref="CurrentDirectoryChanged"/> / <see cref="NavigationStateChanged"/>.
/// </summary>
public sealed class FileManagerController : IDisposable
{
    private readonly VfsRoot _vfs;
    private readonly FileOperationService _fileOps;
    private readonly NavigationStack _nav = new();

    private IReadOnlyList<VfsPath> _selection = Array.Empty<VfsPath>();


    public FileManagerController(VfsRoot vfs, FileOperationService fileOps)
    {
        _vfs = vfs;
        _fileOps = fileOps;
    }

    // ── State ──────────────────────────────────────────────────────────
    public VfsPath CurrentDirectory => _nav.Current;
    public bool CanGoBack => _nav.CanGoBack;
    public bool CanGoForward => _nav.CanGoForward;

    /// <summary>Back-history paths, most-recent-first.</summary>
    public IReadOnlyList<VfsPath> BackHistory => _nav.Back;

    /// <summary>Forward-history paths, nearest-next-first.</summary>
    public IReadOnlyList<VfsPath> ForwardHistory => _nav.Forward;

    /// <summary>
    /// The full navigation history as labeled, indexed entries (oldest first). The address bar's
    /// recent-locations chevron lists their paths (bevel-c11a); an entry's
    /// <see cref="HistoryEntry.Index"/> is what <see cref="JumpToHistory"/> takes.
    /// </summary>
    public IReadOnlyList<HistoryEntry> HistoryMenu
        => _nav.Entries.Select((p, i) => new HistoryEntry(i, p, HistoryEntry.LabelFor(p))).ToArray();

    /// <summary>The absolute index of the current directory within <see cref="HistoryMenu"/>.</summary>
    public int HistoryPosition => _nav.Position;

    public IReadOnlyList<VfsPath> Selection => _selection;
    /// <summary>Where cut and copied files go. The view replaces it with the system clipboard.</summary>
    public IFileClipboard Clipboard { get; set; } = new MemoryFileClipboard();
    public bool HasClipboard => Clipboard.HasFiles;
    public bool CanUndo => _fileOps.Undo.CanUndo;

    /// <summary>What the next undo reverses, for its menu label; null when there is nothing to undo.</summary>
    public FileOpKind? UndoKind => _fileOps.Undo.Peek()?.OriginalKind;

    /// <summary>Live progress of the running operation — the view subscribes for its progress dialog.</summary>
    public IObservable<FileOpProgress> Progress => _fileOps.Progress;

    /// <summary>
    /// Optional hook the view installs to present a running request through a progress UI. It is
    /// handed the request and its live <see cref="IFileOpHandle"/> (the operation is already
    /// started); the runner awaits <see cref="IFileOpHandle.Completion"/> and may call
    /// <see cref="IFileOpHandle.Cancel"/> — which stops only that operation, never another
    /// window's (bevel-c8g). When null, requests run to completion directly. This lets the
    /// ProgressDialog live in the view while all mutations still funnel through this one seam.
    /// </summary>
    public Func<FileOpRequest, IFileOpHandle, Task<FileOpResult>>? OperationRunner { get; set; }

    // ── Events ─────────────────────────────────────────────────────────
    /// <summary>The current directory changed (navigate/refresh) — the view should (re)load it.</summary>
    public event Action<VfsPath>? CurrentDirectoryChanged;

    /// <summary>Back/Forward availability changed.</summary>
    public event Action? NavigationStateChanged;

    /// <summary>A mutation finished (success or partial). For observers — status bar, AE logs.</summary>
    public event Action<FileOpResult>? OperationCompleted;

    // ── Selection (pushed from the view, or set directly by an agent) ───
    public void SetSelection(IReadOnlyList<VfsPath> paths) => _selection = paths ?? Array.Empty<VfsPath>();

    // ── Navigation ─────────────────────────────────────────────────────
    public void NavigateTo(VfsPath path)
    {
        // Navigating to where we already are is a no-op. Re-firing Arrived would start a second,
        // racing LoadDirectory of the same folder — which streams a duplicate listing. (This
        // happens on startup: SetController navigates Home, then the window factory navigates to
        // the same Home.) Use Refresh() to force a genuine reload.
        if (_nav.Count > 0 && _nav.Current == path) return;
        _nav.Push(path);
        Arrived(path);
    }

    /// <summary>Makes <paramref name="path"/> the first entry of a fresh history, for a prepared window that is
    /// now given to the user.</summary>
    public void StartAt(VfsPath path)
    {
        if (_nav.Count > 0 && _nav.Current == path) return;
        _nav.Clear();
        NavigateTo(path);
    }

    /// <summary>A folder was renamed: follow it, in the current location and in the history.</summary>
    public void Repoint(VfsPath from, VfsPath to)
    {
        var before = _nav.Current;
        _nav.Repoint(from, to);
        if (_nav.Current != before) Arrived(_nav.Current);
    }

    public void GoBack() { if (_nav.GoBack() is { } p) Arrived(p); }
    public void GoForward() { if (_nav.GoForward() is { } p) Arrived(p); }

    // GoUp returns the parent without mutating the stack; record it as forward history.
    public void GoUp() { if (_nav.GoUp() is { } p) { _nav.Push(p); Arrived(p); } }

    /// <summary>
    /// Jump directly to an entry in <see cref="HistoryMenu"/> (by its absolute
    /// <see cref="HistoryEntry.Index"/>) — repositions the history pointer WITHOUT pushing a new
    /// entry or truncating forward history, then fires the same arrival events as
    /// <see cref="GoBack"/>/<see cref="GoForward"/>. No-op if <paramref name="index"/> is out of range.
    /// </summary>
    public void JumpToHistory(int index) { if (_nav.GoTo(index) is { } p) Arrived(p); }

    /// <summary>Re-raise the current directory so the view reloads it (no history change).</summary>
    public void Refresh() => CurrentDirectoryChanged?.Invoke(_nav.Current);

    private void Arrived(VfsPath path)
    {
        NavigationStateChanged?.Invoke();
        CurrentDirectoryChanged?.Invoke(path);
    }

    // ── Clipboard ──────────────────────────────────────────────────────
    // With nothing selected, whatever is on the clipboard stays there.
    public Task CopyToClipboard(IReadOnlyList<VfsPath> paths) =>
        paths.Count == 0 ? Task.CompletedTask : Clipboard.SetAsync(new(paths.ToArray(), IsCut: false));
    public Task CutToClipboard(IReadOnlyList<VfsPath> paths) =>
        paths.Count == 0 ? Task.CompletedTask : Clipboard.SetAsync(new(paths.ToArray(), IsCut: true));
    public Task CopySelectionToClipboard() => CopyToClipboard(_selection);
    public Task CutSelectionToClipboard() => CutToClipboard(_selection);

    // ── Mutations (delegate to FileOperationService) ───────────────────
    public Task<FileOpResult> CopyAsync(IReadOnlyList<VfsPath> sources, VfsPath destination, CancellationToken ct = default)
        => RejectSelfNesting(FileOpKind.Copy, sources, destination) is { } r ? Reject(r)
            : RunAsync(new CopyRequest { Timestamp = DateTimeOffset.UtcNow, Sources = sources, Destination = destination }, ct);

    public Task<FileOpResult> MoveAsync(IReadOnlyList<VfsPath> sources, VfsPath destination, CancellationToken ct = default)
        => RejectSelfNesting(FileOpKind.Move, sources, destination) is { } r ? Reject(r)
            : RunAsync(new MoveRequest { Timestamp = DateTimeOffset.UtcNow, Sources = sources, Destination = destination }, ct);

    /// <summary>Surface a pre-flight rejection the same way a completed op is surfaced (dialog/status
    /// via OperationCompleted), without entering FileOperationService.</summary>
    private Task<FileOpResult> Reject(FileOpResult result)
    {
        OperationCompleted?.Invoke(result);
        return Task.FromResult(result);
    }

    /// <summary>Guards the one choke point both the drag-drop and the Move/Copy-To-Folder dialog
    /// paths funnel through: a folder cannot be moved or copied INTO itself or its own subtree —
    /// that would recurse forever / destroy the source. Returns a Failed result (surfaced via
    /// OperationCompleted, no throw) when the destination is the source or lies under it; null to
    /// proceed. (ce-review bevel-4y3y.)</summary>
    private static FileOpResult? RejectSelfNesting(FileOpKind kind, IReadOnlyList<VfsPath> sources, VfsPath destination)
    {
        foreach (var src in sources)
        {
            if (destination.IsAtOrUnder(src))
            {
                var verb = kind == FileOpKind.Move ? "move" : "copy";
                return new FileOpResult
                {
                    OperationId = Guid.NewGuid().ToString("N"),
                    Kind = kind,
                    Status = FileOpStatus.Failed,
                    ItemResults = Array.Empty<FileItemResult>(),
                    ErrorMessage = $"You can't {verb} the folder '{src.FileName}' into itself.",
                };
            }
        }
        return null;
    }

    public Task<FileOpResult> DeleteAsync(IReadOnlyList<VfsPath> paths, bool toTrash, CancellationToken ct = default)
        => RunAsync(new DeleteRequest { Timestamp = DateTimeOffset.UtcNow, Paths = paths, ToTrash = toTrash }, ct);

    /// <summary>bevel-j905: permanently delete EVERY item in the Trash (hidden entries included) through
    /// the normal delete pipeline — so it runs with progress + cancel like any other op. toTrash: false
    /// because the items are already in the Trash. Returns the op result; reachable by an agent too.</summary>
    public async Task<FileOpResult> EmptyTrashAsync(CancellationToken ct = default)
    {
        return await DeleteAsync(await TrashItemsAsync(ct), toTrash: false, ct);
    }

    /// <summary>Sorts deleted items by the folder they came from. Items nobody kept a record of are
    /// under null, and the user has to choose where they go.</summary>
    public Task<ILookup<VfsPath?, VfsPath>> OriginalFoldersAsync(IReadOnlyList<VfsPath> paths) => Task.Run(() =>
        paths.ToLookup(p => _vfs.GetProvider(p) is TrashProvider trash ? trash.OriginalOf(p)?.Parent : null));

    /// <summary>Everything in the Trash, hidden entries included. Listed off the caller's thread.</summary>
    public Task<IReadOnlyList<VfsPath>> TrashItemsAsync(CancellationToken ct = default) => Task.Run(async () =>
    {
        var paths = new List<VfsPath>();
        await foreach (var node in _vfs.EnumerateAsync(VfsPath.Root("trash"),
            new EnumerateOptions { IncludeHidden = true }, ct))
            paths.Add(node.Path);
        return (IReadOnlyList<VfsPath>)paths;
    }, ct);

    public Task<FileOpResult> RenameAsync(VfsPath path, string newName, CancellationToken ct = default)
        => RunAsync(new RenameRequest { Timestamp = DateTimeOffset.UtcNow, Path = path, NewName = newName }, ct);

    public async Task<FileOpResult> UndoAsync(CancellationToken ct = default)
    {
        var result = await _fileOps.UndoAsync(ct);
        OperationCompleted?.Invoke(result);
        return result;
    }

    /// <summary>Delete the current selection; null when nothing is selected.</summary>
    public Task<FileOpResult>? DeleteSelectionAsync(bool toTrash, CancellationToken ct = default)
        => _selection.Count == 0 ? null : DeleteAsync(_selection, toTrash, ct);

    /// <summary>
    /// Paste the clipboard into the current directory: copy, or move for a cut (which is then
    /// consumed). Returns null when the clipboard is empty.
    /// </summary>
    public async Task<FileOpResult?> PasteAsync(CancellationToken ct = default)
    {
        var destination = CurrentDirectory;   // reading the clipboard takes a moment; the user may move on
        if (await Clipboard.GetAsync() is not { } clip) return null;
        var result = clip.IsCut
            ? await MoveAsync(clip.Paths, destination, ct)
            : await CopyAsync(clip.Paths, destination, ct);
        if (clip.IsCut) await Clipboard.ClearAsync();
        return result;
    }

    /// <summary>
    /// Create a new folder in <paramref name="directory"/> (default: current), picking a free
    /// name like Explorer ("New Folder", "New Folder (2)", …). Returns its path, or null when
    /// the target is read-only. Undo is not yet wired (see bevel-o2t.2 / follow-up).
    /// </summary>
    public async Task<VfsPath?> NewFolderAsync(VfsPath? directory = null, string baseName = "New Folder", CancellationToken ct = default)
    {
        var dir = directory ?? CurrentDirectory;
        var mutator = await _vfs.GetProvider(dir).GetMutatorAsync(dir, ct);
        if (mutator is null) return null;

        // CreateFolderAsync is idempotent (Directory.CreateDirectory), so choose a free name
        // ourselves rather than silently reusing an existing folder.
        var existing = await ExistingNamesAsync(dir, ct);

        var name = baseName;
        for (var n = 2; existing.Contains(name); n++)
            name = $"{baseName} ({n})";

        return await mutator.CreateFolderAsync(dir, name, ct);
    }

    /// <summary>The display names already in <paramref name="dir"/>, for picking a free "New …" name.
    /// LocalFsProvider.EnumerateAsync is synchronous, so the walk runs via Task.Run, off the UI thread
    /// (bevel-2vls). Best-effort: any failure yields an empty set and the caller keeps the base name.</summary>
    private async Task<HashSet<string>> ExistingNamesAsync(VfsPath dir, CancellationToken ct)
    {
        try
        {
            return await Task.Run(async () =>
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await foreach (var child in _vfs.EnumerateAsync(dir, new EnumerateOptions(), ct).ConfigureAwait(false))
                    names.Add(child.DisplayName);
                return names;
            }, ct);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Create a new empty file in <paramref name="directory"/> (default: current), picking a free
    /// name like Explorer ("New Text Document.txt", "New Text Document (2).txt", …). Returns its
    /// path, or null when the target is read-only. Reuses the mutator's OpenWriteAsync (FileMode.Create)
    /// to touch an empty file — no new mutator surface needed.
    /// </summary>
    public async Task<VfsPath?> NewFileAsync(VfsPath? directory = null, string baseName = "New Text Document",
        string extension = ".txt", CancellationToken ct = default)
    {
        var dir = directory ?? CurrentDirectory;
        var mutator = await _vfs.GetProvider(dir).GetMutatorAsync(dir, ct);
        if (mutator is null) return null;

        var existing = await ExistingNamesAsync(dir, ct);

        var fileName = baseName + extension;
        for (var n = 2; existing.Contains(fileName); n++)
            fileName = $"{baseName} ({n}){extension}";

        var filePath = VfsPath.Combine(dir, fileName);
        await using (await mutator.OpenWriteAsync(filePath, ct)) { }   // create the empty file, then close
        return filePath;
    }

    /// <summary>
    /// Disposes the wrapped <see cref="FileOperationService"/>: this controller's in-flight
    /// operations are cancelled (draining gracefully as Cancelled) and its progress stream
    /// completes. Each controller owns exactly one service (per tab / per window), so the view
    /// calls this when its tab or window closes (bevel-70g). Mutations afterwards throw
    /// <see cref="ObjectDisposedException"/>; navigation state remains readable.
    /// </summary>
    public void Dispose() => _fileOps.Dispose();

    private async Task<FileOpResult> RunAsync(FileOpRequest request, CancellationToken ct)
    {
        // Begin links ct into the operation's own cancellation source, so an agent/test caller's
        // token keeps working even when a view runner is installed; the runner cancels through
        // the handle instead of a second ambient token (bevel-c8g).
        var handle = _fileOps.Begin(request, ct);
        var result = OperationRunner is { } run ? await run(request, handle) : await handle.Completion;
        OperationCompleted?.Invoke(result);
        return result;
    }
}
