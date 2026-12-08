using Bevel.App.Updates;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// The launcher-side apply path (bevel-ym0). The Velopack manager cannot be faked here, so these pin
/// the guards that must hold before any network or filesystem work: an empty feed and a non-installed
/// build both refuse immediately.
/// </summary>
public class VelopackUpdateApplierTests
{
    [Fact]
    public void An_empty_feed_is_not_applied()
    {
        var log = new List<string>();

        Assert.False(VelopackUpdateApplier.TryApply("", Array.Empty<string>(), log.Add));
        Assert.Contains(log, line => line.Contains("no feed URL", StringComparison.Ordinal));
    }

    [Fact]
    public void A_build_that_is_not_velopack_installed_is_not_applied()
    {
        // The test host has no Velopack locator; TryApply must refuse rather than throw or touch the
        // network. The exact diagnostic depends on where Velopack rejects the manager.
        Assert.False(VelopackUpdateApplier.TryApply(
            "https://example.test/releases", Array.Empty<string>()));
    }
}
