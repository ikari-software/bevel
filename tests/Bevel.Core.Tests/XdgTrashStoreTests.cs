using Bevel.Core.Vfs;
using Xunit;

namespace Bevel.Core.Tests;

/// <summary>The shared Linux trash. Plain files, so it is tested on every platform.</summary>
public sealed class XdgTrashStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bevel-xdg-").FullName;
    private readonly string _disk;
    private readonly string _home;
    private readonly XdgTrashStore _trash;

    public XdgTrashStoreTests()
    {
        _disk = Directory.CreateDirectory(Path.Combine(_root, "usb")).FullName;
        _home = Path.Combine(_root, "data", "Trash");
        _trash = new XdgTrashStore(_home, () => [Path.GetPathRoot(_root)!, _disk], "1000");
    }

    public void Dispose() => Directory.Delete(_root, true);

    private string Make(string folder, string name, string text = "x")
    {
        var path = Path.Combine(Directory.CreateDirectory(folder).FullName, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public async Task A_deleted_file_has_the_record_other_desktops_read()
    {
        var path = Make(Path.Combine(_root, "my docs"), "100% zażółć.txt", "kept");
        var item = await _trash.AddAsync(path);

        Assert.False(File.Exists(path));
        Assert.Equal(Path.Combine(_home, "files", "100% zażółć.txt"), item.NativePath);
        Assert.Equal(path, item.OriginalPath);
        var record = File.ReadAllLines(Path.Combine(_home, "info", "100% zażółć.txt.trashinfo"));
        Assert.Equal("[Trash Info]", record[0]);
        Assert.StartsWith("Path=", record[1]);
        Assert.Contains("my%20docs/100%25%20za%C5%BC%C3%B3%C5%82%C4%87.txt", record[1]);
        Assert.Matches(@"^DeletionDate=\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d$", record[2]);
        Assert.Equal(item, _trash.Find(item.Id));
        Assert.Equal([item], _trash.List());
    }

    [Fact]
    public async Task An_item_on_another_disk_stays_on_that_disk()
    {
        var path = Make(Path.Combine(_disk, "photos"), "a.jpg");
        var item = await _trash.AddAsync(path);
        Assert.Equal(Path.Combine(_disk, ".Trash-1000", "files", "a.jpg"), item.NativePath);
        Assert.Contains("Path=photos/a.jpg", File.ReadAllText(Path.Combine(_disk, ".Trash-1000", "info", "a.jpg.trashinfo")));
        Assert.Equal(path, item.OriginalPath);
    }

    [Fact]
    public async Task Same_names_stay_apart_and_deleting_one_leaves_the_other()
    {
        var one = await _trash.AddAsync(Make(_root, "a.txt", "one"));
        var two = await _trash.AddAsync(Make(_root, "a.txt", "two"));
        Assert.NotEqual(one.NativePath, two.NativePath);
        _trash.Delete(one);
        Assert.Null(_trash.Find(one.Id));
        Assert.Equal([two], _trash.List());
        Assert.Equal("two", File.ReadAllText(two.NativePath));
        Assert.Single(Directory.GetFiles(Path.Combine(_home, "info")));
    }

    [Fact]
    public async Task A_failed_delete_leaves_the_file_and_no_record()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => _trash.AddAsync(Path.Combine(_root, "nope.txt")));
        if (!OperatingSystem.IsWindows()) return;   // only Windows refuses to move an open file
        var path = Make(_root, "open.txt");
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        await Assert.ThrowsAnyAsync<IOException>(() => _trash.AddAsync(path));
        Assert.Empty(Directory.GetFiles(Path.Combine(_home, "info")));
    }

    [Fact]
    public void An_id_cannot_reach_outside_the_trash()
    {
        var secret = Make(_root, "secret.txt");
        Assert.Null(_trash.Find(Uri.EscapeDataString(secret)));
        Assert.Null(_trash.Find(Uri.EscapeDataString(Path.Combine(_home, "files", "..", "..", "..", "secret.txt"))));
        _trash.Forget(Uri.EscapeDataString(secret));
        Assert.True(File.Exists(secret));
    }
}
