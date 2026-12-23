using Avalonia;
using Avalonia.Controls;
using Bevel.UI;
using Xunit;

namespace Bevel.UI.Tests;

public sealed class LinuxWindowFrameTests
{
    [Theory]
    [InlineData(0, 0, WindowEdge.NorthWest)]
    [InlineData(399, 0, WindowEdge.NorthEast)]
    [InlineData(0, 299, WindowEdge.SouthWest)]
    [InlineData(399, 299, WindowEdge.SouthEast)]
    [InlineData(200, 1, WindowEdge.North)]
    [InlineData(200, 298, WindowEdge.South)]
    [InlineData(1, 150, WindowEdge.West)]
    [InlineData(398, 150, WindowEdge.East)]
    [InlineData(200, 12, null)]
    public void The_edges_of_a_window_resize_it(double x, double y, WindowEdge? expected)
        => Assert.Equal(expected, LinuxWindowFrame.EdgeAt(new Point(x, y), new Size(400, 300)));
}
