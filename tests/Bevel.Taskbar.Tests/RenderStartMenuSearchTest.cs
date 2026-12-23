using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.Media;
using Bevel.TestSupport;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// Dev-only visual render of the Start menu's type-to-search strip (bevel-cezo) in both layouts, so the
/// classic sunken field and the Luna rounded field can be eyeballed. The query is typed through the real
/// event path first, then the popup content is detached and hosted in a window — headless cannot screenshot
/// a live popup. Not a pixel assertion; it proves the searching menu renders and dumps images.
/// </summary>
[Collection("TaskbarTheme")]   // the Luna case mutates Application.Current's theme (bevel-hd05)
public class RenderStartMenuSearchTest
{
    [AvaloniaTheory]
    [InlineData(ThemeIds.Industrial1999)]
    [InlineData(ThemeIds.Blue2001)]
    [InlineData(ThemeIds.Flat)]
    [InlineData(ThemeIds.Pastel)]
    public async Task Render_searching_start_menu_to_png(string theme)
    {
        try
        {
            Bevel.UI.ThemeService.Apply(theme);

            var appEnv = new StubAppEnvironment(
                new InstalledApp("com.calc", "Calculator", null, "Utilities"),
                new InstalledApp("com.cale", "Calendar", null, "Productivity"),
                new InstalledApp("com.calm", "Calm Notes", null),
                new InstalledApp("com.term", "Terminal", null, "Developer Tools"));
            using var model = new ShellModel(null, appEnv, null, usage: TestUsage.Scratch());
            model.Start();
            model.StartProgramsAsync();
            Bevel.TestSupport.Settle.Until(() => model.Programs.Count >= 4, "4 programs to load");

            model.Windows.Add(new TaskItemViewModel(new ForeignWindow(new("31"), "Team calendar",
                "Notes", false, false, default, Pid: 42, BundleId: "test.notes"), new TestWindowManager()));
            var menu = new StartMenu(programs: new StartMenuViewModel(model));
            var button = new Button { Content = "Start" };
            var placement = new Window { SystemDecorations = SystemDecorations.None, Content = button };
            placement.Show();
            Dispatcher.UIThread.RunJobs();
            await menu.OpenAsync(button);
            Dispatcher.UIThread.RunJobs();

            // Type through the real routed-event path, so what gets captured is the actual search state.
            var popupRoot = menu.FindControl<Panel>("PopupRoot")!;
            popupRoot.RaiseEvent(new Avalonia.Input.TextInputEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.TextInputEvent,
                Text = "cal",
            });
            Dispatcher.UIThread.RunJobs();   // search publishes are posted (bevel-6sk6)
            Assert.Equal(3, menu.SearchResults.Count);

            // Detach WITHOUT closing (closing would clear the query) and host the content for capture.
            var content = (Control)menu.MenuPopupControl.Child!;
            menu.MenuPopupControl.Child = null;
            var window = new Window
            {
                SystemDecorations = SystemDecorations.None,
                SizeToContent = SizeToContent.WidthAndHeight,
                // Keep the ListBox composition layer on screen. RenderTargetBitmap at
                // twice the DPI clips the rows inside its intermediate layer.
                Content = new LayoutTransformControl
                {
                    LayoutTransform = new ScaleTransform(SiteShot.Scale, SiteShot.Scale), Child = content
                },
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var strip = menu.FindControl<Control>(theme != ThemeIds.Industrial1999 ? "Blue2001SearchStrip" : "ClassicSearchStrip")!;
            Assert.True(strip.IsVisible);
            string count = theme != ThemeIds.Industrial1999 ? "Blue2001SearchCount" : "ClassicSearchCount";
            Assert.Equal("4 matches", strip.FindControl<TextBlock>(count)!.Text);
            Assert.True(strip.Bounds.Height > 0, $"search strip has no height: {strip.Bounds}");

            // Settle before capturing. A single capture returns null under a full-solution run (test
            // assemblies run in parallel, so the first frame can still be pending) even though the strip
            // above already has real bounds — the same flake class as RenderBlue2001StartMenuTest, fixed the
            // same way: poll the FRAME itself on a time-based deadline, not the window's bounds.
            var outPath = Environment.GetEnvironmentVariable("BEVEL_RENDER_OUT")
                          ?? Path.Combine(Path.GetTempPath(), $"bevel-startmenu-search-{theme}.png");
            using var frame = SiteShot.CaptureSettled(window, what: "Start search results");
            frame.Save(outPath);
            window.Close();
            menu.Close();
            placement.Close();
        }
        finally { Bevel.UI.ThemeService.Apply(ThemeIds.Industrial1999); }
    }
}
