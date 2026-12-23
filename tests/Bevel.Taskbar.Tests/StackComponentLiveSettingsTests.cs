using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>Live edits to the stack list (bevel-2ip7), now that a stack is a component: a surviving
/// stack keeps its control, and with it its open flyout and unseen "New items" cue. Also what several
/// bars showing the same stacks must not do to each other.</summary>
[Collection("TaskbarTheme")]
public class StackComponentLiveSettingsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bevel-stack-live").FullName;
    private readonly BevelSettings _settings = TestSettings.NoStacks(new BevelSettings());

    public StackComponentLiveSettingsTests() => TaskbarLayout.Upgrade(_settings);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;

    private static (TaskbarView View, TaskbarWindow Window) Bar(BevelSettings settings, bool show = true)
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var view = new TaskbarView { DataContext = new TaskbarViewModel(model, new StartMenuViewModel(model)) };
        view.Initialize(settings, iconProvider: new Bevel.Pal.Fake.FakeIconProvider(),
            thumbnailProvider: new Bevel.Pal.Fake.FakeThumbnailProvider());
        var window = new TaskbarWindow(null, rows: 1) { Content = view, Width = 900 };
        if (show) { window.Show(); Dispatcher.UIThread.RunJobs(); }
        return (view, window);
    }

    /// <summary>Applies the folders and returns each one's control, in bar order.</summary>
    private async Task<Control[]> Apply(TaskbarView view, params string[] folders)
    {
        TaskbarLayout.SetStacks(_settings, folders);
        view.ApplyLiveSettings(_settings);
        return await Shown(view, folders);
    }

    private async Task<Control[]> Shown(TaskbarView view, string[] folders)
    {
        var ids = folders.Select(f => _settings.TaskbarComponents
            .First(c => c.Settings.GetValueOrDefault("folder") == f).InstanceId).ToArray();
        await ComposedStackRig.PumpAsync(() =>
            view.ComponentHost!.Slots.Select(s => s.InstanceId).SequenceEqual(ids), TimeSpan.FromSeconds(10));
        Assert.Equal(ids, view.ComponentHost!.Slots.Select(s => s.InstanceId));
        Assert.All(view.ComponentHost.Slots, s => Assert.False(s.IsInert));
        var mounted = view.LayoutHost!.Tools.Children.Cast<ContentControl>().Select(m => (Control)m.Content!).ToArray();
        Assert.Equal(view.ComponentHost.Slots.Select(s => s.Content), mounted);
        return mounted;
    }

    [AvaloniaFact]
    public async Task Adding_reordering_and_replacing_stacks_keeps_every_survivor()
    {
        var a = Folder("a"); var b = Folder("b"); var c = Folder("c"); var d = Folder("d");
        var (view, window) = Bar(_settings);
        var one = await Apply(view, a);
        var three = await Apply(view, a, b, c);
        Assert.Same(one[0], three[0]);
        var moved = await Apply(view, c, a, b);
        Assert.Equal([three[2], three[0], three[1]], moved);
        var swapped = await Apply(view, c, d, b);   // a out, d in, in the same update
        Assert.Same(moved[0], swapped[0]);
        Assert.Same(moved[2], swapped[2]);
        Assert.Empty(await Apply(view));
        window.Close();
    }

    [AvaloniaFact]
    public async Task An_unrelated_setting_leaves_the_stacks_alone()
    {
        var (view, window) = Bar(_settings);
        var a = Folder("a");
        var before = await Apply(view, a);
        _settings.TaskbarStartLabel = "Go";
        view.ApplyLiveSettings(_settings);
        await ComposedStackRig.PumpAsync(() => false, TimeSpan.FromMilliseconds(300));
        Assert.Equal(before, await Shown(view, [a]));
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_stacks_change_that_arrives_before_the_bar_loads_is_applied_on_load()
    {
        var a = Folder("a"); var b = Folder("b");
        var (view, window) = Bar(_settings, show: false);
        var next = _settings.Clone();
        TaskbarLayout.SetStacks(next, [a, b]);
        view.ApplyLiveSettings(next);
        Assert.Null(view.ComponentHost);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        await ComposedStackRig.PumpAsync(() => view.ComponentHost!.Slots.Count == 2, TimeSpan.FromSeconds(10));
        Assert.Equal(2, view.ComponentHost!.Slots.Count);
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_stack_removed_and_re_added_comes_back_fresh()
    {
        var (view, window) = Bar(_settings);
        var a = Folder("a");
        var first = await Apply(view, a);
        await Apply(view);
        var second = await Apply(view, a);
        Assert.NotSame(first[0], second[0]);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Two_bars_paint_the_same_stack_through_separate_regions()
    {
        var a = Folder("a");
        for (var i = 0; i < 8; i++)
            File.WriteAllText(Path.Combine(a, $"photo-{i}.png"), "x");
        TaskbarLayout.SetStacks(_settings, [a]);
        var id = _settings.TaskbarComponents.Single(c => c.TypeId == TaskbarComponentTypes.Stack).InstanceId;
        var (first, window1) = Bar(_settings);
        await Shown(first, [a]);
        { var n = await ComposedStackRig.PumpForPaintAsync(first.ComponentHost!, id, 2000); Assert.True(n > 2000, $"first bar painted {n} pixels"); }
        var (second, window2) = Bar(_settings.Clone());
        await Shown(second, [a]);
        { var n = await ComposedStackRig.PumpForPaintAsync(second.ComponentHost!, id, 2000); Assert.True(n > 2000, $"second bar painted {n} pixels"); }

        var one = Assert.Single(first.ComponentHost!.Surfaces.AssignmentsOf(id)).RegionPath;
        var two = Assert.Single(second.ComponentHost!.Surfaces.AssignmentsOf(id)).RegionPath;
        Assert.NotEqual(one, two);
        window1.Close(); window2.Close();
    }

    [AvaloniaFact]
    public async Task A_bar_opened_later_does_not_sweep_an_earlier_bars_regions()
    {
        var regions = Folder("regions");
        ComponentBarHost Host() => new(new ComponentRegistry(new HashSet<string>()),
            new ComponentHealth(), () => new BarGeometry(1), regionDirectory: regions);
        var orphan = Path.Combine(regions, "surface-b1-old-previews-8x8.sfb");
        File.WriteAllText(orphan, "x");
        await using var first = Host();
        await first.ApplyAsync([], default);
        Assert.False(File.Exists(orphan));
        var live = Path.Combine(regions, "surface-b1-live-previews-8x8.sfb");
        File.WriteAllText(live, "x");
        await using var second = Host();
        await second.ApplyAsync([], default);
        Assert.True(File.Exists(live), "the second bar deleted a region the first may have mapped");
    }
}
