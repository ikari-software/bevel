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
/// Dev-only visual render of the Taskbar Properties dialog's Start tab, to eyeball the new Start-menu
/// "Programs to show" control. Vector controls in a BevelWindow → crisp at any DPI. Dumps a PNG.
/// </summary>
[Collection("TaskbarTheme")]   // serialize theme-mutating tests: they share Application.Current (bevel-hd05)
public class RenderOnboardingTest
{
    [AvaloniaFact]
    public void Render_start_tab_to_png()
    {
        // A render must never touch a real settings store, even if a future handler writes on load.
        var dir = Path.Combine(Path.GetTempPath(), "bevel-onb-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsService(dir);
            var win = new OnboardingWindow(settings) { Width = 470, Height = 440 };
            win.Show();
            Dispatcher.UIThread.RunJobs();

            // Select the "Start" tab (General=0, Start=1).
            var tabs = win.GetVisualDescendants().OfType<TabControl>().First();
            tabs.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();

            var count = win.GetVisualDescendants().OfType<Slider>()
                .FirstOrDefault(s => s.Name == "FrequentCountSlider");
            Assert.NotNull(count);              // the new control exists on the Start tab
            Assert.True(count!.Value >= 1);     // seeded from the setting

            var frame = win.CaptureRenderedFrame();
            Assert.NotNull(frame);
            var outPath = Environment.GetEnvironmentVariable("BEVEL_ONB_OUT")
                          ?? Path.Combine(Path.GetTempPath(), "bevel-onboarding-start.png");
            frame!.Save(outPath);
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best-effort cleanup */ } }
    }

    /// <summary>bevel-dw5: the Stacks tab renders the folder list and wires the four buttons
    /// (disabled-with-reason until a row is selected).</summary>
    [AvaloniaFact]
    public async System.Threading.Tasks.Task Render_stacks_tab_to_png()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bevel-onb-stacks-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);   // SettingsService initialises lazily; the seed write needs the dir
            var settings = new SettingsService(dir);
            _ = settings.Current;             // force the load so the DB exists
            // Seed two stacks so the Move Down button has somewhere to go.
            await settings.UpdateAsync(s => s.TaskbarStacks = new[] { "/Users/x/Downloads", "/Users/x/Documents" });
            var win = new OnboardingWindow(settings) { Width = 470, Height = 440 };
            win.Show();
            Dispatcher.UIThread.RunJobs();

            // General=0, Start=1, Buttons=2, Clock=3, Appearance=4, Tray=5, Stacks=6.
            var tabs = win.GetVisualDescendants().OfType<TabControl>().First();
            tabs.SelectedIndex = 6;
            Dispatcher.UIThread.RunJobs();

            var list = win.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(l => l.Name == "StacksList");
            Assert.NotNull(list);
            Assert.Equal(2, list!.Items.Count);   // seeded from the setting

            var remove = win.GetVisualDescendants().OfType<Button>().First(b => b.Name == "StackRemoveButton");
            var up = win.GetVisualDescendants().OfType<Button>().First(b => b.Name == "StackUpButton");
            Assert.False(remove.IsEnabled);   // nothing selected → cannot act
            Assert.False(up.IsEnabled);

            list.SelectedIndex = 0;
            Dispatcher.UIThread.RunJobs();
            Assert.True(remove.IsEnabled);
            Assert.False(up.IsEnabled);       // already at the top
            Assert.True(win.GetVisualDescendants().OfType<Button>().First(b => b.Name == "StackDownButton").IsEnabled);

            var frame = win.CaptureRenderedFrame();
            Assert.NotNull(frame);
            frame!.Save(Environment.GetEnvironmentVariable("BEVEL_ONB_OUT")
                        ?? Path.Combine(Path.GetTempPath(), "bevel-onboarding-stacks.png"));
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best-effort cleanup */ } }
    }

    /// <summary>
    /// The Appearance tab at the exact size the landing page ships (site/shots/theme-win2000.png).
    /// That shot used to be a one-off hand-run with no test behind it, so it silently went stale: it was
    /// harvested while text still rendered ALIASED and stayed that way for months while every sibling shot
    /// was re-harvested antialiased. A shot the suite can reproduce is a shot that cannot drift.
    /// </summary>
    [AvaloniaFact]
    public void Render_appearance_tab_to_png()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bevel-onb-appearance-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsService(dir);
            var win = new OnboardingWindow(settings) { Width = 470, Height = 500 };
            win.Show();
            Dispatcher.UIThread.RunJobs();

            // Select by HEADER, not by index: a new tab inserted ahead of it would silently re-point a
            // magic number at the wrong page, and the shot would go wrong without anything failing.
            var tabs = win.GetVisualDescendants().OfType<TabControl>().First();
            var appearance = tabs.Items.OfType<TabItem>().First(t => (t.Header as string) == "Appearance");
            tabs.SelectedItem = appearance;
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(win.GetVisualDescendants().OfType<CheckBox>()
                .FirstOrDefault(c => c.Name == "CrispBevelsCheck"));   // we are really on Appearance

            Assert.True(string.IsNullOrEmpty(win.SaveStatus.Text), win.SaveStatus.Text);
            var frame = win.CaptureRenderedFrame();
            Assert.NotNull(frame);

            // never-disable-AA, asserted on the PIXELS rather than on a RenderOptions property: the mode is
            // set by FontUtils on a template element deep in the window, so the root reads Unspecified and
            // an assert there proves nothing. What the shot needs is that glyph edges carry a ramp.
            Assert.True(RampedEdgeFraction(frame!) > 0.25,
                "text rendered without antialiasing — the harvested shot would show staircase glyphs");

            var outPath = Environment.GetEnvironmentVariable("BEVEL_ONB_APPEARANCE_OUT")
                          ?? Path.Combine(Path.GetTempPath(), "bevel-onboarding-appearance.png");
            Bevel.TestSupport.SiteShot.Save(win, outPath);
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best-effort cleanup */ } }
    }

    /// <summary>The tabs whose content depends on the platform, as Windows and macOS report themselves.</summary>
    [AvaloniaTheory]
    [InlineData("windows", "General")]
    [InlineData("windows", "Buttons")]
    [InlineData("windows", "Behavior")]
    [InlineData("macos", "General")]
    [InlineData("macos", "Buttons")]
    public void Render_platform_tabs_to_png(string platform, string tab)
    {
        bool mac = platform == "macos";
        var dir = Path.Combine(Path.GetTempPath(), "bevel-onb-" + Guid.NewGuid().ToString("N"));
        try
        {
            var mode = mac ? TrayCapability.Mirrored : TrayCapability.Authoritative;
            var pal = new TestPlatform
            {
                Capabilities = new(true, mode, [], SupportsWorkspaceFilter: mac, SupportsAttention: true, SupportsAppPresence: mac)
            };
            var win = new OnboardingWindow(new SettingsService(dir),
                new TestPermissionBroker(mac ? PermissionState.Granted : PermissionState.NotApplicable), null,
                new Bevel.Pal.Fake.FakeDockController(pal.Capabilities), pal, pal) { Width = 470, Height = 1000 };
            win.Show();
            Settle.Until(() => win.PermissionsSection.IsVisible == mac, "permission rows");
            var tabs = win.GetVisualDescendants().OfType<TabControl>().First();
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => t.Header as string == tab);
            Dispatcher.UIThread.RunJobs();
            win.CaptureRenderedFrame();   // the first frame after a tab change can still show the old tab
            Dispatcher.UIThread.RunJobs();
            var frame = win.CaptureRenderedFrame();
            Assert.NotNull(frame);
            frame!.Save(Path.Combine(Environment.GetEnvironmentVariable("BEVEL_ONB_DIR") ?? Path.GetTempPath(),
                $"bevel-onboarding-{platform}-{tab.ToLowerInvariant()}.png"));
            win.Close();
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best-effort cleanup */ } }
    }

    [AvaloniaFact]
    public void Render_properties_luna_to_png()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bevel-onb-luna-" + Guid.NewGuid().ToString("N"));
        try
        {
            Bevel.UI.ThemeService.Apply(ThemeIds.Blue2001);
            var settings = new SettingsService(dir);
            var win = new OnboardingWindow(settings) { Width = 470, Height = 460 };
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var frame = win.CaptureRenderedFrame();
            Assert.NotNull(frame);
            var outPath = Environment.GetEnvironmentVariable("BEVEL_ONB_LUNA_OUT")
                          ?? Path.Combine(Path.GetTempPath(), "bevel-onboarding-luna.png");
            frame!.Save(outPath);
        }
        finally
        {
            Bevel.UI.ThemeService.Apply(ThemeIds.Industrial1999);
            try { Directory.Delete(dir, true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// Fraction of high-contrast horizontal edges that carry an intermediate pixel. Aliased (bilevel) text
    /// steps straight from ink to paper and scores near zero; antialiased text scores well above a third.
    /// Written against the frame because that is the artifact the site ships.
    /// </summary>
    private static double RampedEdgeFraction(Avalonia.Media.Imaging.WriteableBitmap frame)
    {
        using var fb = frame.Lock();
        int w = fb.Size.Width, h = fb.Size.Height, hard = 0, ramped = 0;

        int Lum(int x, int y)
        {
            var p = fb.Address + y * fb.RowBytes + x * 4;
            int b0 = System.Runtime.InteropServices.Marshal.ReadByte(p, 0);
            int b1 = System.Runtime.InteropServices.Marshal.ReadByte(p, 1);
            int b2 = System.Runtime.InteropServices.Marshal.ReadByte(p, 2);
            var (r, g, b) = fb.Format == Avalonia.Platform.PixelFormat.Rgba8888 ? (b0, b1, b2) : (b2, b1, b0);
            return (r * 299 + g * 587 + b * 114) / 1000;
        }

        for (var y = 0; y < h; y++)
            for (var x = 1; x < w - 2; x++)
            {
                int a = Lum(x, y), b = Lum(x + 1, y);
                if (Math.Abs(a - b) <= 70) continue;
                int lo = Math.Min(a, b), hi = Math.Max(a, b), l = Lum(x - 1, y), r = Lum(x + 2, y);
                if ((l > lo + 15 && l < hi - 15) || (r > lo + 15 && r < hi - 15)) ramped++;
                else hard++;
            }

        return hard + ramped == 0 ? 1.0 : (double)ramped / (hard + ramped);
    }
}
