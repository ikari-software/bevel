using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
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
            // Blue's padding is 10px wider on the right, to clear its curved edge: hence 6, not 1.
            Assert.InRange(logo.TranslatePoint(new(logo.Bounds.Width / 2, 0), start)!.Value.X - start.Bounds.Width / 2, -6, 6);

            // Centered in the strip between Start and the tray: equal space on either side.
            var strip = view.WindowButtonAreaControl.FindAncestorOfType<ScrollViewer>()!;
            double left = buttons.Min(b => b.TranslatePoint(default, strip)!.Value.X);
            double right = strip.Bounds.Width - buttons.Max(b => b.TranslatePoint(new(b.Bounds.Width, 0), strip)!.Value.X);
            Assert.True(left > 40, $"left gap {left}");
            Assert.InRange(left - right, -12, 12);
        }
        finally
        {
            window?.Close();
            Bevel.UI.ThemeService.Apply(previous);
            TaskbarTheme.Configure(TaskbarButtonSize.Normal);
        }
    }
}
