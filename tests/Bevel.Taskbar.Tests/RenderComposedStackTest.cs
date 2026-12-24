using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Bevel.UI;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// bevel-g7wa: proves the renderer (Tasks 1-4) through the host production actually uses —
/// <see cref="ComponentBarHost.ApplyAsync"/> — against the real <see cref="StackComponentManifest"/>,
/// not a hand-built slot or a bespoke test manifest. Every prior renderer assertion
/// (<c>PrimitiveRendererFlyoutTests</c>, <c>ComponentBarHostTests</c>) drove either the renderer alone
/// or the host with synthetic manifests; nothing yet put the two together for the one component this
/// plan ships.
/// </summary>
[Collection("TaskbarTheme")]   // serialize theme-mutating tests: they share Application.Current (bevel-hd05)
public class RenderComposedStackTest
{
    /// <summary>
    /// The real <see cref="StackComponentManifest"/> behind a DELIBERATELY minimal channel: this test
    /// is about the RENDERER — that the host turns that manifest's declared primitives into the right
    /// control tree, and that the glyph paints — so the channel publishes nothing and the slot shows
    /// each primitive in its no-value default (the cue hidden, the surface at its declared size).
    ///
    /// <para>It is NOT the production wiring any more. Up to the stacks switchover this factory was a
    /// copy of <c>TaskbarView.InitComponentRegion</c>'s; that view now registers the real
    /// <see cref="StackComponent"/>, and <c>StacksSwitchoverTests</c> is what asserts the wiring from
    /// a <c>BevelSettings</c> and a shown <c>TaskbarWindow</c>. Keeping a value-free channel here is
    /// the point rather than a shortcut — a real component would publish state and paint pixels, and
    /// the defaults below would never be observed.</para>
    /// </summary>
    private static ComponentRegistry Registry()
    {
        var caps = new HashSet<string>(StringComparer.Ordinal);
        var registry = new ComponentRegistry(caps);
        registry.Register(StackComponentManifest.Create(), inst => new LocalComponentChannel(
            i => new ComponentState(i.InstanceId,
                new Dictionary<string, string> { ["folder"] = i.Settings.GetValueOrDefault("folder", "") },
                false)));
        return registry;
    }

    private static ComponentInstance StackInstance() => new(
        ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
        new Dictionary<string, string> { ["folder"] = "/tmp/doesnotmatter" }, Visible: true);

    [AvaloniaFact]
    public async Task ApplyAsync_composes_the_real_stack_manifest_through_the_production_host()
    {
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(Registry(), new ComponentHealth(), () => geometry);
        var inst = StackInstance();

        // Item 5: awaited from a non-UI-thread context, the way TaskbarView.ApplyComponentRegion
        // actually reaches it (`_ = Task.Run(() => host.ApplyAsync(...))`) — not called directly
        // from this [AvaloniaFact]'s own UI-thread-affine body, which would never exercise the
        // "Call from invalid thread" hazard ApplyCoreAsync's own comments describe. Bounded with a
        // timeout so a regression that reintroduces off-thread control construction hangs loudly
        // here rather than wedging the run.
        var work = Task.Run(() => host.ApplyAsync(new[] { inst }, CancellationToken.None));
        var winner = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(work, winner);
        await work;   // observe/surface any exception the background run threw

        // 1. Exactly one non-inert slot.
        var slot = Assert.Single(host.Slots);
        Assert.False(slot.IsInert);

        // 2 + 3. The real declared tree, as of stacks-switchover Task 7: ONE button carrying the
        // folder glyph (Viewbox/Canvas) AND owning the flyout — the glyph is the popup's anchor, not
        // a sibling, so that clicking the icon opens the stack — plus the boolean attention cue
        // beside it (bare, never wrapped in a button: PrimitiveRenderer excludes it by primitive
        // type). The flyout's content carries the surface's Image at the manifest's declared
        // intrinsic size plus the "Open folder" row. ComponentSlot.Live's host Border wraps the strip.
        var border = Assert.IsType<Border>(slot.Content);
        var strip = Assert.IsType<StackPanel>(border.Child);
        Assert.Equal(2, strip.Children.Count);

        var glyphButton = Assert.IsType<Button>(strip.Children[0]);
        var glyphWindow = new Window { Content = host.View };
        glyphWindow.Show();   // a GlyphIcon builds only while attached
        // GlyphIcon host (fix-wave item 2 (whole-branch review Finding 2)) around the same Viewbox/Canvas.
        var viewbox = Assert.IsType<Viewbox>(Assert.IsType<GlyphIcon>(glyphButton.Content).Child);
        var canvas = Assert.IsType<Canvas>(viewbox.Child);
        Assert.NotEmpty(canvas.Children);   // a glyph that renders an empty Canvas is blank, not drawn
        glyphWindow.Content = null;
        glyphWindow.Close();

        // The attention cue: hidden, because nothing truthy has been published for it by this test's
        // stub channel — which is the correct default, not a missing primitive.
        var cue = Assert.IsType<ContentControl>(strip.Children[1]);
        Assert.False(cue.IsVisible);

        var flyout = Assert.IsType<Flyout>(glyphButton.Flyout);
        Assert.NotNull(flyout);
        var flyoutPanel = Assert.IsType<StackPanel>(flyout.Content);
        var image = Assert.Single(flyoutPanel.Children.OfType<Image>());
        // Declared intrinsic size from StackComponentManifest's SurfacePrimitive("previews", ...),
        // which derives it from StackGridPainter's cell geometry — with no frame published yet, the
        // surface stays at that declared size rather than collapsing or stretching
        // (SurfaceHost.CreateView builds the WriteableBitmap/Image from the same size).
        Assert.Equal(StackGridPainter.IntrinsicWidth, image.Width);
        Assert.Equal(StackGridPainter.IntrinsicHeight, image.Height);
        var bitmap = Assert.IsType<WriteableBitmap>(image.Source);
        Assert.Equal(StackGridPainter.IntrinsicWidth, bitmap.PixelSize.Width);
        Assert.Equal(StackGridPainter.IntrinsicHeight, bitmap.PixelSize.Height);

        // The "Open folder" row, inside the flyout and wrapped in the bar's own themed button so it
        // inherits the active skin's hover/focus/activation (bevel-5nx3 gap 4).
        var openRow = Assert.Single(flyoutPanel.Children.OfType<Button>());
        Assert.Equal("Open folder", Assert.IsType<TextBlock>(openRow.Content).Text);

        // 4. Render the host's View for real and count non-background pixels INSIDE the glyph's own
        // bounds. Every assertion above is purely structural — a glyph whose Canvas carries shapes
        // but whose Viewbox collapses to zero size, or whose shapes paint transparent, would still
        // pass every one of them. Counting painted pixels is the only check that would catch that.
        // NOT SizeToContent: TaskbarComponentsPanel is designed to FILL whatever finite width/height
        // it is given (its real home is a fixed-size cell in the taskbar's own Grid — ComponentRegionHost
        // — not an auto-sizing window), so under SizeToContent it fills the headless screen's full
        // 1920x1080 bounds instead of shrinking to its content. An explicit, bar-sized window — the
        // shape its real container actually gives it — is what makes this render meaningful.
        var window = new Window
        {
            SystemDecorations = SystemDecorations.None,
            Width = 200,
            Height = 28,
            Background = new SolidColorBrush(Color.Parse("#D4D0C8")),   // Win2000 taskbar face
            Content = host.View,
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var frame = Capture(window);
        var outPath = Environment.GetEnvironmentVariable("BEVEL_COMPOSED_STACK_RENDER_OUT")
                      ?? Path.Combine(Path.GetTempPath(), "bevel-composed-stack.png");
        frame.Save(outPath);   // Step 6: harvested for a by-eye look, not only the pixel count below

        var tl = glyphButton.TranslatePoint(default, window)!.Value;
        var rect = new Avalonia.PixelRect(
            (int)tl.X, (int)tl.Y, (int)glyphButton.Bounds.Width, (int)glyphButton.Bounds.Height);
        Assert.True(rect.Width > 0 && rect.Height > 0, $"glyph button has no realized bounds: {rect}");

        var painted = NonBackgroundPixels(frame, rect, Color.Parse("#D4D0C8"));
        Assert.True(painted > 0,
            "the glyph's bounds show no non-background pixels — it renders blank despite a non-empty Canvas");
    }

    /// <summary>Captures the settled frame — the first capture after layout can still be the
    /// pre-composite frame, so compose once more and keep the second (same idiom as
    /// <c>RenderStackGridTest</c>).</summary>
    private static WriteableBitmap Capture(Window window)
    {
        window.CaptureRenderedFrame();
        Dispatcher.UIThread.RunJobs();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        return frame!;
    }

    /// <summary>Counts pixels inside <paramref name="rect"/> that differ meaningfully from
    /// <paramref name="background"/> — the glyph's own painted pixels, not antialiasing noise at
    /// the flat Win2000 face colour.</summary>
    private static int NonBackgroundPixels(WriteableBitmap frame, Avalonia.PixelRect rect, Color background)
    {
        var clipped = rect.Intersect(new Avalonia.PixelRect(default, frame.PixelSize));
        using var buffer = frame.Lock();
        var row = new byte[buffer.RowBytes];
        var count = 0;
        for (var y = clipped.Y; y < clipped.Y + clipped.Height; y++)
        {
            Marshal.Copy(buffer.Address + y * buffer.RowBytes, row, 0, row.Length);
            for (var x = clipped.X; x < clipped.X + clipped.Width; x++)
            {
                var i = x * 4;
                // BGRA order; allow a small antialiasing tolerance around the flat background.
                if (Math.Abs(row[i] - background.B) > 20 || Math.Abs(row[i + 1] - background.G) > 20
                    || Math.Abs(row[i + 2] - background.R) > 20)
                    count++;
            }
        }
        return count;
    }
}
