using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Bevel.Core.Vfs;

namespace Bevel.FileManager.Components;

/// <summary>
/// The Filer's Folders bar (bevel-o6cc child 2): the lazy folder tree that used to live inside
/// <see cref="FileManagerWindow"/>. Root construction, first-expand loading (through
/// <see cref="FolderTreeLoader"/>, off the UI thread) and selection now belong to the control.
/// The window supplies the VfsRoot + enumeration options and observes <see cref="NavigateRequested"/>.
///
/// A node's <c>Tag</c> is its <see cref="VfsPath"/>. Every materialized node is indexed, so
/// <see cref="SelectPath"/> can make the tree follow navigation that happened elsewhere
/// (item view, address bar, a tab switch) without re-expanding anything.
/// </summary>
public partial class FolderTreeView : UserControl
{
    private VfsRoot? _vfsRoot;
    private Func<EnumerateOptions>? _options;
    private CancellationTokenSource _cts = new();
    private bool _syncingSelection;
    private readonly Dictionary<VfsPath, TreeViewItem> _nodes = new();

    public FolderTreeView()
    {
        InitializeComponent();
        Tree.SelectionChanged += OnSelectionChanged;
    }

    /// <summary>The underlying tree, for callers that need containers (tests, automation).</summary>
    public TreeView TreeView => Tree;

    /// <summary>Raised when the user picks a node. Not raised by <see cref="SelectPath"/>.</summary>
    public event Action<VfsPath>? NavigateRequested;

    /// <summary>Point the tree at a root and (re)build it. Safe to call repeatedly.</summary>
    public void SetRoot(VfsRoot root, Func<EnumerateOptions>? options = null)
    {
        _vfsRoot = root;
        _options = options;
        _cts.Cancel();
        _cts.Dispose();
        _cts = new CancellationTokenSource();
        Rebuild();
    }

    public void Rebuild()
    {
        _nodes.Clear();
        Tree.Items.Clear();
        if (_vfsRoot is null) return;

        var desktop = MakeNode("Desktop", null);
        desktop.IsExpanded = true;
        _nodes[HomePath] = MakeNode("Home", HomePath);
        desktop.Items.Add(_nodes[HomePath]);

        var computerPath = VfsPath.Root("computer");
        var computer = MakeNode("My Computer", computerPath);
        computer.Items.Add(FolderTreeLoader.Placeholder());
        _nodes[computerPath] = computer;
        desktop.Items.Add(computer);

        var networkPath = VfsPath.Root("net");
        var network = MakeNode("Network", networkPath);
        network.Items.Add(FolderTreeLoader.Placeholder());
        _nodes[networkPath] = network;
        desktop.Items.Add(network);

        var trashPath = VfsPath.Root("trash");
        var trash = MakeNode("Trash", trashPath);
        _nodes[trashPath] = trash;
        desktop.Items.Add(trash);

        var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        if (Directory.Exists(desktopDir))
        {
            var desktopFsPath = new VfsPath("file", desktopDir);
            var desktopFs = MakeNode("Desktop Files", desktopFsPath);
            desktopFs.Items.Add(FolderTreeLoader.Placeholder());
            _nodes[desktopFsPath] = desktopFs;
            desktop.Items.Add(desktopFs);
        }

        Tree.Items.Add(desktop);
    }

    /// <summary>Best-effort "follow the navigation": select the node if its folder is already
    /// materialized. Does not expand ancestors — a spy pane must not trigger filesystem reads —
    /// so a path whose parent was never opened is simply not selected.</summary>
    public void SelectPath(VfsPath path)
    {
        if (!_nodes.TryGetValue(path, out var node)) return;
        _syncingSelection = true;
        try
        {
            // Set the tree's selection as well as the item flag: a node whose container has not been
            // realized yet (a programmatically-added branch in a headless test) only updates
            // SelectedItem when the TreeView itself is given the item.
            Tree.SelectedItem = node;
            node.IsSelected = true;
            node.BringIntoView();
        }
        finally { _syncingSelection = false; }
    }

    /// <summary>Expand one node (the instance path, used by the tree itself).</summary>
    public Task ExpandNodeAsync(TreeViewItem node)
    {
        if (_vfsRoot is null) return Task.CompletedTask;
        var options = _options?.Invoke() ?? new EnumerateOptions();
        return ExpandNodeAsync(node, _vfsRoot, options, Register, _cts.Token);
    }

    /// <summary>Expand a node against an explicit root/options/token — the window's test-facing
    /// entry point and the shared implementation. Child nodes are created with string headers and a
    /// placeholder, and registered through <paramref name="onCreate"/> when supplied.
    /// The enumeration runs on the pool via <see cref="FolderTreeLoader"/>; only batch delivery
    /// touches the UI thread.</summary>
    public static Task ExpandNodeAsync(TreeViewItem node, VfsRoot root, EnumerateOptions options,
        Action<TreeViewItem, VfsPath>? onCreate, CancellationToken ct)
        => FolderTreeLoader.PopulateAsync(node, root, options, child =>
        {
            var item = NewNode(child.DisplayName, child.Path);
            onCreate?.Invoke(item, child.Path);
            return item;
        }, ct);

    private static VfsPath HomePath =>
        new("file", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    private TreeViewItem MakeNode(string header, VfsPath? path)
    {
        var item = NewNode(header, path);
        item.Expanded += OnNodeExpanded;
        return item;
    }

    private static TreeViewItem NewNode(string header, VfsPath? path)
    {
        var item = new TreeViewItem { Header = header, Tag = path };
        if (path is not null) item.Items.Add(FolderTreeLoader.Placeholder());
        return item;
    }

    private void Register(TreeViewItem item, VfsPath path) => _nodes[path] = item;

    private void OnNodeExpanded(object? sender, RoutedEventArgs e)
    {
        // The Expanded event bubbles: react only to the node the user actually expanded, not the
        // ancestors whose handler also sees it.
        if (sender is TreeViewItem node && ReferenceEquals(e.Source, node)) _ = ExpandNodeAsync(node);
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;
        if (Tree.SelectedItem is TreeViewItem { Tag: VfsPath path }) NavigateRequested?.Invoke(path);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // A re-hosted tree gets a fresh token: the previous detach cancelled the old one.
        if (_cts.IsCancellationRequested) _cts = new CancellationTokenSource();
        base.OnAttachedToVisualTree(e);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _cts.Cancel();
        _cts.Dispose();
        base.OnDetachedFromVisualTree(e);
    }
}
