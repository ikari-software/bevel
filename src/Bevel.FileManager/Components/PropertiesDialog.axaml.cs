using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Bevel.Core.Vfs;
using Bevel.FileManager.Navigation;
using Bevel.UI;

namespace Bevel.FileManager.Components;

/// <summary>
/// Win2000-style modal "Properties" sheet (General tab only, M0): shows type/location/size/dates
/// for a single VFS node, or a simplified combined summary for a multi-selection. Backs Alt+Enter,
/// File&gt;Properties and the toolbar Properties button (FileManagerWindow.ShowProperties).
/// </summary>
/// <remarks>
/// Deliberate simplifications (tracked as follow-ups by the caller):
/// <list type="bullet">
/// <item>
/// "Size on disk" is derived by rounding each file's <see cref="IVfsNode.Size"/> up to a 4 KiB
/// cluster boundary. There's no real cluster-size probe per volume; it's an approximation.
/// </item>
/// <item>
/// For a single-node selection, the name TextBox and the Read-only/Hidden checkboxes are
/// editable and commit via <see cref="IVfsMutator.RenameAsync"/> /
/// <see cref="IVfsMutator.SetAttributesAsync"/> on OK/Apply (bevel-iuh). A multi-selection or
/// empty selection stays display-only/disabled, matching the prior simplified sheet.
/// </item>
/// <item>
/// A multi-selection collapses to a simplified sheet (combined size, common type/location if they
/// agree, no per-item dates/attributes) rather than showing every item's full detail.
/// </item>
/// <item>
/// When a commit fails (permission denied, name collision, node raced away, ...) a message says why and
/// the dialog stays open, so the user can adjust and retry.
/// </item>
/// </list>
/// </remarks>
public partial class PropertiesDialog : BevelWindow
{
    /// <summary>The subset of <see cref="VfsNodeAttributes"/> this sheet's checkboxes edit.
    /// Any other bits (e.g. System) are read at populate time and preserved verbatim on commit.</summary>
    private const VfsNodeAttributes EditableAttributeMask = VfsNodeAttributes.ReadOnly | VfsNodeAttributes.Hidden;

    private readonly VfsRoot _vfsRoot;
    private readonly IReadOnlyList<IVfsNode> _items;
    private readonly CancellationTokenSource _cts = new();

    // Single-node commit state (unused/inert for multi/empty selections).
    private VfsPath _currentPath;
    private string _initialName = "";
    private VfsNodeAttributes _initialAttributes;
    private bool _dirty;
    private bool _committing;

    /// <summary>Parameterless constructor for the XAML previewer only — never used at runtime.</summary>
    public PropertiesDialog() : this(new VfsRoot(), Array.Empty<IVfsNode>())
    {
    }

    /// <summary>Convenience constructor for a single-node selection.</summary>
    public PropertiesDialog(VfsRoot vfsRoot, IVfsNode item) : this(vfsRoot, new[] { item })
    {
    }

    public PropertiesDialog(VfsRoot vfsRoot, IReadOnlyList<IVfsNode> items)
    {
        _vfsRoot = vfsRoot;
        _items = items;
        InitializeComponent();

        OkButton.Click += async (_, _) => await OnOkAsync();
        CancelButton.Click += (_, _) => Close();
        ApplyButton.Click += async (_, _) => await OnApplyAsync();

        Populate();

        // Wire dirty-tracking after the initial populate so setting Text/IsChecked from
        // Populate() above doesn't itself flip the dirty flag.
        NameBox.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) UpdateDirty(); };
        ReadOnlyCheckBox.PropertyChanged += (_, e) => { if (e.Property == ToggleButton.IsCheckedProperty) UpdateDirty(); };
        HiddenCheckBox.PropertyChanged += (_, e) => { if (e.Property == ToggleButton.IsCheckedProperty) UpdateDirty(); };
    }

    /// <summary>Shows the dialog modally over <paramref name="owner"/>.</summary>
    public Task ShowAsync(Window owner) => ShowDialog(owner);

    /// <summary>
    /// True once a rename and/or attribute change committed successfully via OK or Apply, so the
    /// caller (FileManagerWindow.ShowProperties) knows to refresh its listing.
    /// </summary>
    internal bool CommittedChange { get; private set; }

    /// <summary>
    /// Exposed for tests: the async folder Contains/size scan started for a single-folder
    /// selection, if one was started (null for files or multi-selection). Tests await this
    /// instead of racing the background walk.
    /// </summary>
    internal Task? ContainsScanTask { get; private set; }

    /// <summary>
    /// Exposed for tests: the async recursive-size scan started for a multi-selection that
    /// includes one or more folders (null when the selection is folder-free, since that case
    /// resolves synchronously). Mirrors <see cref="ContainsScanTask"/>.
    /// </summary>
    internal Task? MultiScanTask { get; private set; }

    // ── Exposed for tests (InternalsVisibleTo Bevel.FileManager.Tests) ─────

    internal TextBox NameField => NameBox;
    internal TextBlock TypeValue => TypeText;
    internal TextBlock LocationValue => LocationText;
    internal TextBlock SizeValue => SizeText;
    internal TextBlock SizeOnDiskValue => SizeOnDiskText;
    internal TextBlock ContainsValue => ContainsText;
    internal Grid ContainsRowGrid => ContainsRow;
    internal TextBlock CreatedValue => CreatedText;
    internal TextBlock ModifiedValue => ModifiedText;
    internal TextBlock AccessedValue => AccessedText;
    internal CheckBox ReadOnlyCheck => ReadOnlyCheckBox;
    internal CheckBox HiddenCheck => HiddenCheckBox;
    internal Button Ok => OkButton;
    internal Button Cancel => CancelButton;
    internal Button Apply => ApplyButton;

    /// <summary>Test hook: runs the same commit-then-close logic as clicking OK, awaitably
    /// (the Click handler itself is fire-and-forget, which a test can't deterministically await).</summary>
    internal Task OkAsync() => OnOkAsync();

    /// <summary>Test hook: runs the same commit logic as clicking Apply, awaitably.</summary>
    internal Task ApplyAsync() => OnApplyAsync();

    protected override void OnClosed(EventArgs e)
    {
        _cts.Cancel();   // not disposed: a drive may still be answering
        base.OnClosed(e);
    }

    // ── Population ──────────────────────────────────────────────────────

    private void Populate()
    {
        if (_items.Count == 0)
        {
            Title = "Properties";
            ContainsRow.IsVisible = false;
            ReadOnlyCheckBox.IsEnabled = false;
            HiddenCheckBox.IsEnabled = false;
            return;
        }

        if (_items.Count == 1)
            PopulateSingle(_items[0]);
        else
            PopulateMulti(_items);
    }

    private void PopulateSingle(IVfsNode node)
    {
        Title = $"{node.DisplayName} Properties";
        NameBox.Text = node.DisplayName;

        IconHost.Child = GlyphIcon.For(node.IconKey, 32);   // the real per-type semantic glyph

        TypeText.Text = node.TypeDescription;
        LocationText.Text = DescribeLocation(node.Path);

        if (node.Kind == VfsNodeKind.Volume)
        {
            PopulateVolume(node);
            return;
        }

        var isFolder = IsFolderKind(node.Kind);
        ContainsRow.IsVisible = isFolder;

        if (isFolder)
        {
            SizeText.Text = "Calculating...";
            SizeOnDiskText.Text = "Calculating...";
            ContainsText.Text = "Calculating...";
            ContainsScanTask = ScanFolderAsync(node.Path, _cts.Token);
        }
        else
        {
            var size = node.Size ?? 0;
            SizeText.Text = FileSize.WithBytes(size);
            SizeOnDiskText.Text = FileSize.WithBytes(RoundUpToCluster(size));
        }

        CreatedText.Text = node.Created?.ToLocalTime().ToString("g") ?? "-";
        ModifiedText.Text = node.Modified?.ToLocalTime().ToString("g") ?? "-";
        AccessedText.Text = node.Accessed?.ToLocalTime().ToString("g") ?? "-";

        // A single-node selection is editable: name + Read-only/Hidden commit via OK/Apply
        // (see class remarks / bevel-iuh). Track the "as loaded" state for dirty comparison.
        _currentPath = node.Path;
        _initialName = node.DisplayName;
        _initialAttributes = node.Attributes;

        // My Computer and the like have no name to change, and renaming a file in the bin would cut it off from
        // the record of where it came from.
        var editable = node.Kind != VfsNodeKind.VirtualRoot && node.Path.Scheme != "trash";
        NameBox.IsReadOnly = !editable;
        ReadOnlyCheckBox.IsEnabled = editable;
        HiddenCheckBox.IsEnabled = editable;
        ReadOnlyCheckBox.IsChecked = node.Attributes.HasFlag(VfsNodeAttributes.ReadOnly);
        HiddenCheckBox.IsChecked = node.Attributes.HasFlag(VfsNodeAttributes.Hidden);
    }

    /// <summary>A drive has room rather than contents, and nothing about it can be edited here.</summary>
    private void PopulateVolume(IVfsNode node)
    {
        NameBox.IsReadOnly = true;
        DatesAndAttributes.IsVisible = false;
        ReadOnlyCheckBox.IsEnabled = false;
        HiddenCheckBox.IsEnabled = false;
        LocationLabel.Text = "File system:";
        SizeLabel.Text = "Used space:";
        SizeOnDiskLabel.Text = "Free space:";
        ContainsLabel.Text = "Capacity:";

        Show(node.Volume);
        if (node.Volume is { TotalSize: 0 } unknown) ContainsScanTask = ReadAsync(unknown.MountPath);

        void Show(VolumeInfo? drive)
        {
            var known = drive is { TotalSize: > 0 };
            LocationText.Text = known && drive!.Format.Length > 0 ? drive.Format : "-";
            SizeText.Text = known ? FileSize.WithBytes(drive!.TotalSize - drive.FreeSpace) : "-";
            SizeOnDiskText.Text = known ? FileSize.WithBytes(drive!.FreeSpace) : "-";
            ContainsText.Text = known ? FileSize.WithBytes(drive!.TotalSize) : "-";
        }

        // The Network list doesn't ask its drives, because one that is offline takes long to answer.
        async Task ReadAsync(string mount)
        {
            if (await Task.Run(() => VolumeInfo.Read(mount)) is { } read && !_cts.IsCancellationRequested) Show(read);
        }
    }

    private void PopulateMulti(IReadOnlyList<IVfsNode> items)
    {
        Title = $"{items.Count} Items Properties";
        NameBox.Text = $"{items.Count} items selected";
        NameBox.IsReadOnly = true;

        IconHost.Child = GlyphIcon.For(IconKey.Unknown, 32);   // generic document for a mixed selection

        var allFolders = items.All(i => IsFolderKind(i.Kind));
        var allFiles = items.All(i => i.Kind == VfsNodeKind.File);
        TypeText.Text = allFolders ? "File Folders" : allFiles ? "Files" : "Multiple Types";

        var parents = items.Select(i => DescribeLocation(i.Path)).Distinct().ToList();
        LocationText.Text = parents.Count == 1 ? parents[0] : "(various locations)";

        // Multi-selection sums the selected items' sizes; folders in the selection are recursed
        // into (same capped/skip-on-error walk as ScanFolderAsync) so their contents count toward
        // the combined size. Size-on-disk sums each individual file's size rounded up to a 4 KiB
        // cluster boundary (no per-volume cluster probe — see class remarks).
        var topFiles = items.Where(i => !IsFolderKind(i.Kind)).ToList();
        var topFolders = items.Where(i => IsFolderKind(i.Kind) && i.Volume is null).ToList();

        // A drive counts with its used space.
        var used = items.Sum(i => i.Volume is { } v ? v.TotalSize - v.FreeSpace : 0);
        var fileSize = used + topFiles.Where(i => i.Size.HasValue).Sum(i => i.Size!.Value);
        var fileSizeOnDisk = used + topFiles.Sum(i => RoundUpToCluster(i.Size ?? 0));

        if (topFolders.Count == 0)
        {
            SizeText.Text = FileSize.WithBytes(fileSize);
            SizeOnDiskText.Text = FileSize.WithBytes(fileSizeOnDisk);
        }
        else
        {
            SizeText.Text = "Calculating...";
            SizeOnDiskText.Text = "Calculating...";
            MultiScanTask = ScanMultiAsync(topFolders, fileSize, fileSizeOnDisk, _cts.Token);
        }

        ContainsRow.IsVisible = false;
        CreatedText.Text = "-";
        ModifiedText.Text = "-";
        AccessedText.Text = "-";

        // Multi-selection stays a simplified, display-only sheet — no per-item commit target.
        ReadOnlyCheckBox.IsEnabled = false;
        HiddenCheckBox.IsEnabled = false;
        ReadOnlyCheckBox.IsChecked = false;
        HiddenCheckBox.IsChecked = false;
    }

    // ── Dirty tracking + commit (single-node selection only) ────────────

    /// <summary>Recomputes <see cref="_dirty"/> from the current name/attribute controls and
    /// enables/disables Apply accordingly. No-op for multi/empty selections.</summary>
    private void UpdateDirty()
    {
        if (_items.Count != 1) return;

        var nameChanged = !string.Equals(NameBox.Text, _initialName, StringComparison.Ordinal);
        var attrsChanged = CurrentEditableAttributes() != (_initialAttributes & EditableAttributeMask);
        _dirty = nameChanged || attrsChanged;
        ApplyButton.IsEnabled = _dirty && !_committing;
    }

    private VfsNodeAttributes CurrentEditableAttributes()
    {
        var attrs = VfsNodeAttributes.None;
        if (ReadOnlyCheckBox.IsChecked == true) attrs |= VfsNodeAttributes.ReadOnly;
        if (HiddenCheckBox.IsChecked == true) attrs |= VfsNodeAttributes.Hidden;
        return attrs;
    }

    private async Task OnOkAsync()
    {
        if (_dirty && !await CommitAsync())
            return; // commit failed — keep the dialog open so the user can adjust/retry.

        Close();
    }

    private async Task OnApplyAsync()
    {
        if (!_dirty) return;
        await CommitAsync(); // stays open regardless of outcome; UpdateDirty() re-syncs Apply.
    }

    /// <summary>
    /// Commits the pending name/attribute changes for the single selected node via its parent
    /// folder's <see cref="IVfsMutator"/>. On a failure (permission denied, name collision, node raced
    /// away, ...) says why and returns <c>false</c>, so the caller can leave the dialog open.
    /// </summary>
    private async Task<bool> CommitAsync()
    {
        if (_items.Count != 1 || !_dirty) return true;

        _committing = true;
        OkButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        ApplyButton.IsEnabled = false;
        CommitError = null;

        try
        {
            var parent = _currentPath.Parent;
            var mutator = await _vfsRoot.GetProvider(parent).GetMutatorAsync(parent, _cts.Token)
                ?? throw new IOException("This item can't be changed.");

            // An untouched name is left alone, even one with spaces around it.
            var newName = NameBox.Text == _initialName ? _initialName : NameBox.Text?.Trim() ?? "";
            if (!string.Equals(newName, _initialName, StringComparison.Ordinal))
            {
                var from = _currentPath;
                await Task.Run(async () => await mutator.RenameAsync(from, newName, _cts.Token));
                // Recorded at once: if the attributes fail below, a retry must look for the new name.
                _currentPath = VfsPath.Combine(parent, newName);
                _initialName = newName;
                CommittedChange = true;
            }
            NameBox.Text = _initialName;

            var newEditableAttrs = CurrentEditableAttributes();
            if (newEditableAttrs != (_initialAttributes & EditableAttributeMask))
            {
                var mergedAttrs = (_initialAttributes & ~EditableAttributeMask) | newEditableAttrs;
                var path = _currentPath;
                await Task.Run(async () => await mutator.SetAttributesAsync(path, mergedAttrs, _cts.Token));
                _initialAttributes = mergedAttrs;
                CommittedChange = true;
            }
        }
        catch (OperationCanceledException) { return false; }   // closed meanwhile
        catch (Exception e) { CommitError = e.Message; }
        finally
        {
            _committing = false;
            OkButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
            UpdateDirty();
        }

        if (CommitError is null) return true;
        if (IsVisible) await new MessageDialog("Properties", CommitError).ShowDialog(this);
        return false;
    }

    /// <summary>Why the last OK or Apply failed, as shown to the user; null when it worked.</summary>
    internal string? CommitError { get; private set; }

    private static string DescribeLocation(VfsPath path)
        => FilerPaths.Full(FilerPaths.Parent(path) ?? path);

    // ── Folder size / contents scan ─────────────────────────────────────

    /// <summary>What a walk through some folders added up to.</summary>
    /// <param name="Truncated">The walk stopped at its limit, so the numbers are too low.</param>
    /// <param name="Unread">Folders that couldn't be read, usually for lack of permission.</param>
    private sealed record Totals(long Size, long SizeOnDisk, int Files, int Folders, bool Truncated, int Unread)
    {
        public string Note => Truncated ? " (partial — large folder)" : Unread > 0 ? " (partial — some folders can't be read)" : "";
    }

    /// <summary>
    /// Recursively walks <paramref name="roots"/> to compute a total size and file/folder count,
    /// depth- and node-capped (mirrors SearchService's approach) so a pathologically large tree
    /// can't hang the dialog. Folders that fail to enumerate (permissions, races) are counted and
    /// skipped rather than aborting the whole walk. Hidden and system files count; what a link to
    /// another folder points at does not.
    /// </summary>
    private async Task<Totals> WalkAsync(IEnumerable<VfsPath> roots, CancellationToken ct)
    {
        const int MaxNodes = 50_000;
        const int MaxDepth = 32;
        var options = new EnumerateOptions { IncludeHidden = true, IncludeSystem = true };

        long size = 0, sizeOnDisk = 0;
        int files = 0, folders = 0, unread = 0;
        var stack = new Stack<(VfsPath Path, int Depth)>(roots.Select(r => (r, 0)));
        while (stack.Count > 0)
        {
            var (path, depth) = stack.Pop();
            try
            {
                await foreach (var child in _vfsRoot.EnumerateAsync(path, options, ct).ConfigureAwait(false))
                {
                    if (files + folders >= MaxNodes) return new Totals(size, sizeOnDisk, files, folders, true, unread);
                    if (IsFolderKind(child.Kind))
                    {
                        folders++;
                        if (depth < MaxDepth && !FileOperations.FileOpHelpers.IsFolderLink(_vfsRoot, child.Path))
                            stack.Push((child.Path, depth + 1));
                    }
                    else
                    {
                        files++;
                        var childSize = child.Size ?? 0;
                        size += childSize;
                        sizeOnDisk += RoundUpToCluster(childSize);   // per file, not on the total
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException) { unread++; }
        }
        return new Totals(size, sizeOnDisk, files, folders, false, unread);
    }

    /// <summary>Fills in a single folder's sheet once the walk is done; until then it says "Calculating...".</summary>
    private async Task ScanFolderAsync(VfsPath root, CancellationToken ct)
    {
        Totals found;
        try { found = await Task.Run(() => WalkAsync([root], ct), ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }   // the dialog was closed

        var plus = found.Truncated ? "+" : "";
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            SizeText.Text = FileSize.WithBytes(found.Size) + found.Note;
            SizeOnDiskText.Text = FileSize.WithBytes(found.SizeOnDisk) + (found.Note.Length > 0 ? " (partial)" : "");
            ContainsText.Text = $"{found.Files}{plus} Files, {found.Folders}{plus} Folders";
        });
    }

    /// <summary>Adds what is in the folders of a multi-selection to the sizes already summed.</summary>
    private async Task ScanMultiAsync(IReadOnlyList<IVfsNode> folders, long baseSize, long baseSizeOnDisk, CancellationToken ct)
    {
        Totals found;
        try { found = await Task.Run(() => WalkAsync(folders.Select(f => f.Path), ct), ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }   // the dialog was closed

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            SizeText.Text = FileSize.WithBytes(baseSize + found.Size) + found.Note;
            SizeOnDiskText.Text = FileSize.WithBytes(baseSizeOnDisk + found.SizeOnDisk) + (found.Note.Length > 0 ? " (partial)" : "");
        });
    }

    private static bool IsFolderKind(VfsNodeKind kind)
        => kind is VfsNodeKind.Folder or VfsNodeKind.Volume or VfsNodeKind.VirtualRoot;

    private static long RoundUpToCluster(long bytes, long clusterSize = 4096)
        => bytes <= 0 ? 0 : (bytes + clusterSize - 1) / clusterSize * clusterSize;
}
