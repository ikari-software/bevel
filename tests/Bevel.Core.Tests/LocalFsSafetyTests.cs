using Bevel.Core.Vfs;
using Xunit;

namespace Bevel.Core.Tests;

/// <summary>Names that would lose or misplace a file, and files other programs are using.</summary>
public sealed class LocalFsSafetyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bevel-safe-{Guid.NewGuid():N}");
    private readonly LocalFsProvider _provider = new();

    public LocalFsSafetyTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private VfsPath Folder => new("file", _dir);

    private string Make(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    private async Task Rename(string from, string to)
        => await (await _provider.GetMutatorAsync(Folder, default))!.RenameAsync(VfsPath.Combine(Folder, from), to, default);

    [Theory]
    [InlineData("a:b", true, false)]
    [InlineData("a:b", false, true)]
    [InlineData("what?", true, false)]
    [InlineData("nul", true, false)]
    [InlineData("COM1.txt", true, false)]
    [InlineData("NUL", false, true)]
    [InlineData("console.txt", true, true)]
    [InlineData("..", false, false)]
    [InlineData("sub/a", false, false)]
    [InlineData("sub\\a", false, false)]
    [InlineData(" ", true, false)]
    [InlineData(".gitignore", true, true)]
    public void Knows_which_names_can_be_used(string name, bool windows, bool ok)
        => Assert.Equal(ok, LocalFsProvider.NameProblem(name, windows) is null);

    [Fact]
    public async Task Rename_never_moves_the_file_to_another_folder()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        var file = Make("a.txt", "mine");
        await Assert.ThrowsAsync<IOException>(() => Rename("a.txt", "sub/b.txt"));
        await Assert.ThrowsAsync<IOException>(() => Rename("a.txt", "../b.txt"));
        Assert.Equal("mine", File.ReadAllText(file));
    }

    [Fact]
    public async Task Rename_to_a_taken_name_says_so_and_keeps_both_files()
    {
        var a = Make("a.txt", "A");
        var b = Make("b.txt", "B");
        var e = await Assert.ThrowsAsync<IOException>(() => Rename("a.txt", "b.txt"));
        Assert.Contains("already", e.Message);
        Assert.Equal(("A", "B"), (File.ReadAllText(a), File.ReadAllText(b)));
    }

    [Fact]
    public async Task Rename_can_change_only_the_case()
    {
        Make("a.txt", "A");
        await Rename("a.txt", "A.txt");
        Assert.Equal("A.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(_dir))));
    }

    [Fact]
    public async Task Renaming_a_file_that_is_gone_fails()
        => await Assert.ThrowsAnyAsync<IOException>(() => Rename("gone.txt", "b.txt"));

    [Fact]
    public async Task A_file_that_is_still_being_written_can_be_read_and_copied()
    {
        var log = Path.Combine(_dir, "app.log");
        using var writer = new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        writer.Write("line"u8);
        writer.Flush();

        await using (var read = await _provider.OpenReadAsync(new VfsPath("file", log), default))
            Assert.Equal(4, read.Length);
        var copy = Path.Combine(_dir, "copy.log");
        LocalFileCopy.Copy(log, copy, default);
        Assert.Equal("line", File.ReadAllText(copy));
    }

    [Fact]
    public async Task Only_hidden_system_files_are_protected()
    {
        if (!OperatingSystem.IsWindows()) return;   // no system attribute elsewhere
        File.SetAttributes(Make("system.txt", ""), FileAttributes.System);
        File.SetAttributes(Make("protected.txt", ""), FileAttributes.System | FileAttributes.Hidden);

        async Task<List<string>> Names(bool system)
        {
            var names = new List<string>();
            await foreach (var n in _provider.EnumerateAsync(Folder, new EnumerateOptions { IncludeHidden = true, IncludeSystem = system }, default))
                names.Add(n.DisplayName);
            return names;
        }
        Assert.Equal(["system.txt"], await Names(system: false));
        Assert.Equal(2, (await Names(system: true)).Count);
    }
}
