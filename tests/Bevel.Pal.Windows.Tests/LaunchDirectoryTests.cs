using Bevel.Pal.Windows;
using Xunit;

namespace Bevel.Pal.Windows.Tests;

public class LaunchDirectoryTests
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    [Fact]
    public void Launched_apps_never_inherit_bevels_working_directory()
    {
        if (!OperatingSystem.IsWindows()) return;
        var notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");

        Assert.Equal(Environment.SystemDirectory, LaunchDirectory.For(notepad), ignoreCase: true);
        Assert.Equal(Environment.SystemDirectory, LaunchDirectory.For(Environment.SystemDirectory), ignoreCase: true);
        Assert.Equal(Home, LaunchDirectory.For(Path.Combine(Environment.SystemDirectory, "Some App.lnk")));
        Assert.Equal(Home, LaunchDirectory.For(Path.Combine(Environment.SystemDirectory, "Some Game.url")));
        Assert.Equal(Home, LaunchDirectory.For("explorer.exe"));
        Assert.Equal(Home, LaunchDirectory.For("Microsoft.Paint_8wekyb3d8bbwe!App"));
        Assert.Equal(Home, LaunchDirectory.For(@"C:\no\such\folder\a.exe"));
    }
}
