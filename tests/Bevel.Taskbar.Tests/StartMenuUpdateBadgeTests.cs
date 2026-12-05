using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// bevel-ij3n: the Start menu offers a real action when the core reports a newer release, in both
/// skins. The Start-button dot is covered by the polling path in TaskbarView (a render test would
/// only prove a Border exists); this pins the labels and the Luna badge.
/// </summary>
[Collection("TaskbarTheme")]
public class StartMenuUpdateBadgeTests
{
    [AvaloniaFact]
    public async Task A_newer_release_relabels_both_restart_entries()
    {
        var menu = new StartMenu(
            null, null,
            queryUpdate: () => Task.FromResult((true, "9.9.9", true)));

        var button = new Button { Content = "Start" };
        var host = new Window { SystemDecorations = SystemDecorations.None, Content = button };
        host.Show();
        Dispatcher.UIThread.RunJobs();

        await menu.OpenAsync(button);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("Restart to _update (v9.9.9)", menu.ClassicRestartLabel);
        Assert.Equal("Restart to update (v9.9.9)", menu.Blue2001RestartLabel);
        Assert.True(menu.Blue2001UpdateBadgeVisible);

        menu.Close();
        host.Close();
    }

    [AvaloniaFact]
    public async Task No_update_keeps_the_plain_restart_labels()
    {
        var menu = new StartMenu(
            null, null,
            queryUpdate: () => Task.FromResult((false, (string?)null, false)));

        var button = new Button { Content = "Start" };
        var host = new Window { SystemDecorations = SystemDecorations.None, Content = button };
        host.Show();
        Dispatcher.UIThread.RunJobs();

        await menu.OpenAsync(button);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("_Restart Bevel", menu.ClassicRestartLabel);
        Assert.Equal("Restart Bevel", menu.Blue2001RestartLabel);
        Assert.False(menu.Blue2001UpdateBadgeVisible);

        menu.Close();
        host.Close();
    }
}
