using Xunit;

namespace Bevel.Pal.Windows.Tests;

/// <summary>Only the decision is tested: the cleanup itself changes the registry and the Start menu.</summary>
public class WindowsUninstallTests
{
    private const string Exe = @"C:\Users\me\AppData\Local\BevelDesktop\current\Bevel.App.exe";

    [Theory]
    [InlineData(Exe, true)]
    [InlineData(@"c:\users\ME\AppData\Local\BevelDesktop\current\bevel.app.exe", true)]
    [InlineData("\"" + Exe + "\"", true)]
    [InlineData("\"" + Exe + "\" --pal=windows", true)]
    [InlineData(Exe + " --pal=windows", true)]
    [InlineData(Exe + ".bak", false)]
    [InlineData(@"D:\Portable\Bevel\Bevel.App.exe", false)]
    [InlineData("explorer.exe", false)]
    [InlineData("\"" + Exe, false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Uninstall_removes_only_entries_that_start_this_copy(string? command, bool expected)
        => Assert.Equal(expected, WindowsUninstall.PointsAt(command, Exe));
}
