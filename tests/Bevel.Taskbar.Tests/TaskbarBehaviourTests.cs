using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.App.ShellCore;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Bevel.UI;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>What a user sees when dropping on, hiding, focusing and resizing the bar.</summary>
[Collection("TaskbarTheme")]
public sealed class TaskbarBehaviourTests
{
    private sealed class Rig : IDisposable
    {
        public readonly ShellModel Model;
        public readonly TaskbarViewModel Vm;
        public readonly TaskbarView View;
        public readonly TaskbarWindow Window;

        public Rig(BevelSettings settings, TaskbarDisplay? secondary = null, ISystemTrayHost? tray = null)
        {
            Model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
            Vm = new TaskbarViewModel(Model, new StartMenuViewModel(Model), tray: tray);
            View = new TaskbarView { DataContext = Vm };
            View.Initialize(TestSettings.NoStacks(settings));
            Window = new TaskbarWindow(secondary: secondary) { Content = View };
            Window.Show();
            Dispatcher.UIThread.RunJobs();
        }

        public T Part<T>(string name) where T : Control => View.FindControl<T>(name)!;
        public void Dispose() { Window.Close(); View.Release(); Vm.Dispose(); Model.Dispose(); }
    }

    private static object? Field(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target);
    private static void Invoke(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, args);

    /// <summary>What the platform reports when another app's window becomes the active one.</summary>
    private static void LoseFocus(Window window) =>
        ((Action)typeof(Window).Assembly.GetType("Avalonia.Platform.IWindowBaseImpl")!
            .GetProperty("Deactivated")!.GetValue(window.PlatformImpl)!)();

    [AvaloniaTheory]
    [InlineData("TaskStrip")]
    [InlineData("StartButton")]
    [InlineData("Clock")]
    public void A_drop_that_nothing_on_the_bar_takes_reports_no_effect(string part)
    {
        using var rig = new Rig(new BevelSettings());
        using var data = new DataTransfer();
        data.Add(DataTransferItem.CreateText("x"));
        var target = rig.Part<Control>(part);
        foreach (var type in new[] { DragDrop.DragOverEvent, DragDrop.DropEvent })
        {
            var e = new DragEventArgs(type, data, target, default, KeyModifiers.None)
                { DragEffects = DragDropEffects.Copy | DragDropEffects.Move };
            target.RaiseEvent(e);
            Assert.Equal(DragDropEffects.None, e.DragEffects);
        }
    }

    [AvaloniaFact]
    public void An_auto_hide_bar_stays_while_the_pointer_is_on_the_preview()
    {
        using var rig = new Rig(new BevelSettings { TaskbarAutoHide = true });
        Invoke(rig.View, "OnPreviewPointerEntered", null, null);
        rig.View.ConcealIfIdle();
        Assert.False(rig.Window.IsConcealed);
        Invoke(rig.View, "OnPreviewPointerExited", null, null);
        Assert.True(((DispatcherTimer)Field(rig.View, "_concealTimer")!).IsEnabled);
        rig.View.ConcealIfIdle();
        Assert.True(rig.Window.IsConcealed);
    }

    [AvaloniaFact]
    public void Losing_focus_to_another_app_ends_keyboard_mode()
    {
        using var rig = new Rig(new BevelSettings { TaskbarAutoHide = true });
        rig.View.BeginKeyboard();
        Assert.True(rig.Window.IsKeyFocusAllowed);

        // A flyout of the bar's own took the focus: the session waits for it to close.
        rig.View.EnterMenuScope();
        LoseFocus(rig.Window);
        Dispatcher.UIThread.RunJobs();
        Assert.True(rig.Window.IsKeyFocusAllowed);

        rig.View.ExitMenuScope();
        Dispatcher.UIThread.RunJobs();
        Assert.False(rig.Window.IsKeyFocusAllowed);
        rig.View.ConcealIfIdle();
        Assert.True(rig.Window.IsConcealed);
    }

    [AvaloniaFact]
    public void Clock_and_repair_menus_hold_the_bar_and_take_the_keys()
    {
        using var rig = new Rig(new BevelSettings { TaskbarAutoHide = true });
        var menus = new[] { FlyoutBase.GetAttachedFlyout(rig.Part<Grid>("DisconnectedIndicator")), rig.View.ClockControl.ContextFlyout };
        foreach (var menu in menus.OfType<FlyoutBase>())
        {
            menu.ShowAt(rig.View.ClockControl);
            Dispatcher.UIThread.RunJobs();
            Assert.True(rig.Window.IsKeyFocusAllowed);
            menu.Hide();
            Dispatcher.UIThread.RunJobs();
            Assert.False(rig.Window.IsKeyFocusAllowed);
        }
    }

    [Fact]
    public void Mac_level_follows_the_always_on_top_choice()
    {
        Assert.Equal(23, TaskbarWindow.MacLevel(true));
        Assert.Equal(0, TaskbarWindow.MacLevel(false));
    }

    [Fact]
    public void Animation_effects_off_or_unreadable_means_less_motion()
    {
        Assert.False(WindowsTaskbarNative.AnimationsOff(read: true, on: 1));
        Assert.True(WindowsTaskbarNative.AnimationsOff(read: true, on: 0));
        Assert.True(WindowsTaskbarNative.AnimationsOff(read: false, on: 1));
    }

    [AvaloniaFact]
    public void A_closing_button_does_not_animate_when_motion_is_reduced()
    {
        var before = TaskAttentionPolicy.Shared.ReduceMotion;
        TaskAttentionPolicy.Shared.ReduceMotion = true;
        var button = new TaskButton { Transitions = [new Avalonia.Animation.DoubleTransition
            { Property = Avalonia.Layout.Layoutable.WidthProperty, Duration = TimeSpan.FromSeconds(5) }] };
        var window = new Window { Content = button };
        window.Show();
        try
        {
            button.Present(120, true);
            Assert.Equal(120, button.Width);
            button.Closing = true;
            Assert.Equal(0, button.Width);
            Assert.NotNull(button.Transitions);
        }
        finally { window.Close(); TaskAttentionPolicy.Shared.ReduceMotion = before; }
    }

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 23, 14, 5, 0, TimeSpan.Zero);
        public TimeZoneInfo Zone = TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => Zone;
    }

    [AvaloniaFact]
    public async Task Clock_follows_a_new_time_zone_and_catches_up_after_sleep()
    {
        var time = new FakeTime();
        var clock = new ClockWidget { Time = time };
        var window = new Window { Content = clock };
        window.Show();
        try
        {
            var text = clock.FindControl<TextBlock>("TimeDisplay")!;
            Assert.Equal("14:05", text.Text);

            time.Now = time.Now.AddHours(14);   // the timer stood still
            clock.CatchUp();
            Assert.Equal("04:05", text.Text);

            var cached = TimeZoneInfo.Local;
            time.Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(2), "test", "test");
            await clock.RefreshZoneAsync();
            Assert.Equal("06:05", text.Text);
            Assert.NotSame(cached, TimeZoneInfo.Local);   // .NET really looked again
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void A_side_bar_puts_the_date_under_the_time_and_shows_both_whole()
    {
        using var rig = new Rig(new BevelSettings
        {
            TaskbarEdge = TaskbarEdge.Left, TaskbarClockShowDate = true, TaskbarClockShowSeconds = true,
            TaskbarClock24Hour = false, TaskbarFontSize = 16
        });
        var date = rig.View.ClockControl.FindControl<TextBlock>("DateDisplay")!;
        var time = rig.View.ClockControl.FindControl<TextBlock>("TimeDisplay")!;
        Assert.True(date.IsVisible);
        Assert.DoesNotContain(date.Text!, time.Text);
        foreach (var line in new[] { time, date })
        {
            var left = line.TranslatePoint(default, rig.View)!.Value.X;
            Assert.InRange(left, 0, rig.View.Bounds.Width);
            Assert.InRange(left + line.Bounds.Width, 0, rig.View.Bounds.Width);
            Assert.True(line.TextLayout.Width <= line.Bounds.Width + 1, $"{line.Text}: {line.TextLayout.Width} in {line.Bounds.Width}");
        }
    }

    [AvaloniaFact]
    public void Font_size_reaches_buttons_clock_and_start_and_the_bar_makes_room()
    {
        var settings = new BevelSettings { TaskbarClockShowDate = true, TaskbarButtonSize = TaskbarButtonSize.Small };
        using var rig = new Rig(settings);
        rig.Model.Windows.Add(new TaskItemViewModel(new ForeignWindow(new("a"), "Alpha", "A", false, false, default),
            new StubWindowManager()));
        Dispatcher.UIThread.RunJobs();
        var button = Assert.Single(rig.View.GetVisualDescendants().OfType<TaskButton>());
        var time = rig.View.ClockControl.FindControl<TextBlock>("TimeDisplay")!;
        var start = rig.Part<TextBlock>("StartLabelText");
        double themed = start.FontSize, height = rig.Window.Height;
        Assert.Equal(11, button.FontSize);
        Assert.Equal(18, button.Height);

        settings.TaskbarFontSize = 16;
        rig.View.ApplyLiveSettings(TestSettings.NoStacks(settings));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(16, button.FontSize);
        Assert.Equal(16, time.FontSize);
        Assert.Equal(themed + 5, start.FontSize);
        Assert.Equal(25, button.Height);
        Assert.Equal(height + 7, rig.Window.Height);

        settings.TaskbarFontSize = 0;
        rig.View.ApplyLiveSettings(TestSettings.NoStacks(settings));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(themed, start.FontSize);
        Assert.Equal(18, button.Height);
        Assert.Equal(height, rig.Window.Height);
    }

    [AvaloniaFact]
    public void A_bar_on_another_display_reads_the_live_work_area_of_its_screen()
    {
        var probe = new Window();
        var screen = probe.Screens.All[0];
        var stale = new TaskbarDisplay(screen.Bounds, new PixelRect(screen.Bounds.X, screen.Bounds.Y, 100, 100), 3);
        var bar = new TaskbarWindow(secondary: stale);
        try { Assert.Equal(TaskbarDisplay.FromScreen(screen), bar.Display); }
        finally { bar.Close(); }
    }

    [Theory]
    [InlineData(1.0, 8, true)]
    [InlineData(2.0, 13, true)]     // the overhang Windows uses at 192 dpi
    [InlineData(2.5, 16, true)]
    [InlineData(1.0, 13, false)]
    public void A_maximized_window_is_recognised_at_every_scale(double scale, int overhang, bool expected)
    {
        var zoom = new PalRect(0, 0, 3840, 2160);
        var window = new PalRect(-overhang, -overhang, 3840 + 2 * overhang, 2160 + 2 * overhang);
        Assert.Equal(expected, WorkAreaMitigator.IsZoomShaped(window, zoom, scale));
    }

    [AvaloniaFact]
    public void Consolidating_the_menu_bar_on_a_side_bar_keeps_one_icon_inline()
    {
        var settings = new BevelSettings { TaskbarEdge = TaskbarEdge.Right, TaskbarTrayOverflowCap = 8 };
        using var rig = new Rig(settings);
        rig.View.ApplyLiveSettings(TestSettings.NoStacks(settings));
        settings.TaskbarConsolidateMenuBar = true;
        rig.View.ApplyLiveSettings(TestSettings.NoStacks(settings));
        Assert.Equal(1, rig.Vm.Tray.VisibleCap);
    }

    [AvaloniaFact]
    public void Underscores_in_window_titles_survive_the_task_menu()
    {
        var item = new TaskItemViewModel(new ForeignWindow(new("a"), "my_report.txt", "My_App", false, false, default),
            new StubWindowManager());
        var menu = TaskButtonMenu.Build(item, null, null)!;
        var rows = ((IEnumerable<object>)menu.ItemsSource!).OfType<MenuItem>().ToArray();
        Assert.DoesNotContain("_", ((string)rows[0].Header!).Replace("__", ""));
        var windows = rows.Single(r => Equals(r.Header, "_Windows"));
        Assert.Equal("my__report.txt", ((MenuItem)windows.Items[0]!).Header);
    }

    [AvaloniaFact]
    public void Entries_that_open_a_system_page_exist_only_where_there_is_one()
    {
        bool known = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        Assert.Equal(known, SystemOpen.For(SystemOpen.Place.TaskManager) is not null);
        Assert.Equal(known, SystemOpen.For(SystemOpen.Place.DateTime) is not null);
        Assert.Equal(known, new ClockWidget().ContextFlyout is not null);
        if (OperatingSystem.IsWindows())
            Assert.Equal("taskmgr.exe", SystemOpen.For(SystemOpen.Place.TaskManager)!.FileName);

        static int Buttons(Action? adjust) => new ClockCalendar(() => new DateTime(2026, 1, 1), adjust)
            .Children.OfType<StackPanel>().Single().Children.Count;
        Assert.Equal(2, Buttons(() => { }));
        Assert.Equal(1, Buttons(null));
    }

    [Fact]
    public void Extra_clocks_name_a_place()
    {
        Assert.Equal("Los Angeles", ClockCalendar.PlaceName(TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles")));
        Assert.Equal("UTC", ClockCalendar.PlaceName(TimeZoneInfo.Utc));
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal("Paris", ClockCalendar.PlaceName(TimeZoneInfo.FindSystemTimeZoneById("Romance Standard Time")));
        var eleven = ClockCalendar.PlaceName(TimeZoneInfo.FindSystemTimeZoneById("UTC-11"));
        Assert.DoesNotContain("+", eleven);
        Assert.NotEmpty(eleven);
    }

    [AvaloniaFact]
    public async Task Opening_a_stack_clears_its_dot_on_every_bar()
    {
        var dir = Directory.CreateTempSubdirectory("bevel-stack-").FullName;
        try
        {
            using var here = new StackViewModel(dir, null, new IconLoader(null));
            using var there = new StackViewModel(dir, null, new IconLoader(null));
            await Settle.UntilAsync(() => here.IsWatching && there.IsWatching, "watchers", TimeSpan.FromSeconds(10));
            File.WriteAllText(Path.Combine(dir, "new.txt"), "x");
            await Settle.UntilAsync(() => { Dispatcher.UIThread.RunJobs(); return here.HasNew && there.HasNew; },
                "both dots", TimeSpan.FromSeconds(10));
            here.MarkSeen();
            Assert.False(here.HasNew);
            Assert.False(there.HasNew);
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class Tray(TrayCapability mode) : TestPlatform, ISystemTrayHost
    {
        Capabilities ISystemTrayHost.Capabilities => new(true, mode, []);
        public override Task<bool> ForwardClickAsync(TrayItemId id, TrayButton button, TrayModifiers modifiers,
            bool park = false, CancellationToken ct = default) =>
            Task.Delay(System.Threading.Timeout.Infinite, ct).ContinueWith(_ => false, TaskScheduler.Default);
    }

    [AvaloniaTheory]
    [InlineData(TrayCapability.Mirrored, true)]
    [InlineData(TrayCapability.Authoritative, false)]
    public void Tray_icon_choices_show_only_where_icons_are_mirrored(TrayCapability mode, bool shown)
    {
        using var rig = new Rig(new BevelSettings(), tray: new Tray(mode));
        using var panel = new QuickSettingsView(rig.Vm);
        Assert.Equal(shown, panel.ShowsTrayIcons);
        var menu = (MenuFlyout)rig.Part<Grid>("RootGrid").ContextFlyout!;
        var item = menu.Items.OfType<MenuItem>().Single(i => i.Name == "MenuQuick");
        Assert.Equal(shown, ((string)item.Header!).Contains("tray icons"));
    }

    [Fact]
    public async Task A_tray_click_the_core_never_answers_fails_quietly()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pal = new Tray(TrayCapability.Mirrored);
        var path = Path.Combine(Path.GetTempPath(), $"bvltray-{Guid.NewGuid():N}"[..14] + ".sock");
        var nonce = RandomNumberGenerator.GetBytes(32);
        var dir = Directory.CreateTempSubdirectory("bevel-tray-").FullName;
        try { await Run(); }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }

        async Task Run()
        {
            await using var server = new ShellCoreServer(pal, pal, pal, new SettingsService(dir), path, nonce);
            await server.StartAsync(limit.Token);
            await using var core = new ShellCoreClient(path, nonce);
            await core.StartSessionAsync(limit.Token);
            core.LiveTimeout = TimeSpan.FromMilliseconds(200);
            var host = new ShellCoreSystemTrayHost(core);
            Assert.False(await host.ForwardClickAsync(new("1:1"), TrayButton.Left, TrayModifiers.None, ct: limit.Token));
            Assert.False(await host.ForwardClickAsync(new("1:1"), TrayButton.Left, TrayModifiers.None, park: true, ct: limit.Token));
        }
    }
}
