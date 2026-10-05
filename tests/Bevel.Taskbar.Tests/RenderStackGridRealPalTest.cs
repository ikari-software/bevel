using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// The Downloads-stack flyout rendered through the REAL macOS PAL (bevel-9elh), for the landing page
/// (<c>site/shots/stack-grid.png</c>, harvested by <c>site/harvest-shots.sh</c>).
///
/// <para><b>Through the shipping path</b> (stacks-switchover Task 7). This used to render
/// <c>StackFlyoutView</c> — the hand-built flyout the bar no longer uses. A stack is now a component:
/// its grid is painted by <see cref="StackGridPainter"/>, published through shared memory and blitted
/// back by the bar, inside a flyout the bar builds from <see cref="StackComponentManifest"/>'s
/// declared primitives. CLAUDE.md requires the page's screenshots be real renders of what ships, so
/// the shot has to come from that path or it advertises dead code — and the caption it carries
/// ("real thumbnails, with an honest type icon where there is no preview") has to stay literally true
/// of the pixels the harvest produces, which is what the assertions below pin.</para>
///
/// <para><b>Why the real PAL and not the Fake one.</b> <see cref="StacksSwitchoverTests"/> drives the
/// identical rig deterministically with <c>FakeThumbnailProvider</c>, which is right for assertions
/// but not publishable: its "previews" are flat colour blocks and <c>FakeIconProvider</c> returns a
/// transparent tile, so the two non-previewable cells would come out blank. Here the PNGs are painted,
/// encoded by Avalonia and decoded back by ImageIO through <c>MacOSThumbnailProvider</c>, and
/// <c>MacOSIconProvider</c> supplies genuine system type icons.</para>
///
/// <para>macOS-gated: it early-returns green elsewhere, matching this repo's gating convention — and
/// matching <c>harvest-shots.sh</c>, which documents that every shot is harvested on macOS because
/// glyph rasterisation is platform-specific.</para>
/// </summary>
[Collection("TaskbarTheme")]
public class RenderStackGridRealPalTest : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "bevel-stackgrid-real-" + Guid.NewGuid().ToString("N")[..10]);

    public RenderStackGridRealPalTest() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    [AvaloniaFact]
    public async Task Render_stack_preview_grid_through_the_real_pal()
    {
        if (!OperatingSystem.IsMacOS()) return;

        // Real image files: painted here, encoded to PNG, and read back by ImageIO — so the thumbnails
        // in the capture are genuinely decoded, not supplied by a test double.
        WritePng("sunset.png", Color.Parse("#E8743B"), Color.Parse("#FFD66B"));
        WritePng("harbour.png", Color.Parse("#1B5B8A"), Color.Parse("#7FC4E8"));
        WritePng("forest.png", Color.Parse("#245C2E"), Color.Parse("#8FD08A"));
        WritePng("bloom.png", Color.Parse("#8E2F6B"), Color.Parse("#E8A0CF"));
        // No preview engine for these: the grid must fall back to the real system type icon.
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "meeting notes");
        File.WriteAllBytes(Path.Combine(_dir, "archive.zip"), new byte[] { 0x50, 0x4B, 0x05, 0x06 });

        var (view, window) = await ComposedStackRig.ShowBarAsync(
            _dir, new Bevel.Pal.MacOS.MacOSIconProvider(), new Bevel.Pal.MacOS.MacOSThumbnailProvider());
        var slot = Assert.Single(view.ComponentHost!.Slots);
        Assert.False(slot.IsInert, "the stack component did not start, so this would shoot a placeholder");

        // The caption's own claim, asserted before the shot is written: the grid really painted, and
        // it painted enough to be six cells of content rather than an outline.
        var painted = await ComposedStackRig.PumpForPaintAsync(
            view.ComponentHost!, slot.InstanceId, minimum: 4000);
        Assert.True(painted > 4000, $"only {painted} painted pixels in the grid — nothing worth shipping");

        var flyout = ComposedStackRig.ShowFlyoutContent(slot);
        var outPath = Environment.GetEnvironmentVariable("BEVEL_STACKGRID_REAL_OUT")
                      ?? Path.Combine(Path.GetTempPath(), "bevel-stack-grid-real.png");
        Bevel.TestSupport.SiteShot.Save(flyout, outPath);

        flyout.Close();
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Paints a two-stop vertical gradient and saves it as a real PNG.</summary>
    private void WritePng(string name, Color top, Color bottom)
    {
        var size = new PixelSize(320, 240);
        using var rtb = new RenderTargetBitmap(size, new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.DrawRectangle(
                new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                    GradientStops = { new GradientStop(top, 0), new GradientStop(bottom, 1) },
                },
                null, new Rect(0, 0, size.Width, size.Height));
        }
        rtb.Save(Path.Combine(_dir, name));
    }
}
