using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Taskbar.Tests;

[Collection("TaskbarTheme")]
public sealed class TaskbarDisplayTests
{
    private static readonly TaskbarDisplay Left = new(new(-2000, -180, 2000, 1440),
        new(-2000, -130, 2000, 1390), 2);
    private static readonly TaskbarDisplay Primary = new(new(0, 0, 1920, 1080), new(0, 25, 1920, 1055), 1);

    [Theory]
    [InlineData(TaskbarEdge.Bottom, -2000, 1200, 2000, 60)]
    [InlineData(TaskbarEdge.Top, -2000, -130, 2000, 60)]
    [InlineData(TaskbarEdge.Left, -2000, -130, 60, 1390)]
    [InlineData(TaskbarEdge.Right, -60, -130, 60, 1390)]
    public void All_edges_use_their_own_scale_origin_and_usable_extent(TaskbarEdge edge, int x, int y, int w, int h)
    {
        var p = TaskbarPlacement.Compute(Left, edge, 30, false, false);
        Assert.Equal(new PixelRect(x, y, w, h), p.Frame);
        Assert.Equal(new PalRect(x / 2, y / 2, w / 2, h / 2), p.Band);
        Assert.Equal(p.Zoom.Width * p.Zoom.Height,
            p.Available.Width * p.Available.Height + p.Band.Width * p.Band.Height);
        Assert.Equal(p.Zoom, TaskbarPlacement.Compute(Left, edge, 30, true, false).Available);
        var win = TaskbarPlacement.Compute(Left, edge, 30, false, true);
        Assert.Equal(new PalRect(-2000, -180, 2000, 1440), win.Zoom);
        Assert.Equal(60, TaskbarPlacement.Vertical(edge) ? win.Band.Width : win.Band.Height);
    }

    [Theory]
    [InlineData(TaskbarEdge.Top)]
    [InlineData(TaskbarEdge.Bottom)]
    [InlineData(TaskbarEdge.Left)]
    [InlineData(TaskbarEdge.Right)]
    public void Resizing_starts_at_the_native_working_edge_and_keeps_the_existing_row_on_press(TaskbarEdge edge)
    {
        var screen = new TaskbarDisplay(new(-1920, -180, 1920, 1440), new(-1830, -110, 1720, 1200), 1.5);
        var side = TaskbarPlacement.Vertical(edge);
        int first = side ? 88 : 30, step = side ? 40 : 28;
        var placement = TaskbarPlacement.Compute(screen, edge, first, false, physical: true, useWorkingArea: true);
        var frame = placement.Frame;
        PixelPoint At(int pixels) => edge switch
        {
            TaskbarEdge.Top => new(frame.X, frame.Bottom + pixels),
            TaskbarEdge.Left => new(frame.Right + pixels, frame.Y),
            TaskbarEdge.Right => new(frame.X - pixels, frame.Y),
            _ => new(frame.X, frame.Y - pixels)
        };
        Assert.Equal(1, placement.RowsAt(At(0), edge, screen.Scale, first, step));
        Assert.Equal(2, placement.RowsAt(At((int)(step * screen.Scale)), edge, screen.Scale, first, step));
    }

    [AvaloniaFact]
    public void A_portrait_side_bar_clamps_width_even_when_height_allows_eight_rows()
    {
        var display = new TaskbarDisplay(new(-900, 0, 900, 2400), new(-900, 0, 900, 2400), 2);
        var bar = new TaskbarWindow(rows: 8, secondary: display);
        try
        {
            bar.SetPlacement(TaskbarEdge.Right, false);
            Assert.Equal(3, bar.MaxRows);
            Assert.Equal(3, bar.Rows);
            Assert.InRange(bar.ThicknessDip, 1, 180);
            bar.SetPlacement(TaskbarEdge.Bottom, false);
            Assert.Equal(8, bar.MaxRows);
        }
        finally { bar.Close(); }
    }

    [Fact]
    public void Preset_undo_keeps_edits_made_after_preview_and_preserves_every_pin_and_folder()
    {
        var s = new BevelSettings
        {
            TaskbarRows = 2, TaskbarEdge = TaskbarEdge.Top, TaskbarAutoHide = true,
            TaskbarDisplayMode = TaskbarDisplayMode.Local, TaskbarPinnedApps = ["com.editor"],
            TaskbarStacks = ["/example"], TaskbarQuiet = true
        };
        var before = TaskbarArrangement.Read(s);
        var dock = TaskbarArrangement.Choices.Single(p => p.Name == "Dock").Layout;
        dock.Write(s);
        Assert.True(s.TaskbarAnchorPins);
        Assert.Equal(TaskbarButtonLabels.IconOnly, s.TaskbarButtonLabels);
        Assert.Equal(TaskbarAlignment.Center, s.TaskbarAlignment);
        s.TaskbarEdge = TaskbarEdge.Right;
        before.Write(s, dock);
        Assert.Equal(before with { Edge = TaskbarEdge.Right }, TaskbarArrangement.Read(s));
        Assert.Equal("com.editor", Assert.Single(s.TaskbarPinnedApps));
        Assert.Equal("/example", Assert.Single(s.TaskbarStacks));
        Assert.True(s.TaskbarQuiet);
        s.TaskbarLocked = true;
        dock.Write(s);
        Assert.Equal(TaskbarEdge.Right, s.TaskbarEdge);
    }

    [Fact]
    public void Explorer_keeps_its_insets_on_every_edge_and_bevel_uses_remaining_pixels()
    {
        var display = new TaskbarDisplay(new(-1000, -180, 1000, 1440), new(-942, -162, 900, 1360), 2);
        foreach (var edge in Enum.GetValues<TaskbarEdge>())
        {
            var bar = TaskbarPlacement.Compute(display, edge, 30, false, true, useWorkingArea: true);
            Assert.Equal(display.ToWindowSpace(display.Work, true), bar.Zoom);
            Assert.Equal(bar.Frame, display.Work.Intersect(bar.Frame));
            Assert.Equal(bar.Zoom.Width * bar.Zoom.Height,
                bar.Available.Width * bar.Available.Height + bar.Band.Width * bar.Band.Height);
        }
    }

    private static ForeignWindow Item(string id, PalRect rect, bool remote = false) =>
        new(new(id), "Editor " + id, "Editor", false, false, rect, BundleId: "com.editor",
            IsOnOtherSpace: remote, Pid: 42);

    [AvaloniaFact]
    public void Ownership_tracks_cross_display_moves_space_changes_and_unplug_without_losing_windows()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var primary = new TaskbarViewModel(model, new StartMenuViewModel(model));
        using var local = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var monitors = new[] { Primary.ToWindowSpace(Primary.Bounds, false), Left.ToWindowSpace(Left.Bounds, false) };
        primary.OnDisplay(monitors, 0, TaskbarDisplayMode.Local);
        local.OnDisplay(monitors, 1, TaskbarDisplayMode.Local);
        var w = new TaskItemViewModel(Item("w", new(-320, 100, 440, 350)), new StubWindowManager());
        model.Windows.Add(w);
        Assert.Same(w, Assert.Single(local.Items));
        Assert.Empty(primary.Items);
        w.Update(Item("w", new(-150, 100, 440, 350)));
        Assert.Same(w, Assert.Single(primary.Items));
        Assert.Empty(local.Items);
        w.Update(Item("w", new(-400, 100, 440, 350), remote: true));
        local.SetShowOtherSpaces(false);
        Assert.Empty(local.Items);
        primary.OnDisplay(monitors, 0, TaskbarDisplayMode.PrimaryAndLocal);
        Assert.Same(w, Assert.Single(primary.Items));
        primary.OnDisplay([monitors[0]], 0, TaskbarDisplayMode.Local);
        local.Dispose();
        w.Update(Item("w", default));
        Assert.Same(w, Assert.Single(primary.Items));
        Assert.Empty(local.Items);
    }

    [AvaloniaFact]
    public void Independent_bars_can_change_edge_density_and_visibility_on_the_same_window()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var first = new TaskbarViewModel(model, new StartMenuViewModel(model));
        using var second = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var item = new TaskItemViewModel(Item("w", new(30, 50, 440, 350)), new StubWindowManager())
            { Width = 152, Opacity = 1 };
        model.Windows.Add(item);
        var primary = new TaskbarView { DataContext = first };
        var side = new TaskbarView { DataContext = second };
        primary.Initialize(TestSettings.NoStacks(new BevelSettings { TaskbarButtonWidth = 152 }));
        var settings = TestSettings.NoStacks(new BevelSettings
        {
            TaskbarButtonSize = TaskbarButtonSize.Big, TaskbarEdge = TaskbarEdge.Left,
            TaskbarAutoHide = true, TaskbarAlignment = TaskbarAlignment.Center
        });
        side.Initialize(settings);
        var bar = new TaskbarWindow() { Content = primary };
        var extra = new TaskbarWindow(secondary: Left) { Content = side };
        bar.Show();
        extra.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            using var otherFrame = bar.CaptureRenderedFrame();
            using var frame = extra.CaptureRenderedFrame();
            Dispatcher.UIThread.RunJobs();
            var wide = Assert.Single(primary.GetVisualDescendants().OfType<TaskButton>());
            var narrow = Assert.Single(side.GetVisualDescendants().OfType<TaskButton>());
            Assert.Same(wide.DataContext, narrow.DataContext);
            Assert.True(wide.ShowLabel);
            Assert.False(narrow.ShowLabel);
            Assert.Equal(40, narrow.Height);
            Assert.Equal(24, wide.Height);
            Assert.True(wide.Width > narrow.Width, $"primary {wide.Width}, side {narrow.Width}, strip widths {primary.WindowButtonAreaControl.Bounds} {side.WindowButtonAreaControl.Bounds}");
            Assert.Equal(PlacementMode.Right, side.PopupDirection);
            Assert.True(extra.Height > extra.Width);
            Assert.Null(extra.Reservation());
            side.BeginKeyboard();
            side.ConcealIfIdle();
            Assert.False(extra.IsConcealed);
            side.EndKeyboard();
            extra.SetConcealed(true);
            Assert.Equal(3, extra.Width);
            side.Reveal();
            Assert.Equal(extra.ThicknessDip, extra.Width);
            settings.TaskbarAutoHide = false;
            settings.TaskbarEdge = TaskbarEdge.Top;
            side.ApplyLiveSettings(settings);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(PlacementMode.Bottom, side.PopupDirection);
            Assert.True(extra.Width > extra.Height);
            Assert.Equal(TaskbarEdge.Top, extra.Reservation()!.Value.Edge);
            Assert.True(wide.ShowLabel);
            Assert.Equal(24, wide.Height);
        }
        finally { extra.Close(); bar.Close(); }
    }

    private sealed class Positioner : Bevel.TestSupport.TestWindowManager
    {
        public readonly Dictionary<ForeignWindowId, TaskItemViewModel> Live = new();
        public ForeignWindowId? Fail, Ignore, Hang;
        public bool RepositionBeforeHang;
        public Positioner() => Capabilities = RepositionCapable;
        public override Task RepositionAsync(ForeignWindowId id, PalRect bounds, PalRect? expected = null,
            CancellationToken ct = default)
        {
            if (id == Fail) throw new InvalidOperationException("Unsupported");
            if (id != Ignore && (id != Hang || RepositionBeforeHang))
            {
                var item = Live[id];
                Assert.Equal(item.Bounds, expected);
                item.Update(Item(id.Value, bounds));
            }
            return id == Hang ? Task.Delay(Timeout.Infinite, ct) : base.RepositionAsync(id, bounds, expected, ct);
        }
    }

    [AvaloniaFact]
    public async Task Undo_and_redo_require_observed_frames_and_original_owners()
    {
        var manager = new Positioner();
        using var model = new ShellModel(manager, null, null, usage: TestUsage.Scratch());
        using var view = new TaskbarViewModel(model, new StartMenuViewModel(model));
        view.WorkArea = () => new(10, 35, 1200, 800);
        view.Layouts.ObservationLimit = TimeSpan.Zero;
        var origin = new PalRect(40, 80, 460, 340);
        var all = Enumerable.Range(1, 7).Select(i =>
            new TaskItemViewModel(Item(i.ToString(), origin), manager)).ToArray();
        foreach (var item in all)
        {
            model.Windows.Add(item);
            manager.Live[item.Id] = item;
        }
        manager.Fail = all[4].Id;
        manager.Ignore = all[5].Id;
        await view.Layouts.ApplyAsync(all.Take(6), WindowArranger.Grid);
        Assert.True(view.Layouts.CanReverse);
        Assert.Equal("4 moved, 2 skipped", view.Layouts.Status);
        Assert.DoesNotContain(manager.Repositions, entry => entry.Id == all[6].Id);
        var firstFrame = all[0].Bounds;
        all[1].Update(Item("2", new(100, 120, 400, 320))); // user resized
        all[2].Update(Item("3", all[2].Bounds) with { Pid = 600 }); // recycled
        model.Windows.Remove(all[3]); // gone
        manager.Repositions.Clear();
        await view.Layouts.ReverseAsync();
        var undo = Assert.Single(manager.Repositions);
        Assert.Equal(all[0].Id, undo.Id);
        Assert.Equal(origin, undo.Bounds);
        Assert.Equal(firstFrame, undo.Expected);
        Assert.Equal("Redo arrangement", view.Layouts.ReverseLabel);
        await view.Layouts.ReverseAsync();
        Assert.Equal(firstFrame, all[0].Bounds);
        view.WorkArea = () => new(0, 0, 900, 600);
        Assert.False(view.Layouts.CanReverse);
        await view.Layouts.ReverseAsync();
        Assert.Equal(2, manager.Repositions.Count);
        view.Layouts.Invalidate();
        Assert.False(view.Layouts.CanReverse);
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Partial_arrangement_is_reversible_after_a_deadline_but_not_after_invalidation(
        bool invalidate, bool appliedBeforeReply)
    {
        var manager = new Positioner();
        using var model = new ShellModel(manager, null, null, usage: TestUsage.Scratch());
        using var view = new TaskbarViewModel(model, new StartMenuViewModel(model));
        view.WorkArea = () => new(10, 35, 1200, 800);
        view.Layouts.BatchLimit = TimeSpan.FromMilliseconds(500);
        var origin = new PalRect(40, 80, 460, 340);
        var first = new TaskItemViewModel(Item("first", origin), manager);
        var slow = new TaskItemViewModel(Item("slow", origin), manager);
        foreach (var item in new[] { first, slow })
        {
            model.Windows.Add(item);
            manager.Live[item.Id] = item;
        }
        manager.Hang = slow.Id;
        manager.RepositionBeforeHang = appliedBeforeReply;
        var arrange = view.Layouts.ApplyAsync([first, slow], WindowArranger.Grid);
        Assert.NotEqual(origin, first.Bounds);
        if (invalidate) view.Layouts.Invalidate();
        await arrange;

        Assert.Equal(!invalidate, view.Layouts.CanReverse);
        Assert.Equal(invalidate ? "" : appliedBeforeReply ? "2 moved, 0 skipped" : "1 moved, 1 skipped",
            view.Layouts.Status);
        if (!invalidate)
        {
            manager.Hang = null;
            await view.Layouts.ReverseAsync();
            Assert.Equal(origin, first.Bounds);
            Assert.Equal("Redo arrangement", view.Layouts.ReverseLabel);
        }
        Assert.Equal(origin, slow.Bounds);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Partial_undo_finishes_other_windows_when_a_target_times_out(bool stallsAgain)
    {
        var manager = new Positioner();
        using var model = new ShellModel(manager, null, null, usage: TestUsage.Scratch());
        using var view = new TaskbarViewModel(model, new StartMenuViewModel(model));
        view.WorkArea = () => new(10, 35, 1200, 800);
        view.Layouts.BatchLimit = TimeSpan.FromMilliseconds(500);
        var origin = new PalRect(40, 80, 460, 340);
        var items = new[] { "first", "slow", "last" }
            .Select(id => new TaskItemViewModel(Item(id, origin), manager)).ToArray();
        foreach (var item in items)
        {
            model.Windows.Add(item);
            manager.Live[item.Id] = item;
        }
        await view.Layouts.ApplyAsync(items, WindowArranger.Grid);
        var arranged = items.Select(item => item.Bounds).ToArray();
        manager.Hang = items[1].Id;
        await view.Layouts.ReverseAsync();

        Assert.Equal(origin, items[0].Bounds);
        Assert.Equal(arranged[1], items[1].Bounds);
        Assert.Equal(arranged[2], items[2].Bounds);
        Assert.True(view.Layouts.CanReverse);
        Assert.Equal("Undo arrangement", view.Layouts.ReverseLabel);

        if (!stallsAgain) manager.Hang = null;
        manager.Repositions.Clear();
        await view.Layouts.ReverseAsync();

        Assert.Equal(origin, items[0].Bounds);
        Assert.Equal(stallsAgain ? arranged[1] : origin, items[1].Bounds);
        Assert.Equal(origin, items[2].Bounds);
        var retried = stallsAgain ? new[] { items[2].Id } : new[] { items[2].Id, items[1].Id };
        Assert.Equal(retried, manager.Repositions.Select(move => move.Id));
        Assert.Equal("Redo arrangement", view.Layouts.ReverseLabel);

        manager.Repositions.Clear();
        await view.Layouts.ReverseAsync();
        Assert.Equal(arranged, items.Select(item => item.Bounds));
        Assert.Equal(stallsAgain ? 2 : 3, manager.Repositions.Count);
    }

    [AvaloniaFact]
    public void Overview_shows_arrangement_only_when_the_window_manager_supports_it()
    {
        var manager = new Positioner();
        using var model = new ShellModel(manager, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        vm.WorkArea = () => new(0, 0, 1200, 800);
        var first = new TaskItemViewModel(Item("w", new(25, 30, 240, 310)), manager);
        model.Windows.Add(first);
        var picker = new WindowPicker();
        var window = new Window { Content = picker };
        window.Show();
        try
        {
            picker.Start(vm, null, () => { }, () => { }, _ => { });
            Dispatcher.UIThread.RunJobs();
            var toggle = Assert.Single(picker.GetVisualDescendants().OfType<CheckBox>());
            var arrange = picker.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "Arrange");
            Assert.False(arrange.IsEnabled);
            toggle.IsChecked = true;
            Assert.True(arrange.IsEnabled);
            vm.WorkArea = null;
            picker.Start(vm, null, () => { }, () => { }, _ => { });
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(picker.GetVisualDescendants().OfType<CheckBox>());
        }
        finally { picker.Stop(); window.Close(); }
    }

    [AvaloniaFact]
    public void Removing_a_display_releases_only_that_projection_and_reconnecting_reuses_the_model()
    {
        string directory = Directory.CreateTempSubdirectory("bevel-displays").FullName;
        using var settings = new SettingsService(directory);
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var bar = new TaskbarWindow { Content = new TaskbarView { DataContext = vm } };
        bar.Show();
        try
        {
            var peers = new List<TaskbarViewModel>();
            using var displays = new TaskbarDisplays(bar, settings, d =>
            {
                var other = new TaskbarViewModel(model, new StartMenuViewModel(model));
                peers.Add(other);
                return new TaskbarWindow(secondary: d) { Content = new TaskbarView { DataContext = other } };
            });
            displays.Reconcile([Primary, Left], TaskbarDisplayMode.All);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, displays.Reservations().Count);
            displays.Reconcile([Primary], TaskbarDisplayMode.Local);
            model.Windows.Add(new TaskItemViewModel(Item("new", default), new StubWindowManager()));
            Assert.Empty(Assert.Single(peers).Items);
            Assert.Single(vm.Items);
            displays.Reconcile([Primary, Left], TaskbarDisplayMode.All);
            Assert.Equal(2, peers.Count);
            Assert.Same(vm.Model, peers[1].Model);
            Assert.Single(peers[1].Items);
        }
        finally { bar.Close(); Directory.Delete(directory, true); }
    }
}
