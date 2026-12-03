using System;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// bevel-n41t: <see cref="ScreenRefresh.Invalidate"/> drops Avalonia's cached screens list + count so
/// the next read re-scans native geometry (a macOS Dock shown/hidden changes WorkingArea with no
/// <c>Screens.Changed</c>, leaving bar-anchored popups laid out against a stale work area).
/// Avalonia's <c>Screens</c>/<c>ScreensBase</c> can't be constructed in tests, so these drive the
/// reflection against an object exposing the same private field names.
/// </summary>
public sealed class ScreenRefreshTests
{
    [Fact]
    public void Invalidate_clears_cached_screens_list_and_count()
    {
        var impl = new FakeImpl { _screenCount = 3 };
        impl._allScreens = new object();   // stand-in for a materialized screens array
        var screens = new FakeScreens { _iScreenImpl = impl };

        ScreenRefresh.Invalidate(screens);

        Assert.Null(impl._allScreens);     // next read re-scans native geometry
        Assert.Null(impl._screenCount);
    }

    [Fact]
    public void Invalidate_is_safe_on_null_and_unknown_shapes()
    {
        ScreenRefresh.Invalidate(null);                    // must not throw
        ScreenRefresh.Invalidate(new object());            // no _iScreenImpl — no-op
        ScreenRefresh.Invalidate(new FakeScreens());       // _iScreenImpl null — no-op
        ScreenRefresh.Invalidate(new FakeScreens { _iScreenImpl = new object() }); // no cache fields — no-op
    }

    private sealed class FakeScreens
    {
#pragma warning disable CS0649 // assigned by the test / reflection
        public object? _iScreenImpl;
#pragma warning restore CS0649
    }

    private sealed class FakeImpl
    {
#pragma warning disable CS0649 // assigned by the test / reflection
        public object? _allScreens;
        public int? _screenCount;
#pragma warning restore CS0649
    }
}
