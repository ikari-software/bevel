using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// bevel-c54t — the Win10/11 big-icons bar. Before this, <c>Large</c> only grew the chrome: the task
/// button's Image was a hardcoded 16×16 in the template, so a taller bar just meant taller empty
/// buttons. The glyph edge now comes from the <c>Bevel.Metric.TaskbarIconSize</c> token, published from
/// <see cref="TaskbarTheme.TaskIconSize"/>, so the realized Image really is 24 px under Large and 32 px
/// under Big — and it re-sizes LIVE when the tier changes through the settings path, without rebuilding
/// the strip.
///
/// <para>The source PNG is 64×64 (the size the macOS helper renders app icons at), so every tier is a
/// DOWNSCALE with HighQuality interpolation — nothing is an upscaled 16 px bitmap.</para>
/// </summary>
[Collection("TaskbarTheme")]   // mutates the shared TaskbarTheme metrics + Application.Current resources
public class RenderBigIconsTaskbarTest
{
    /// <summary>A 64×64 RGBA app-icon stand-in — the same source size the macOS helper emits, so the
    /// bigger tiers downscale it rather than upscaling a 16px bitmap.</summary>
    private static readonly byte[] AppIcon64 = System.Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAYAAACqaXHeAAACUElEQVR42u3bZU8VcBzFcV6SM2bMmDFjxowZMyYgISEhISEhISEh" +
        "4QUkJCQkJCQk7H4P570crw/uducDLsdH7tx7tt8L+Hz/j/9xcbHFFlv4tsWD2xNAN1d+B1jQGcEVwu9IBHfe8YkQwhc+A4sCm7jC" +
        "8buSwN3J4J4UcG8quO8uuD8NPBC8g+ngoQzwcCZ45B54NAs8lg0ezwFP5IIn74On8sDT+eCZAvBsIXjuAXi+CLwQvIvF4KUS8HIp" +
        "eOUheLUMvFYOXq8Ab1SCNx+Bt6rA29VgfA2YUAsmPgaT6sDk4KXUg6kNYFojmP4EzGgCM5vBrBYwuxXMeQrmtoF57eDf+OJAhIeN" +
        "anxoUY3/M0d8SZcQwBFf2i0EcMSX9QgBHPHlz4UAjviKXiGAI76yTwjgiK/qFwI44qsHhACO+JoXQgBHfO2gEMARXzckBHDE1w8L" +
        "ARzxDSNCAEd840shgCO+aVQI4IhvVgI44lvGhACO+NZxIYAjvm1CCOCIb38lBHDEd0wKARzxnVNCAEd8YFoI4IjvmhECOOK7XwsB" +
        "HPE9s0IAR3zvnBDAEd83LwRwxPcvCAEc8QNvhACO+MFFIYAjfkgJ4IgfXhICOOJHloUAjvjRFSGAI37srRDAET++KgRwxE+sCQEc" +
        "8ZPrQgBH/NSGEMARP/1OCOCIn3kvBHDEz34QAjji5z4KARzx85+EAI74hc9CAEf84hchgCN+SQngiF/+usUArviVb+Dq9wgR3PFr" +
        "P8D1n5tE+Oc/Nv/5wvEbvyK43PChbQkfW2zRt98voG3La2mntgAAAABJRU5ErkJggg==");

    /// <summary>Realized task-button glyph slots in the strip, in logical px.</summary>
    private static double[] IconSlots(TaskbarView view) =>
        view.WindowButtonAreaControl.GetRealizedContainers()
            .SelectMany(c => c.GetVisualDescendants().OfType<Image>())
            .Select(i => i.Width)
            .ToArray();

    private static (TaskbarWindow Window, TaskbarView View, ShellModel Model) BuildBar(int rows = 1)
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows) { Content = view, Width = 900 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        for (var i = 0; i < 5; i++)
        {
            var fw = new ForeignWindow(
                new ForeignWindowId($"w{i}"), $"Window {i + 1}", "App", false, i == 0, default, AppIcon64);
            // ShellModel's own enumeration path decodes ForeignWindow.IconPng off-thread; a hand-built VM
            // gets the same 64px bitmap assigned directly so the render shows a real (downscaled) glyph.
            model.Windows.Add(new TaskItemViewModel(fw, null!)
            {
                Width = 48,
                Opacity = 1,
                IconSource = new Avalonia.Media.Imaging.Bitmap(new MemoryStream(AppIcon64)),
            });
        }
        Dispatcher.UIThread.RunJobs();
        return (window, view, model);
    }

    [AvaloniaFact]
    public void Task_icon_slot_follows_the_button_size_tier()
    {
        try
        {
            TaskbarTheme.Configure(TaskbarButtonSize.Normal);
            var (_, view, _) = BuildBar();
            Assert.All(IconSlots(view), w => Assert.Equal(16, w));

            // Live tier change through the same entry point the 750 ms settings poll uses. No restart,
            // no strip rebuild — the DynamicResource token re-measures the existing Images.
            view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings { TaskbarButtonSize = TaskbarButtonSize.Large }));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(16, TaskbarTheme.TaskIconSize); // live density stays local
            var large = IconSlots(view);
            Assert.NotEmpty(large);
            Assert.All(large, w => Assert.Equal(24, w));

            view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings { TaskbarButtonSize = TaskbarButtonSize.Big }));
            Dispatcher.UIThread.RunJobs();
            var big = IconSlots(view);
            Assert.NotEmpty(big);
            Assert.All(big, w => Assert.Equal(32, w));

            // Clearly larger than Normal — the whole point of the bead: not just taller empty chrome.
            Assert.True(big[0] > 16 * 1.5);

            // Small must still be the classic 16px glyph (no regression at the other end).
            view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings { TaskbarButtonSize = TaskbarButtonSize.Small }));
            Dispatcher.UIThread.RunJobs();
            Assert.All(IconSlots(view), w => Assert.Equal(16, w));
        }
        finally { TaskbarTheme.Configure(TaskbarButtonSize.Normal); }
    }

    /// <summary>The bar height (and therefore the reserved work area) follows the tier through the ONE
    /// authority — <see cref="TaskbarTheme.HeightForRows"/> — for single and multi-row bars alike.</summary>
    [AvaloniaFact]
    public void Big_icons_grow_the_bar_height_for_one_and_two_rows()
    {
        try
        {
            TaskbarTheme.Configure(TaskbarButtonSize.Normal);
            var normal1 = TaskbarTheme.HeightForRows(1);
            var normal2 = TaskbarTheme.HeightForRows(2);

            var (window, view, _) = BuildBar(rows: 2);
            view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings { TaskbarButtonSize = TaskbarButtonSize.Big, TaskbarRows = 2 }));
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.Geometry.HeightForRows(1) > normal1);
            Assert.True(window.Geometry.HeightForRows(2) > normal2);
            // ReapplyMetrics pins the window to the ONE height authority (HeightForRows) and refreshes the
            // work-area band from it — no forked height maths for the big tier.
            Assert.Equal(window.Geometry.Height, window.MinHeight);
            Assert.Equal(window.Geometry.Height, window.MaxHeight);
        }
        finally { TaskbarTheme.Configure(TaskbarButtonSize.Normal); }
    }

    /// <summary>
    /// Visual harvest: the icon-only Win10/11 bar (Big + IconOnly). Dumps a real render to the
    /// scratchpad — the shot `site/index.html` should carry for this mode rather than a hand-drawn one.
    /// </summary>
    [AvaloniaFact]
    public void Render_big_icons_taskbar_to_png()
    {
        try
        {
            TaskbarTheme.Configure(TaskbarButtonSize.Big);
            var (window, view, _) = BuildBar();
            view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings
            {
                TaskbarButtonSize = TaskbarButtonSize.Big,
                TaskbarButtonLabels = TaskbarButtonLabels.IconOnly,
            }));
            Dispatcher.UIThread.RunJobs();

            var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            var outPath = Environment.GetEnvironmentVariable("BEVEL_BIGICONS_TASKBAR_OUT")
                          ?? Path.Combine(Path.GetTempPath(), "bevel-taskbar-big-icons.png");
            frame!.Save(outPath);
        }
        finally { TaskbarTheme.Configure(TaskbarButtonSize.Normal); }
    }

    /// <summary>The whole "2020" preset, as Properties applies it, in every shipped theme.</summary>
    [AvaloniaTheory]
    [InlineData(ThemeIds.Industrial1999)]
    [InlineData(ThemeIds.Blue2001)]
    [InlineData(ThemeIds.Flat)]
    [InlineData(ThemeIds.Pastel)]
    public void The_2020_arrangement_centers_big_unlabelled_icons(string theme)
    {
        string previous = Bevel.UI.ThemeService.Current;
        TaskbarWindow? window = null;
        try
        {
            Bevel.UI.ThemeService.Apply(theme);
            (window, var view, var model) = BuildBar();
            for (var i = 0; i < model.Windows.Count; i++)   // one app each, so grouping leaves five buttons
                model.Windows[i].Update(new ForeignWindow(new($"w{i}"), $"Window {i + 1}", $"App {i}", false, i == 0,
                    default, AppIcon64, BundleId: $"org.example.app{i}", Pid: i + 1));
            var settings = TestSettings.NoStacks(new BevelSettings { TaskbarLocked = false });
            TaskbarArrangement.Choices.Single(c => c.Name == "2020").Layout.Write(settings);
            view.ApplyLiveSettings(settings);
            Dispatcher.UIThread.RunJobs();

            TaskButton[] Buttons() => view.GetVisualDescendants().OfType<TaskButton>().Where(b => b.IsEffectivelyVisible).ToArray();
            var shrinking = Buttons();
            if (!TaskAttentionPolicy.Shared.ReduceMotion)   // the macOS and Windows CI runners ask for reduced motion
                Assert.Contains(shrinking, b => b.Width > 56);   // still animating down from the labelled width
            Assert.Single(shrinking.Select(b => b.TranslatePoint(default, view)!.Value.Y).Distinct());

            using var frame = SiteShot.CaptureSettled(window, _ => Buttons().All(b => b.Width == 56), what: "icon-sized buttons");
            if (Environment.GetEnvironmentVariable("BEVEL_TASKBAR_SHOTS") is { } folder)
            {
                Directory.CreateDirectory(folder);
                frame.Save(Path.Combine(folder, $"{theme}-2020.png"));
            }

            var buttons = Buttons();
            Assert.Equal(5, buttons.Length);
            Assert.All(IconSlots(view), w => Assert.Equal(32, w));
            Assert.DoesNotContain(buttons.SelectMany(b => b.GetVisualDescendants().OfType<TextBlock>()),
                t => t.IsEffectivelyVisible && t.Text?.StartsWith("Window") == true);
            Assert.False(view.FindControl<TextBlock>("StartLabelText")!.IsVisible);
            var start = view.FindControl<Button>("StartButton")!;
            var logo = view.FindControl<ContentControl>("StartLogoHost")!;
            double middle = logo.TranslatePoint(new(logo.Bounds.Width / 2, 0), start)!.Value.X;
            Assert.InRange(middle - start.Bounds.Width / 2, -1, 1);

            // Start and the icons are centered together, between the corner and the tray.
            double At(Visual v, double x = 0) => v.TranslatePoint(new(x, 0), view)!.Value.X;
            var tray = view.FindControl<StackPanel>("TrayArea")!;
            double iconsLeft = buttons.Min(b => At(b)), iconsRight = buttons.Max(b => At(b, b.Bounds.Width));
            Assert.InRange(iconsLeft - At(start, start.Bounds.Width), 0, 8);
            Assert.InRange(At(start) - (At(tray) - iconsRight), -14, 14);
            Assert.Equal(0, view.FindControl<Border>("StartDivider")!.Opacity);

            AssertStartTakesClicks(window, start);
            Assert.Equal("ResizeGrip", (window.InputHitTest(start.TranslatePoint(new(start.Bounds.Width / 2, 1), window)!.Value) as Control)?.Name);

            // The Start menu opens from the button's new place, not from the corner.
            start.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var menu = view.GetLogicalDescendants().Concat(view.GetVisualDescendants().OfType<ILogical>()).OfType<StartMenu>().First().MenuPopupControl;
            Settle.Until(() => menu.IsOpen && menu.Child!.IsEffectivelyVisible && menu.Child.Bounds.Width > 0, "Start menu");
            Assert.InRange(menu.Child!.PointToScreen(default).X - start.PointToScreen(default).X, -200, 200);
            menu.IsOpen = false;

            // With no windows Start waits in the middle; turning the option off returns it to the corner.
            model.Windows.Clear();
            Dispatcher.UIThread.RunJobs();
            Settle.Until(() => Math.Abs(At(start) - (At(tray) - At(start, start.Bounds.Width))) < 20, "Start alone in the middle");
            settings.TaskbarStartBesideButtons = false;
            view.ApplyLiveSettings(settings);
            Dispatcher.UIThread.RunJobs();
            Assert.InRange(At(start), 0, 2);
            Assert.True(view.FindControl<Border>("StartDivider") is { IsVisible: true, Opacity: 1 });
        }
        finally
        {
            window?.Close();
            Bevel.UI.ThemeService.Apply(previous);
            TaskbarTheme.Configure(TaskbarButtonSize.Normal);
        }
    }

    /// <summary>The click has to land on Start where it is drawn, not on the strip it overlaps there.</summary>
    private static void AssertStartTakesClicks(Window window, Button start)
    {
        SiteShot.CaptureSettled(window).Dispose();   // hit testing reads the last rendered scene
        var hit = window.InputHitTest(start.TranslatePoint(new(start.Bounds.Width / 2, start.Bounds.Height / 2), window)!.Value);
        Assert.Same(start, (hit as Visual)?.FindAncestorOfType<Button>(includeSelf: true));
    }

    [AvaloniaTheory]
    [InlineData(TaskbarEdge.Bottom, TaskbarAlignment.Trailing)]
    [InlineData(TaskbarEdge.Top, TaskbarAlignment.Center)]
    [InlineData(TaskbarEdge.Left, TaskbarAlignment.Center)]
    [InlineData(TaskbarEdge.Right, TaskbarAlignment.Trailing)]
    public void Start_sits_beside_the_buttons_on_every_edge_and_returns_to_the_corner(TaskbarEdge edge, TaskbarAlignment alignment)
    {
        TaskbarWindow? window = null;
        try
        {
            (window, var view, var model) = BuildBar();
            var settings = TestSettings.NoStacks(new BevelSettings
            {
                TaskbarEdge = edge, TaskbarAlignment = alignment, TaskbarStartBesideButtons = true,
                TaskbarButtonLabels = TaskbarButtonLabels.IconOnly,
            });
            view.ApplyLiveSettings(settings);
            var start = view.FindControl<Button>("StartButton")!;
            bool side = TaskbarPlacement.Vertical(edge);
            double Near(Visual v) => v.TranslatePoint(default, view) is { } p ? side ? p.Y : p.X : double.NaN;
            double Far(Visual v) => Near(v) + (side ? v.Bounds.Height : v.Bounds.Width);
            double FirstButton() => view.GetVisualDescendants().OfType<TaskButton>().Min(Near);

            Settle.Until(() => Near(start) > 100 && Math.Abs(FirstButton() - Far(start) - 4) <= 4, $"Start beside the buttons on {edge}");
            AssertStartTakesClicks(window, start);

            // A strip full of windows has no free space, so Start goes back to the corner.
            for (var i = 10; i < 140; i++)
                model.Windows.Add(new TaskItemViewModel(new ForeignWindow(new($"w{i}"), $"Window {i}", "App", false, false, default), null!));
            Settle.Until(() => Near(start) < 12, $"Start back in the corner of a full {edge} bar");
            Assert.DoesNotContain("floating", start.Classes);
            AssertStartTakesClicks(window, start);

            // Buttons at the leading edge leave Start where it always was.
            while (model.Windows.Count > 3) model.Windows.RemoveAt(3);
            Settle.Until(() => Near(start) > 100, "Start beside the buttons again");
            settings.TaskbarAlignment = TaskbarAlignment.Leading;
            view.ApplyLiveSettings(settings);
            Settle.Until(() => Near(start) < 12, "Start in the corner");
        }
        finally { window?.Close(); }
    }

    /// <summary>Buttons that share the whole strip leave Start no free space, only rounding. It belongs in
    /// the corner then, and moving it must not change the space the buttons share.</summary>
    [AvaloniaTheory]
    [InlineData(TaskbarAlignment.Center)]
    [InlineData(TaskbarAlignment.Trailing)]
    public void Start_rests_in_the_corner_while_shrunken_buttons_fill_the_bar(TaskbarAlignment alignment)
    {
        TaskbarWindow? window = null;
        try
        {
            (window, var view, var model) = BuildBar();
            for (var i = 5; i < 10; i++)
                model.Windows.Add(new TaskItemViewModel(new ForeignWindow(new($"w{i}"), $"Window {i}", "App", false, false, default), null!));
            view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings
            {
                TaskbarAlignment = alignment, TaskbarStartBesideButtons = true, TaskbarGrouping = TaskbarGroupingMode.Never,
            }));
            var start = view.FindControl<Button>("StartButton")!;
            var strip = view.FindControl<Grid>("TaskStrip")!;
            double At() => start.TranslatePoint(default, view)!.Value.X;
            TaskButton[] Buttons() => view.GetVisualDescendants().OfType<TaskButton>().ToArray();

            window.Width = 899;   // applying the settings stretched the bar across the screen
            SiteShot.CaptureSettled(window, _ => Buttons().Length == 10 && Buttons().All(b => b.Bounds.Width is > 40 and < 120),
                what: "ten buttons sharing the strip, short of their 160 maximum").Dispose();
            for (int width = 900; width < 924; width++)   // every remainder the shared width can leave
            {
                window.Width = width;
                int resized = 0;
                using var watch = strip.GetObservable(Visual.BoundsProperty).Subscribe(new Avalonia.Reactive.AnonymousObserver<Rect>(_ =>
                {
                    if (++resized > 200) throw new InvalidOperationException($"The strip never settles at {width}px");
                }));
                Settle.Until(() => At() < 2, $"Start in the corner at {width}px ({At()})");
                Assert.True(resized < 20, $"{resized} strip widths at {width}px");
            }

            // With room to spare Start moves in again, and the strip keeps its width.
            double full = strip.Bounds.Width;
            while (model.Windows.Count > 3) model.Windows.RemoveAt(3);
            Settle.Until(() => At() > 60, "Start beside the buttons");
            Assert.Equal(full, strip.Bounds.Width);
        }
        finally { window?.Close(); }
    }

    /// <summary>At 150% and 175% every slot is rounded to whole device pixels, so a row that fits on paper
    /// may not fit on screen. The row must make room for the overflow button, not slide under it.</summary>
    [AvaloniaTheory]
    [InlineData(TaskbarEdge.Bottom, TaskbarAlignment.Center, 1.5)]
    [InlineData(TaskbarEdge.Bottom, TaskbarAlignment.Trailing, 1.5)]
    [InlineData(TaskbarEdge.Bottom, TaskbarAlignment.Center, 1.75)]
    [InlineData(TaskbarEdge.Bottom, TaskbarAlignment.Center, 2)]
    [InlineData(TaskbarEdge.Left, TaskbarAlignment.Center, 1.75)]
    [InlineData(TaskbarEdge.Left, TaskbarAlignment.Trailing, 1.75)]
    public void The_last_visible_icon_takes_its_clicks_on_a_scaled_display(TaskbarEdge edge, TaskbarAlignment alignment, double scale)
    {
        TaskbarWindow? window = null;
        try
        {
            (window, var view, var model) = BuildBar();
            for (var i = 5; i < 20; i++)
                model.Windows.Add(new TaskItemViewModel(new ForeignWindow(new($"w{i}"), $"Window {i}", "App", false, false, default), null!));
            SiteShot.SetScale(window, scale);
            view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings
            {
                TaskbarEdge = edge, TaskbarAlignment = alignment, TaskbarGrouping = TaskbarGroupingMode.Never,
                TaskbarButtonLabels = TaskbarButtonLabels.IconOnly, TaskbarButtonWidthMode = TaskbarButtonWidthMode.Fixed,
            }));
            bool side = TaskbarPlacement.Vertical(edge);
            var strip = view.FindControl<Grid>("TaskStrip")!;
            var scroller = view.FindControl<ScrollViewer>("WindowButtonScroller")!;
            TaskButton[] Buttons() => view.GetVisualDescendants().OfType<TaskButton>().ToArray();
            double Along(Rect r) => side ? r.Height : r.Width;
            Settle.Until(() => Buttons().Length == 20, "twenty buttons");
            double slot = side ? 28 : 41;   // before rounding

            for (double length = 20 * slot - 2; length <= 20 * slot + 14; length += 2)
            {
                for (int pass = 0; pass < 3; pass++)   // the rest of the bar may round differently as it grows
                {
                    double more = length - Along(strip.Bounds);
                    if (side) window.Height = window.Bounds.Height + more; else window.Width = window.Bounds.Width + more;
                    Dispatcher.UIThread.RunJobs();
                }
                SiteShot.CaptureSettled(window).Dispose();
                Assert.InRange(Along(strip.Bounds), length - 1, length + 1);

                var view0 = new Rect(scroller.Bounds.Size);
                var last = Buttons().Where(b => view0.Contains(new Rect(b.TranslatePoint(default, scroller)!.Value, b.Bounds.Size).Center))
                    .MaxBy(b => b.TranslatePoint(default, scroller) is { } at ? side ? at.Y : at.X : 0)!;
                var hit = window.InputHitTest(last.TranslatePoint(new(last.Bounds.Width / 2, last.Bounds.Height / 2), window)!.Value);
                Assert.True(ReferenceEquals(last, (hit as Visual)?.FindAncestorOfType<TaskButton>(includeSelf: true)),
                    $"{(hit as Visual)?.FindAncestorOfType<Button>(includeSelf: true)?.Name ?? hit?.ToString()} covers the last icon of a {length}px strip");
            }
        }
        finally { window?.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(TaskbarEdge.Bottom)]
    [InlineData(TaskbarEdge.Left)]
    public void An_open_start_menu_follows_start_when_windows_close(TaskbarEdge edge)
    {
        TaskbarWindow? window = null;
        try
        {
            (window, var view, var model) = BuildBar();
            for (var i = 5; i < 14; i++)
                model.Windows.Add(new TaskItemViewModel(new ForeignWindow(new($"w{i}"), $"Window {i}", "App", false, false, default), null!));
            view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings
            {
                TaskbarEdge = edge, TaskbarAlignment = TaskbarAlignment.Center, TaskbarStartBesideButtons = true,
                TaskbarGrouping = TaskbarGroupingMode.Never, TaskbarButtonLabels = TaskbarButtonLabels.IconOnly,
            }));
            bool side = TaskbarPlacement.Vertical(edge);
            var start = view.FindControl<Button>("StartButton")!;
            double At(Visual v) => v.PointToScreen(default) is var p && side ? p.Y : v.PointToScreen(default).X;
            Settle.Until(() => start.Classes.Contains("floating"), "Start beside the buttons");
            SiteShot.CaptureSettled(window).Dispose();

            view.ToggleStartMenu();
            var menu = view.GetVisualDescendants().OfType<StartMenu>().Single().MenuPopupControl;
            Settle.Until(() => menu.IsOpen && menu.Child!.IsEffectivelyVisible && menu.Child.Bounds.Width > 0, "the Start menu");
            SiteShot.CaptureSettled(window).Dispose();
            double startBefore = At(start), menuBefore = At(menu.Child!);

            while (model.Windows.Count > 2) model.Windows.RemoveAt(2);
            Settle.Until(() => At(start) > startBefore + 100, "Start moving in with the remaining buttons");
            SiteShot.CaptureSettled(window).Dispose();

            Assert.True(menu.IsOpen);
            Assert.Equal(At(start) - startBefore, At(menu.Child!) - menuBefore, 1.0);
        }
        finally { window?.Close(); }
    }
}
