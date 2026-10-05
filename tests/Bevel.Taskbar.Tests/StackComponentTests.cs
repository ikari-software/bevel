using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Bevel.Core.Components;
using Bevel.Pal.Abstractions;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// Stacks-switchover Task 6: the Downloads stack as a REAL component, driven through the path a THIRD
/// PARTY would use — a declared primitive tree the bar renders, a published <see cref="ComponentState"/>,
/// a preview grid rasterized into a shared-memory region the bar maps READ-ONLY, and semantic
/// <see cref="ComponentInput"/> events. Every test here goes through <c>ComponentBarHost.ApplyAsync</c>
/// and the real <see cref="StackComponentManifest"/>, so a pass is evidence about the contract rather
/// than about a fixture.
///
/// <para>The acceptance assertion is <see cref="The_surface_receives_a_frame_whose_pixels_are_not_uniformly_background"/>:
/// a BLANK grid satisfies every structural check in this file (right slot, right size, frame accepted,
/// bitmap rebuilt) while being completely broken, which is exactly why pixels are counted.</para>
/// </summary>
[Collection("TaskbarTheme")]   // shares Application.Current with every other render test (bevel-hd05)
public class StackComponentTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "bevel-stackcomp-" + Guid.NewGuid().ToString("N")[..10]);

    private readonly string _folder;
    private readonly string _regions;

    public StackComponentTests()
    {
        _folder = Path.Combine(_root, "Downloads");
        _regions = Path.Combine(_root, "surfaces");
        Directory.CreateDirectory(_folder);
        Directory.CreateDirectory(_regions);
    }

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    /// <summary>Newest first, so <c>Items[0]</c> is the file written with the smallest
    /// <paramref name="minutesAgo"/> — the order <see cref="StackViewModel.RecentEntries"/> produces.</summary>
    private string Seed(string name, int minutesAgo)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesAgo));
        return path;
    }

    private string[] SeedSix()
    {
        var names = new[] { "a.png", "b.png", "c.png", "d.txt", "e.png", "f.zip" };
        return names.Select((n, i) => Seed(n, i)).ToArray();
    }

    // ── The manifest's declared tree ─────────────────────────────────────────────────────────────

    [Fact]
    public void The_manifest_declares_the_whole_legacy_stack_glyph_cue_previews_and_open_folder()
    {
        var manifest = StackComponentManifest.Create();
        Assert.True(ManifestValidator.Validate(manifest).IsValid);

        var glyph = Assert.IsType<GlyphPrimitive>(manifest.View[0]);
        Assert.Equal(StackComponentManifest.GlyphKey, glyph.Key);

        var cue = Assert.IsType<AttentionPrimitive>(manifest.View[1]);
        Assert.Equal(StackComponentManifest.AttentionKey, cue.Key);
        // The legacy ellipse's text alternative. AT users hear this today; the migration keeps it.
        Assert.Equal("New items", cue.AccessibleName);

        var flyout = Assert.IsType<FlyoutPrimitive>(manifest.View[2]);
        Assert.Equal(StackComponentManifest.FlyoutKey, flyout.Key);

        var surface = Assert.Single(flyout.Children.OfType<SurfacePrimitive>());
        Assert.Equal(StackComponentManifest.PreviewsKey, surface.Key);
        // Derived from the painter's cell geometry, not a literal — the two must agree or every frame
        // is refused on a dimension mismatch.
        Assert.Equal(StackGridPainter.IntrinsicWidth, surface.IntrinsicWidth);
        Assert.Equal(StackGridPainter.IntrinsicHeight, surface.IntrinsicHeight);

        var open = Assert.Single(flyout.Children.OfType<LabelPrimitive>());
        Assert.Equal(StackComponentManifest.OpenFolderKey, open.Key);
        Assert.Equal("Open folder", open.Text);
    }

    // ── Published state ──────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task Publishes_the_folder_name_as_its_accessible_name_and_tooltip()
    {
        var (component, instance) = NewComponent();
        await using var _ = component;
        var state = await component.ConnectAsync(instance, CancellationToken.None);

        Assert.Equal("Downloads", state.AccessibleName);
        Assert.Equal("Downloads", state.Tooltip);
        // bevel-k3pr's actual defect: without these the slot falls back to the manifest DisplayName
        // and every stack announces as "Folder stack".
        Assert.NotEqual(StackComponentManifest.Create().DisplayName, state.AccessibleName);
    }

    [AvaloniaFact]
    public async Task Publishes_a_false_attention_value_until_the_folder_changes()
    {
        var (component, instance) = NewComponent();
        await using var _ = component;
        var state = await component.ConnectAsync(instance, CancellationToken.None);
        Assert.Equal("false", state.Values[StackComponentManifest.AttentionKey]);
    }

    [AvaloniaFact]
    public async Task Republishes_a_truthy_attention_value_when_the_folder_changes()
    {
        var (component, instance) = NewComponent();
        await using var _ = component;
        string? latest = null;
        component.StateChanged += s =>
        {
            if (s.Values.TryGetValue(StackComponentManifest.AttentionKey, out var value)) latest = value;
        };
        await component.ConnectAsync(instance, CancellationToken.None);
        Assert.Equal("false", latest);

        // The watcher is armed off-thread (StackViewModel's own TCC-safety note), so a single file
        // creation can land before it is listening. Retry in ROUNDS — one arrival, then a patient
        // wait — rather than hammering a file per turn: the first version of this test created 300
        // files in three seconds and failed under a loaded full-solution run, where ~900 filesystem
        // notifications and a saturated thread pool are a far better way to lose the event than to
        // observe it.
        var seen = false;
        for (var round = 0; round < 10 && !seen; round++)
        {
            Seed($"arrival-{round}.png", 0);
            for (var i = 0; i < 100 && !seen; i++)
            {
                Dispatcher.UIThread.RunJobs();   // the watcher's Post, then the component's publish
                Thread.Sleep(5);
                Dispatcher.UIThread.RunJobs();
                seen = latest == "true";
            }
        }

        // "true"/"false" is not cosmetic: PrimitiveRenderer's one definition of truthy is
        // bool.TryParse, so any other spelling silently HIDES the cue instead of failing.
        Assert.True(seen, $"the attention cue never republished as truthy (last published: {latest})");
    }

    // ── Pixels: the acceptance test ──────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task The_surface_receives_a_frame_whose_pixels_are_not_uniformly_background()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();

        var slot = Assert.Single(rig.Host.Slots);
        Assert.False(slot.IsInert, "the stack component must start, not fall back to the placeholder");

        var bitmap = rig.Bitmap();
        Assert.NotNull(bitmap);
        Assert.Equal(StackGridPainter.IntrinsicWidth, bitmap!.PixelSize.Width);
        Assert.Equal(StackGridPainter.IntrinsicHeight, bitmap.PixelSize.Height);

        var painted = rig.PumpUntilPainted(minimum: 2000);
        Assert.True(painted > 2000,
            $"the previews surface shows {painted} painted pixels — a blank grid passes every "
            + "structural assertion above while being completely broken");
        Assert.True(Distinct(bitmap) > 2,
            "the surface is a single flat colour: pixels arrived but nothing was drawn into them");
    }

    [AvaloniaFact]
    public async Task A_scale_change_repaints_at_the_new_device_size_instead_of_being_refused()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        Assert.True(rig.PumpUntilPainted(2000) > 2000);

        // The two-step ComponentBarHost.Scale documents: set it, then push. SurfaceHost rebuilds its
        // bitmap at the new device size, and every frame still painted at the OLD size is refused
        // from here on — silently — so the component MUST notice the push and repaint.
        rig.Host.Scale = 2.0;
        rig.Host.OnThemeChanged();

        var (width, height) = StackGridPainter.DeviceSize(2.0);
        Pump(() => rig.Bitmap()?.PixelSize.Width == width);
        var bitmap = rig.Bitmap();
        Assert.NotNull(bitmap);
        Assert.Equal(width, bitmap!.PixelSize.Width);
        Assert.Equal(height, bitmap.PixelSize.Height);

        var painted = rig.PumpUntilPainted(minimum: 8000);
        Assert.True(painted > 8000,
            $"after the scale change the 2x surface shows only {painted} painted pixels — the "
            + "component did not repaint at the pushed scale, so every frame is being refused");
    }

    [AvaloniaFact]
    public async Task Repaints_coalesce_so_a_storm_cannot_flood_the_dispatcher()
    {
        // NOT connected, and over an EMPTY folder: nothing else in the component can queue a repaint,
        // so "exactly one" is a real count rather than a settling race. (Connecting kicks an
        // enumeration whose own collection-reset and completion each legitimately request a paint,
        // which is correct behaviour and exactly the noise this count must not be measured against.)
        var (component, _) = NewComponent(slot: 3);
        await using var _1 = component;

        var frames = 0;
        component.FrameReady += _ => Interlocked.Increment(ref frames);

        for (var i = 0; i < 50; i++) component.RequestRepaint();
        Pump(() => Volatile.Read(ref frames) >= 1);
        Pump(() => false, iterations: 20);          // and give a second frame every chance to arrive

        Assert.Equal(1, Volatile.Read(ref frames));
    }

    // ── Input ────────────────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task A_tap_with_a_position_opens_that_cells_file()
    {
        var seeded = SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(2000);

        // Cell 5 is row 1, column 1 — a cell the bar could not possibly name, because it knows
        // nothing about the grid's internal geometry (spec §3.3). The position is in the component's
        // own PAINTED space, which at scale 1.0 is its logical space.
        await rig.Component().SendAsync(
            new ComponentInput(
                rig.Instance.InstanceId, StackComponentManifest.PreviewsKey, "tapped", CellCentre(5)),
            CancellationToken.None);

        Pump(() => rig.AppEnv.Launched.Count > 0);
        Assert.Equal(seeded[5], Assert.Single(rig.AppEnv.Launched));
    }

    [AvaloniaFact]
    public async Task A_tap_in_the_gutter_past_the_last_cell_opens_nothing()
    {
        Seed("only.png", 0);
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(100);

        await rig.Component().SendAsync(
            new ComponentInput(
                rig.Instance.InstanceId, StackComponentManifest.PreviewsKey, "tapped", CellCentre(9)),
            CancellationToken.None);

        Pump(() => false, iterations: 20);
        Assert.Empty(rig.AppEnv.Launched);
    }

    [AvaloniaFact]
    public async Task A_keyboard_user_moves_a_focus_cursor_the_component_owns_and_activates_it()
    {
        var seeded = SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(2000);
        var component = rig.Component();

        // The positionless vocabulary PrimitiveRenderer sends for Tab-then-arrows-then-Enter. The bar
        // supplies no coordinate for any of it; the component resolves every one against its OWN
        // focused-cell notion, which is the whole reason option (a) was chosen in Task 5.
        await Send(component, rig, "focus-right");   // nothing focused yet → first cell
        await Send(component, rig, "focus-down");    // one row down → index 0 + Columns
        await Send(component, rig, "tapped");        // positionless: activate the focused cell

        Pump(() => rig.AppEnv.Launched.Count > 0);
        Assert.Equal(seeded[StackGridPainter.Columns], Assert.Single(rig.AppEnv.Launched));
    }

    [AvaloniaFact]
    public async Task A_keyboard_activation_with_nothing_focused_opens_nothing()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(2000);

        await Send(rig.Component(), rig, "tapped");
        Pump(() => false, iterations: 20);
        Assert.Empty(rig.AppEnv.Launched);
    }

    [AvaloniaFact]
    public async Task The_open_folder_row_launches_the_folder_itself()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();

        await rig.Component().SendAsync(
            new ComponentInput(rig.Instance.InstanceId, StackComponentManifest.OpenFolderKey, "tapped"),
            CancellationToken.None);

        Pump(() => rig.AppEnv.Launched.Count > 0);
        Assert.Equal(_folder, Assert.Single(rig.AppEnv.Launched));
    }

    // ── Review Focus 5: the folder goes away while the component is live ─────────────────────────

    [AvaloniaFact]
    public async Task A_folder_deleted_while_live_publishes_an_honest_empty_grid()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        var full = rig.PumpUntilPainted(2000);
        Assert.True(full > 2000);

        Directory.Delete(_folder, recursive: true);

        // Opening the flyout is the stack's own refresh signal — the same gesture that refreshed the
        // legacy flyout. RecentEntries answers a vanished folder with an empty list, so this must
        // repaint to the empty state rather than throw on whichever thread drove it.
        await rig.Component().SendAsync(
            new ComponentInput(rig.Instance.InstanceId, StackComponentManifest.FlyoutKey, "tapped"),
            CancellationToken.None);

        var bitmap = rig.Bitmap()!;
        Pump(() => Painted(bitmap) < full);
        var empty = Painted(bitmap);

        Assert.True(empty < full,
            $"the surface still shows {empty} painted pixels of the vanished folder's files");
        Assert.True(empty > 0,
            "the surface went completely blank — an empty hole reads as a broken component, which is "
            + "why the painter draws an explicit empty state instead");
    }

    [AvaloniaFact]
    public async Task Every_input_kind_against_a_vanished_folder_is_survivable()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(2000);
        Directory.Delete(_folder, recursive: true);

        // An exception escaping the component's handler would surface out of RunJobs below (the
        // handler runs as a posted dispatcher job), which is exactly the failure spec §6 forbids: one
        // component must not be able to take the bar's dispatcher loop down.
        foreach (var kind in new[] { "tapped", "focus-left", "focus-right", "focus-up", "focus-down" })
        {
            await rig.Component().SendAsync(
                new ComponentInput(rig.Instance.InstanceId, StackComponentManifest.PreviewsKey, kind),
                CancellationToken.None);
            await rig.Component().SendAsync(
                new ComponentInput(
                    rig.Instance.InstanceId, StackComponentManifest.PreviewsKey, kind, CellCentre(0)),
                CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
        }

        foreach (var key in new[]
                 {
                     StackComponentManifest.FlyoutKey, StackComponentManifest.OpenFolderKey,
                     StackComponentManifest.GlyphKey, "not-a-primitive",
                 })
        {
            await rig.Component().SendAsync(
                new ComponentInput(rig.Instance.InstanceId, key, "tapped"), CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
        }

        Pump(() => false, iterations: 20);
        Assert.Single(rig.Host.Slots);   // still exactly one live slot: nothing took the bar down
    }

    [Fact]
    public void An_instance_with_no_folder_configured_is_refused_rather_than_guessing_one()
    {
        var instance = new ComponentInstance(
            ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
            new Dictionary<string, string>(), Visible: true);

        // ApplyCoreAsync catches a throwing factory and gives this instance the inert placeholder,
        // costing its own slot and nothing else (spec §6).
        Assert.Throws<ArgumentException>(() => new StackComponent(instance, null, null, null));
    }

    // ── Geometry: the component's half of Review Focus 3 ─────────────────────────────────────────

    [Fact]
    public void A_tap_at_the_same_visual_spot_resolves_the_same_cell_at_every_scale()
    {
        foreach (var scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0, 3.0 })
        {
            var (width, height) = StackGridPainter.DeviceSize(scale);
            for (var cell = 0; cell < StackGridPainter.Columns * StackGridPainter.Rows; cell++)
            {
                var point = CellCentre(cell, scale)!.Value;
                Assert.Equal(
                    cell,
                    StackGridPainter.CellIndexAt(point, width, height, StackViewModel.MaxItems));
            }
        }
    }

    [AvaloniaFact]
    public async Task A_frame_painted_before_the_bar_assigned_a_slot_is_announced_once_one_exists()
    {
        // The ordering this exists for: SurfaceHost.CreateView assigns the slot in ApplyCoreAsync's
        // UI-thread hop, STRICTLY after ConnectAsync returns — so a component's very first frame can
        // legitimately have no slot to name. Without the wait that frame is the one silently lost,
        // and for a folder with no cells (hence no thumbnail arrivals to trigger a second paint)
        // there may never be another.
        var slot = -1L;
        var instance = new ComponentInstance(
            ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
            new Dictionary<string, string> { [StackComponentManifest.FolderSetting] = _folder },
            Visible: true);
        await using var component = new StackComponent(
            instance, new RecordingAppEnv(), new Bevel.Pal.Fake.FakeIconProvider(),
            new Bevel.Pal.Fake.FakeThumbnailProvider(),
            resolveSlot: _ => Interlocked.Read(ref slot) is var s and >= 0 ? (uint)s : null,
            regionDirectory: _regions);

        var announced = new List<SurfaceFrame>();
        component.FrameReady += frame => { lock (announced) announced.Add(frame); };
        await component.ConnectAsync(instance, CancellationToken.None);

        Pump(() => false, iterations: 16);   // ~80ms: the frame is painted, but there is no slot yet
        lock (announced) Assert.Empty(announced);

        Interlocked.Exchange(ref slot, 7);   // the bar has now built the view
        Pump(() => { lock (announced) return announced.Count > 0; });

        lock (announced)
        {
            // NOT Assert.Single: connecting legitimately produces more than one paint (the
            // enumeration's collection reset and its completion each request one), and every frame
            // held back by the missing slot is announced once it appears. What matters is that the
            // held-back frames reached the bar at all, naming the slot it assigned.
            Assert.NotEmpty(announced);
            Assert.All(announced, frame =>
            {
                Assert.Equal(7u, frame.Slot);
                Assert.Equal(StackComponentManifest.PreviewsKey, frame.PrimitiveKey);
                Assert.Equal((uint)StackGridPainter.IntrinsicWidth, frame.Width);
            });
        }
    }

    [AvaloniaFact]
    public void The_painters_device_size_is_the_size_the_bar_builds_its_bitmap_at()
    {
        // The cross-process rounding contract from the proto's ThemePush.scale doc, asserted against
        // the OTHER side rather than against a restatement of the painter's own formula: SurfaceHost
        // rounds intrinsic*scale with Math.Round's banker's rule, and a component disagreeing by one
        // device pixel has every frame refused — silently, forever. 1.1 is in the list on purpose:
        // the grid's own geometry is divisible by 4, so every quarter scale happens to be exact and
        // a truncating component would look correct at all of them.
        var surfaces = new SurfaceHost(new SurfaceOwnership());
        var flyout = Assert.IsType<FlyoutPrimitive>(StackComponentManifest.Create().View[2]);
        var primitive = Assert.Single(flyout.Children.OfType<SurfacePrimitive>());

        foreach (var scale in new[] { 1.0, 1.1, 1.25, 1.5, 1.75, 2.0 })
        {
            surfaces.Scale = scale;
            var image = Assert.IsType<Image>(surfaces.CreateView(primitive, $"inst-{scale}"));
            var built = Assert.IsType<WriteableBitmap>(image.Source).PixelSize;
            var (width, height) = StackGridPainter.DeviceSize(scale);
            Assert.Equal(built.Width, width);
            Assert.Equal(built.Height, height);
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>A bare component with no bar behind it — for the assertions that need neither a bar
    /// nor a blit, only the component's own published state and frames. <paramref name="slot"/>
    /// stands in for the slot <c>SurfaceHost.CreateView</c> would have assigned; a negative value
    /// means "no surface yet", the state a component's first paint really starts in.</summary>
    private (StackComponent Component, ComponentInstance Instance) NewComponent(int slot = -1)
    {
        var instance = new ComponentInstance(
            ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
            new Dictionary<string, string> { [StackComponentManifest.FolderSetting] = _folder },
            Visible: true);
        var component = new StackComponent(
            instance, new RecordingAppEnv(), new Bevel.Pal.Fake.FakeIconProvider(),
            new Bevel.Pal.Fake.FakeThumbnailProvider(),
            resolveSlot: slot >= 0 ? _ => (uint)slot : null,
            regionDirectory: _regions);
        return (component, instance);
    }

    /// <summary>The centre of cell <paramref name="index"/> in the component's painted space at
    /// <paramref name="scale"/> — the same conversion <c>PrimitiveRenderer.MapToPaintedSpace</c> does
    /// for a real pointer gesture: logical position over the layout size, times the bitmap's device
    /// size.</summary>
    private static SurfacePoint? CellCentre(int index, double scale = 1.0)
    {
        var column = index % StackGridPainter.Columns;
        var row = index / StackGridPainter.Columns;
        var logicalX = StackGridPainter.Pad + (column + 0.5) * StackGridPainter.CellWidth;
        var logicalY = StackGridPainter.Pad + (row + 0.5) * StackGridPainter.CellHeight;
        var (width, height) = StackGridPainter.DeviceSize(scale);
        return new SurfacePoint(
            (int)(logicalX / StackGridPainter.IntrinsicWidth * width),
            (int)(logicalY / StackGridPainter.IntrinsicHeight * height));
    }

    /// <summary>Sends one positionless surface input and lets the component's posted handler run — the
    /// handler marshals to the UI thread before it touches the item collection, so nothing has
    /// happened until the dispatcher turns.</summary>
    private static async Task Send(StackComponent component, Rig rig, string kind)
    {
        await component.SendAsync(
            new ComponentInput(rig.Instance.InstanceId, StackComponentManifest.PreviewsKey, kind),
            CancellationToken.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Pump(Func<bool> ready, int iterations = 400)
    {
        for (var i = 0; i < iterations && !ready(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Pixels in <paramref name="bitmap"/> that are not fully transparent — the surface's
    /// own background, since the grid deliberately paints no face colour of its own over the bar's
    /// themed flyout chrome.</summary>
    private static int Painted(WriteableBitmap bitmap)
    {
        using var buffer = bitmap.Lock();
        var row = new byte[buffer.RowBytes];
        var count = 0;
        for (var y = 0; y < bitmap.PixelSize.Height; y++)
        {
            Marshal.Copy(buffer.Address + y * buffer.RowBytes, row, 0, row.Length);
            for (var x = 0; x < bitmap.PixelSize.Width; x++)
                if (row[x * 4] != 0 || row[x * 4 + 1] != 0 || row[x * 4 + 2] != 0 || row[x * 4 + 3] != 0)
                    count++;
        }
        return count;
    }

    private static int Distinct(WriteableBitmap bitmap)
    {
        using var buffer = bitmap.Lock();
        var row = new byte[buffer.RowBytes];
        var seen = new HashSet<uint>();
        for (var y = 0; y < bitmap.PixelSize.Height; y++)
        {
            Marshal.Copy(buffer.Address + y * buffer.RowBytes, row, 0, row.Length);
            for (var x = 0; x < bitmap.PixelSize.Width; x++)
                seen.Add(BitConverter.ToUInt32(row, x * 4));
        }
        return seen.Count;
    }

    /// <summary>
    /// The production wiring, assembled exactly as a bar must assemble it for a surface-publishing
    /// component: a registry whose factory builds the real <see cref="StackComponent"/>, a slot
    /// resolver over the host's own <c>SurfaceHost</c>, a <see cref="SurfaceRegionCache"/> fed by the
    /// component's region announcements, and a <see cref="SurfaceFrameReader"/> over that cache. The
    /// component is handed a region PATH, never the buffer it writes through, so the bar maps the
    /// region read-only the same way it would a separate process's.
    /// </summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly SurfaceRegionCache _cache = new();
        private readonly BarGeometry _geometry = new(1);
        private readonly object _gate = new();
        private StackComponent? _component;

        public Rig(string folder, string regionDirectory)
        {
            Instance = new ComponentInstance(
                ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
                new Dictionary<string, string> { [StackComponentManifest.FolderSetting] = folder },
                Visible: true);

            var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
            ComponentBarHost? host = null;
            var icons = new Bevel.Pal.Fake.FakeIconProvider();
            var thumbnails = new Bevel.Pal.Fake.FakeThumbnailProvider();

            registry.Register(StackComponentManifest.Create(), instance =>
            {
                var component = new StackComponent(
                    instance, AppEnv, icons, thumbnails,
                    resolveSlot: key => host!.Surfaces.TrySlotOf(instance.InstanceId, key),
                    announceRegion: _cache.Set,
                    regionDirectory: regionDirectory);
                lock (_gate) _component = component;
                return component;
            });

            host = new ComponentBarHost(registry, new ComponentHealth(), () => _geometry)
            {
                FrameReader = new SurfaceFrameReader(_cache.Find),
            };
            Host = host;
        }

        public ComponentInstance Instance { get; }
        public ComponentBarHost Host { get; }
        public RecordingAppEnv AppEnv { get; } = new();

        /// <summary>Applies the instance the way production does — off the UI thread, because
        /// <c>ApplyCoreAsync</c> builds controls only inside its own single dispatcher hop and calling
        /// it from a UI-thread-affine test body would never exercise that.</summary>
        public async Task ApplyAsync()
        {
            var work = Task.Run(() => Host.ApplyAsync(new[] { Instance }, CancellationToken.None));
            // Pumped while waiting: ApplyCoreAsync's UI-thread hop needs this thread to run it.
            for (var i = 0; i < 400 && !work.IsCompleted; i++)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }
            Dispatcher.UIThread.RunJobs();
            await work;   // surface any exception the background apply threw
        }

        public StackComponent Component()
        {
            lock (_gate)
                return _component ?? throw new InvalidOperationException("no component built yet");
        }

        public WriteableBitmap? Bitmap()
            => Host.Surfaces.BitmapFor(Instance.InstanceId, StackComponentManifest.PreviewsKey);

        /// <summary>Pumps until the surface's bitmap holds at least <paramref name="minimum"/> painted
        /// pixels, then returns however many it actually holds — so a failing assertion can report the
        /// real number rather than just "not enough".</summary>
        public int PumpUntilPainted(int minimum)
        {
            Pump(() => Bitmap() is { } b && Painted(b) > minimum);
            return Bitmap() is { } bitmap ? Painted(bitmap) : 0;
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            _cache.Dispose();
        }
    }

    /// <summary>Records what the component asked the platform to open, so "a tap opened THAT file"
    /// is an assertion rather than an absence of exceptions.</summary>
    private sealed class RecordingAppEnv : IAppEnvironment
    {
        private readonly object _gate = new();
        private readonly List<string> _launched = new();

        public IReadOnlyList<string> Launched
        {
            get { lock (_gate) return _launched.ToArray(); }
        }

        public Task LaunchAsync(string appIdOrPath, CancellationToken ct = default)
        {
            lock (_gate) _launched.Add(appIdOrPath);
            return Task.CompletedTask;
        }

        public ValueTask<IReadOnlyList<RunningApp>> GetRunningAppsAsync(CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<RunningApp>>(Array.Empty<RunningApp>());

        public ValueTask<IReadOnlyList<InstalledApp>> EnumerateInstalledAppsAsync(CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<InstalledApp>>(Array.Empty<InstalledApp>());

#pragma warning disable CS0067   // the component never subscribes to these
        public event EventHandler<RunningApp>? AppLaunched;
        public event EventHandler<RunningApp>? AppTerminated;
        public event EventHandler<IReadOnlyList<InstalledApp>>? InstalledAppsChanged;
#pragma warning restore CS0067
    }
}
