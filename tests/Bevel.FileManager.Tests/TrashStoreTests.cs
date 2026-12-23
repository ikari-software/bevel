using Bevel.Core.Vfs;
using Bevel.FileManager.FileOperations;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>Filer on top of a system trash, from Delete to Empty. The store is the Linux one, rooted in a
/// scratch folder: it is real, and runs everywhere without touching anyone's trash.</summary>
public sealed class TrashStoreTests : IDisposable
{
    private static readonly VfsPath Trash = VfsPath.Root("trash");
    private readonly string _root = Directory.CreateTempSubdirectory("bevel-store-").FullName;
    private readonly string _legacy;
    private readonly ITrashStore _store;
    private readonly VfsRoot _vfs = new();
    private readonly FileManagerController _filer;

    public TrashStoreTests()
    {
        _legacy = Directory.CreateDirectory(Path.Combine(_root, "legacy")).FullName;
        _store = new XdgTrashStore(Path.Combine(_root, "Trash"), () => [Path.GetPathRoot(_root)!], "1000");
        _vfs.Register(new LocalFsProvider(_legacy, _store));
        _vfs.Register(new TrashProvider(_legacy, _store));
        _filer = new FileManagerController(_vfs, new FileOperationService(_vfs, new DefaultConflictHandler()));
    }

    public void Dispose() => Directory.Delete(_root, true);

    private string At(params string[] parts) => Path.Combine([_root, .. parts]);

    private VfsPath Make(string relative, string text = "x")
    {
        var path = At(relative.Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return new VfsPath("file", path);
    }

    private async Task<List<IVfsNode>> ListAsync(VfsPath folder)
    {
        var nodes = new List<IVfsNode>();
        await foreach (var node in _vfs.EnumerateAsync(folder, new EnumerateOptions { IncludeHidden = true }, default)) nodes.Add(node);
        return nodes;
    }

    private async Task DeleteAsync(params VfsPath[] paths) =>
        Assert.Null((await _filer.DeleteAsync(paths, toTrash: true)).ErrorMessage);

    [Fact]
    public async Task Deleted_items_show_their_own_names_and_open()
    {
        await DeleteAsync(Make("a/notes.txt"), Make("b/notes.txt"));
        File.WriteAllText(Path.Combine(_legacy, "old.txt"), "from an earlier version");

        var nodes = await ListAsync(Trash);
        Assert.Equal(["notes.txt", "notes.txt", "old.txt"], nodes.Select(n => n.DisplayName).Order());
        Assert.All(nodes, n => Assert.True(File.Exists(_vfs.GetProvider(n.Path).ResolveEffectivePath(n.Path))));
        Assert.Equal(3, nodes.Select(n => n.Path).Distinct().Count());
    }

    [Fact]
    public async Task A_deleted_folder_can_be_browsed_and_up_leads_back_to_the_trash()
    {
        Make("docs/inner/deep.txt");
        await DeleteAsync(new VfsPath("file", At("docs")));
        var folder = Assert.Single(await ListAsync(Trash)).Path;
        var inner = Assert.Single(await ListAsync(folder));
        Assert.Equal("deep.txt", Assert.Single(await ListAsync(inner.Path)).DisplayName);
        Assert.Equal(TrashProvider.DisplayName, (await _vfs.ResolveAsync(folder.Parent, default)).DisplayName);
        Assert.Equal(folder, Assert.Single(await ListAsync(folder.Parent)).Path);
    }

    [Fact]
    public async Task Undo_brings_files_and_whole_folders_back()
    {
        var file = Make("one.txt", "1");
        Make("docs/inner/deep.txt", "2");
        await DeleteAsync(file, new VfsPath("file", At("docs")));
        Assert.False(File.Exists(At("one.txt")) || Directory.Exists(At("docs")));

        Assert.Null((await _filer.UndoAsync()).ErrorMessage);
        Assert.Equal("1", File.ReadAllText(At("one.txt")));
        Assert.Equal("2", File.ReadAllText(At("docs", "inner", "deep.txt")));
        Assert.Empty(_store.List());
        Assert.Empty(Directory.GetFiles(At("Trash", "info")));
    }

    [Fact]
    public async Task Undo_after_the_trash_was_emptied_says_so()
    {
        await DeleteAsync(Make("gone.txt"));
        _store.Delete(_store.List().Single());
        Assert.Contains("gone.txt", (await _filer.UndoAsync()).ErrorMessage);
    }

    [Fact]
    public async Task Restore_puts_items_back_where_they_were_even_if_the_folder_is_gone()
    {
        Make("docs/inner/deep.txt", "2");
        await DeleteAsync(Make("work/plan.txt", "1"), new VfsPath("file", At("docs")));
        Directory.Delete(At("work"));
        File.WriteAllText(Path.Combine(_legacy, "old.txt"), "");

        var origins = await _filer.OriginalFoldersAsync(await _filer.TrashItemsAsync());
        Assert.Equal("old.txt", Assert.Single(origins[null]).FileName);   // unknown origin: the user picks
        foreach (var group in origins.Where(g => g.Key is not null))
            Assert.Null((await _filer.MoveAsync(group.ToArray(), group.Key!.Value)).ErrorMessage);

        Assert.Equal("1", File.ReadAllText(At("work", "plan.txt")));
        Assert.Equal("2", File.ReadAllText(At("docs", "inner", "deep.txt")));
        Assert.Empty(_store.List());
        Assert.Empty(Directory.GetFiles(At("Trash", "info")));
        Assert.Empty(Directory.GetFileSystemEntries(At("Trash", "files")));
    }

    [Fact]
    public async Task Empty_removes_everything_with_its_records()
    {
        Make("docs/inner/deep.txt");
        await DeleteAsync(Make("a.txt"), new VfsPath("file", At("docs")));
        File.WriteAllText(Path.Combine(_legacy, "old.txt"), "");
        Assert.Null((await _filer.EmptyTrashAsync()).ErrorMessage);
        Assert.Empty(await ListAsync(Trash));
        Assert.Empty(Directory.GetFiles(At("Trash", "info")));
        Assert.True(Directory.Exists(_legacy));
    }

    [Fact]
    public async Task Deleting_the_trash_itself_is_refused()
    {
        File.WriteAllText(Path.Combine(_legacy, "old.txt"), "");
        Assert.NotNull((await _filer.DeleteAsync([Trash], toTrash: false)).ErrorMessage);
        Assert.True(File.Exists(Path.Combine(_legacy, "old.txt")));
    }
}
