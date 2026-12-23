using Avalonia.Controls;
using Avalonia.Interactivity;
using Bevel.Core.Vfs;
using Bevel.UI;

namespace Bevel.FileManager.Components;

/// <summary>
/// Win2000-style modal "Browse For Folder" dialog: a lazy-loading, folders-only TreeView that
/// backs File&gt;Move To Folder / File&gt;Copy To Folder. Construct with the window's
/// <see cref="VfsRoot"/> and an optional starting location/title, then await
/// <see cref="PickAsync"/> for the chosen folder (null on Cancel).
/// </summary>
public partial class FolderPickerDialog : BevelWindow
{
    private readonly System.Diagnostics.Stopwatch _typeClock = System.Diagnostics.Stopwatch.StartNew();
    private readonly VfsRoot _vfsRoot;
    private VfsPath? _selectedPath;
    private readonly CancellationTokenSource _cts = new();   // cancels in-flight tree expansion on close

    /// <summary>Parameterless constructor for the XAML previewer only — never used at runtime.</summary>
    public FolderPickerDialog() : this(new VfsRoot(), null)
    {
    }

    public FolderPickerDialog(VfsRoot vfsRoot, VfsPath? rootPath = null, string title = "Browse For Folder")
    {
        _vfsRoot = vfsRoot;
        InitializeComponent();

        Title = title;
        OkButton.Click += (_, _) => Close(ConfirmSelection());
        CancelButton.Click += (_, _) => Close(null);
        TreeView.SelectionChanged += (_, _) => SelectNode(TreeView.SelectedItem as TreeViewItem);
        // Type-ahead in the picker tree (bevel-psro): same shared matcher as the Filer sidebar.
        TreeTypeAhead.Attach(TreeView, new Bevel.Core.Input.TypeToFind(() => _typeClock.ElapsedMilliseconds));

        var start = rootPath ?? VfsPath.Home;
        BuildTree(start);
    }

    protected override void OnClosed(EventArgs e)
    {
        // Stop any in-flight tree expansion so it doesn't outlive the dialog (ce-review: the
        // expansion enumerations ran with CancellationToken.None; same pattern PropertiesDialog uses).
        _cts.Cancel();
        _cts.Dispose();
        base.OnClosed(e);
    }

    /// <summary>Exposed for tests (InternalsVisibleTo Bevel.FileManager.Tests).</summary>
    internal TreeView Tree => TreeView;

    /// <summary>Exposed for tests.</summary>
    internal Button Ok => OkButton;

    /// <summary>Exposed for tests.</summary>
    internal Button Cancel => CancelButton;

    /// <summary>Shows the dialog modally over <paramref name="owner"/> and resolves to the
    /// chosen folder, or null if the user cancelled.</summary>
    public Task<VfsPath?> PickAsync(Window owner) => ShowDialog<VfsPath?>(owner);

    /// <summary>A picker for where files should go: Home, every drive and the network, opened at
    /// <paramref name="current"/> when that is a real folder. The Trash is left out, since nothing can be
    /// put there by hand.</summary>
    public static FolderPickerDialog ForDestination(VfsRoot vfsRoot, VfsPath current, string title)
    {
        var dialog = new FolderPickerDialog(vfsRoot, null, title);
        dialog.TreeView.Items.Clear();
        dialog.TreeView.Items.Add(dialog.CreateTreeNode("Home", VfsPath.Home, mightHaveChildren: true));
        dialog.TreeView.Items.Add(dialog.CreateTreeNode("My Computer", VfsPath.Root("computer"), mightHaveChildren: true));
        dialog.TreeView.Items.Add(dialog.CreateTreeNode("Network", VfsPath.Root("net"), mightHaveChildren: true));
        dialog.Revealed = dialog.RevealAsync(current.Scheme == "file" ? current : VfsPath.Home);
        return dialog;
    }

    /// <summary>Completes when the starting folder is on show. Exposed for tests.</summary>
    internal Task Revealed { get; private set; } = Task.CompletedTask;

    /// <summary>Opens the tree down to a folder and selects it. If the folder is gone nothing is selected,
    /// so that OK never means a folder the user didn't choose.</summary>
    private async Task RevealAsync(VfsPath target)
    {
        var roots = TreeView.Items.OfType<TreeViewItem>().ToList();
        var node = roots[0];
        if (!target.IsAtOrUnder(VfsPath.Home))
        {
            node = roots[1];   // My Computer: its drives are the next step down
            await OpenAsync(node);
            if (Below(node, target) is not { } drive) return;
            node = drive;
        }
        while (node.Tag is VfsPath path && !path.Equals(target))
        {
            await OpenAsync(node);
            if (_cts.IsCancellationRequested) return;
            var next = Below(node, target) ?? await UnlistedAsync(node, path, target);
            if (next is null) return;
            node = next;
        }
        if (_selectedPath is not null) return;   // the user was quicker
        TreeView.SelectedItem = node;
        SelectNode(node);
        node.BringIntoView();
    }

    /// <summary>Adds the next folder on the way to the target when the listing left it out because it is
    /// hidden: the user is already working inside it.</summary>
    private async Task<TreeViewItem?> UnlistedAsync(TreeViewItem node, VfsPath parent, VfsPath target)
    {
        var step = VfsPath.Combine(parent, target.Value[parent.Value.Length..].TrimStart('/').Split('/')[0]);
        try
        {
            var found = await Task.Run(async () => await _vfsRoot.ResolveAsync(step, _cts.Token), _cts.Token);
            if (_cts.IsCancellationRequested || found.Kind != VfsNodeKind.Folder) return null;
            var item = CreateTreeNode(found.DisplayName, step, mightHaveChildren: true);
            node.Items.Add(item);
            return item;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { return null; }
    }

    private async Task OpenAsync(TreeViewItem node)
    {
        if (_cts.IsCancellationRequested) return;   // closed while an earlier step was loading
        var load = ExpandTreeNodeAsync(node);
        node.IsExpanded = true;
        await load;
    }

    /// <summary>The child that is the target or leads to it; the deepest one when mounts nest.</summary>
    private static TreeViewItem? Below(TreeViewItem node, VfsPath target) => node.Items.OfType<TreeViewItem>()
        .Where(c => c.Tag is VfsPath p && target.IsAtOrUnder(p))
        .MaxBy(c => ((VfsPath)c.Tag!).Value.Length);

    private void BuildTree(VfsPath rootPath)
    {
        TreeView.Items.Clear();
        var root = CreateTreeNode(RootLabel(rootPath), rootPath, mightHaveChildren: true);
        TreeView.Items.Add(root);
        root.IsExpanded = true;
    }

    private static string RootLabel(VfsPath path) => path.IsRoot ? path.Scheme.ToUpperInvariant() : path.FileName;

    private TreeViewItem CreateTreeNode(string header, VfsPath tag, bool mightHaveChildren)
    {
        var item = new TreeViewItem { Header = header, Tag = tag };
        if (mightHaveChildren)
        {
            item.Items.Add(Placeholder());
            item.Expanded += OnTreeNodeExpanded;
        }
        return item;
    }

    private static TreeViewItem Placeholder() => FolderTreeLoader.Placeholder();

    internal async void OnTreeNodeExpanded(object? sender, RoutedEventArgs e)
    {
        if (sender is TreeViewItem node) await ExpandTreeNodeAsync(node);
    }

    /// <summary>
    /// Lazily populates a node's folder children on first expand — only folders (and
    /// volume/virtual-root nodes) are shown, files are excluded. The listing is read on the pool and
    /// lands one batch at a time (bevel-so27). Internal so tests can drive expansion directly and wait
    /// on it, rather than relying on the visual Expanded event firing headlessly.
    /// </summary>
    internal Task ExpandTreeNodeAsync(TreeViewItem node)
        => FolderTreeLoader.PopulateAsync(node, _vfsRoot, new EnumerateOptions(),
            child => CreateTreeNode(child.DisplayName, Target(child.Path), child.MightHaveChildren), _cts.Token);

    /// <summary>Drives and network places stand for a real folder. That is what gets listed and chosen.</summary>
    private VfsPath Target(VfsPath path) =>
        path.Scheme is "computer" or "net" ? _vfsRoot.GetProvider(path).ResolveNavigationTarget(path) ?? path : path;

    /// <summary>
    /// The selection logic behind TreeView.SelectionChanged — internal so tests can drive it
    /// directly instead of depending on headless TreeView selection event plumbing.
    /// </summary>
    internal void SelectNode(TreeViewItem? node)
    {
        _selectedPath = node?.Tag is VfsPath p ? p : (VfsPath?)null;
        // My Computer and Network only hold folders; nothing can be put in them directly.
        if (_selectedPath is { Scheme: "computer" or "net" }) _selectedPath = null;
        OkButton.IsEnabled = _selectedPath is not null;
    }

    /// <summary>
    /// The confirm logic behind OK — returns the currently selected folder (or null). Internal
    /// so tests can invoke it directly rather than driving a real modal ShowDialog loop.
    /// </summary>
    internal VfsPath? ConfirmSelection() => _selectedPath;
}
