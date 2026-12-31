using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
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
    public void The_2020_preset_uses_big_icons_and_leaving_it_restores_size_and_a_start_caption()
    {
        static TaskbarArrangement Preset(string name) => TaskbarArrangement.Choices.Single(p => p.Name == name).Layout;
        var s = new BevelSettings { TaskbarStartLabel = "Go", TaskbarClockShowDate = true };
        var before = TaskbarArrangement.Read(s);

        Preset("Classic").Write(s);
        Assert.Equal("Go", s.TaskbarStartLabel);   // the user's own caption survives a captioned preset

        Preset("2020").Write(s);
        Assert.Equal(TaskbarButtonSize.Big, s.TaskbarButtonSize);
        Assert.Equal(TaskbarButtonLabels.IconOnly, s.TaskbarButtonLabels);
        Assert.Equal(TaskbarGroupingMode.Always, s.TaskbarGrouping);
        Assert.Equal(TaskbarAlignment.Center, s.TaskbarAlignment);
        Assert.Equal("", s.TaskbarStartLabel);
        Assert.True(s.TaskbarStartBesideButtons);
        Assert.True(s.TaskbarClockShowDate);

        var written = TaskbarArrangement.Read(s);
        before.Write(s, written);
        Assert.Equal(before, TaskbarArrangement.Read(s));   // undo brings "Go" back

        Preset("2020").Write(s);
        Preset("Classic").Write(s);
        Assert.Equal(TaskbarButtonSize.Normal, s.TaskbarButtonSize);
        Assert.Equal(BevelSettings.DefaultStartLabel, s.TaskbarStartLabel);
        Assert.False(s.TaskbarStartBesideButtons);
    }

    [Theory]
    [InlineData(TaskbarButtonSize.Small, TaskbarButtonSize.Small)]
    [InlineData(TaskbarButtonSize.Large, TaskbarButtonSize.Large)]
    [InlineData(TaskbarButtonSize.Big, TaskbarButtonSize.Normal)]   // the size "2020" sets goes with it
    public void Other_presets_keep_the_chosen_button_size(TaskbarButtonSize chosen, TaskbarButtonSize kept)
    {
        foreach (var (name, _, layout) in TaskbarArrangement.Choices.Where(c => c.Name != "2020"))
        {
            var s = new BevelSettings { TaskbarButtonSize = chosen };
            layout.Write(s);
            Assert.True(kept == s.TaskbarButtonSize, $"{name}: {s.TaskbarButtonSize}");
        }
    }

    [Fact]
    public void Undoing_2020_keeps_a_later_caption_size_and_start_place()
    {
        var s = new BevelSettings { TaskbarStartLabel = "Go" };
        var before = TaskbarArrangement.Read(s);
        TaskbarArrangement.Choices.Single(c => c.Name == "2020").Layout.Write(s);
        var written = TaskbarArrangement.Read(s);

        s.TaskbarStartLabel = "Menu";
        s.TaskbarButtonSize = TaskbarButtonSize.Large;
        s.TaskbarStartBesideButtons = false;
        before.Write(s, written);

        Assert.Equal("Menu", s.TaskbarStartLabel);
        Assert.Equal(TaskbarButtonSize.Large, s.TaskbarButtonSize);
        Assert.False(s.TaskbarStartBesideButtons);
        Assert.Equal(before.Alignment, s.TaskbarAlignment);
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

    [AvaloniaTheory]
    [InlineData(TaskbarEdge.Top, 0, -1)]
    [InlineData(TaskbarEdge.Bottom, 0, 1)]
    [InlineData(TaskbarEdge.Left, -1, 0)]
    [InlineData(TaskbarEdge.Right, 1, 0)]
    public async Task Fullscreen_slide_reveals_from_its_own_edge_and_can_reverse(
        TaskbarEdge edge, int x, int y)
    {
        var bar = new TaskbarWindow(secondary: Primary) { Content = new Border() };
        bar.SetPlacement(edge, autoHide: false);
        bar.Show();
        try
        {
            var presenter = Assert.Single(bar.GetVisualDescendants().OfType<ContentPresenter>(),
                p => p.Name == "PART_ContentPresenter");
            var slide = Assert.IsType<TranslateTransform>(presenter.RenderTransform);
            var hidden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bar.PropertyChanged += (_, e) =>
            {
                if (e.Property == Visual.IsVisibleProperty && !bar.IsVisible) hidden.TrySetResult();
            };

            bar.SetFullscreenSuppressed(true, animate: true);
            Assert.True(bar.IsVisible);
            Assert.False(bar.IsHitTestVisible);
            Assert.Null(bar.Reservation());
            await hidden.Task.WaitAsync(TimeSpan.FromSeconds(5));

            bar.SetFullscreenSuppressed(false, animate: true);
            Assert.True(bar.IsVisible);
            Assert.Equal(x * bar.ThicknessDip, slide.X);
            Assert.Equal(y * bar.ThicknessDip, slide.Y);
            Assert.NotNull(bar.Reservation());

            bar.SetFullscreenSuppressed(true, animate: true);
            Assert.Equal(x * bar.ThicknessDip, slide.X);
            Assert.Equal(y * bar.ThicknessDip, slide.Y);
            bar.SetFullscreenSuppressed(false, animate: false);
            Assert.True(bar.IsVisible);
            Assert.True(bar.IsHitTestVisible);
            Assert.Equal(0, slide.X);
            Assert.Equal(0, slide.Y);
        }
        finally { bar.Close(); }
    }

    [AvaloniaFact]
    public void Fullscreen_hides_only_its_display_and_releases_the_reservation_until_exit()
    {
        var directory = Directory.CreateTempSubdirectory("bevel-fullscreen");
        using var settings = new SettingsService(directory.FullName);
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var primary = new TaskbarWindow { Content = new TaskbarView { DataContext = vm } };
        TaskbarWindow? secondary = null;
        primary.Show();
        try
        {
            using var displays = new TaskbarDisplays(primary, settings, d =>
            {
                var other = new TaskbarViewModel(model, new StartMenuViewModel(model));
                secondary = new TaskbarWindow(secondary: d) { Content = new TaskbarView { DataContext = other } };
                return secondary;
            }) { FullscreenHasOwnSpace = true };
            displays.Reconcile([Primary, Left], TaskbarDisplayMode.All);
            var peer = Assert.IsType<TaskbarWindow>(secondary);
            var full = Left.ToWindowSpace(Left.Bounds, OperatingSystem.IsWindows());
            var usable = Left.ToWindowSpace(Left.Work, OperatingSystem.IsWindows());
            var state = Item("game", full) with { IsFocused = true };
            var game = new TaskItemViewModel(state, new StubWindowManager());
            model.Windows.Add(game);

            displays.UpdateFullscreenVisibility();
            Assert.True(peer.IsVisible);

            settings.Current.TaskbarHideForFullscreen = true;
            displays.UpdateFullscreenVisibility();
            Assert.True(primary.IsVisible);
            Assert.False(peer.IsVisible);
            Assert.Null(peer.Reservation());

            game.Update(state with { Bounds = usable });
            displays.UpdateFullscreenVisibility();
            Assert.True(peer.IsVisible);
            Assert.Equal(full, Assert.NotNull(peer.Reservation()).Display);

            game.Update(state with { IsFullscreen = true, IsOnOtherSpace = true });
            displays.UpdateFullscreenVisibility();
            Assert.True(peer.IsVisible);

            game.Update(state with { IsFullscreen = true });
            game.SetFocused(false);
            displays.UpdateFullscreenVisibility();
            Assert.False(peer.IsVisible);

            settings.Current.TaskbarHideForFullscreen = false;
            displays.UpdateFullscreenVisibility();
            Assert.True(peer.IsVisible);
        }
        finally
        {
            primary.Close();
            directory.Delete(recursive: true);
        }
    }

    /// <summary>On Windows a fullscreen window shares the desktop, so one that lies behind the window
    /// in use must not keep the bar away.</summary>
    [AvaloniaFact]
    public void Without_its_own_space_a_fullscreen_window_needs_focus_like_a_borderless_one()
    {
        using var rig = new FullscreenRig(ownSpace: false);
        var film = rig.Add("film", FullscreenRig.LeftScreen, focused: true, fullscreen: true);
        var note = rig.Add("note", new PalRect(FullscreenRig.LeftScreen.X + 100, FullscreenRig.LeftScreen.Y + 100, 300, 200));
        rig.Update();
        Assert.False(rig.LeftBar.IsVisible);

        rig.Focus(note);
        Assert.True(rig.LeftBar.IsVisible);
        rig.Focus(film);
        Assert.False(rig.LeftBar.IsVisible);
    }

    private sealed class StubConnection : IShellConnectionStatus
    {
        public bool IsConnected { get; private set; } = true;
        public event EventHandler<bool>? ConnectionChanged;
        public void Set(bool connected)
        {
            IsConnected = connected;
            ConnectionChanged?.Invoke(this, connected);
        }
    }

    /// <summary>Two bars, Primary and Left, with the fullscreen option on.</summary>
    private sealed class FullscreenRig : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("bevel-fullscreen").FullName;
        private readonly SettingsService _settings;
        private readonly TaskbarViewModel _vm;
        private readonly TaskbarDisplays _displays;
        public readonly ShellModel Model = new(null, null, null, usage: TestUsage.Scratch());
        public readonly HashSet<int> HiddenApps = [];
        public readonly StubConnection Connection = new();
        public readonly TaskbarWindow PrimaryBar;
        public TaskbarWindow LeftBar { get; private set; } = null!;
        public static PalRect LeftScreen => Left.ToWindowSpace(Left.Bounds, OperatingSystem.IsWindows());
        public static PalRect PrimaryScreen => Primary.ToWindowSpace(Primary.Bounds, OperatingSystem.IsWindows());

        public FullscreenRig(bool ownSpace = true)
        {
            _settings = new SettingsService(_directory);
            _settings.Current.TaskbarHideForFullscreen = true;
            _vm = new TaskbarViewModel(Model, new StartMenuViewModel(Model), Connection);
            PrimaryBar = new TaskbarWindow { Content = new TaskbarView { DataContext = _vm } };
            PrimaryBar.Show();
            _displays = new TaskbarDisplays(PrimaryBar, _settings, d => LeftBar = new TaskbarWindow(secondary: d)
            {
                Content = new TaskbarView { DataContext = new TaskbarViewModel(Model, new StartMenuViewModel(Model)) }
            }) { IsAppHidden = HiddenApps.Contains, FullscreenHasOwnSpace = ownSpace };
            _displays.Reconcile([Primary, Left], TaskbarDisplayMode.All);
        }

        public TaskItemViewModel Add(string id, PalRect bounds, bool focused = false, bool fullscreen = false,
            bool minimized = false, bool presence = false, int pid = 1)
        {
            var item = new TaskItemViewModel(Item(id, bounds) with
            {
                IsFocused = focused, IsFullscreen = fullscreen, IsMinimized = minimized,
                IsAppPresence = presence, Pid = pid
            }, new StubWindowManager());
            Model.Windows.Add(item);
            return item;
        }

        public void Focus(TaskItemViewModel? item)
        {
            foreach (var window in Model.Windows) window.SetFocused(window == item);
            Update();
        }

        public void Update() => _displays.UpdateFullscreenVisibility();

        public void Connect(bool connected)
        {
            Connection.Set(connected);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(!connected, _vm.IsDisconnected);
            Update();
        }

        public void MoveWorkArea()
        {
            var left = Left with { Work = Left.Bounds };
            _displays.Reconcile([Primary, left], TaskbarDisplayMode.All);
            Update();
        }

        public void Dispose()
        {
            _displays.Dispose();
            PrimaryBar.Close();
            _vm.Dispose();
            Model.Dispose();
            _settings.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(0, 1, 0, true)]        // the whole display
    [InlineData(0, 1, 38, true)]       // below a notch or a pinned menu bar
    [InlineData(0, 0.5, 0, true)]      // Split View, left tile
    [InlineData(0.5, 0.5, 38, true)]   // Split View, right tile below a notch
    [InlineData(0.2, 0.3, 500, false)] // a small window that belongs to every Space
    public void Native_fullscreen_hides_the_bar_without_covering_the_whole_display(
        double left, double width, int top, bool hides)
    {
        using var rig = new FullscreenRig();
        var screen = FullscreenRig.LeftScreen;
        rig.Add("app", new PalRect(screen.X + (int)(screen.Width * left), screen.Y + top,
            (int)(screen.Width * width), screen.Height - top), fullscreen: true);
        rig.Update();
        Assert.Equal(!hides, rig.LeftBar.IsVisible);
        Assert.True(rig.PrimaryBar.IsVisible);
        Assert.NotNull(rig.PrimaryBar.Reservation());
    }

    [AvaloniaTheory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void A_display_sized_window_needs_focus_and_a_visible_frame_to_hide_the_bar(
        bool focused, bool minimized, bool presence)
    {
        using var rig = new FullscreenRig();
        rig.Add("app", FullscreenRig.LeftScreen, focused: focused, minimized: minimized, presence: presence);
        rig.Update();
        Assert.True(rig.LeftBar.IsVisible);
    }

    [AvaloniaFact]
    public void Borderless_game_keeps_its_bar_hidden_while_another_display_has_focus()
    {
        using var rig = new FullscreenRig();
        var game = rig.Add("game", FullscreenRig.LeftScreen);
        var chat = rig.Add("chat", new PalRect(100, 100, 400, 300), pid: 2);
        var screen = FullscreenRig.LeftScreen;
        var beside = rig.Add("beside", new PalRect(screen.X + 50, screen.Y + 50, 200, 200), pid: 3);

        rig.Focus(chat);
        Assert.True(rig.LeftBar.IsVisible);   // never focused, so it has not claimed the display
        rig.Focus(game);
        Assert.False(rig.LeftBar.IsVisible);
        rig.Focus(chat);
        Assert.False(rig.LeftBar.IsVisible);
        rig.Focus(null);
        Assert.False(rig.LeftBar.IsVisible);
        Assert.True(rig.PrimaryBar.IsVisible);

        rig.Focus(beside);                    // Alt+Tab on the game's own display
        Assert.True(rig.LeftBar.IsVisible);
        rig.Focus(chat);
        Assert.True(rig.LeftBar.IsVisible);   // the claim ended

        rig.Focus(game);
        rig.Focus(chat);
        rig.Model.Windows.Remove(game);
        rig.Update();
        Assert.True(rig.LeftBar.IsVisible);
    }

    [AvaloniaFact]
    public void Hiding_the_game_app_brings_the_bar_back_even_while_it_is_still_marked_focused()
    {
        using var rig = new FullscreenRig();
        rig.Focus(rig.Add("game", FullscreenRig.LeftScreen, pid: 7));
        Assert.False(rig.LeftBar.IsVisible);
        rig.HiddenApps.Add(7);
        rig.Update();
        Assert.True(rig.LeftBar.IsVisible);
        rig.HiddenApps.Clear();
        rig.Update();
        Assert.False(rig.LeftBar.IsVisible);
    }

    [AvaloniaFact]
    public void Losing_the_core_shows_the_bar_and_reconnecting_hides_it_again()
    {
        using var rig = new FullscreenRig();
        var game = rig.Add("game", FullscreenRig.LeftScreen);
        var chat = rig.Add("chat", new PalRect(100, 100, 400, 300), pid: 2);
        rig.Focus(game);
        rig.Focus(chat);
        Assert.False(rig.LeftBar.IsVisible);

        rig.Connect(false);
        Assert.True(rig.LeftBar.IsVisible);
        rig.Connect(true);                    // focus is still on the other display
        Assert.False(rig.LeftBar.IsVisible);
    }

    [AvaloniaFact]
    public void A_changed_work_area_keeps_the_claim_of_an_unfocused_game()
    {
        using var rig = new FullscreenRig();
        var game = rig.Add("game", FullscreenRig.LeftScreen);
        rig.Focus(game);
        rig.Focus(null);
        Assert.False(rig.LeftBar.IsVisible);
        rig.MoveWorkArea();
        Assert.False(rig.LeftBar.IsVisible);
    }

    [AvaloniaFact]
    public void A_closing_game_brings_the_bar_back()
    {
        using var rig = new FullscreenRig();
        var game = rig.Add("game", FullscreenRig.LeftScreen);
        rig.Focus(game);
        Assert.False(rig.LeftBar.IsVisible);
        game.IsClosing = true;
        rig.Update();
        Assert.True(rig.LeftBar.IsVisible);
    }

    [AvaloniaFact]
    public async Task The_watch_hides_and_shows_the_bar_without_being_asked()
    {
        using var rig = new FullscreenRig();
        var game = rig.Add("game", FullscreenRig.LeftScreen, focused: true);
        await WaitForVisibility(rig.LeftBar, false);
        rig.Model.Windows.Remove(game);
        await WaitForVisibility(rig.LeftBar, true);
    }

    private static async Task WaitForVisibility(TaskbarWindow bar, bool visible)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Visual.IsVisibleProperty && bar.IsVisible == visible) changed.TrySetResult();
        }
        Assert.NotEqual(visible, bar.IsVisible);
        bar.PropertyChanged += OnChanged;
        try { await changed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { bar.PropertyChanged -= OnChanged; }
    }

    [AvaloniaFact]
    public async Task Changing_the_setting_starts_and_stops_the_fullscreen_watch()
    {
        var directory = Directory.CreateTempSubdirectory("bevel-fullscreen");
        using var settings = new SettingsService(directory.FullName);
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var bar = new TaskbarWindow { Content = new TaskbarView { DataContext = vm } };
        bar.Show();
        try
        {
            var displays = new TaskbarDisplays(bar, settings, _ => throw new InvalidOperationException());
            var screen = TaskbarDisplay.FromScreen(bar.Screens.Primary ?? bar.Screens.All[0]);
            model.Windows.Add(new TaskItemViewModel(Item("game",
                screen.ToWindowSpace(screen.Bounds, OperatingSystem.IsWindows())) with { IsFocused = true },
                new StubWindowManager()));
            Assert.False(displays.WatchesFullscreen);

            // A snapshot from the settings owner.
            using var owner = new SettingsService(directory.FullName);
            await owner.UpdateAsync(s => s.TaskbarHideForFullscreen = true);
            Assert.True(await settings.ReloadIfChangedAsync());
            Dispatcher.UIThread.RunJobs();
            Assert.True(displays.WatchesFullscreen);
            Assert.False(bar.IsVisible);

            // A live change from Taskbar Properties.
            var view = Assert.IsType<TaskbarView>(bar.Content);
            settings.Current.TaskbarHideForFullscreen = false;
            view.BroadcastSettings!(settings.Current);
            Assert.False(displays.WatchesFullscreen);
            Assert.True(bar.IsVisible);

            settings.Current.TaskbarHideForFullscreen = true;
            view.BroadcastSettings!(settings.Current);
            Assert.True(displays.WatchesFullscreen);
            displays.Dispose();
            Assert.False(displays.WatchesFullscreen);
        }
        finally
        {
            bar.Close();
            settings.Dispose();   // Windows cannot delete the folder while the database is open
            directory.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public void Reversing_a_slide_part_way_continues_from_the_current_offset()
    {
        var bar = new TaskbarWindow(secondary: Primary) { Content = new Border() };
        bar.SetPlacement(TaskbarEdge.Bottom, autoHide: false);
        bar.Show();
        try
        {
            var slide = Assert.IsType<TranslateTransform>(Assert.Single(
                bar.GetVisualDescendants().OfType<ContentPresenter>(), p => p.Name == "PART_ContentPresenter").RenderTransform);
            bar.SetFullscreenSuppressed(true, animate: true);
            bar.StepFullscreenSlide(0.3);
            var partial = slide.Y;
            Assert.InRange(partial, 1, bar.ThicknessDip - 1);

            bar.SetFullscreenSuppressed(false, animate: true);
            Assert.Equal(partial, slide.Y);
            bar.StepFullscreenSlide(0.3);
            Assert.InRange(slide.Y, 0.01, partial - 0.01);
            bar.StepFullscreenSlide(1);
            Assert.Equal(0, slide.Y);
            Assert.True(bar.IsVisible);
        }
        finally { bar.Close(); }
    }

    [Theory]
    [InlineData(0, 0, 1600, 1000, true)]
    [InlineData(-2, 2, 1602, 998, true)]
    [InlineData(-3, 0, 1603, 1000, false)]
    [InlineData(0, 30, 1600, 970, false)]
    [InlineData(0, 0, 0, 0, false)]
    public void Covering_a_display_allows_two_units_of_rounding(int x, int y, int w, int h, bool covers) =>
        Assert.Equal(covers, TaskbarPlacement.CoversDisplay(new PalRect(x, y, w, h), new PalRect(0, 0, 1600, 1000)));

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
