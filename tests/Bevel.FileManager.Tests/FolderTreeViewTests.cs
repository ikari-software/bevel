using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>bevel-o6cc child 2: the extracted Folders bar loads children off the UI thread, keeps
/// string headers (tests and automation read them), and follows programmatic navigation with its
/// selection while never treating that sync as a user navigation.</summary>
public sealed class FolderTreeViewTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bevel-ftree-{Guid.NewGuid():N}");

    public FolderTreeViewTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "alpha"));
        Directory.CreateDirectory(Path.Combine(_dir, "beta"));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static VfsRoot Root()
    {
        var root = new VfsRoot();
        root.Register(new LocalFsProvider());
        return root;
    }

    private static TreeViewItem? Child(TreeViewItem node, string name)
        => node.Items.OfType<TreeViewItem>().FirstOrDefault(i => (i.Header as string) == name);

    [AvaloniaFact]
    public void Expand_loads_folder_children_and_string_headers()
    {
        var view = new FolderTreeView();
        var window = new Window { Content = view, Width = 300, Height = 400 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        view.SetRoot(Root());

        var node = TempNodeUnderHome(view);
        DispatcherPump.PumpUntil(view.ExpandNodeAsync(node));

        Assert.Contains("alpha", node.Items.OfType<TreeViewItem>().Select(i => i.Header as string));
        Assert.Contains("beta", node.Items.OfType<TreeViewItem>().Select(i => i.Header as string));
    }

    [AvaloniaFact]
    public void Selection_follows_navigation_without_echoing_a_navigation_request()
    {
        var view = new FolderTreeView();
        var window = new Window { Content = view, Width = 300, Height = 400 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        view.SetRoot(Root());
        VfsPath? requested = null;
        view.NavigateRequested += p => requested = p;

        var node = TempNodeUnderHome(view);
        DispatcherPump.PumpUntil(view.ExpandNodeAsync(node));
        var alpha = new VfsPath("file", Path.Combine(_dir, "alpha"));
        view.SelectPath(alpha);
        Dispatcher.UIThread.RunJobs();

        var selected = view.TreeView.SelectedItem as TreeViewItem;
        Assert.True(alpha.Equals((view.TreeView.SelectedItem as TreeViewItem)?.Tag),
            "selected tag=" + ((selected?.Tag as VfsPath?)?.ToString() ?? "<null>") + " header=" + (selected?.Header ?? "<null>")
            + " expected=" + alpha);
        Assert.Null(requested);               // a sync must not navigate
    }

    [AvaloniaFact]
    public void User_selection_raises_navigate_requested()
    {
        var view = new FolderTreeView();
        var window = new Window { Content = view, Width = 300, Height = 400 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        view.SetRoot(Root());
        VfsPath? requested = null;
        view.NavigateRequested += p => requested = p;

        var home = Child(RootDesktop(view), "Home")!;
        home.IsSelected = true;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(new VfsPath("file", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), requested);
    }

    [AvaloniaFact]
    public void Every_level_opens_when_the_user_expands_it()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "alpha", "deep"));
        var root = Root();
        root.Register(new ComputerProvider());
        var view = new FolderTreeView();
        new Window { Content = view, Width = 300, Height = 400 }.Show();
        view.SetRoot(root);
        Dispatcher.UIThread.RunJobs();

        TreeViewItem Open(TreeViewItem node, string child)
        {
            node.IsExpanded = true;   // what a click on the arrow does; nothing is loaded by hand
            for (var i = 0; i < 200 && Child(node, child) is null; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
            return Child(node, child) ?? throw new Xunit.Sdk.XunitException($"'{child}' never appeared under '{node.Header}'");
        }

        var alpha = Open(TempNodeUnderHome(view, view.ExpandNodeAsync), "alpha");
        Open(alpha, "deep");

        var computer = Child(RootDesktop(view), "My Computer")!;
        computer.IsExpanded = true;
        for (var i = 0; i < 200 && (computer.Items.Count == 0 || Child(computer, FolderTreeLoader.PlaceholderHeader) is not null); i++)
        { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        Assert.NotEmpty(computer.Items);
        Assert.All(computer.Items.OfType<TreeViewItem>(), drive => Assert.Equal("file", ((VfsPath)drive.Tag!).Scheme));
    }

    /// <summary>The temporary folder, loaded, since its own node is made by the test.</summary>
    private TreeViewItem TempNodeUnderHome(FolderTreeView view, Func<TreeViewItem, Task> load)
    {
        var node = TempNodeUnderHome(view);
        DispatcherPump.PumpUntil(load(node));
        return node;
    }

    private static TreeViewItem RootDesktop(FolderTreeView view)
        => view.TreeView.Items.OfType<TreeViewItem>().Single();

    private TreeViewItem TempNodeUnderHome(FolderTreeView view)
    {
        var home = Child(RootDesktop(view), "Home")!;
        home.IsExpanded = true;
        var node = new TreeViewItem { Header = "tmp", Tag = new VfsPath("file", _dir) };
        node.Items.Add(FolderTreeLoader.Placeholder());
        // Insert under Home; the tree now owns the node, so expansion + selection follow the real path.
        home.Items.Add(node);
        return node;
    }
}
