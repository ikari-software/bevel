using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Xunit;

namespace Bevel.FileManager.Tests;

public class PackageMenuTests
{
    [AvaloniaTheory, InlineData(true), InlineData(false)]
    public void An_app_opens_and_offers_its_contents_while_a_folder_is_explored(bool package)
    {
        var node = new FakeNode { Path = new VfsPath("test", "X.app"), DisplayName = "X.app", Kind = VfsNodeKind.Folder, IsPackage = package };
        var headers = ContextMenuBuilder.BuildItemMenu(node, new() { Open = () => { }, ShowPackageContents = () => { } })
            .Items.OfType<MenuItem>().Select(i => i.Header as string).ToArray();
        Assert.Equal(package ? "_Open" : "E_xplore", headers[0]);
        Assert.Equal(package, headers.Contains("Show Package _Contents"));
    }
}
