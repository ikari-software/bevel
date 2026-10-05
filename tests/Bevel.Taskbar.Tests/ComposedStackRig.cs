using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Pal.Abstractions;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// Boots the stacks region the way the shell does — a real <see cref="TaskbarView"/> in a real
/// <see cref="TaskbarWindow"/> over a settings blob whose component list is what
/// <see cref="TaskbarComponentsMigration"/> produces — and hands back the pieces a test or a
/// screenshot needs.
///
/// <para>Shared rather than duplicated because two very different callers need the identical boot:
/// <see cref="StacksSwitchoverTests"/>, which asserts the production wiring, and
/// <see cref="RenderStackGridRealPalTest"/>, which harvests the landing-page shot through the real
/// platform PAL. A screenshot of a path the assertions never run against is how a page ends up
/// advertising something that no longer ships.</para>
/// </summary>
internal static class ComposedStackRig
{
    /// <summary>
    /// Shows a one-stack taskbar and pumps until the component region has composed its slot.
    /// </summary>
    public static async Task<(TaskbarView View, TaskbarWindow Window)> ShowBarAsync(
        string folder, IIconProvider? icons, IThumbnailProvider? thumbnails)
    {
        var settings = new BevelSettings { TaskbarStacks = new[] { folder } };
        settings.TaskbarComponents = TaskbarComponentsMigration.BuildDefaultList(settings);

        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var view = new TaskbarView { DataContext = new TaskbarViewModel(model, new StartMenuViewModel(model)) };
        view.Initialize(settings, iconProvider: icons, thumbnailProvider: thumbnails);
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        await PumpAsync(() => view.ComponentHost?.Slots.Count == 1, TimeSpan.FromSeconds(10));
        Assert.NotNull(view.ComponentHost);
        return (view, window);
    }

    /// <summary>The slot's own strip: the flyout anchor (which draws the folder glyph) then the
    /// attention cue — see <see cref="StackComponentManifest"/>'s declared view.</summary>
    public static StackPanel Strip(ComponentSlot slot) =>
        Assert.IsType<StackPanel>(Assert.IsType<Border>(slot.Content).Child);

    /// <summary>The preview surface's control, inside the flyout the anchor owns.</summary>
    public static Control Surface(ComponentSlot slot)
    {
        var flyout = Assert.IsType<Flyout>(Assert.IsType<Button>(Strip(slot).Children[0]).Flyout);
        return Assert.Single(Assert.IsType<StackPanel>(flyout.Content).Children.OfType<Image>());
    }

    /// <summary>
    /// The surface's automation PEER — what a screen reader actually talks to.
    ///
    /// <para>Read through the peer, never through <c>AutomationProperties.GetName</c>: this
    /// repository has twice shipped an accessibility defect where the attached property was set
    /// correctly and the peer still exposed nothing (<c>ComponentSlot.Inert</c> and the attention
    /// cue both needed <c>ControlTypeOverride</c>/<c>AccessibilityView</c> on top of the name,
    /// because the default peer reported ControlType=None and filtered the element out of both UIA
    /// views). A test asserting the property is blind to exactly that failure.</para>
    /// </summary>
    public static AutomationPeer Peer(Control control) => ControlAutomationPeer.CreatePeerForElement(control);

    /// <summary>
    /// Presses <paramref name="key"/> on the surface and pumps until the name its automation PEER
    /// reports moves off <paramref name="from"/>, then returns the new one. The focus move is
    /// coalesced through the component's repaint/publish gates and lands back on the bar a dispatcher
    /// turn later, so the name cannot be read synchronously after the key.
    /// </summary>
    public static async Task<string> PumpForNameChangeAsync(Control surface, Key key, string from)
    {
        var peer = Peer(surface);
        surface.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
        await PumpAsync(
            () => peer.GetName() is { Length: > 0 } n && n != from,
            TimeSpan.FromSeconds(5));
        return peer.GetName() ?? "";
    }

    /// <summary>
    /// Re-hosts the flyout's content in a window of its own and shows it — the same treatment the
    /// legacy harvest gave <c>StackFlyoutView</c>, so a before/after pair is comparable instead of
    /// one being a popup capture. The surface <see cref="Image"/> keeps its
    /// <see cref="WriteableBitmap"/>, which the bar goes on blitting into, so the re-hosted copy is
    /// live rather than a snapshot.
    /// </summary>
    public static Window ShowFlyoutContent(ComponentSlot slot)
    {
        var flyout = Assert.IsType<Flyout>(Assert.IsType<Button>(Strip(slot).Children[0]).Flyout);
        var panel = Assert.IsType<StackPanel>(flyout.Content);
        flyout.Content = null;   // a control has one parent; detach before re-hosting
        var window = new Window
        {
            SystemDecorations = SystemDecorations.None,
            SizeToContent = SizeToContent.WidthAndHeight,
            Background = new SolidColorBrush(Color.Parse("#D4D0C8")),   // Win2000 flyout face
            Content = panel,
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    /// <summary>Pumps until the stack's preview surface holds more than <paramref name="minimum"/>
    /// painted pixels, then returns however many it actually holds — so a failing assertion can
    /// report the real number rather than just "not enough".</summary>
    public static async Task<int> PumpForPaintAsync(
        ComponentBarHost host, string instanceId, int minimum, TimeSpan? timeout = null)
    {
        var painted = 0;
        await PumpAsync(
            () =>
            {
                var bitmap = host.Surfaces.BitmapFor(instanceId, StackComponentManifest.PreviewsKey);
                painted = bitmap is null ? 0 : Painted(bitmap);
                return painted > minimum;
            },
            timeout ?? TimeSpan.FromSeconds(20));
        return painted;
    }

    /// <summary>
    /// Drops files into <paramref name="folder"/> until the bar's attention cue turns visible — all
    /// the way from a real filesystem event, through the component's watcher and its published
    /// state, to the control the bar renders that key onto.
    ///
    /// <para>In ROUNDS (one arrival, then a patient wait) rather than a file per turn: the watcher is
    /// armed off-thread, so an early creation can land before it is listening, and hammering the
    /// folder is a better way to lose the notification than to observe it — the lesson
    /// <c>StackComponentTests</c> already recorded against this same cue.</para>
    /// </summary>
    public static async Task<bool> PumpForCueAsync(ContentControl cue, string folder)
    {
        for (var round = 0; round < 10 && !cue.IsVisible; round++)
        {
            File.WriteAllText(Path.Combine(folder, $"arrival-{round}.png"), "y");
            await PumpAsync(() => cue.IsVisible, TimeSpan.FromSeconds(1));
        }
        return cue.IsVisible;
    }

    /// <summary>Pumps the dispatcher (and yields, so off-thread work runs) until
    /// <paramref name="ready"/> holds or the deadline passes.</summary>
    public static async Task PumpAsync(Func<bool> ready, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !ready())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Non-transparent pixels in a published surface frame — the bar builds the surface's
    /// bitmap fully transparent, so anything above zero is painted content.</summary>
    public static int Painted(WriteableBitmap bitmap)
    {
        using var buffer = bitmap.Lock();
        var row = new byte[buffer.RowBytes];
        var count = 0;
        for (var y = 0; y < bitmap.PixelSize.Height; y++)
        {
            Marshal.Copy(buffer.Address + y * buffer.RowBytes, row, 0, row.Length);
            for (var x = 0; x < bitmap.PixelSize.Width; x++)
                if (row[x * 4 + 3] != 0) count++;
        }
        return count;
    }

    /// <summary>Captures the settled frame — the first capture after layout can still be the
    /// pre-composite one, so compose once more and keep the second.</summary>
    public static WriteableBitmap Capture(Window window)
    {
        window.CaptureRenderedFrame();
        Dispatcher.UIThread.RunJobs();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        return frame!;
    }

    /// <summary>Re-rasterizes a window at <paramref name="zoom"/> — a genuine re-render, the trick
    /// <c>SiteShot</c> already uses — and hands back a LOCKABLE bitmap so a region can be cropped
    /// out of it. Only for the comparison harvest, never for a landing-page shot (which goes through
    /// <c>SiteShot.Save</c> so it settles the frame first).</summary>
    public static WriteableBitmap RenderScaled(Window window, PixelSize logical, int zoom)
    {
        using var rtb = new RenderTargetBitmap(
            new PixelSize(logical.Width * zoom, logical.Height * zoom), new Vector(96 * zoom, 96 * zoom));
        rtb.Render(window);
        using var stream = new MemoryStream();
        rtb.Save(stream);
        stream.Position = 0;
        return WriteableBitmap.Decode(stream);
    }

    public static WriteableBitmap Crop(WriteableBitmap source, PixelRect rect)
    {
        var clipped = rect.Intersect(new PixelRect(default, source.PixelSize));
        var target = new WriteableBitmap(
            new PixelSize(clipped.Width, clipped.Height), new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        using var src = source.Lock();
        using var dst = target.Lock();
        var row = new byte[clipped.Width * 4];
        for (var y = 0; y < clipped.Height; y++)
        {
            Marshal.Copy(src.Address + (clipped.Y + y) * src.RowBytes + clipped.X * 4, row, 0, row.Length);
            Marshal.Copy(row, 0, dst.Address + y * dst.RowBytes, row.Length);
        }
        return target;
    }
}
