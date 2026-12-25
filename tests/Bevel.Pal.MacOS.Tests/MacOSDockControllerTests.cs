using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Bevel.Pal.MacOS.Tests;

/// <summary>What happens to the user's Dock setting. The Dock itself is a variable here.</summary>
public sealed class MacOSDockControllerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bevel-dock-").FullName;
    private bool _hidden, _broken;

    private string Marker => Path.Combine(_dir, "dock-claimed.json");

    private MacOSDockController Dock() => new(NullLogger<MacOSDockController>.Instance, Marker, () => _hidden,
        on => _hidden = _broken ? throw new IOException("defaults failed") : on);

    [Fact]
    public void Dispose_shows_the_dock_again()
    {
        var dock = Dock();
        dock.SetAutoHideCore(true);
        Assert.True(_hidden);
        Assert.True(File.Exists(Marker));

        dock.Dispose();
        Assert.False(_hidden);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void A_failed_restore_is_made_good_at_the_next_launch()
    {
        var dock = Dock();
        dock.SetAutoHideCore(true);
        _broken = true;
        dock.Dispose();
        Assert.True(File.Exists(Marker));

        var stillBroken = Dock();
        stillBroken.SetAutoHideCore(true);   // must not take "hidden" for the user's own choice
        _broken = false;
        stillBroken.Dispose();
        Assert.False(_hidden);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void A_dock_that_the_user_hides_stays_hidden()
    {
        _hidden = true;
        var dock = Dock();
        dock.SetAutoHideCore(true);
        dock.Dispose();
        Assert.True(_hidden);
        Assert.False(File.Exists(Marker));
    }

    [Theory]
    [InlineData(true, 1, null)]
    [InlineData(true, 2, "approval")]
    [InlineData(true, 0, "did not accept")]
    [InlineData(true, 3, "did not accept")]
    [InlineData(false, 0, null)]
    [InlineData(false, 1, "did not remove")]
    public void A_refused_login_item_is_explained(bool enabled, int status, string? expected)
    {
        var problem = LoginItemRegistrar.Problem(enabled, status);
        if (expected is null) Assert.Null(problem);
        else Assert.Contains(expected, problem);
    }

    public void Dispose() => Directory.Delete(_dir, true);
}
