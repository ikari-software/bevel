using Bevel.Core.Vfs;
using Bevel.FileManager.FileOperations;
using Bevel.FileManager.Navigation;
using Xunit;

namespace Bevel.FileManager.Tests;

public sealed class FilerPathsTests
{
    private static VfsPath F(string value) => new("file", value);

    [Theory]
    [InlineData(@"D:\", "computer", "")]
    [InlineData(@"D:\Games", "file", "D:")]
    [InlineData(@"\\nas\media", "computer", "")]
    [InlineData(@"\\nas\media\films", "file", "//nas/media")]
    [InlineData("/home", "file", "/")]
    [InlineData("/home/me", "file", "/home")]
    public void Up_goes_to_the_folder_above_or_to_My_Computer(string from, string scheme, string value)
    {
        var nav = new NavigationStack();
        nav.Push(F(from));
        Assert.Equal(new VfsPath(scheme, value), nav.GoUp());
    }

    [Fact]
    public void There_is_nothing_above_a_root()
    {
        Assert.Null(FilerPaths.Parent(F("/")));
        Assert.Null(FilerPaths.Parent(VfsPath.Root("computer")));
    }

    [Theory]
    [InlineData("C:/Users/me", '\\', @"C:\Users\me")]
    [InlineData("C:", '\\', @"C:\")]
    [InlineData("//nas/media", '\\', @"\\nas\media")]
    [InlineData("/home/me", '/', "/home/me")]
    public void Paths_are_shown_the_way_the_system_writes_them(string value, char separator, string expected)
        => Assert.Equal(expected, FilerPaths.Native(value, separator));

    [Fact]
    public void Places_have_names_and_not_schemes()
    {
        Assert.Equal(TrashProvider.DisplayName, FilerPaths.Full(VfsPath.Root("trash")));
        Assert.Equal("My Computer", FilerPaths.Full(VfsPath.Root("computer")));
        Assert.Equal("My Computer", FilerPaths.ZoneFor(F("C:/Users")));
        Assert.Equal("Network", FilerPaths.ZoneFor(F("//nas/media")));
        Assert.Equal("Network", FilerPaths.ZoneFor(VfsPath.Root("net")));
    }

    [Fact]
    public void Folders_with_the_same_name_are_told_apart()
        => Assert.Equal(
            new[] { "bin (app)", "docs", "bin (tool)", "bin (app)" },
            FilerPaths.LabelsFor([F("/src/app/bin"), F("/docs"), F("/work/tool/bin"), F("/src/app/bin")]));

    [Fact]
    public void My_Documents_is_the_documents_folder()
    {
        var expected = OperatingSystem.IsMacOS() ? "" : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        Assert.Equal(expected.Length == 0 ? VfsPath.Home : F(expected), FilerPaths.Documents);
    }

    [Fact]
    public void Shortcut_names_are_free_and_keep_the_type_of_a_symlink()
    {
        var dir = Directory.CreateTempSubdirectory("bevel-lnk-").FullName;
        try
        {
            var target = Path.Combine(dir, "report.pdf");
            Assert.Equal(Path.Combine(dir, "report - Shortcut.pdf"), ShortcutCreator.FreePath(dir, target, ""));
            var first = ShortcutCreator.FreePath(dir, target, ".lnk");
            Assert.Equal(Path.Combine(dir, "report.pdf - Shortcut.lnk"), first);
            File.WriteAllText(first, "");
            Assert.Equal(Path.Combine(dir, "report.pdf - Shortcut (2).lnk"), ShortcutCreator.FreePath(dir, target, ".lnk"));
        }
        finally { Directory.Delete(dir, true); }
    }
}
