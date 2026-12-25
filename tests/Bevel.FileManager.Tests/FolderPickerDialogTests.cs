using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>
/// Tests for the "Browse For Folder" modal backing File&gt;Move To Folder / Copy To Folder.
/// Mirrors FileManagerWindowTreeTests: lazy expansion is driven directly (internal methods,
/// visible via InternalsVisibleTo) rather than relying on the visual Expanded/SelectionChanged
/// events firing in a headless run, and OK confirmation is checked without a real modal loop.
/// </summary>
public sealed class FolderPickerDialogTests : IDisposable
{
    private readonly string _dir;

    public FolderPickerDialogTests()
    {
        // Canonical '/' form (what VfsPath.Value always is); '/' is a valid separator for .NET file I/O on Windows.
        _dir = Path.Combine(Path.GetTempPath(), $"bevel-folderpicker-{Guid.NewGuid():N}").Replace('\\', '/');
        Directory.CreateDirectory(Path.Combine(_dir, "SubFolder"));
        File.WriteAllText(Path.Combine(_dir, "note.txt"), "not a folder");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static VfsRoot NewVfsRoot()
    {
        var root = new VfsRoot();
        root.Register(new LocalFsProvider());
        return root;
    }

    /// <summary>Drives lazy expansion of a node the same way FileManagerWindowTreeTests does: start
    /// (or join) the node's load, then pump the dispatcher until that load completes. The listing is
    /// read on the pool and lands in batches (bevel-so27), so "placeholder gone" no longer means done.</summary>
    private static void Expand(FolderPickerDialog dialog, TreeViewItem node)
        => DispatcherPump.PumpUntil(dialog.ExpandTreeNodeAsync(node));

    [AvaloniaFact]
    public void Root_node_is_created_expanded_and_tagged_with_the_starting_path()
    {
        var dialog = new FolderPickerDialog(NewVfsRoot(), new VfsPath("file", _dir));

        var root = Assert.IsType<TreeViewItem>(dialog.Tree.Items.Single());
        Assert.True(root.IsExpanded);
        Assert.Equal(_dir, ((VfsPath)root.Tag!).Value);
    }

    [AvaloniaFact]
    public void Expanding_root_lazily_populates_only_folder_children()
    {
        var dialog = new FolderPickerDialog(NewVfsRoot(), new VfsPath("file", _dir));
        var root = (TreeViewItem)dialog.Tree.Items.Single()!;

        Expand(dialog, root);

        var children = root.Items.OfType<TreeViewItem>().Select(t => t.Header as string ?? "").ToList();
        Assert.Contains("SubFolder", children);
        Assert.DoesNotContain("note.txt", children); // files are excluded from the folder picker
    }

    [AvaloniaFact]
    public void No_selection_disables_ok_and_confirm_returns_null()
    {
        var dialog = new FolderPickerDialog(NewVfsRoot(), new VfsPath("file", _dir));

        Assert.False(dialog.Ok.IsEnabled);
        Assert.Null(dialog.ConfirmSelection());
    }

    [AvaloniaFact]
    public void Selecting_a_folder_enables_ok_and_confirm_yields_its_path()
    {
        var dialog = new FolderPickerDialog(NewVfsRoot(), new VfsPath("file", _dir));
        var root = (TreeViewItem)dialog.Tree.Items.Single()!;
        Expand(dialog, root);
        var subFolder = root.Items.OfType<TreeViewItem>().Single(t => (t.Header as string) == "SubFolder");

        dialog.SelectNode(subFolder);

        Assert.True(dialog.Ok.IsEnabled);
        var confirmed = dialog.ConfirmSelection();
        Assert.NotNull(confirmed);
        Assert.Equal(Path.Combine(_dir, "SubFolder").Replace('\\', '/'), confirmed!.Value.Value);
        Assert.Equal("file", confirmed.Value.Scheme);
    }

    private static FolderPickerDialog Destination(VfsPath current)
    {
        var root = NewVfsRoot();
        root.Register(new ComputerProvider());
        root.Register(new NetworkProvider());
        var dialog = FolderPickerDialog.ForDestination(root, current, "Move Items");
        DispatcherPump.PumpUntil(dialog.Revealed);
        return dialog;
    }

    [AvaloniaFact]
    public void Picking_a_destination_offers_every_place_and_starts_at_the_current_folder()
    {
        var current = new VfsPath("file", Path.Combine(_dir, "SubFolder"));
        var dialog = Destination(current);

        Assert.Equal(["Home", "My Computer", "Network"], dialog.Tree.Items.OfType<TreeViewItem>().Select(i => i.Header));
        Assert.Equal(current, dialog.ConfirmSelection());
        Assert.True(dialog.Ok.IsEnabled);
    }

    [AvaloniaFact]
    public void A_drive_can_be_opened_and_chosen_but_my_computer_cannot()
    {
        var dialog = Destination(new VfsPath("file", Path.GetPathRoot(_dir)!));
        var computer = dialog.Tree.Items.OfType<TreeViewItem>().ElementAt(1);
        var drive = Assert.IsType<TreeViewItem>(dialog.Tree.SelectedItem);
        Assert.Contains(drive, computer.Items);
        Assert.Equal("file", dialog.ConfirmSelection()!.Value.Scheme);
        Expand(dialog, drive);
        Assert.NotEmpty(drive.Items);

        dialog.SelectNode(computer);
        Assert.False(dialog.Ok.IsEnabled);
        Assert.Null(dialog.ConfirmSelection());
    }

    [AvaloniaFact]
    public void A_folder_that_is_not_listed_leaves_nothing_chosen()
    {
        var dialog = Destination(new VfsPath("file", Path.Combine(_dir, "gone", "deeper")));
        Assert.Null(dialog.ConfirmSelection());
        Assert.False(dialog.Ok.IsEnabled);
    }

    [AvaloniaFact]
    public void Deselecting_disables_ok_and_confirm_returns_null_again()
    {
        var dialog = new FolderPickerDialog(NewVfsRoot(), new VfsPath("file", _dir));
        var root = (TreeViewItem)dialog.Tree.Items.Single()!;
        Expand(dialog, root);
        var subFolder = root.Items.OfType<TreeViewItem>().Single(t => (t.Header as string) == "SubFolder");

        dialog.SelectNode(subFolder);
        Assert.True(dialog.Ok.IsEnabled);

        dialog.SelectNode(null);

        Assert.False(dialog.Ok.IsEnabled);
        Assert.Null(dialog.ConfirmSelection());
    }
}
