using Bevel.App.Updates;
using Bevel.Core.Updates;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// bevel-ym0: the Velopack-backed IUpdateSource. Two guarantees matter most: it never throws on a
/// broken feed (an unreachable feed must look like "up to date"), and an empty feed URL short-circuits
/// without any network attempt.
/// </summary>
public class VelopackUpdateSourceTests
{
    [Fact]
    public async Task Empty_feed_url_returns_None_without_network()
    {
        var src = new VelopackUpdateSource();
        var result = await src.CheckAsync("", "0.1.0", CancellationToken.None);
        Assert.False(result.Available);
        Assert.Equal(UpdateAvailability.None, result);
    }

    [Fact]
    public async Task Unreachable_feed_returns_None_never_throws()
    {
        var src = new VelopackUpdateSource();
        // A URL that cannot resolve / will 404 — must not throw.
        var result = await src.CheckAsync(
            "https://bevel.run/updates-nonexistent-feed-xyz/", "0.1.0", CancellationToken.None);
        Assert.False(result.Available);
    }

    [Fact]
    public async Task Malformed_feed_url_returns_None_never_throws()
    {
        var src = new VelopackUpdateSource();
        var result = await src.CheckAsync("not-a-url", "0.1.0", CancellationToken.None);
        Assert.False(result.Available);
    }

    [Fact]
    public async Task Local_dir_with_no_valid_feed_returns_None_never_throws()
    {
        // A local directory that exists but has no valid Velopack feed must not throw.
        var dir = Path.Combine(Path.GetTempPath(), "bevel-vpfeed-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "garbage.txt"), "not a feed");
            var src = new VelopackUpdateSource();
            var result = await src.CheckAsync(dir, "0.1.0", CancellationToken.None);
            Assert.False(result.Available);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Local_empty_dir_returns_None()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bevel-vpfeed-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        try
        {
            var src = new VelopackUpdateSource();
            var result = await src.CheckAsync(dir, "0.1.0", CancellationToken.None);
            Assert.False(result.Available);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("0.4.2", false)]
    [InlineData("0.4.2+1defc267cd70426ca99a238a08fc78bd056bf630", false)]
    [InlineData("0.4.2.0", false)]
    [InlineData("0.4.3", false)]
    [InlineData("0.4.2-rc.1", true)]
    [InlineData("0.4.1+abc", true)]
    public async Task Published_full_release_and_installed_stamp_use_the_same_version_rules(
        string current, bool expected)
    {
        var result = await CheckFeed(current, ("0.4.2", "Full"));
        Assert.Equal(expected, result.Available);
        Assert.Equal(expected ? "0.4.2" : null, result.Version);
    }

    [Fact]
    public async Task Selects_the_newest_stable_full_package_even_when_the_feed_is_unordered()
    {
        var result = await CheckFeed("0.4.2+abc",
            ("0.4.1", "Full"), ("0.4.3", "Full"), ("0.4.5", "Delta"),
            ("0.5.0-beta.1", "Full"), ("0.4.4", "Full"));
        Assert.True(result.Available);
        Assert.Equal("0.4.4", result.Version);
    }

    private static async Task<UpdateAvailability> CheckFeed(string current, params (string Version, string Type)[] assets)
    {
        // Use the real Velopack parser and the GitHub release asset shape. A hand-built
        // System.Version("0.4.2") would miss the fourth component Velopack fills in.
        var dir = Directory.CreateTempSubdirectory("bevel-releases-");
        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                Assets = assets.Select(x => new
                {
                    PackageId = "BevelDesktop", x.Version, x.Type,
                    FileName = $"BevelDesktop-{x.Version}-{x.Type}.nupkg", Size = 100
                })
            });
            foreach (var channel in new[] { "osx-arm64", "osx-x64", "linux-x64", "win-x64" })
                await File.WriteAllTextAsync(Path.Combine(dir.FullName, $"releases.{channel}-stable.json"), json);
            return await new VelopackUpdateSource().CheckAsync(dir.FullName, current, CancellationToken.None);
        }
        finally { dir.Delete(recursive: true); }
    }
}
