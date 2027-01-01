using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Pal.Abstractions;
using Bevel.Taskbar.Components;
using Bevel.TestSupport;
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

        var flyout = Assert.IsType<FlyoutPrimitive>(manifest.View[0]);
        Assert.Equal(StackComponentManifest.FlyoutKey, flyout.Key);

        // The folder glyph is the flyout's ANCHOR, not a sibling (Task 7 fix round 1). Declared as a
        // sibling — which is how the migration first shipped — the icon could not open the popup,
        // and clicking the folder icon is how a stack is opened. This assertion is the structural
        // guard for that; StacksSwitchoverTests.Clicking_the_folder_glyph_opens_the_stack is the
        // behavioural one.
        var glyph = Assert.IsType<GlyphPrimitive>(flyout.Anchor);
        Assert.Equal(StackComponentManifest.GlyphKey, glyph.Key);

        var cue = Assert.IsType<AttentionPrimitive>(manifest.View[1]);
        Assert.Equal(StackComponentManifest.AttentionKey, cue.Key);
        // The legacy ellipse's text alternative. AT users hear this today; the migration keeps it.
        Assert.Equal("New items", cue.AccessibleName);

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

        var painted = rig.PumpUntilPainted(minimum: 2000);
        Assert.True(painted > 2000,
            $"the previews surface shows {painted} painted pixels — a blank grid passes every "
            + "structural assertion below while being completely broken");

        var bitmap = rig.Bitmap();
        Assert.NotNull(bitmap);
        Assert.Equal(StackGridPainter.IntrinsicWidth, bitmap!.PixelSize.Width);
        // SIX files, so two rows — not the manifest's four-row maximum (stacks-switchover Task 6b,
        // bevel-kn5g). Read AFTER the pump on purpose: the shrink is a round trip (the component
        // reports its intrinsic size, the bar rebuilds the bitmap and re-assigns, the component
        // repaints), so the bitmap handed out before any frame lands is still the declared size.
        Assert.Equal(StackGridPainter.IntrinsicHeightFor(6), bitmap.PixelSize.Height);
        Assert.NotEqual(StackGridPainter.IntrinsicHeight, bitmap.PixelSize.Height);
        Assert.True(Distinct(bitmap) > 2,
            "the surface is a single flat colour: pixels arrived but nothing was drawn into them");
    }

    /// <summary>
    /// bevel-kn5g end to end, through the production path: the legacy flyout auto-sized to its
    /// content, so a two-file stack was a two-cell flyout, and the component path painted the full
    /// four-row region however few files there were (~300 logical units of bare flyout face below the
    /// cells, for every folder under roughly 13 items).
    ///
    /// <para>Asserts BOTH halves of the fix, because the bitmap alone is not the regression: the
    /// <c>Image</c>'s logical Width/Height is the bar's LAYOUT footprint, so shrinking the pixels
    /// while leaving the footprint at the declared size would move the empty space rather than
    /// remove it — and leaving the BITMAP would refuse every frame silently instead. Also asserts the
    /// surface still PAINTS afterwards, which is the thing a half-done resize breaks.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task A_short_folder_shrinks_the_surface_to_its_content_and_still_paints()
    {
        Seed("only.png", 0);
        using var diag = new SwallowedLog();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();

        // Diagnosed, not assumed: "0 painted pixels" has three very different causes (the slot
        // failed to start, the surface was never built, or no frame was accepted) and the pixel
        // count alone cannot tell them apart — which cost a round of guessing when this test failed
        // only in a full-class run.
        Assert.False(Assert.Single(rig.Host.Slots).IsInert, "the stack component did not start");
        Assert.NotNull(rig.Bitmap());

        // The failure message carries the facts, because the pixel count alone sent the first fix
        // round down two wrong paths: a surface can read 0 painted pixels because no frame was
        // published, because one was published and refused, or because one was accepted and its
        // blit found no region. The bitmap size, the blit count and the swallowed log separate them.
        var painted = rig.PumpUntilPainted(minimum: 100);
        Assert.True(painted > 100,
            $"a one-file stack painted only {painted} pixels; bitmap={rig.Bitmap()?.PixelSize}, "
            + $"blits={rig.Host.BlitJobsPosted}, "
            + $"regions=[{string.Join(",", Directory.GetFiles(_regions).Select(Path.GetFileName))}], "
            + $"loc={rig.Host.Regions.LocationOf(SurfaceFrameReader.KeyFor(rig.Instance.InstanceId, StackComponentManifest.PreviewsKey))}, "
            + $"swallowed=[{string.Join(" | ", diag.Lines)}]");

        var oneRow = StackGridPainter.IntrinsicHeightFor(1);
        Assert.True(oneRow < StackGridPainter.IntrinsicHeight, "the premise: one row is shorter");

        var bitmap = rig.Bitmap()!;
        Assert.Equal(oneRow, bitmap.PixelSize.Height);

        var image = rig.Host.Surfaces.ImageFor(
            rig.Instance.InstanceId, StackComponentManifest.PreviewsKey);
        Assert.NotNull(image);
        Assert.Equal(oneRow, image!.Height);
        Assert.Equal(StackGridPainter.IntrinsicWidth, image.Width);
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

        // SIX files, so the two-row intrinsic size the component reported (Task 6b), at 2x.
        var (width, height) = StackGridPainter.DeviceSizeFor(6, 2.0);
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

    // A fully painted backing bitmap can still be cropped by the Image displaying it. At 2x
    // only the first two previews used to fill the whole grid, but clicks still targeted eight.
    [AvaloniaTheory]
    [InlineData(TaskbarButtonSize.Normal, 1.0)]
    [InlineData(TaskbarButtonSize.Normal, 2.0)]
    [InlineData(TaskbarButtonSize.Big, 1.0)]
    [InlineData(TaskbarButtonSize.Big, 1.5)]
    [InlineData(TaskbarButtonSize.Big, 2.0)]
    public async Task Downloads_shows_the_preview_at_each_click_target(TaskbarButtonSize size, double scale)
    {
        var files = Enumerable.Range(0, 8).Select(i => Seed($"tile-{i}.png", i)).ToArray();
        await using var rig = new Rig(_folder, _regions, size);
        await rig.ApplyAsync();
        rig.Host.Scale = scale;
        rig.Host.OnThemeChanged();

        // The headless popup shares its parent's viewport. Leave room for both rows and the footer.
        var window = new Window { Width = 600, Height = 500, Content = rig.Host.View };
        SiteShot.SetScale(window, scale);
        window.Show();
        try
        {
            var slot = Assert.Single(rig.Host.Slots);
            var anchor = Assert.IsType<Button>(ComposedStackRig.Strip(slot).Children[0]);
            var image = ComposedStackRig.Surface(slot);
            Assert.IsType<Flyout>(anchor.Flyout).ShowAt(anchor);
            var cells = Enumerable.Range(0, files.Length).Select(i => CellCentre(i)!.Value).ToArray();
            using var frame = SiteShot.CaptureSettled(window, _ =>
                rig.Bitmap() is { } source && image.Bounds.Height == StackGridPainter.IntrinsicHeightFor(files.Length)
                && cells.All(c => Pixel(source, new Point(c.X, c.Y)).A == 255), what: "all eight stack previews");

            foreach (var cell in cells)
            {
                var center = new Point(cell.X, cell.Y);
                var target = image.TranslatePoint(center, window)!.Value;
                Assert.Equal(Pixel(rig.Bitmap()!, center), Pixel(frame, target));
            }

            var last = image.TranslatePoint(new Point(cells[^1].X, cells[^1].Y), window)!.Value;
            window.MouseDown(last, Avalonia.Input.MouseButton.Left);
            window.MouseUp(last, Avalonia.Input.MouseButton.Left);
            Pump(() => rig.AppEnv.Launched.Count > 0);
            Assert.Equal(files[^1], Assert.Single(rig.AppEnv.Launched));
        }
        finally { window.Close(); }

        Avalonia.Media.Color Pixel(WriteableBitmap bitmap, Point point)
        {
            using var buffer = bitmap.Lock();
            var p = PixelPoint.FromPoint(point, scale);
            Assert.InRange(p.X, 0, buffer.Size.Width - 1);
            Assert.InRange(p.Y, 0, buffer.Size.Height - 1);
            var address = buffer.Address + p.Y * buffer.RowBytes + p.X * 4;
            var rgba = buffer.Format == Avalonia.Platform.PixelFormat.Rgba8888;
            return Avalonia.Media.Color.FromArgb(Marshal.ReadByte(address, 3), Marshal.ReadByte(address, rgba ? 0 : 2),
                Marshal.ReadByte(address, 1), Marshal.ReadByte(address, rgba ? 2 : 0));
        }
    }

    [AvaloniaFact]
    public async Task Repaints_coalesce_so_a_storm_cannot_flood_the_dispatcher()
    {
        // NOT connected, and over an EMPTY folder: nothing else in the component can queue a repaint,
        // so "exactly one" is a real count rather than a settling race. (Connecting kicks an
        // enumeration whose own collection-reset and completion each legitimately request a paint,
        // which is correct behaviour and exactly the noise this count must not be measured against.)
        var (component, instance) = NewComponent();
        await using var _1 = component;

        // Assigned but NOT connected: the assignment is what licenses publishing (Task 6b), and it
        // requests one repaint of its own — which the 50 below then coalesce into, so "exactly one"
        // still means what it says.
        await AssignAsync(component, instance, count: 0);

        var frames = 0;
        component.FrameReady += _ => Interlocked.Increment(ref frames);

        for (var i = 0; i < 50; i++) component.RequestRepaint();
        Pump(() => Volatile.Read(ref frames) >= 1);
        Pump(() => false, iterations: 20);          // and give a second frame every chance to arrive

        Assert.Equal(1, Volatile.Read(ref frames));
    }

    /// <summary>
    /// Spec §3.3 rule 2, and the <c>bevel-voqo</c> staleness class it exists to prevent. Fix round 1:
    /// forcing the painter's brush lookup to ignore the pushed map left the whole suite green, so the
    /// single mechanism a surface HAS for staying in-skin was untested. A surface cannot inherit
    /// <c>DynamicResource</c> — measured, a detached tree resolves nothing — so a pushed token is not
    /// one option among several; it is the only one.
    /// </summary>
    [AvaloniaFact]
    public async Task A_theme_push_changes_the_painted_pixels()
    {
        // An EMPTY folder on purpose: the painted pixels are then exactly the empty-state text, whose
        // colour comes straight from the pushed Bevel.Brush.ButtonText — no thumbnails landing
        // mid-capture, and no other reason for any pixel to move.
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        var bitmap = rig.Bitmap()!;
        Pump(() => Painted(bitmap) > 0);
        Assert.True(Painted(bitmap) > 0, "nothing painted, so there is nothing to recolour");

        await PushTextColour(rig, "#FF000000", revision: 2);
        Pump(() => false, iterations: 20);
        var black = Snapshot(bitmap);

        await PushTextColour(rig, "#FFFF0000", revision: 3);
        Pump(() => !Snapshot(bitmap).SequenceEqual(black));

        Assert.False(Snapshot(bitmap).SequenceEqual(black),
            "a theme push changed not one painted pixel — the surface is ignoring the tokens it is "
            + "handed, which is the exact staleness spec §3.3 rule 2 exists to prevent");
    }

    /// <summary>
    /// WCAG 2.4.7, which the legacy XAML grid handled with a <c>:focus-visible</c> style. Fix round 1:
    /// stubbing the focus ring out (<c>if (false)</c>) left the whole suite green, so losing it would
    /// have been an invisible accessibility regression. Painter-level because it is a pure pixel
    /// question, with the wiring asserted separately by
    /// <see cref="A_focus_move_repaints_so_the_cue_is_actually_perceivable"/>.
    /// </summary>
    [AvaloniaFact]
    public void A_focused_cell_is_painted_differently_from_an_unfocused_one()
    {
        var cells = new[]
        {
            new StackCell("a.png", null, false),
            new StackCell("b.png", null, false),
        };

        var unfocused = StackGridPainter.Render(cells, -1, 1.0, Tokens("#FF000000"));
        var focused = StackGridPainter.Render(cells, 0, 1.0, Tokens("#FF000000"));
        Assert.NotNull(unfocused);
        Assert.NotNull(focused);

        Assert.False(unfocused!.Bgra.SequenceEqual(focused!.Bgra),
            "a focused cell paints identically to an unfocused one — a keyboard user has no way to "
            + "see where they are, which the legacy grid's :focus-visible style did not allow");
    }

    [AvaloniaFact]
    public async Task A_focus_move_repaints_so_the_cue_is_actually_perceivable()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(2000);
        var component = rig.Component();

        var frames = 0;
        component.FrameReady += _ => Interlocked.Increment(ref frames);

        // Wait for QUIESCENCE first, and assert it: a thumbnail landing later would otherwise hand
        // this test a frame it did nothing to earn.
        Pump(() => false, iterations: 40);
        var baseline = Volatile.Read(ref frames);
        Pump(() => false, iterations: 20);
        Assert.Equal(baseline, Volatile.Read(ref frames));

        await Send(component, rig, StackComponentManifest.PreviewsKey, "focus-right");
        Pump(() => Volatile.Read(ref frames) > baseline);

        Assert.True(Volatile.Read(ref frames) > baseline,
            "moving the focus cursor published no new frame, so the ring the painter draws never "
            + "reaches the screen");
    }

    /// <summary>
    /// Fix round 1. <see cref="StackComponent.RequestSync"/>'s doc claimed a coalescing bound its code
    /// did not keep: it copied the repaint path's single-flag idiom, which clears its mark before an
    /// <c>await</c> and therefore bounds nothing — 40 interleaved taps measured 40 enumerations at
    /// peak concurrency 2. The code was changed to match the claim rather than the claim softened,
    /// because a directory walk per tap is real off-thread work over a folder that may be large or
    /// network-backed.
    /// </summary>
    [AvaloniaFact]
    public async Task A_tap_storm_never_runs_more_than_one_enumeration_at_a_time()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(2000);
        var component = rig.Component();

        // INTERLEAVED (a dispatcher turn between taps), which is the shape that reproduced peak 2 —
        // back-to-back taps with no turn between them collapse on the request gate alone and would
        // pass even against the broken version.
        for (var i = 0; i < 40; i++)
            await Send(component, rig, StackComponentManifest.FlyoutKey, "tapped");
        Pump(() => false, iterations: 40);

        Assert.Equal(1, component.PeakSyncConcurrency);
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

    /// <summary>
    /// bevel-pka3's parity behaviour, end to end through the production path: the LEGACY flyout
    /// closed itself when a file was opened (<c>StackFileViewModel.Opened</c> told
    /// <c>StackFlyoutView</c>'s host to dismiss the popup), and after Task 7 deletes that UI the
    /// component path has to do the same — otherwise clicking a thumbnail opens the file and leaves
    /// the flyout hanging over the app that just launched, which is WORSE than what it replaces and a
    /// direct violation of bevel-5nx3's "no user-visible regression".
    ///
    /// <para>BOTH halves asserted, because asserting only the open leaves the regression uncaught —
    /// which is exactly how it was missed in Task 6. And asserted against a REAL open
    /// <c>Flyout</c>, not against the request reaching the bar: the whole chain (component →
    /// <c>ComponentRequest</c> → <c>ComponentBarHost.ApplyRequest</c> → the renderer's dismiss sink →
    /// <c>Flyout.Hide</c>) is what the user experiences, and any link of it being wrong looks
    /// identical from the component's side.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task A_tap_that_opens_a_file_also_dismisses_the_flyout_the_bar_opened()
    {
        var seeded = SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(2000);

        var window = new Window { Width = 600, Height = 400, Content = rig.Host.View };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var anchor = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window)
            .OfType<Button>().Single(b => b.Flyout is not null);
        var flyout = Assert.IsType<Avalonia.Controls.Flyout>(anchor.Flyout);
        flyout.ShowAt(anchor);
        Dispatcher.UIThread.RunJobs();
        Assert.True(flyout.IsOpen, "the premise: the stack's flyout really is open before the tap");

        await rig.Component().SendAsync(
            new ComponentInput(
                rig.Instance.InstanceId, StackComponentManifest.PreviewsKey, "tapped", CellCentre(2)),
            CancellationToken.None);

        Pump(() => rig.AppEnv.Launched.Count > 0 && !flyout.IsOpen);

        Assert.Equal(seeded[2], Assert.Single(rig.AppEnv.Launched));   // it opened the file
        Assert.False(flyout.IsOpen, "the file opened but the flyout stayed up — the legacy stack "
                                    + "dismissed it, so this is a user-visible regression");

        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// The keyboard route to the same parity behaviour: a positionless activation (Enter/Space on the
    /// focused cell) opens the file and must dismiss the flyout too. Separate from the pointer case
    /// because they go through different arms of <c>HandleSurfaceInput</c>, and a fix applied to only
    /// one of them is exactly the kind of half-done parity this task exists to close.
    /// </summary>
    [AvaloniaFact]
    public async Task A_keyboard_activation_that_opens_a_file_also_dismisses_the_flyout()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(2000);
        var component = rig.Component();

        var dismissals = new List<ComponentRequest>();
        component.RequestReceived += r => { lock (dismissals) dismissals.Add(r); };

        await Send(component, rig, StackComponentManifest.PreviewsKey, "focus-right");
        await Send(component, rig, StackComponentManifest.PreviewsKey, "tapped");

        Pump(() => rig.AppEnv.Launched.Count > 0);
        Assert.Single(rig.AppEnv.Launched);

        lock (dismissals)
        {
            var dismiss = Assert.IsType<DismissFlyoutRequest>(
                dismissals.Single(r => r is DismissFlyoutRequest));
            // The FLYOUT's key, not the surface's: the flyout to close is the one the surface is
            // inside.
            Assert.Equal(StackComponentManifest.FlyoutKey, dismiss.PrimitiveKey);
            Assert.Equal(rig.Instance.InstanceId, dismiss.InstanceId);
        }
    }

    /// <summary>bevel-aop4, end to end with real mouse input in the open flyout: dragging a cell hands
    /// the OS that cell's file and does not open it; a plain click on the same cell still opens it.</summary>
    [AvaloniaFact]
    public async Task Dragging_a_cell_out_drags_its_file_and_a_click_still_opens_it()
    {
        var seeded = SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(2000);
        var dragged = new List<string>();
        rig.Host.Surfaces.StartFileDrag = (_, items) =>
        {
            dragged.AddRange(items.Select(i => i.Path.LocalPath));
            return Task.CompletedTask;
        };

        var window = new Window { Width = 600, Height = 700, Content = rig.Host.View };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var anchor = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window)
            .OfType<Button>().Single(b => b.Flyout is not null);
        var flyout = Assert.IsType<Avalonia.Controls.Flyout>(anchor.Flyout);
        flyout.ShowAt(anchor);
        Dispatcher.UIThread.RunJobs();

        var image = Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants((Control)flyout.Content!)
            .Prepend((Control)flyout.Content!).OfType<Image>().Single(i => PrimitiveRenderer.GestureOf(i) is not null);
        var gesture = PrimitiveRenderer.GestureOf(image)!;
        var top = TopLevel.GetTopLevel(image)!;
        var bitmap = rig.Host.Surfaces.BitmapFor(rig.Instance.InstanceId, StackComponentManifest.PreviewsKey)!;
        var cell = CellCentre(2)!.Value;
        var at = image.TranslatePoint(new Avalonia.Point(
            cell.X * image.Bounds.Width / bitmap.PixelSize.Width,
            cell.Y * image.Bounds.Height / bitmap.PixelSize.Height), top)!.Value;
        var left = Avalonia.Input.RawInputModifiers.LeftMouseButton;

        top.MouseDown(at, Avalonia.Input.MouseButton.Left);
        Pump(() => gesture.IsArmed);
        Assert.True(gesture.IsArmed, "the component never named the pressed cell's file");
        top.MouseMove(at + new Avalonia.Point(2, 0), left);
        Assert.Empty(dragged);   // jitter is not a drag
        top.MouseMove(at + new Avalonia.Point(9, 0), left);
        top.MouseUp(at + new Avalonia.Point(9, 0), Avalonia.Input.MouseButton.Left);
        Pump(() => false, iterations: 20);
        Assert.Equal([seeded[2]], dragged);
        Assert.Empty(rig.AppEnv.Launched);
        Assert.True(flyout.IsOpen);

        top.MouseDown(at, Avalonia.Input.MouseButton.Left);
        top.MouseUp(at, Avalonia.Input.MouseButton.Left);
        Pump(() => rig.AppEnv.Launched.Count > 0 && !flyout.IsOpen);
        Assert.Equal(seeded[2], Assert.Single(rig.AppEnv.Launched));
        Assert.False(flyout.IsOpen);
        Assert.Single(dragged);
        window.Close();
    }

    /// <summary>bevel-7ad3, end to end with a real pointer: the cell under it is painted in the theme's
    /// selection colour and named in a tooltip, both follow it to the next cell, and both go when it
    /// leaves.</summary>
    [AvaloniaFact]
    public async Task Hovering_highlights_and_names_the_cell_under_the_pointer()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        await rig.Component().PushThemeAsync(new Dictionary<string, string>(Tokens("#FF000000"))
        {
            [Bevel.UI.ThemeTokens.BrushHighlight] = "#FF112233",
        }, 99, 1.0, CancellationToken.None);
        rig.PumpUntilPainted(2000);
        var window = new Window { Width = 600, Height = 700, Content = rig.Host.View };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var anchor = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window)
            .OfType<Button>().Single(b => b.Flyout is not null);
        var flyout = Assert.IsType<Avalonia.Controls.Flyout>(anchor.Flyout);
        flyout.ShowAt(anchor);
        Dispatcher.UIThread.RunJobs();

        var image = Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants((Control)flyout.Content!)
            .Prepend((Control)flyout.Content!).OfType<Image>().Single(i => PrimitiveRenderer.GestureOf(i) is not null);
        var top = TopLevel.GetTopLevel(image)!;
        WriteableBitmap Bitmap() => rig.Host.Surfaces.BitmapFor(rig.Instance.InstanceId, StackComponentManifest.PreviewsKey)!;
        Point At(int cell)
        {
            var c = CellCentre(cell)!.Value;
            return image.TranslatePoint(new Point(c.X * image.Bounds.Width / Bitmap().PixelSize.Width,
                c.Y * image.Bounds.Height / Bitmap().PixelSize.Height), top)!.Value;
        }
        // Two pixels inside the cell's margin: selection colour there or nothing.
        bool Lit(int cell)
        {
            var bytes = Snapshot(Bitmap());
            var x = (int)(StackGridPainter.Pad + cell % 4 * StackGridPainter.CellWidth) + 3;
            var y = (int)(StackGridPainter.Pad + cell / 4 * StackGridPainter.CellHeight) + 3;
            var i = (y * Bitmap().PixelSize.Width + x) * 4;
            return bytes.AsSpan(i, 4).SequenceEqual(new byte[] { 0x33, 0x22, 0x11, 0xFF });
        }

        Assert.False(Lit(1));
        top.MouseMove(At(1));
        await ComposedStackRig.PumpAsync(() => Lit(1) && ToolTip.GetIsOpen(image), TimeSpan.FromSeconds(5));
        Assert.True(Lit(1));
        Assert.True(ToolTip.GetIsOpen(image));
        var firstName = Assert.IsType<string>(ToolTip.GetTip(image));

        top.MouseMove(At(2));
        await ComposedStackRig.PumpAsync(() => Lit(2) && ToolTip.GetIsOpen(image) && !Equals(firstName, ToolTip.GetTip(image)), TimeSpan.FromSeconds(5));
        Assert.True(Lit(2));
        Assert.False(Lit(1));
        Assert.NotEqual(firstName, ToolTip.GetTip(image));
        Assert.True(ToolTip.GetIsOpen(image));

        top.MouseMove(new Point(-5, -5));
        await ComposedStackRig.PumpAsync(() => !Lit(2) && !ToolTip.GetIsOpen(image), TimeSpan.FromSeconds(5));
        Assert.False(Lit(2));
        Assert.False(ToolTip.GetIsOpen(image));
        window.Close();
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
        await Send(component, rig, StackComponentManifest.PreviewsKey, "focus-right");   // nothing focused yet → first cell
        await Send(component, rig, StackComponentManifest.PreviewsKey, "focus-down");    // one row down → index 0 + Columns
        await Send(component, rig, StackComponentManifest.PreviewsKey, "tapped");        // positionless: activate the focused cell

        Pump(() => rig.AppEnv.Launched.Count > 0);
        Assert.Equal(seeded[StackGridPainter.Columns], Assert.Single(rig.AppEnv.Launched));
    }

    /// <summary>What a screen reader hears for the focused cell, as last published.</summary>
    private static Func<string> SpokenCell(Rig rig)
    {
        var name = "";
        rig.Component().StateChanged += s => Volatile.Write(ref name, s.Values[StackComponentManifest.PreviewsKey]);
        return () => Volatile.Read(ref name);
    }

    [AvaloniaFact]
    public async Task Up_and_down_stop_at_the_edges_and_reach_a_short_last_row()
    {
        SeedSix();   // one full row of four, then two
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(2000);
        var spoken = SpokenCell(rig);
        async Task Press(string kind, string expected)
        {
            await Send(rig.Component(), rig, StackComponentManifest.PreviewsKey, kind);
            Pump(() => spoken().StartsWith(expected));
            Assert.StartsWith(expected, spoken());
        }
        await Press("focus-right", "a.png");
        await Press("focus-right", "b.png");
        await Press("focus-right", "c.png");
        await Press("focus-up", "c.png");
        await Press("focus-down", "f.zip");
        await Press("focus-down", "f.zip");
        await Press("focus-up", "b.png");
    }

    [AvaloniaFact]
    public async Task Focus_follows_its_file_when_a_newer_one_arrives()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(2000);
        var spoken = SpokenCell(rig);
        await Send(rig.Component(), rig, StackComponentManifest.PreviewsKey, "focus-right");
        Pump(() => spoken().StartsWith("a.png"));

        Seed("newest.png", -5);
        await Send(rig.Component(), rig, StackComponentManifest.FlyoutKey, "tapped");
        Pump(() => spoken() == "a.png (2 of 7)");
        Assert.Equal("a.png (2 of 7)", spoken());
    }

    [AvaloniaFact]
    public async Task Open_folder_closes_the_flyout()
    {
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        var dismissed = 0;
        rig.Component().RequestReceived += r => { if (r is DismissFlyoutRequest) Interlocked.Increment(ref dismissed); };
        await Send(rig.Component(), rig, StackComponentManifest.OpenFolderKey, "tapped");
        Pump(() => dismissed > 0);
        Assert.Equal(1, dismissed);
    }

    [AvaloniaFact]
    public async Task A_keyboard_activation_with_nothing_focused_opens_nothing()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        rig.PumpUntilPainted(2000);

        await Send(rig.Component(), rig, StackComponentManifest.PreviewsKey, "tapped");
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

        // Re-read per poll, never captured once: the surface SHRINKS to its content now
        // (stacks-switchover Task 6b), so the empty state's pixels land in a NEW bitmap and a
        // captured handle would never change again.
        var empty = rig.PumpUntilPaintedBelow(full);

        Assert.True(empty < full,
            $"the surface still shows {empty} painted pixels of the vanished folder's files");
        Assert.True(empty > 0,
            "the surface went completely blank — an empty hole reads as a broken component, which is "
            + "why the painter draws an explicit empty state instead");
    }

    /// <summary>
    /// Spec §6: one component's failure must not take the bar down. Fix round 1 rewrote this, because
    /// the first version COULD NOT FAIL — measured, removing the cell-bounds guard left it green, and
    /// so did removing the input handler's own catch. Two reasons, both now closed:
    ///
    /// <list type="number">
    /// <item><c>Directory.Delete</c> does not empty <c>StackViewModel.Items</c> — only a refresh
    /// does — and the refresh-triggering flyout tap came AFTER all five surface kinds. So every input
    /// ran against a fully populated list and the vanished folder was never actually in play. The
    /// refresh now happens FIRST, and the test asserts the surface really did repaint to the empty
    /// state before the barrage starts.</item>
    /// <item>The only assertion was a slot count that holds by construction. What §6 actually claims
    /// is that the component ABSORBS its own failure — so both halves are asserted: nothing escapes
    /// to the dispatcher (an escape surfaces out of <c>RunJobs</c>, failing the test), and nothing is
    /// quietly absorbed either, which is what <see cref="SwallowedLog"/> watches. A correct component
    /// does not throw on these inputs AT ALL; a guard removed anywhere in the input path turns up as
    /// a swallowed-exception line.</item>
    /// </list>
    /// </summary>
    [AvaloniaFact]
    public async Task Every_input_kind_against_a_vanished_folder_is_absorbed_by_the_component_alone()
    {
        SeedSix();
        await using var rig = new Rig(_folder, _regions);
        await rig.ApplyAsync();
        var full = rig.PumpUntilPainted(2000);
        Assert.True(full > 2000);
        var component = rig.Component();

        // Focus a cell WHILE the folder is populated, so the positionless activation below has a
        // stale index (4) to resolve against a list that by then has nothing in it.
        await Send(component, rig, StackComponentManifest.PreviewsKey, "focus-right");
        await Send(component, rig, StackComponentManifest.PreviewsKey, "focus-down");

        Directory.Delete(_folder, recursive: true);

        // THE STEP THAT MAKES THE REST OF THIS TEST MEAN ANYTHING: reach the state the inputs will
        // run against. Asserted, not assumed.
        await Send(component, rig, StackComponentManifest.FlyoutKey, "tapped");
        // Re-read per poll — the surface shrinks to its content (Task 6b), so the empty state lands
        // in a new bitmap.
        var empty = rig.PumpUntilPaintedBelow(full);
        Assert.True(empty < full,
            "the refresh never reached the surface, so the barrage below would have run against the "
            + "vanished folder's still-populated item list");

        using var swallowed = new SwallowedLog();

        foreach (var kind in new[] { "tapped", "focus-left", "focus-right", "focus-up", "focus-down" })
        {
            await Send(component, rig, StackComponentManifest.PreviewsKey, kind);
            await Send(component, rig, StackComponentManifest.PreviewsKey, kind, CellCentre(0));
            await Send(component, rig, StackComponentManifest.PreviewsKey, kind, CellCentre(15));
        }

        foreach (var key in new[]
                 {
                     StackComponentManifest.OpenFolderKey, StackComponentManifest.GlyphKey,
                     StackComponentManifest.AttentionKey, "not-a-primitive",
                 })
        {
            await Send(component, rig, key, "tapped");
        }

        Pump(() => false, iterations: 20);

        Assert.Empty(swallowed.Lines);
        Assert.Single(rig.Host.Slots);   // still exactly one live slot: nothing took the bar down

        // And still ALIVE, not merely silent: the folder coming back (a remounted volume, or the user
        // recreating it) must repaint. A component that had quietly wedged itself would stay at the
        // empty state forever and pass every assertion above.
        Directory.CreateDirectory(_folder);
        Seed("returned.png", 0);
        await Send(component, rig, StackComponentManifest.FlyoutKey, "tapped");
        // rig.Bitmap() per poll, not a captured handle: one file is still one row, but the surface is
        // free to be rebuilt at any point now that it resizes (Task 6b).
        var revived = rig.PumpUntilPainted(empty);
        Assert.True(revived > empty,
            "the component never repainted after the folder came back — it survived the barrage by "
            + "going dead, which is not what spec §6 asks for");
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

    /// <summary>
    /// The ordering half of bevel-gfsi, and the test that the Task 6b fix is REAL rather than
    /// cosmetic. <c>SurfaceHost.CreateView</c> assigns a surface's slot and region inside
    /// <c>ApplyCoreAsync</c>'s UI-thread hop, STRICTLY after <c>ConnectAsync</c> returns — so a
    /// component's very first paint genuinely has no slot to name and no region to write.
    ///
    /// <para>This component used to paper over exactly that with a 500 ms bounded retry
    /// (<c>MaxSlotWaitAttempts</c>, 10 attempts 50 ms apart) on an injected
    /// <c>Func&lt;string, uint?&gt;</c> over the bar's own <c>SurfaceHost</c> — an option no
    /// third-party process has. THE RETRY IS GONE. The assignment arriving is itself the repaint
    /// signal, so the held-back frame is not queued behind a timer at all: it is dropped, and the
    /// assignment produces a fresh one. Both halves are asserted, because asserting only the second
    /// would pass against a component that published an unslotted frame and got lucky.</para>
    ///
    /// <para>Deliberately given MORE real time (~1 s of pumping) before the assignment than the old
    /// 500 ms wait ever had: if a retry loop were still in there, this is where it would fire.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task A_frame_painted_before_the_bar_assigns_the_surface_waits_for_the_assignment()
    {
        var (component, instance) = NewComponent();
        await using var _ = component;

        var announced = new List<SurfaceFrame>();
        component.FrameReady += frame => { lock (announced) announced.Add(frame); };
        await component.ConnectAsync(instance, CancellationToken.None);

        // ~1s: the grid is painted (the enumeration's reset and completion each request a paint),
        // but there is no assignment, so there is nothing legal to publish.
        Pump(() => false, iterations: 200);
        lock (announced)
            Assert.Empty(announced);

        await AssignAsync(component, instance, count: 0, slot: 7);   // the bar has now built the view
        Pump(() => { lock (announced) return announced.Count > 0; });

        lock (announced)
        {
            // NOT Assert.Single: the assignment requests a repaint, and a coalesced repaint storm can
            // still legitimately produce more than one frame. What matters is that a frame reached
            // the bar at all, naming the slot and the device size the bar assigned.
            Assert.NotEmpty(announced);
            Assert.All(announced, frame =>
            {
                Assert.Equal(7u, frame.Slot);
                Assert.Equal(StackComponentManifest.PreviewsKey, frame.PrimitiveKey);
                Assert.Equal((uint)StackGridPainter.IntrinsicWidth, frame.Width);
                // The EMPTY folder's own height, not the manifest's four-row maximum (bevel-kn5g).
                Assert.Equal((uint)StackGridPainter.IntrinsicHeightFor(0), frame.Height);
            });
        }
    }

    /// <summary>
    /// Fix round 1, finding 2: <b><c>AssignSurfaceAsync</c> must not take
    /// <c>StackComponent._publishGate</c>.</b> <c>ComponentBarHost.ApplyRequest</c> calls it ON THE
    /// UI THREAD (an accepted resize re-assigns synchronously), and that monitor is held by
    /// <c>PublishFrame</c> across <c>SurfaceFrameBuffer.CreateOrOpen</c> — a file creation — and a
    /// ~0.5 MB <c>TryPublish</c> memcpy. CLAUDE.md's "never block the Avalonia UI thread" is
    /// unqualified, and this was a regression introduced by Task 6b itself, not an inheritance.
    ///
    /// <para>The gate is reached by reflection because that is the only way to hold it from outside
    /// while the component is otherwise idle; the alternative (racing a real publish) would assert
    /// nothing reliably. The call is made from a POOL thread on purpose: a regression then shows up
    /// as this bounded wait failing, where calling it on the test's own thread would DEADLOCK the
    /// run instead of reporting.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task Assigning_a_surface_never_waits_on_the_publish_gate()
    {
        var (component, instance) = NewComponent();
        await using var _ = component;
        await component.ConnectAsync(instance, CancellationToken.None);

        var gate = typeof(StackComponent)
            .GetField("_publishGate", System.Reflection.BindingFlags.Instance
                                      | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(component)!;

        var held = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var holder = Task.Run(() =>
        {
            lock (gate)
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        });

        try
        {
            Assert.True(held.Wait(TimeSpan.FromSeconds(5)), "the premise: the gate is held");

            var assigned = Task.Run(() => AssignAsync(component, instance, count: 0));
            Assert.True(
                assigned.Wait(TimeSpan.FromSeconds(3)),
                "AssignSurfaceAsync blocked while _publishGate was held — in production that is the "
                + "UI thread waiting on a file creation and a half-megabyte memcpy");
            await assigned;
        }
        finally
        {
            release.Set();
            await holder;
        }
    }

    /// <summary>
    /// Fix round 2 (BLOCKING): a publish already in flight when a NEWER assignment lands must be
    /// refused, not completed against its stale snapshot. Reading the snapshot outside
    /// <c>_publishGate</c> is what unblocked the UI thread in round 1, and it opened this: the
    /// publish could reach the region work believing a geometry that had since been superseded, swap
    /// the live mapping out, and — in the version that also unlinked the previous file — delete the
    /// region the component had just started writing.
    ///
    /// <para><b>Platform-independent, deliberately.</b> The WORST consequence of the hole is
    /// Unix-only (unlink of a mapped file succeeds there and fails on Windows, orphaning the bar's
    /// cached reader mapping so the surface freezes forever), and a test that reproduced the freeze
    /// would therefore be green on Windows while implying coverage. So this asserts the GUARD's own
    /// observable effect instead, which holds identically on every platform: the stale publish
    /// announces NO frame. The unlink is separately removed outright rather than guarded — see
    /// <see cref="Replacing_a_region_never_unlinks_the_previous_file_while_the_component_is_alive"/>,
    /// also platform-independent.</para>
    ///
    /// <para>Deterministic by holding the gate: the snapshot is read before the gate and the region
    /// work happens inside it, so parking a publish on the gate and delivering the newer assignment
    /// while it waits reproduces the interleaving exactly, with no timing assumptions. The control
    /// arm matters as much as the negative — a component that simply stopped publishing would
    /// satisfy the negative alone.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task A_publish_in_flight_when_a_newer_assignment_lands_is_refused()
    {
        var (component, instance) = NewComponent();
        await using var _ = component;
        await component.ConnectAsync(instance, CancellationToken.None);

        var announced = new List<SurfaceFrame>();
        component.FrameReady += f => { lock (announced) announced.Add(f); };

        // Current geometry (an empty folder's one row), slot 11. Control arm: it publishes.
        await AssignAsync(component, instance, count: 0, slot: 11);
        Pump(() => { lock (announced) return announced.Count > 0; });
        lock (announced)
        {
            Assert.NotEmpty(announced);
            Assert.All(announced, f => Assert.Equal(11u, f.Slot));
            announced.Clear();
        }

        var gate = typeof(StackComponent)
            .GetField("_publishGate", System.Reflection.BindingFlags.Instance
                                      | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(component)!;

        var held = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var holder = Task.Run(() =>
        {
            lock (gate)
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        });

        try
        {
            Assert.True(held.Wait(TimeSpan.FromSeconds(5)), "the premise: the gate is held");

            // A paint now snapshots the CURRENT assignment (slot 11) and then parks on the gate.
            component.RequestRepaint();
            Pump(() => false, iterations: 20);
            // A second first paint may have been announced just before the gate closed. Nothing can pass it now.
            lock (announced) announced.Clear();

            // The newer assignment lands while that publish is parked — same geometry so the size
            // check cannot be what refuses it, different slot so a frame published against the
            // stale snapshot is unmistakable.
            await AssignAsync(component, instance, count: 0, slot: 22);
        }
        finally
        {
            release.Set();
            await holder;
        }

        // The parked publish now proceeds — and must refuse, because its snapshot is superseded.
        Pump(() => { lock (announced) return announced.Any(f => f.Slot == 22u); });

        lock (announced)
        {
            Assert.DoesNotContain(announced, f => f.Slot == 11u);
            // And the surface is alive, not merely silent: the newer assignment's own repaint
            // publishes under the newer slot.
            Assert.Contains(announced, f => f.Slot == 22u);
        }
    }

    /// <summary>
    /// Fix round 2 (BLOCKING), the structural half: replacing a region must not unlink the previous
    /// file while this component is alive. Unlinking on the publish path cannot be made safe —
    /// the only thing that establishes "the previous region is dead" is an assignment read outside
    /// the gate, which can be stale — so every retirement is deferred to <c>DisposeAsync</c>
    /// instead of narrowing the window.
    ///
    /// <para>Platform-independent: it asserts the file is STILL THERE, which is the same on every
    /// platform, rather than reproducing the Unix-only orphaned-mapping freeze that made the hole
    /// severe. (On Windows the old code's delete failed anyway, which is precisely why a test
    /// written against the symptom would have passed here while the primary platform broke.)</para>
    /// </summary>
    [AvaloniaFact]
    public async Task Replacing_a_region_never_unlinks_the_previous_file_while_the_component_is_alive()
    {
        var (component, instance) = NewComponent();
        await using var _ = component;
        await component.ConnectAsync(instance, CancellationToken.None);

        var announced = 0;
        component.FrameReady += _ => Interlocked.Increment(ref announced);

        // Publish into geometry A (an empty folder's one row).
        await AssignAsync(component, instance, count: 0);
        Pump(() => Volatile.Read(ref announced) > 0);
        var first = Assert.Single(Directory.GetFiles(_regions));

        // Now a real geometry change. A SCALE change rather than a content change on purpose:
        // seeding files does not re-enumerate (only a refresh does), so the painted size would not
        // have moved and the publish would have been refused on size — the premise has to be driven,
        // not assumed. A pushed scale repaints immediately, by contract.
        await component.PushThemeAsync(
            Tokens("#FF000000"), revision: 2, scale: 2.0, CancellationToken.None);
        await AssignAsync(component, instance, count: 0, scale: 2.0);
        Pump(() => Directory.GetFiles(_regions).Length > 1);

        var files = Directory.GetFiles(_regions);
        Assert.Equal(2, files.Length);
        Assert.Contains(first, files);
        Assert.True(File.Exists(first),
            "the previous region was unlinked on the publish path — on Unix that orphans the bar's "
            + "cached reader mapping and the surface freezes forever, silently");
    }

    /// <summary>
    /// Fix round 3 (BLOCKING, finding G): <b>teardown must not unlink the region either.</b> Round 2
    /// moved the delete from the publish path to <c>DisposeAsync</c> on the argument that nothing is
    /// unlinked while the component is alive — true, and falsified by a third path:
    /// <c>ComponentBarHost.ApplyCoreAsync</c> disposes every channel at the top of EVERY re-apply,
    /// while the host's <c>SurfaceRegionCache</c> survives it. The rebuilt component has the same
    /// instance id and, at unchanged geometry, the same region path, so its higher-revision
    /// registration hits the path/bytes idempotency early-return — the one added as round 1's
    /// finding 3 — and the bar keeps the mapping it already holds without re-opening the file. On
    /// macOS/Linux the unlink succeeds, the replacement creates a fresh inode, and the bar reads the
    /// dead one forever.
    ///
    /// <para>Platform-independent for the same reason as its sibling: it asserts the file is STILL
    /// THERE after a dispose, not that the freeze happens (which is Unix-only — on Windows the
    /// delete fails and the bug hides, so a symptom test would be green here while the primary
    /// platform broke).</para>
    /// </summary>
    [AvaloniaFact]
    public async Task Disposing_a_component_never_unlinks_its_region_so_a_re_apply_cannot_orphan_it()
    {
        var instance = new ComponentInstance(
            ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
            new Dictionary<string, string> { [StackComponentManifest.FolderSetting] = _folder },
            Visible: true);

        string region;
        var component = new StackComponent(
            instance, new RecordingAppEnv(), new Bevel.Pal.Fake.FakeIconProvider(),
            new Bevel.Pal.Fake.FakeThumbnailProvider());
        try
        {
            var announced = 0;
            component.FrameReady += _ => Interlocked.Increment(ref announced);
            await component.ConnectAsync(instance, CancellationToken.None);
            await AssignAsync(component, instance, count: 0);
            Pump(() => Volatile.Read(ref announced) > 0);
            region = Assert.Single(Directory.GetFiles(_regions));
        }
        finally
        {
            // What a re-apply does to every channel, at the top of ApplyCoreAsync.
            await component.DisposeAsync();
        }

        Assert.True(File.Exists(region),
            "teardown unlinked the region. A re-apply tears every channel down while the host's "
            + "region cache survives, and the rebuilt component re-registers the IDENTICAL path — "
            + "so the bar keeps its mapping and, on Unix, reads an unlinked inode forever");

        // And the replacement — same instance, same geometry, as a re-apply produces — re-attaches
        // to that very file rather than needing it gone.
        await using var rebuilt = new StackComponent(
            instance, new RecordingAppEnv(), new Bevel.Pal.Fake.FakeIconProvider(),
            new Bevel.Pal.Fake.FakeThumbnailProvider());
        var reannounced = 0;
        rebuilt.FrameReady += _ => Interlocked.Increment(ref reannounced);
        await rebuilt.ConnectAsync(instance, CancellationToken.None);
        await AssignAsync(rebuilt, instance, count: 0);
        Pump(() => Volatile.Read(ref reannounced) > 0);

        Assert.True(Volatile.Read(ref reannounced) > 0, "the rebuilt component never published");
        Assert.Equal(region, Assert.Single(Directory.GetFiles(_regions)));
    }

    /// <summary>
    /// Fix round 3, finding J: the stale-assignment drop has to be DETECTABLE, which is what I was
    /// asked for in round 1 and did not deliver. It went to <c>TaskbarLog.Swallowed</c> →
    /// <c>Trace.TraceWarning</c>, and <b>no <c>TraceListener</c> is registered anywhere in this
    /// process</b> (measured by grep over <c>src/</c>), so in a shipped build it reached nothing but
    /// an attached debugger. It now goes to <c>TaskbarLog.Info</c>, the established always-on sink
    /// (stderr, plus the process log file), which this test reads back off stderr.
    /// </summary>
    [AvaloniaFact]
    public async Task A_dropped_stale_assignment_is_actually_reported()
    {
        var (component, instance) = NewComponent();
        await using var _ = component;
        await component.ConnectAsync(instance, CancellationToken.None);

        // The report is written from a POOL thread now (fix round 4, finding O: the drop happens on
        // the UI thread, so the file append must not), so the capture is WAITED FOR before stderr is
        // restored — see StderrCapture for why neither StringWriter nor TextWriter.Synchronized works.
        using var captured = new StderrCapture();

        await AssignAsync(component, instance, count: 0, revision: 9);
        await AssignAsync(component, instance, count: 0, revision: 8);   // stale

        Assert.True(captured.WaitFor("stale surface assignment"),
            $"the dropped stale assignment was never reported anywhere; captured: {captured.Text}");
    }

    /// <summary>
    /// Fix round 1, finding 1 — the PERMANENT STALL, which the reviewer reproduced and my own report
    /// had wrongly claimed was self-healing. The bar pushes assignments from two places with no
    /// ordering between them (<c>PushAssignments</c> on a pool thread after the apply's hop,
    /// <c>ApplyRequest</c>'s re-assignment on the UI thread), so a STALE one can arrive last. Before
    /// the revision field that latched the component to a geometry the bar's bitmap no longer had:
    /// every frame refused by design, and nothing re-triggered the round trip because the component
    /// only reports an intrinsic size it has not already reported. The surface stopped forever, with
    /// nothing logged.
    ///
    /// <para>Asserted on the OUTCOME, not on a log line: after the stale push the component still
    /// publishes frames at the NEWER geometry. A control arm first (the newer assignment alone
    /// publishes) so this cannot pass by the component never publishing at all.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task A_stale_assignment_arriving_last_does_not_stall_the_surface()
    {
        var (component, instance) = NewComponent();
        await using var _ = component;

        var announced = new List<SurfaceFrame>();
        component.FrameReady += f => { lock (announced) announced.Add(f); };
        await component.ConnectAsync(instance, CancellationToken.None);

        // The CURRENT geometry, revision 9: an empty folder's one row, which is what the component
        // paints. Control arm — it publishes.
        await AssignAsync(component, instance, count: 0, slot: 4, revision: 9);
        Pump(() => { lock (announced) return announced.Count > 0; });
        int afterFirst;
        lock (announced)
        {
            afterFirst = announced.Count;
            Assert.True(afterFirst > 0, "the premise: the current assignment publishes");
            Assert.All(announced, f => Assert.Equal(4u, f.Slot));
        }

        // Now a STALE push — an older revision describing the FULL four-row grid, i.e. a geometry
        // this component is not painting. Latching onto it is the stall.
        await AssignAsync(
            component, instance, count: StackViewModel.MaxItems, slot: 4, revision: 8);

        // And the surface is still alive: a focus move repaints, and that frame must still be
        // published — under the newer geometry, with the newer slot.
        component.RequestRepaint();
        Pump(() => { lock (announced) return announced.Count > afterFirst; });

        lock (announced)
        {
            Assert.True(announced.Count > afterFirst,
                "the surface published nothing after a stale assignment — it latched onto the older "
                + "geometry, which is the permanent silent stall finding 1 reproduced");
            Assert.All(announced, f =>
                Assert.Equal((uint)StackGridPainter.IntrinsicHeightFor(0), f.Height));
        }
    }

    /// <summary>
    /// The other recovery path finding 1 needs, and the one the revision check CANNOT cover: the bar
    /// never answers a size request at all (it declines a size it will not build, or the host went
    /// away mid-flight). The component's "I already reported this height" latch would then never
    /// re-ask, so the surface stalls for a different reason. <c>PublishFrame</c>'s mismatch branch
    /// clears the latch, so the next paint re-reports — asserted by watching the request actually
    /// come round again.
    /// </summary>
    [AvaloniaFact]
    public async Task A_size_request_the_bar_never_answers_is_reported_again_on_the_next_paint()
    {
        SeedSix();
        var (component, instance) = NewComponent();
        await using var _ = component;

        var sizes = new List<IntrinsicSizeRequest>();
        component.RequestReceived += r =>
        {
            if (r is IntrinsicSizeRequest s) { lock (sizes) sizes.Add(s); }
        };
        await component.ConnectAsync(instance, CancellationToken.None);

        // Deliberately assign a geometry the component will NOT paint (the full grid, against six
        // files) and never answer its request — exactly the shape of a declined resize.
        await AssignAsync(component, instance, count: StackViewModel.MaxItems);

        Pump(() => { lock (sizes) return sizes.Count >= 1; });
        int first;
        lock (sizes)
        {
            first = sizes.Count;
            Assert.True(first >= 1, "the premise: the component reported its content height once");
        }

        component.RequestRepaint();
        Pump(() => { lock (sizes) return sizes.Count > first; });

        lock (sizes)
            Assert.True(sizes.Count > first,
                "the component never re-reported its size after the bar ignored the first request — "
                + "the latch is permanent, so the surface can never recover");
    }

    /// <summary>
    /// The OTHER latch clear — the one in <c>AssignSurfaceAsync</c>, which the publish-side clear
    /// cannot stand in for. Both exist; only the publish-side one had a test, and removing the
    /// assignment-side one passed the whole suite.
    ///
    /// <para>The distinction is in the comment on that line and this test is built to match it: the
    /// publish-side clear happens AFTER the paint that would have used it, so it needs some LATER
    /// unrelated trigger to carry the re-report — and a QUIET surface produces none. An empty folder
    /// is the quietest there is: no items means no icon loads, no thumbnail arrivals, no focus moves,
    /// nothing that would repaint by accident and hide the stall. The bar's first assignment is at
    /// the manifest's DECLARED full-grid size, which an empty folder will never paint, so without the
    /// assignment-side clear the sequence is: request height once, latch it, receive the wrong
    /// geometry, repaint, decline to re-request because the latch still holds, refuse the publish on
    /// the size mismatch, clear the latch — and then stop forever, with the surface stuck at a size
    /// the component will not paint.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task An_assignment_the_component_will_not_paint_makes_it_re_report_even_on_a_quiet_surface()
    {
        // No SeedSix: an EMPTY folder, deliberately — see the doc above.
        var (component, instance) = NewComponent();
        await using var _ = component;

        var sizes = new List<IntrinsicSizeRequest>();
        component.RequestReceived += r =>
        {
            if (r is IntrinsicSizeRequest s) { lock (sizes) sizes.Add(s); }
        };
        await component.ConnectAsync(instance, CancellationToken.None);

        Pump(() => { lock (sizes) return sizes.Count >= 1; });
        int first;
        lock (sizes) first = sizes.Count;
        Assert.True(first >= 1, "the premise: the component reported its content height before any assignment");

        // The bar's first assignment is for the DECLARED size (the full 4-row grid), which an empty
        // folder never paints. Nothing else is done to this component afterwards — no repaint is
        // requested by the test, which is the whole point.
        await AssignAsync(component, instance, count: StackViewModel.MaxItems);

        Pump(() => { lock (sizes) return sizes.Count > first; });
        lock (sizes)
            Assert.True(sizes.Count > first,
                "the component never re-reported its height after being assigned a geometry it will "
                + "not paint — on a quiet surface nothing else will ever ask, so it is stuck at a "
                + "size that can never be published");
    }

    /// <summary>
    /// The other half of the same gate: an assignment for a DIFFERENT device size than the component
    /// painted at buys it nothing. This is what makes a resize and a scale change safe without any
    /// cross-process rounding agreement — a frame can only be published against the geometry the bar
    /// actually built, so the worst case is a dropped frame and a repaint, never a torn or refused
    /// blit nobody logs.
    /// </summary>
    [AvaloniaFact]
    public async Task An_assignment_for_a_different_device_size_publishes_nothing()
    {
        var (component, instance) = NewComponent();
        await using var _ = component;

        var announced = 0;
        component.FrameReady += _ => Interlocked.Increment(ref announced);
        await component.ConnectAsync(instance, CancellationToken.None);

        // An EMPTY folder paints one row; this assignment describes the full four-row grid.
        await AssignAsync(component, instance, count: StackViewModel.MaxItems);
        Pump(() => false, iterations: 60);
        Assert.Equal(0, Volatile.Read(ref announced));

        // The matching one publishes, so this is discrimination rather than a component that simply
        // never publishes.
        await AssignAsync(component, instance, count: 0);
        Pump(() => Volatile.Read(ref announced) > 0);
        Assert.True(Volatile.Read(ref announced) > 0);
    }

    /// <summary>
    /// Fix round 2: the FOURTH <c>width * height * 4</c> overflow in this codebase, after
    /// <c>MmfBgraPool.TryGet</c>, <c>PalImageBitmap</c> and <c>SurfaceFrameBuffer</c>'s reader. The
    /// guard meant to refuse an impossible scale LOUDLY computed its byte count by multiplying, and
    /// .NET's double→int conversion saturates (measured: <c>(int)1e300 == int.MaxValue</c>, on x64 as
    /// well as arm64 — this is not platform-divergent), so an infinite or merely enormous scale gave
    /// <c>DeviceSize</c> exactly <c>(int.MaxValue, int.MaxValue)</c>. <c>(long)int.MaxValue *
    /// int.MaxValue</c> fits a long at ~4.6e18; the <c>* 4</c> wraps it to <b>-17179869180</b>, so
    /// <c>negative &gt; ceiling</c> was false and the refusal branch never ran — for precisely the
    /// case its own doc named.
    /// </summary>
    [AvaloniaFact]
    public void An_impossible_scale_is_refused_instead_of_overflowing_its_own_guard()
    {
        var tokens = Tokens("#FF000000");
        var cells = new[] { new StackCell("a.png", null, false) };

        foreach (var scale in new[] { double.PositiveInfinity, 1e300, 1e9, 1e7 })
        {
            var (width, height) = StackGridPainter.DeviceSize(scale);
            // Pin the premise, so this test still means something if DeviceSize ever changes: the
            // scale really does produce a frame past the ceiling.
            Assert.True((long)width * height > StackGridPainter.MaxFramePixels,
                $"scale {scale} produced {width}x{height}, which is not past the ceiling at all");

            Assert.Null(StackGridPainter.Render(cells, -1, scale, tokens));
        }

        // And the ceiling does not refuse anything real: 4x the declared size is still ~8 Mpx.
        Assert.NotNull(StackGridPainter.Render(cells, -1, 4.0, tokens));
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
        var flyout = Assert.IsType<FlyoutPrimitive>(StackComponentManifest.Create().View[0]);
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
    /// nor a blit, only the component's own published state and frames. It starts with NO surface
    /// assignment, which is the state a real component's first paint genuinely begins in; hand it one
    /// with <see cref="AssignAsync"/> when a test needs published frames.</summary>
    private (StackComponent Component, ComponentInstance Instance) NewComponent()
    {
        var instance = new ComponentInstance(
            ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
            new Dictionary<string, string> { [StackComponentManifest.FolderSetting] = _folder },
            Visible: true);
        var component = new StackComponent(
            instance, new RecordingAppEnv(), new Bevel.Pal.Fake.FakeIconProvider(),
            new Bevel.Pal.Fake.FakeThumbnailProvider());
        return (component, instance);
    }

    /// <summary>
    /// Plays the BAR for a bare component: builds the <see cref="SurfaceAssignment"/> a real
    /// <c>SurfaceHost</c> would have produced for <paramref name="count"/> items at
    /// <paramref name="scale"/> and hands it over (stacks-switchover Task 6b). The device size is
    /// computed the same way both real sides compute it, so a frame painted for this many items at
    /// this scale is publishable against it — and a frame painted for any OTHER size is not, which is
    /// the gate that replaced the old 500 ms slot wait.
    ///
    /// <para><paramref name="revision"/> defaults to this fixture's own MONOTONIC counter, mirroring
    /// <c>SurfaceHost</c>'s (fix round 1, finding 1) — a component is required to reject an
    /// assignment that is not newer than the one it holds, so a rig that reused one number would
    /// have its second assignment correctly ignored and would look like a component bug. Pass an
    /// explicit value to play a STALE push deliberately.</para>
    /// </summary>
    private Task AssignAsync(
        StackComponent component, ComponentInstance instance, int count, double scale = 1.0,
        uint slot = 3, uint? revision = null)
    {
        var (width, height) = StackGridPainter.DeviceSizeFor(count, scale);
        return component.AssignSurfaceAsync(
            new SurfaceAssignment(
                instance.InstanceId, StackComponentManifest.PreviewsKey, slot,
                SurfaceRegions.PathFor(
                    _regions, instance.InstanceId, StackComponentManifest.PreviewsKey, width, height),
                width * height * 4, (uint)width, (uint)height,
                revision ?? ++_assignmentRevision),
            CancellationToken.None);
    }

    private uint _assignmentRevision;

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

    /// <summary>A token map carrying just the text colour the empty state and the cell labels paint
    /// with — enough for the two properties that turn on "the pushed palette reaches the pixels".</summary>
    private static Dictionary<string, string> Tokens(string trayText) => new(StringComparer.Ordinal)
    {
        ["Bevel.Brush.ButtonText"] = trayText,
        ["Bevel.Brush.ButtonShadow"] = "#FF808080",
        ["Bevel.Brush.ButtonHighlight"] = "#FFFFFFFF",
    };

    private static Task PushTextColour(Rig rig, string trayText, int revision)
        => rig.Component().PushThemeAsync(Tokens(trayText), revision, 1.0, CancellationToken.None);

    private static byte[] Snapshot(WriteableBitmap bitmap)
    {
        using var buffer = bitmap.Lock();
        // `checked`, for the shape's sake: this is the same `w * h * 4` that has produced four
        // overflow defects in this codebase, and the one site that already gets it right
        // (WindowsIconBits.Premultiply) gets it right exactly this way. Unreachable here — the
        // dimensions come from a WriteableBitmap the bar successfully allocated — but a test helper
        // that models the broken shape is a bad place to learn it from.
        var bytes = new byte[checked(bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4)];
        var stride = bitmap.PixelSize.Width * 4;
        for (var y = 0; y < bitmap.PixelSize.Height; y++)
            Marshal.Copy(buffer.Address + y * buffer.RowBytes, bytes, y * stride, stride);
        return bytes;
    }

    /// <summary>Sends one input and lets the component's posted handler run — the handler marshals to
    /// the UI thread before it touches the item collection, so nothing has happened until the
    /// dispatcher turns.</summary>
    private static async Task Send(
        StackComponent component, Rig rig, string primitiveKey, string kind, SurfacePoint? position = null)
    {
        await component.SendAsync(
            new ComponentInput(rig.Instance.InstanceId, primitiveKey, kind, position),
            CancellationToken.None);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Captures <c>TaskbarLog.Swallowed</c> lines for the duration of a block. The component is
    /// REQUIRED to absorb its own faults (spec §6), which makes "it did not crash" nearly vacuous on
    /// its own — the interesting assertion is that there was nothing to absorb, and this is the only
    /// place that distinction is observable. Filters on the sink's own prefix so unrelated trace
    /// traffic in the shared test host cannot contribute.
    /// </summary>
    private sealed class SwallowedLog : TraceListener
    {
        private const string Marker = "[Bevel.Taskbar] swallowed";
        private readonly List<string> _lines = new();

        public SwallowedLog() => Trace.Listeners.Add(this);

        public override void Write(string? message) => Capture(message);

        public override void WriteLine(string? message) => Capture(message);

        private void Capture(string? message)
        {
            if (message is null || !message.Contains(Marker, StringComparison.Ordinal)) return;
            lock (_lines) _lines.Add(message);
        }

        public IReadOnlyList<string> Lines
        {
            get { lock (_lines) return _lines.ToArray(); }
        }

        protected override void Dispose(bool disposing)
        {
            Trace.Listeners.Remove(this);
            base.Dispose(disposing);
        }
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
    /// component: a registry whose factory builds the real <see cref="StackComponent"/>, and a
    /// <see cref="SurfaceFrameReader"/> over the HOST's OWN region cache.
    ///
    /// <para>Stacks-switchover Task 6b shrank this rig, which is the point of the task. It used to
    /// inject a slot resolver over the host's <c>SurfaceHost</c> and feed a test-owned
    /// <see cref="SurfaceRegionCache"/> from the component's region announcements — two couplings no
    /// third-party process could have. Both are gone: the bar assigns the slot, names the region and
    /// tells the component through <see cref="SurfaceAssignment"/>, so the only wiring left is
    /// pointing a reader at the regions the bar itself registered.</para>
    /// </summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly BarGeometry _geometry = new(1);
        private readonly object _gate = new();
        private StackComponent? _component;

        public Rig(string folder, string regionDirectory, TaskbarButtonSize size = TaskbarButtonSize.Normal)
        {
            _geometry.SetContribution("tasks", BarGeometry.ButtonHeightFor(size));
            Instance = new ComponentInstance(
                ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
                new Dictionary<string, string> { [StackComponentManifest.FolderSetting] = folder },
                Visible: true);

            var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
            var icons = new Bevel.Pal.Fake.FakeIconProvider();
            var thumbnails = new Bevel.Pal.Fake.FakeThumbnailProvider();

            registry.Register(StackComponentManifest.Create(), instance =>
            {
                var component = new StackComponent(instance, AppEnv, icons, thumbnails);
                lock (_gate) _component = component;
                return component;
            });

            var host = new ComponentBarHost(
                registry, new ComponentHealth(), () => _geometry, regionDirectory: regionDirectory);
            // Over the HOST's own cache: the bar names every region (Task 6b), so the bar is also
            // what registers the names on the read side. Nothing else is in a position to keep the
            // naming and the mapping in agreement.
            host.FrameReader = new SurfaceFrameReader(host.Regions.Find);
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

        /// <summary>
        /// Pumps until the surface's CURRENT bitmap holds SOME painted pixels but fewer than
        /// <paramref name="below"/> — the shape "it repainted to a smaller state" needs now that a
        /// surface can shrink (stacks-switchover Task 6b): the bar replaces the bitmap on a resize,
        /// so a handle captured before the shrink never changes again, and a freshly-built
        /// replacement is momentarily blank (hence the &gt; 0 half, which is also the assertion the
        /// empty state must satisfy).
        /// </summary>
        public int PumpUntilPaintedBelow(int below)
        {
            Pump(() =>
            {
                if (Bitmap() is not { } b) return false;
                var painted = Painted(b);
                return painted > 0 && painted < below;
            });
            return Bitmap() is { } bitmap ? Painted(bitmap) : 0;
        }

        public async ValueTask DisposeAsync() => await Host.DisposeAsync();   // disposes its regions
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
