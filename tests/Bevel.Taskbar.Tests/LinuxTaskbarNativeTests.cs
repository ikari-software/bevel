using Avalonia;
using Bevel.Core;
using Xunit;

namespace Bevel.Taskbar.Tests;

public sealed class LinuxTaskbarNativeTests
{
    private static readonly PixelRect Main = new(0, 0, 1280, 800), Right = new(1280, 0, 1920, 1080), Below = new(0, 800, 1280, 800);

    [Fact]
    public void Each_edge_reserves_the_space_of_the_bar()
    {
        Assert.Equal([0, 0, 0, 30, 0, 0, 0, 0, 0, 0, 0, 1279], LinuxTaskbarNative.Strut(new(0, 770, 1280, 30), TaskbarEdge.Bottom, [Main]));
        Assert.Equal([0, 0, 30, 0, 0, 0, 0, 0, 0, 1279, 0, 0], LinuxTaskbarNative.Strut(new(0, 0, 1280, 30), TaskbarEdge.Top, [Main]));
        Assert.Equal([90, 0, 0, 0, 0, 799, 0, 0, 0, 0, 0, 0], LinuxTaskbarNative.Strut(new(0, 0, 90, 800), TaskbarEdge.Left, [Main]));
        Assert.Equal([0, 90, 0, 0, 0, 0, 0, 799, 0, 0, 0, 0], LinuxTaskbarNative.Strut(new(1190, 0, 90, 800), TaskbarEdge.Right, [Main]));
    }

    [Fact]
    public void A_shorter_display_counts_from_the_edge_of_all_displays()
        => Assert.Equal(310, LinuxTaskbarNative.Strut(new(0, 770, 1280, 30), TaskbarEdge.Bottom, [Main, Right])[3]);

    [Fact]
    public void Nothing_is_reserved_across_another_display()
    {
        Assert.All(LinuxTaskbarNative.Strut(new(0, 770, 1280, 30), TaskbarEdge.Bottom, [Main, Below]), v => Assert.Equal(0, v));
        Assert.All(LinuxTaskbarNative.Strut(new(1190, 0, 90, 800), TaskbarEdge.Right, [Main, Right]), v => Assert.Equal(0, v));
    }
}
