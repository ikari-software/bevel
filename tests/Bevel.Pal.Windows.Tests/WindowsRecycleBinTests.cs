using System.Text;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Pal.Windows.Tests;

/// <summary>Uses the real Recycle Bin of the user who runs the tests, so each test removes exactly the
/// items it put there and touches nothing else.</summary>
public sealed class WindowsRecycleBinTests : IDisposable
{
    private readonly WindowsRecycleBin _bin = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("bevel-bin-").FullName;

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows()) { Directory.Delete(_dir, true); return; }
        foreach (var item in _bin.List().Where(i => i.OriginalPath.StartsWith(_dir + "\\", StringComparison.OrdinalIgnoreCase)))
            _bin.Delete(item);
        PermanentDelete.Run(_dir);
    }

    private static string RecordOf(TrashedItem item) =>
        Path.Combine(Path.GetDirectoryName(item.NativePath)!, "$I" + Path.GetFileName(item.NativePath)[2..]);

    private string Make(string name, string text = "x")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public async Task A_file_goes_to_the_real_bin_and_remembers_where_it_was()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Make("zażółć notes.txt", "kept");
        var item = await _bin.AddAsync(path);

        Assert.False(File.Exists(path));
        Assert.Equal(path, item.OriginalPath, ignoreCase: true);
        Assert.Equal("zażółć notes.txt", item.Name);
        Assert.Contains("$Recycle.Bin", item.NativePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("kept", File.ReadAllText(item.NativePath));
        Assert.InRange(item.DeletedAt, DateTimeOffset.Now.AddMinutes(-2), DateTimeOffset.Now.AddMinutes(2));
        Assert.Equal(item, _bin.Find(item.Id));
        Assert.Contains(item, _bin.List());
    }

    [Fact]
    public async Task Two_files_with_one_name_stay_apart()
    {
        if (!OperatingSystem.IsWindows()) return;
        var first = await _bin.AddAsync(Make("same.txt", "one"));
        var second = await _bin.AddAsync(Make("same.txt", "two"));
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("one", File.ReadAllText(first.NativePath));
        Assert.Equal("two", File.ReadAllText(second.NativePath));
    }

    [Fact]
    public async Task Deleting_for_good_takes_read_only_files_and_leaves_no_record()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "repo")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "objects"));
        var locked = Path.Combine(folder, "objects", "ab12");
        File.WriteAllText(locked, "git object");
        File.SetAttributes(locked, FileAttributes.ReadOnly);

        var item = await _bin.AddAsync(folder);
        Assert.False(Directory.Exists(folder));
        Assert.True(File.Exists(Path.Combine(item.NativePath, "objects", "ab12")));

        Assert.True(File.Exists(RecordOf(item)));
        _bin.Delete(item);
        Assert.Null(_bin.Find(item.Id));
        Assert.False(Directory.Exists(item.NativePath));
        Assert.False(File.Exists(RecordOf(item)));
    }

    [Fact]
    public async Task The_record_goes_only_after_the_contents()
    {
        if (!OperatingSystem.IsWindows()) return;
        var item = await _bin.AddAsync(Make("a.txt"));
        var record = RecordOf(item);
        _bin.Forget(item.Id);
        Assert.True(File.Exists(record));
        File.Move(item.NativePath, Path.Combine(_dir, "back.txt"));
        _bin.Forget(item.Id);
        Assert.False(File.Exists(record));
    }

    [Fact]
    public async Task A_file_in_use_stays_put_and_the_reason_is_readable()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Make("open.txt");
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var problem = await Assert.ThrowsAsync<IOException>(() => _bin.AddAsync(path));
        Assert.Contains("open.txt", problem.Message);
        Assert.True(File.Exists(path));
    }

    /// <summary>A network path has no bin. The shell's own answer is to delete for good without a word.</summary>
    [Fact]
    public async Task Where_there_is_no_bin_nothing_is_deleted()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Make("precious.txt");
        var share = $@"\\localhost\{path[0]}$\{path[3..]}";
        if (!File.Exists(share)) return;   // no access to the administrative share
        var problem = await Assert.ThrowsAsync<IOException>(() => _bin.AddAsync(share));
        Assert.Contains("Shift+Delete", problem.Message);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void An_item_the_bin_will_not_take_is_stopped_before_it_is_deleted()
    {
        var sink = new RecycleSink();
        Assert.Equal(0, sink.PreDeleteItem(0x80, 0));
        Assert.False(sink.Refused);
        Assert.True(sink.PreDeleteItem(0, 0) < 0);
        Assert.True(sink.Refused);
    }

    [Theory]
    [InlineData("")]
    [InlineData("C$R")]
    [InlineData("C$Iabc.txt")]
    [InlineData(@"C$R..\..\x")]
    [InlineData("C$R/../x")]
    [InlineData("notes.txt")]
    public void Only_real_ids_are_looked_up(string id) => Assert.Null(_bin.Find(id));

    [Fact]
    public void Both_record_versions_are_read()
    {
        var when = new DateTimeOffset(2026, 12, 23, 15, 30, 0, TimeSpan.Zero);
        const string path = @"C:\Users\me\a file.txt";
        byte[] Head(long version) => [.. BitConverter.GetBytes(version), .. BitConverter.GetBytes(5L), .. BitConverter.GetBytes(when.ToFileTime())];
        byte[] one = [.. Head(1), .. Encoding.Unicode.GetBytes(path.PadRight(260, '\0'))];
        byte[] two = [.. Head(2), .. BitConverter.GetBytes(path.Length + 1), .. Encoding.Unicode.GetBytes(path + "\0")];
        Assert.Equal((path, when), WindowsRecycleBin.ParseRecord(one));
        Assert.Equal((path, when), WindowsRecycleBin.ParseRecord(two));
        Assert.Null(WindowsRecycleBin.ParseRecord(new byte[10]));
        Assert.Null(WindowsRecycleBin.ParseRecord([.. Head(9), .. new byte[40]]));
    }
}
