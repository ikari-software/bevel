using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>The two halves of the region through the real production call: native controls keep their
/// identity, stacks come from the component contract, and list order holds across both.</summary>
[Collection("TaskbarTheme")]
public class ComponentRegionFilterTests
{
    [AvaloniaTheory]
    [InlineData(ThemeIds.Industrial1999)]
    [InlineData(ThemeIds.Blue2001)]
    [InlineData(ThemeIds.Flat)]
    [InlineData(ThemeIds.Pastel)]
    public async Task Clock_is_native_and_the_stack_is_a_component_across_live_edits(string theme)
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
            var layout = Assert.IsType<TaskbarLayoutHost>(view.LayoutHost);
            var components = Assert.IsType<ComponentBarHost>(view.ComponentHost);
            Assert.Equal([TaskbarComponentTypes.Stack, TaskbarComponentTypes.Clock, TaskbarComponentTypes.ShowDesktop],
                layout.Slots.Select(s => s.TypeId));
            var mount = Assert.IsType<ContentControl>(layout.Slots[0].Content);
            Assert.True(await Pump(() => mount.Content is not null), "the component never reached its mount");
            var slot = Assert.Single(components.Slots);
            Assert.False(slot.IsInert);
            Assert.Same(slot.Content, mount.Content);
            Assert.Same(view.ClockControl, layout.Slots[1].Content);
            Assert.Single(view.GetVisualDescendants().OfType<ClockWidget>());

            settings.TaskbarShowClock = false;
            view.ApplyLiveSettings(settings);
            await Pump(() => false, 200);
            Assert.DoesNotContain(layout.Slots, s => s.TypeId == TaskbarComponentTypes.Clock);
            Assert.Same(mount, layout.Slots[0].Content);
            Assert.Same(slot.Content, mount.Content);

            settings.TaskbarShowClock = true;
            TaskbarLayout.SetStacks(settings, []);
            view.ApplyLiveSettings(settings);
            Assert.True(await Pump(() => components.Slots.Count == 0));
            Assert.Same(view.ClockControl, Assert.Single(view.GetVisualDescendants().OfType<ClockWidget>()));
            Assert.Equal(2, layout.Slots.Count);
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
    public async Task A_stack_keeps_its_place_between_native_tools_and_its_popup_follows_the_edge()
    {
        string folder = Directory.CreateTempSubdirectory("bevel-stack-order").FullName;
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var settings = new BevelSettings { TaskbarStacks = [folder] };
        TaskbarLayout.Upgrade(settings);
        Assert.True(ToolbarEditor.Add(settings, TaskbarComponentTypes.WebLink, "https://example.com/"));
        Assert.True(ToolbarEditor.Add(settings, TaskbarComponentTypes.Location));
        var tools = ToolbarEditor.Entries(settings);
        var stackId = tools.Single(t => t.TypeId == TaskbarComponentTypes.Stack).InstanceId;
        ToolbarEditor.Move(settings, stackId, 1);
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow { Content = view };
        try
        {
            view.Initialize(settings);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var expected = ToolbarEditor.Entries(settings).Select(t => t.InstanceId).ToArray();
            Assert.Equal(1, Array.IndexOf(expected, stackId));
            var mount = Assert.IsType<ContentControl>(view.LayoutHost!.Tools.Children[1]);
            Assert.True(await Pump(() => mount.Content is not null));
            Assert.Equal(PlacementMode.Top, Anchor(mount).Placement);
            var menu = Assert.IsType<MenuFlyout>(mount.ContextFlyout);
            Assert.Equal("_Browse folders and files", Assert.IsType<MenuItem>(Assert.Single(menu.Items)).Header);

            settings.TaskbarEdge = TaskbarEdge.Left;
            view.ApplyLiveSettings(settings);
            Assert.True(await Pump(() => Anchor(mount).Placement == PlacementMode.Right),
                "the stack still opens for the old edge");
        }
        finally
        {
            window.Close();
            view.Release();
            Directory.Delete(folder, true);
        }
    }

    [AvaloniaFact]
    public void A_bad_renderer_does_not_replace_a_healthy_sibling_or_start_an_unknown_type()
    {
        var host = new TaskbarLayoutHost(new ComponentHealth());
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

    private static Flyout Anchor(ContentControl mount) =>
        mount.GetLogicalDescendants().OfType<Button>().Select(b => b.Flyout).OfType<Flyout>().First();

    private static async Task<bool> Pump(Func<bool> ready, int ms = 10_000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!ready() && DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
        return ready();
    }
}
