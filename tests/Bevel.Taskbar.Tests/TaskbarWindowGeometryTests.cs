using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// A bar’s own component contributions determine both the rendered height and the work area.
/// Resizing must keep those contributions and leave every other bar alone.
/// </summary>
[Collection("TaskbarTheme")]
public class TaskbarWindowGeometryTests
{
    [AvaloniaFact]
    public void Contributions_survive_a_SetRows_rebuild()
    {
        var window = new TaskbarWindow(null, rows: 1);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.ContributeHeight("a", 40);
        Assert.Equal(40, window.Geometry.ButtonHeight);

        window.SetRows(2);

        // The rebuild inside SetRows must carry the instance's contribution forward rather than
        // dropping it — otherwise a row-count change would silently reset every component's
        // recorded height.
        Assert.Equal(40, window.Geometry.ButtonHeight);
        Assert.True(window.Geometry.Contributions.TryGetValue("a", out var h));
        Assert.Equal(40, h);
    }

    [AvaloniaFact]
    public void ContributeHeight_resizes_only_the_owning_bar()
    {
        var window = new TaskbarWindow(null, rows: 1);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var before = window.MinHeight;
        window.ContributeHeight("a", 40);

        Assert.Equal(40, window.Geometry.ButtonHeight);
        Assert.True(window.MinHeight > before);
        Assert.Equal(window.Geometry.Height, window.MinHeight);
        Assert.Equal(window.Geometry.Height, window.MaxHeight);
        Assert.Equal(before, new TaskbarWindow().MinHeight);
    }

    // bevel-u6ue (review follow-up): the zoom area is cached from Screen.WorkingArea, which also moves
    // when the menu bar auto-hides or a Dock appears, events that raise neither PositionChanged,
    // ScalingChanged nor Screens.Changed. A periodic re-check must notice, and must stay silent
    // otherwise, since a change kicks a mitigation pass.
    [AvaloniaFact]
    public void Work_area_refresh_notices_a_stale_zoom_area_and_is_silent_otherwise()
    {
        var window = new TaskbarWindow(null, rows: 1);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.False(window.RefreshWorkArea());                      // nothing changed since opening
        Assert.False(window.RefreshWorkArea());

        window.StaleWorkAreaForTest();                               // the real top moved under the cache
        Assert.True(window.RefreshWorkArea());
        Assert.False(window.RefreshWorkArea());                      // refreshed: quiet again
    }
}
