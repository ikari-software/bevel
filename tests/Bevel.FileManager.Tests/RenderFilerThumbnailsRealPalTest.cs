using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Bevel.UI;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>
/// The Filer's Thumbnails view rendered through the REAL macOS PAL, for the landing page (bevel-ioxx).
///
/// The files are painted here, encoded to PNG and decoded back by ImageIO, so the previews in the
/// capture come from the shipping pipeline rather than a test double. The two files the platform
/// cannot preview (<c>.txt</c>, <c>.zip</c>) must keep their vector glyph — that pair is what makes
/// the shot honest: it shows previews where they exist and a type icon where they do not.
///
/// macOS-gated: it early-returns green elsewhere, matching this repo's gating convention.
/// </summary>
[Collection("TaskbarTheme")]
public sealed class RenderFilerThumbnailsRealPalTest : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "bevel-filer-thumbs-" + Guid.NewGuid().ToString("N")[..10]);

    public RenderFilerThumbnailsRealPalTest() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    [AvaloniaFact]
    public void Render_thumbnails_view_through_the_real_pal()
    {
        if (!OperatingSystem.IsMacOS()) return;

        WriteGradient("sunset.png", Color.Parse("#E8743B"), Color.Parse("#FFD66B"));
        WriteGradient("harbour.png", Color.Parse("#1B5B8A"), Color.Parse("#7FC4E8"));
        WriteGradient("forest.png", Color.Parse("#245C2E"), Color.Parse("#8FD08A"));
        WriteGradient("bloom.png", Color.Parse("#8E2F6B"), Color.Parse("#E8A0CF"));
        WriteGradient("desert.png", Color.Parse("#B06A2C"), Color.Parse("#F2C879"));
        WriteGradient("glacier.png", Color.Parse("#3E6E8A"), Color.Parse("#C9E4F0"));
        WriteGradient("plum.png", Color.Parse("#4A2545"), Color.Parse("#C08BB5"));
        WriteGradient("meadow.png", Color.Parse("#5C7A1E"), Color.Parse("#D7E58A"));
        WriteGradient("dusk.png", Color.Parse("#2B2F63"), Color.Parse("#9A8FD6"));
        WriteGradient("clay.png", Color.Parse("#8A3B2E"), Color.Parse("#E8A98A"));
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "meeting notes");
        File.WriteAllBytes(Path.Combine(_dir, "archive.zip"), new byte[] { 0x50, 0x4B, 0x05, 0x06 });

        var nodes = new List<IVfsNode>();
        var provider = new LocalFsProvider();
        foreach (var node in provider.EnumerateAsync(new VfsPath("file", _dir), new EnumerateOptions(), CancellationToken.None)
                     .ToBlockingEnumerable())
            nodes.Add(node);
        Assert.Equal(12, nodes.Count);

        var view = new ItemView { ViewMode = ViewMode.Thumbnails };
        var window = new Window
        {
            SystemDecorations = SystemDecorations.None, Width = 600, Height = 400, Content = view,
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var icons = new IconLoader(new Bevel.Pal.MacOS.MacOSIconProvider());
        view.SetImageLoaders(icons, new Bevel.Pal.MacOS.MacOSThumbnailProvider());
        view.ResetItems();
        view.AddItems(nodes);

        Pump(() => view.GetVisualDescendants().OfType<ItemImage>().Count(i => i.Child is Image) >= 10);

        var images = view.GetVisualDescendants().OfType<ItemImage>().ToList();
        Assert.Equal(10, images.Count(i => i.Child is Image));                // the ten photos decoded
        Assert.Equal(2, images.Count(i => i.Child is GlyphIcon));            // txt / zip keep the glyph

        var outPath = Environment.GetEnvironmentVariable("BEVEL_FILER_THUMBS_OUT")
                      ?? Path.Combine(Path.GetTempPath(), "bevel-filer-thumbnails.png");
        Bevel.TestSupport.SiteShot.Save(window, outPath);
        window.Close();
    }

    /// <summary>Paints a two-stop vertical gradient and saves it as a real PNG.</summary>
    private void WriteGradient(string name, Color top, Color bottom)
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

    private static void Pump(Func<bool> ready)
    {
        for (var i = 0; i < 400 && !ready(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }
}
