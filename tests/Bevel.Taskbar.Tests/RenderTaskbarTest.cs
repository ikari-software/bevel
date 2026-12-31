using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// Dev-only visual render of the taskbar at 2 rows, to eyeball the multi-row layout
/// (bevel-0ml) and the data-bound window-button strip (bevel-d2z): Start button + clock span
/// the full height, window buttons wrap across the rows. Dumps a PNG to the scratchpad; not a
/// pixel assertion.
/// </summary>
[Collection("TaskbarTheme")]   // serialize theme-mutating tests: they share Application.Current (bevel-hd05)
public class RenderTaskbarTest
{
    [AvaloniaFact]
    public void Render_two_row_taskbar_to_png()
    {
        // Bind the view to the same shape the app uses: a TaskbarViewModel over a ShellModel.
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var wm = new TestWindowManager { Capabilities = TestWindowManager.RepositionCapable };

        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows: 2) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // Populate the observable Windows collection; the layout pass sizes the buttons. Width /
        // Opacity are seeded to the visible steady state so the render doesn't catch mid-animation.
        for (var i = 0; i < 6; i++)
        {
            var fw = new ForeignWindow(new ForeignWindowId($"w{i}"), $"Window {i + 1}", "App", false, i == 0, default);
            model.Windows.Add(new TaskItemViewModel(fw, wm) { Width = 150, Opacity = 1 });
        }
        Dispatcher.UIThread.RunJobs();

        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);

        var outPath = Environment.GetEnvironmentVariable("BEVEL_TASKBAR_RENDER_OUT")
                      ?? Path.Combine(Path.GetTempPath(), "bevel-taskbar-2row.png");
        frame!.Save(outPath);
    }

    [AvaloniaFact]
    public void Render_luna_taskbar_to_png()
    {
        try
        {
            Bevel.UI.ThemeService.Apply(ThemeIds.Blue2001);
            var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
            var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
            var wm = new TestWindowManager { Capabilities = TestWindowManager.RepositionCapable };
            var view = new TaskbarView { DataContext = vm };
            var window = new TaskbarWindow(null, rows: 1) { Content = view, Width = 900 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            for (var i = 0; i < 2; i++)
            {
                var fw = new ForeignWindow(new ForeignWindowId($"w{i}"), $"Window {i + 1}", "App", false, i == 0, default);
                model.Windows.Add(new TaskItemViewModel(fw, wm) { Width = 150, Opacity = 1 });
            }
            Dispatcher.UIThread.RunJobs();

            // Pin the clock. This render feeds the landing page's hero, and a live clock would change
            // the shot's bytes every minute — the drift check would then fail on every run.
            foreach (var clock in window.GetVisualDescendants().OfType<ClockWidget>())
                clock.Time = new PinnedClock();
            Dispatcher.UIThread.RunJobs();

            var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            var outPath = Environment.GetEnvironmentVariable("BEVEL_LUNA_TASKBAR_OUT")
                          ?? Path.Combine(Path.GetTempPath(), "bevel-luna-taskbar.png");
            frame!.Save(outPath);

            // Landing-page hero part — see RenderBlue2001StartMenuTest.
            if (Environment.GetEnvironmentVariable("BEVEL_HERO_PARTS") is { } heroParts)
                Bevel.TestSupport.SiteShot.Save(window, Path.Combine(heroParts, "taskbar.png"));
        }
        finally { Bevel.UI.ThemeService.Apply(ThemeIds.Industrial1999); }
    }

    /// <summary>The landing page's "2020" bar: the real preset over five apps, drawn with Bevel's own glyphs.</summary>
    [AvaloniaFact]
    public void Render_2020_taskbar_for_the_site()
    {
        TaskbarWindow? window = null;
        try
        {
            Bevel.UI.ThemeService.Apply(ThemeIds.Blue2001);
            var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
            var view = new TaskbarView { DataContext = new TaskbarViewModel(model, new StartMenuViewModel(model)) };
            window = new TaskbarWindow(null, rows: 1) { Content = view, Width = 900 };
            window.Show();
            IconKey[] icons = [IconKey.Folder(), IconKey.Computer(), IconKey.File("txt"), IconKey.Network(), IconKey.Trash()];
            for (var i = 0; i < icons.Length; i++)
                model.Windows.Add(new TaskItemViewModel(new ForeignWindow(new($"w{i}"), $"Window {i}", $"App {i}", false, i == 0,
                    default, BundleId: $"org.example.app{i}", Pid: i + 1), null!) { IconSource = Draw(icons[i]) });
            var settings = TestSettings.NoStacks(new BevelSettings());
            TaskbarArrangement.Choices.Single(c => c.Name == "2020").Layout.Write(settings);
            view.ApplyLiveSettings(settings);
            Dispatcher.UIThread.RunJobs();   // placing the bar stretches it across the screen
            window.Width = 720;
            foreach (var clock in window.GetVisualDescendants().OfType<ClockWidget>())
                clock.Time = new PinnedClock();   // a live clock would change the shot every minute

            TaskButton[] Buttons() => view.GetVisualDescendants().OfType<TaskButton>().ToArray();
            SiteShot.CaptureSettled(window, f => f.PixelSize.Width == 720 && Buttons().Length == 5 && Buttons().All(b => b.Width == 56),
                what: "the 2020 bar").Dispose();
            Assert.True(view.FindControl<Button>("StartButton")!.TranslatePoint(default, view)!.Value.X > 100);
            if (Environment.GetEnvironmentVariable("BEVEL_2020_TASKBAR_OUT") is { } path)
                SiteShot.Save(window, path);
        }
        finally
        {
            window?.Close();
            Bevel.UI.ThemeService.Apply(ThemeIds.Industrial1999);
            TaskbarTheme.Configure(TaskbarButtonSize.Normal);
        }

        static Bitmap Draw(IconKey key)
        {
            var glyph = Bevel.UI.Glyphs.Icon(64, key);
            glyph.Measure(new Size(64, 64));
            glyph.Arrange(new Rect(0, 0, 64, 64));
            var bitmap = new RenderTargetBitmap(new PixelSize(64, 64));
            bitmap.Render(glyph);
            return bitmap;
        }
    }

    [AvaloniaFact]
    public void Overflow_chevrons_are_flat_vector_arrows_not_classic_buttons()
    {
        // The row-overflow scroll buttons used to be default Classic RepeatButtons with a "▲"/"▼" font
        // glyph — grey and ugly on the themed bar. They must now be flat "chevron"-styled buttons whose
        // content is a vector Path arrow (themed fill via Bevel.Brush.TrayText), so they read cleanly on
        // both the Win2000 grey and the Luna blue.
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows: 2) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        foreach (var name in new[] { "ScrollUpBtn", "ScrollDownBtn" })
        {
            var btn = view.FindControl<RepeatButton>(name);
            Assert.NotNull(btn);
            Assert.Contains("chevron", btn!.Classes);                          // flat styled, not a Classic button
            Assert.IsType<Avalonia.Controls.Shapes.Path>(btn.Content);         // vector arrow, not a font glyph
        }
    }

    /// <summary>
    /// Clicking an unfocused task button optimistically presses it (bevel-c04q) via the shell's
    /// exclusive focus claim — and <see cref="TaskButton"/> itself never self-toggles (bevel-zk4a),
    /// so the pressed face comes only from the <c>IsFocused</c> binding. The stub WM never raises
    /// <c>ForegroundChanged</c>, so the optimistic claim sticks until a real focus event; that is
    /// product behaviour, not a stuck ToggleButton (bevel-yslj).
    /// </summary>
    [AvaloniaFact]
    public void Clicking_an_unfocused_task_button_optimistically_presses_it_exclusively()
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var wm = new TestWindowManager { Capabilities = TestWindowManager.RepositionCapable };

        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // One UNFOCUSED window, wired through the shell claim so exclusivity holds.
        var fw = new ForeignWindow(new ForeignWindowId("w0"), "Window", "App", false, false, default);
        model.Windows.Add(new TaskItemViewModel(fw, wm, claimFocus: model.ClaimFocus) { Width = 150, Opacity = 1 });
        Dispatcher.UIThread.RunJobs();

        var button = view.WindowButtonAreaControl.GetRealizedContainers()
            .Select(c => c as ToggleButton ?? c.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault())
            .FirstOrDefault(b => b is not null);
        Assert.NotNull(button);
        Assert.IsType<TaskButton>(button);
        Assert.False(button!.IsChecked);

        // The real gesture — pointer down + up over the button — runs the ToggleButton click path exactly
        // as the user's click does (the stub window manager never moves focus).
        var tl = button.TranslatePoint(default, window)!.Value;
        var p = new Point(tl.X + button.Bounds.Width / 2, tl.Y + button.Bounds.Height / 2);
        window.MouseDown(p, Avalonia.Input.MouseButton.Left);
        window.MouseUp(p, Avalonia.Input.MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        // Optimistic exclusive press (bevel-c04q): lit via IsFocused binding, not ToggleButton self-check.
        Assert.True(button.IsChecked);
    }

    /// <summary>No-op window manager so TaskItemViewModel's activate command has a target.</summary>
    /// <summary>A clock stopped at 21:47 UTC. The TIME ZONE is pinned too: GetLocalNow() would otherwise
    /// convert through TimeZoneInfo.Local, so the same instant would render as a different time in CI
    /// (UTC) than on a developer's machine, and the shot would look stale to whichever ran second.</summary>
    private sealed class PinnedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 21, 47, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
