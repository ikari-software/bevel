using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

[Collection("TaskbarTheme")]
public class ComponentRegionFilterTests
{
    [AvaloniaTheory]
    [InlineData(ThemeIds.Industrial1999)]
    [InlineData(ThemeIds.Blue2001)]
    [InlineData(ThemeIds.Flat)]
    [InlineData(ThemeIds.Pastel)]
    public void Clock_and_stack_use_the_real_controls_once_across_live_edits(string theme)
    {
        string previous = Bevel.UI.ThemeService.Current;
        string folder = Directory.CreateTempSubdirectory("bevel-stack-render").FullName;
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var settings = new BevelSettings { TaskbarStacks = [folder], TaskbarShowDesktopButton = true };
        TaskbarLayout.Upgrade(settings);
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow { Content = view };
        try
        {
            Bevel.UI.ThemeService.Apply(theme);
            view.Initialize(settings);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var host = Assert.IsType<ComponentBarHost>(view.ComponentHost);
            Assert.Equal([TaskbarComponentTypes.Stack, TaskbarComponentTypes.Clock, TaskbarComponentTypes.ShowDesktop],
                host.Slots.Select(s => s.TypeId));
            var stack = Assert.IsType<Button>(host.Slots[0].Content);
            Assert.IsType<StackViewModel>(stack.DataContext);
            Assert.IsType<StackFlyoutView>(Assert.IsType<Flyout>(stack.Flyout).Content);
            Assert.Same(view.ClockControl, host.Slots[1].Content);
            Assert.Single(view.GetVisualDescendants().OfType<ClockWidget>());
            settings.TaskbarShowClock = false;
            view.ApplyLiveSettings(settings);
            Assert.DoesNotContain(host.Slots, slot => slot.TypeId == TaskbarComponentTypes.Clock);
            Assert.Same(stack, host.Slots[0].Content);
            settings.TaskbarShowClock = true;
            TaskbarLayout.SetStacks(settings, []);
            view.ApplyLiveSettings(settings);
            Assert.Empty(vm.Stacks.Stacks);
            Assert.Same(view.ClockControl, Assert.Single(view.GetVisualDescendants().OfType<ClockWidget>()));
            Assert.Equal(2, host.Slots.Count);
        }
        finally
        {
            window.Close();
            view.Release();
            Bevel.UI.ThemeService.Apply(previous);
            Directory.Delete(folder, true);
        }
    }

    [AvaloniaFact]
    public void A_bad_renderer_does_not_replace_a_healthy_sibling_or_start_an_unknown_type()
    {
        var host = new ComponentBarHost(new ComponentRegistry(new HashSet<string>()),
            new ComponentHealth(), () => new BarGeometry(1));
        var clock = new ClockWidget();
        host.RegisterLocal(TaskbarComponentTypes.Clock, _ => clock);
        host.RegisterLocal(TaskbarComponentTypes.Stack, _ => throw new IOException("missing"));
        host.ApplyLocal([
            new("broken", TaskbarComponentTypes.Stack, new(), true),
            new("foreign", "other.unknown", new(), true),
            new("live", TaskbarComponentTypes.Clock, new(), true)
        ], false);
        Assert.True(host.Slots[0].IsInert);
        Assert.Same(clock, host.Slots[1].Content);
        Assert.Equal(2, host.Slots.Count);
    }
}
