using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Bevel.Core;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>The offer, labels, tooltips and restart action share one verified version.</summary>
[Collection("TaskbarTheme")]
public class StartMenuUpdateBadgeTests
{
    [AvaloniaFact]
    public async Task A_newer_release_relabels_both_restart_entries()
    {
        var menu = new StartMenu(
            queryUpdate: () => Task.FromResult((true, (string?)"9.9.9", true)));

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
    public async Task An_update_that_needs_an_administrator_says_so()
    {
        var menu = new StartMenu(
            queryUpdate: () => Task.FromResult((true, (string?)"9.9.9", true)),
            updateNeedsAdministrator: () => true);

        await menu.RefreshUpdateBadgeAsync();

        Assert.Equal("Restart to _update (v9.9.9, needs administrator)", menu.ClassicRestartLabel);
        Assert.Equal("Restart to update (v9.9.9, needs administrator)", menu.Blue2001RestartLabel);
    }

    [AvaloniaFact]
    public async Task No_update_keeps_the_plain_restart_labels()
    {
        var menu = new StartMenu(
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

    [AvaloniaFact]
    public async Task A_failed_download_does_not_offer_an_update_or_invoke_the_applier()
    {
        int apply = 0, restart = 0;
        var menu = new StartMenu(
            restart: () => restart++, applyUpdate: () => apply++,
            queryUpdate: () => Task.FromResult((true, (string?)"0.4.2.0", false)));
        var button = new Button { Content = "Start" };
        var host = new Window { Content = button };
        host.Show();
        try
        {
            await menu.OpenAsync(button);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("_Restart Bevel", menu.ClassicRestartLabel);
            Assert.Equal("Restart Bevel", menu.Blue2001RestartLabel);
            Assert.False(menu.Blue2001UpdateBadgeVisible);
            menu.FindControl<MenuItem>("RestartItem")!.RaiseEvent(
                new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(0, apply);
            Assert.Equal(1, restart);
        }
        finally { menu.Close(); host.Close(); }
    }

    [AvaloniaFact]
    public async Task A_failed_recheck_clears_the_previous_package_offer()
    {
        int queries = 0;
        var menu = new StartMenu(queryUpdate: () => ++queries == 1
            ? Task.FromResult((true, (string?)"0.4.3", true))
            : throw new IOException("Core disconnected"));
        var button = new Button { Content = "Start" };
        var host = new Window { Content = button };
        host.Show();
        try
        {
            await menu.OpenAsync(button);
            Dispatcher.UIThread.RunJobs();
            Assert.True(menu.Blue2001UpdateBadgeVisible);
            menu.Close();
            await menu.OpenAsync(button);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("_Restart Bevel", menu.ClassicRestartLabel);
            Assert.Equal("Restart Bevel", menu.Blue2001RestartLabel);
            Assert.False(menu.Blue2001UpdateBadgeVisible);
        }
        finally { menu.Close(); host.Close(); }
    }

    [AvaloniaFact]
    public async Task Start_button_and_menu_share_one_refresh_and_clear_stale_tips_together()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        int queries = 0;
        bool ready = true;
        view.Initialize(TestSettings.NoStacks(new BevelSettings()), queryUpdate: () =>
        {
            queries++;
            return Task.FromResult((true, (string?)"0.4.3", ready));
        });
        var host = new Window { Width = 900, Height = 50, Content = view };
        try
        {
            host.Show();
            Dispatcher.UIThread.RunJobs();
            var start = view.StartButtonControl;
            var dot = view.FindControl<Border>("StartUpdateBadge")!;
            var menu = view.GetVisualDescendants().OfType<StartMenu>().Single();
            Assert.Equal(1, queries);
            Assert.True(dot.IsVisible);
            Assert.Equal($"Restart to update Bevel from v{BevelVersion.Display} to v0.4.3", ToolTip.GetTip(start));
            ToolTip.SetShowDelay(start, 0);
            host.MouseMove(start.TranslatePoint(new Point(start.Bounds.Width / 2, start.Bounds.Height / 2), host)!.Value);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ToolTip.GetIsOpen(start));
            host.MouseMove(new Point(880, 45));
            Dispatcher.UIThread.RunJobs();
            Assert.False(ToolTip.GetIsOpen(start));
            host.FocusManager!.ClearFocus();
            start.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ToolTip.GetIsOpen(start));
            ready = false;
            await menu.RefreshUpdateBadgeAsync();
            Assert.Equal(2, queries);
            Assert.False(dot.IsVisible);
            Assert.False(ToolTip.GetIsOpen(start));
            Assert.Null(ToolTip.GetTip(start));
            Assert.Equal("Restart Bevel", menu.Blue2001RestartLabel);
        }
        finally { host.Close(); }
    }

    [AvaloniaFact]
    public async Task A_ready_offer_only_requests_apply_and_never_a_plain_restart()
    {
        int apply = 0, restart = 0;
        var menu = new StartMenu(
            restart: () => restart++, applyUpdate: () => apply++,
            queryUpdate: () => Task.FromResult((true, (string?)"0.4.3", true)));
        var button = new Button { Content = "Start" };
        var host = new Window { Content = button };
        host.Show();
        try
        {
            await menu.OpenAsync(button);
            menu.FindControl<Button>("Blue2001RestartButton")!.RaiseEvent(
                new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, apply);
            Assert.Equal(0, restart);
        }
        finally { menu.Close(); host.Close(); }
    }
}
