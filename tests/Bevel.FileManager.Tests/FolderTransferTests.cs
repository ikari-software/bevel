using System.Diagnostics;
using Bevel.Core.Vfs;
using Bevel.FileManager.FileOperations;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>
/// Whole-folder transfers with <see cref="DefaultConflictHandler"/>, the handler the app really uses.
/// It cancels on the first conflict, so anything wrongly treated as one stops the operation; a stub
/// that answers Yes hides that.
/// </summary>
public sealed class FolderTransferTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bevel-ftx-{Guid.NewGuid():N}");
    private readonly VfsRoot _vfs = new();
    private readonly FileOperationService _svc;

    public FolderTransferTests()
    {
        Directory.CreateDirectory(_root);
        _vfs.Register(new LocalFsProvider(Abs("_trash")));   // never the user's real trash
        _svc = new FileOperationService(_vfs, new DefaultConflictHandler());
    }

    public void Dispose()
    {
        _svc.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string Abs(params string[] parts) => Path.Combine([_root, .. parts]);
    private VfsPath P(params string[] parts) => new("file", Abs(parts));

    private void Write(string text, params string[] parts)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Abs(parts))!);
        File.WriteAllText(Abs(parts), text);
    }

    private Task<FileOpResult> Copy(VfsPath to, params VfsPath[] from)
        => _svc.ExecuteAsync(new CopyRequest { Sources = from, Destination = to, Timestamp = DateTimeOffset.UtcNow });
    private Task<FileOpResult> Move(VfsPath to, params VfsPath[] from)
        => _svc.ExecuteAsync(new MoveRequest { Sources = from, Destination = to, Timestamp = DateTimeOffset.UtcNow });

    /// <summary>Two folders, each with a subfolder: the shape that used to stop after A/one.</summary>
    private void WriteTwoTrees()
    {
        Write("1", "A", "one", "a.txt");
        Write("2", "A", "two", "b.txt");
        Write("3", "A", "top.txt");
        Write("4", "B", "c.txt");
        Directory.CreateDirectory(Abs("A", "empty"));
        Directory.CreateDirectory(Abs("dst"));
    }

    private void AssertTwoTreesAt(params string[] parent)
    {
        Assert.Equal("1", File.ReadAllText(Abs([.. parent, "A", "one", "a.txt"])));
        Assert.Equal("2", File.ReadAllText(Abs([.. parent, "A", "two", "b.txt"])));
        Assert.Equal("3", File.ReadAllText(Abs([.. parent, "A", "top.txt"])));
        Assert.Equal("4", File.ReadAllText(Abs([.. parent, "B", "c.txt"])));
        Assert.True(Directory.Exists(Abs([.. parent, "A", "empty"])));
    }

    [Fact]
    public async Task Copying_folders_copies_everything_in_them()
    {
        WriteTwoTrees();
        var result = await Copy(P("dst"), P("A"), P("B"));

        AssertTwoTreesAt("dst");
        Assert.Equal(FileOpStatus.Completed, result.Status);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public async Task Moving_folders_moves_everything_and_undo_brings_it_back()
    {
        WriteTwoTrees();
        var result = await Move(P("dst"), P("A"), P("B"));

        AssertTwoTreesAt("dst");
        Assert.Equal(FileOpStatus.Completed, result.Status);
        Assert.False(Directory.Exists(Abs("A")));
        Assert.False(Directory.Exists(Abs("B")));

        var undo = await _svc.UndoAsync();
        AssertTwoTreesAt();
        Assert.Null(undo.ErrorMessage);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Abs("dst")));
    }

    [Fact]
    public async Task Copying_onto_an_existing_folder_merges_and_undo_keeps_what_was_there()
    {
        Write("new", "A", "sub", "new.txt");
        Write("mine", "dst", "A", "sub", "mine.txt");

        var result = await Copy(P("dst"), P("A"));
        Assert.Equal(FileOpStatus.Completed, result.Status);
        Assert.Equal("new", File.ReadAllText(Abs("dst", "A", "sub", "new.txt")));

        await _svc.UndoAsync();
        Assert.False(File.Exists(Abs("dst", "A", "sub", "new.txt")));
        Assert.Equal("mine", File.ReadAllText(Abs("dst", "A", "sub", "mine.txt")));
    }

    [Fact]
    public async Task Undoing_a_copy_keeps_later_work()
    {
        Write("template", "A", "form.txt");
        Directory.CreateDirectory(Abs("dst"));
        await Copy(P("dst"), P("A"));
        Write("edited", "dst", "A", "form.txt");
        Write("added", "dst", "A", "added.txt");

        await _svc.UndoAsync();

        Assert.Equal("added", File.ReadAllText(Abs("dst", "A", "added.txt")));
        Assert.Equal("edited", File.ReadAllText(Abs("_trash", "form.txt")));   // recoverable, not deleted
    }

    [Fact]
    public async Task A_name_clash_stops_the_copy_and_says_so()
    {
        Write("new", "A", "1.txt");
        Write("old", "dst", "A", "1.txt");
        Write("x", "B", "2.txt");

        var result = await Copy(P("dst"), P("A"), P("B"));

        Assert.Equal("old", File.ReadAllText(Abs("dst", "A", "1.txt")));
        Assert.Equal(FileOpStatus.Cancelled, result.Status);
        Assert.Contains("'1.txt' already exists", result.ErrorMessage);
        Assert.Contains("4 item", result.ErrorMessage);   // two files and their two folders
    }

    [Fact]
    public async Task A_partly_finished_copy_is_not_reported_as_completed()
    {
        Write("x", "A", "0.txt");
        Write("new", "B", "1.txt");
        Write("old", "dst", "B", "1.txt");

        var result = await Copy(P("dst"), P("A"), P("B"));

        Assert.True(File.Exists(Abs("dst", "A", "0.txt")));
        Assert.Equal(FileOpStatus.PartiallyCompleted, result.Status);
        Assert.NotNull(result.ErrorMessage);
    }

    [Fact]
    public async Task Moving_an_empty_folder_to_where_it_already_is_keeps_it()
    {
        Directory.CreateDirectory(Abs("empty"));
        var result = await Move(P(), P("empty"));
        Assert.True(Directory.Exists(Abs("empty")));
        Assert.Contains("same", result.ErrorMessage);
    }

    [Fact]
    public async Task Copying_into_the_same_folder_makes_a_named_copy()
    {
        Write("1", "A", "a.txt");
        await Copy(P(), P("A"));
        await Copy(P(), P("A"));
        await Copy(P("A"), P("A", "a.txt"));

        Assert.Equal("1", File.ReadAllText(Abs("Copy of A", "a.txt")));
        Assert.Equal("1", File.ReadAllText(Abs("Copy (2) of A", "a.txt")));
        Assert.Equal("1", File.ReadAllText(Abs("A", "Copy of a.txt")));
    }

    [Fact]
    public async Task No_to_all_keeps_every_existing_file()
    {
        foreach (var n in new[] { "1.txt", "2.txt" }) { Write("new", "A", n); Write("old", "dst", "A", n); }
        Write("new", "A", "3.txt");
        using var svc = new FileOperationService(_vfs, new StubConflictHandler(ConflictResolution.NoToAll));

        await svc.ExecuteAsync(new CopyRequest { Sources = [P("A")], Destination = P("dst"), Timestamp = DateTimeOffset.UtcNow });

        Assert.Equal("old", File.ReadAllText(Abs("dst", "A", "1.txt")));
        Assert.Equal("old", File.ReadAllText(Abs("dst", "A", "2.txt")));
        Assert.Equal("new", File.ReadAllText(Abs("dst", "A", "3.txt")));
    }

    [Fact]
    public async Task A_copy_keeps_the_date_and_the_downloaded_mark()
    {
        Write("x", "a.txt");
        var date = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        if (OperatingSystem.IsWindows()) File.WriteAllText(Abs("a.txt") + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3");
        File.SetLastWriteTimeUtc(Abs("a.txt"), date);
        Directory.CreateDirectory(Abs("dst"));

        await Copy(P("dst"), P("a.txt"));

        Assert.Equal(date, File.GetLastWriteTimeUtc(Abs("dst", "a.txt")));
        if (OperatingSystem.IsWindows())
            Assert.Contains("ZoneId=3", File.ReadAllText(Abs("dst", "a.txt") + ":Zone.Identifier"));
    }

    [Fact]
    public async Task A_copy_that_fails_leaves_the_old_file_and_no_debris()
    {
        if (!OperatingSystem.IsWindows()) return;   // relies on Windows file locking
        Write("new", "A", "a.txt");
        Write("old", "dst", "A", "a.txt");
        using var svc = new FileOperationService(_vfs, new StubConflictHandler(ConflictResolution.Yes));
        using (new FileStream(Abs("dst", "A", "a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = await svc.ExecuteAsync(new CopyRequest { Sources = [P("A")], Destination = P("dst"), Timestamp = DateTimeOffset.UtcNow });
            Assert.Contains("a.txt", result.ErrorMessage);
        }
        Assert.Equal("old", File.ReadAllText(Abs("dst", "A", "a.txt")));
        Assert.Single(Directory.GetFiles(Abs("dst", "A")));
    }

    [Fact]
    public async Task Cancelling_midway_through_a_large_file_leaves_nothing_behind()
    {
        if (!OperatingSystem.IsWindows()) return;   // elsewhere the current file finishes first
        using (var f = File.Create(Abs("big.bin"))) f.SetLength(2L << 30);
        Directory.CreateDirectory(Abs("dst"));

        var op = _svc.Begin(new CopyRequest { Sources = [P("big.bin")], Destination = P("dst"), Timestamp = DateTimeOffset.UtcNow });
        Assert.True(SpinWait.SpinUntil(() => Directory.EnumerateFiles(Abs("dst")).Any(), 10_000));
        op.Cancel();
        var result = await op.Completion;

        Assert.Equal(FileOpStatus.Cancelled, result.Status);
        Assert.Empty(Directory.EnumerateFiles(Abs("dst")));
    }

    [Fact]
    public async Task A_failed_delete_says_which_item_and_why()
    {
        var result = await _svc.ExecuteAsync(new DeleteRequest
        {
            Paths = [P("no-such-folder", "gone.txt")], ToTrash = true, Timestamp = DateTimeOffset.UtcNow,
        });
        Assert.Contains("gone.txt", result.ErrorMessage);
    }

    [Fact]
    public async Task Undoing_a_folder_deletion_restores_its_contents()
    {
        WriteTwoTrees();
        await _svc.ExecuteAsync(new DeleteRequest
        {
            Paths = [P("A"), P("B")], ToTrash = true, Timestamp = DateTimeOffset.UtcNow,
        });
        Assert.False(Directory.Exists(Abs("A")));

        var undo = await _svc.UndoAsync();

        AssertTwoTreesAt();
        Assert.Null(undo.ErrorMessage);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Abs("_trash")));
    }

    // ── Links to folders ─────────────────────────────────────────────────────

    /// <summary>A junction on Windows (needs no privilege), a symlink elsewhere. Made by the OS tool, not
    /// by the code under test.</summary>
    private void LinkFolder(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    private void AssertLinkToShared(string link)
    {
        Assert.Equal(Abs("shared"), new DirectoryInfo(link).LinkTarget?.TrimEnd('\\', '/'));
        Assert.Equal("shared", File.ReadAllText(Path.Combine(link, "asset.txt")));
    }

    [Fact]
    public async Task Moving_a_folder_moves_the_link_in_it_and_leaves_the_target_alone()
    {
        Write("shared", "shared", "asset.txt");
        Write("code", "proj", "main.txt");
        LinkFolder(Abs("proj", "link"), Abs("shared"));
        Directory.CreateDirectory(Abs("dst"));

        var result = await Move(P("dst"), P("proj"));

        Assert.Equal("shared", File.ReadAllText(Abs("shared", "asset.txt")));
        AssertLinkToShared(Abs("dst", "proj", "link"));
        Assert.Equal(FileOpStatus.Completed, result.Status);
        Assert.False(Directory.Exists(Abs("proj")));

        await _svc.UndoAsync();
        AssertLinkToShared(Abs("proj", "link"));
        Assert.False(Directory.Exists(Abs("dst", "proj")));
    }

    [Fact]
    public async Task Copying_a_folder_copies_the_link_and_undo_leaves_the_target_alone()
    {
        Write("shared", "shared", "asset.txt");
        Directory.CreateDirectory(Abs("proj"));
        LinkFolder(Abs("proj", "link"), Abs("shared"));
        LinkFolder(Abs("proj", "loop"), Abs("proj"));   // points at its own parent
        Directory.CreateDirectory(Abs("dst"));

        var result = await Copy(P("dst"), P("proj"));

        Assert.Equal(FileOpStatus.Completed, result.Status);
        AssertLinkToShared(Abs("dst", "proj", "link"));
        Assert.NotNull(new DirectoryInfo(Abs("dst", "proj", "loop")).LinkTarget);

        await _svc.UndoAsync();
        Assert.False(Directory.Exists(Abs("dst", "proj")));
        Assert.Equal("shared", File.ReadAllText(Abs("shared", "asset.txt")));
        Assert.True(Directory.Exists(Abs("proj", "link")));
    }
}
