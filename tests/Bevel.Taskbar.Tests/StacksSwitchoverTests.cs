using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Bevel.UI;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// Stacks-switchover Task 7 (bevel-k3pr, bevel-5nx3): the stacks region is composed from the
/// component registry, through the REAL production entry point — <see cref="TaskbarView"/>'s own
/// <c>InitComponentRegion</c>/<c>ApplyComponentRegion</c> — and not from a hand-built
/// <c>ItemsControl</c>.
///
/// <para><b>Why this file exists next to <c>StackComponentTests</c>.</b> That suite proves the
/// component itself: the per-folder name, the attention cue, the painted grid, cell taps opening
/// files and dismissing the flyout. Every one of those assertions passed while the shell still
/// rendered stacks from XAML and <c>ApplyComponentRegion</c> composed an empty list, because they
/// drive the host through their own rig. What was never asserted — and what shipped broken — is the
/// WIRING: that the production view registers the real <see cref="StackComponent"/> (rather than a
/// display-only stub channel), that it attaches a <see cref="SurfaceFrameReader"/> at all (without
/// one the bar enforces frame ownership and then paints nothing, which is how production looked for
/// this feature's whole life), and that the filter hands a Stack instance to the host. These tests
/// start from a <see cref="BevelSettings"/> and a shown <see cref="TaskbarWindow"/>, the only shape
/// that can catch a missing one of those three.</para>
/// </summary>
[Collection("TaskbarTheme")]   // serialize theme-mutating tests: they share Application.Current (bevel-hd05)
public class StacksSwitchoverTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "bevel-switchover-" + Guid.NewGuid().ToString("N")[..8]);

    public StacksSwitchoverTests()
    {
        Directory.CreateDirectory(_dir);
        // The same file set the landing-page shot uses: four previewable images and two files that
        // only have a type icon, so both branches of a cell are exercised.
        var names = new[] { "sunset.png", "harbour.png", "forest.png", "bloom.png", "notes.txt", "archive.zip" };
        for (var i = 0; i < names.Length; i++)
        {
            var path = Path.Combine(_dir, names[i]);
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-i));
        }
    }

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    /// <summary>Deterministic stand-in previews plus a blank-tile icon provider — the pair
    /// <c>RenderStackGridTest</c> has always used, so the assertions need no Quick Look, no ImageIO
    /// and no fixture images. The landing-page shot uses the real platform PAL instead
    /// (<see cref="RenderStackGridRealPalTest"/>).</summary>
    private Task<(TaskbarView View, TaskbarWindow Window)> ShowBarAsync() =>
        ComposedStackRig.ShowBarAsync(
            _dir, new Bevel.Pal.Fake.FakeIconProvider(), new Bevel.Pal.Fake.FakeThumbnailProvider());

    // ── The switchover itself ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The acceptance test for spec §9's first clause. A stock settings blob — one whose
    /// <c>TaskbarComponents</c> is exactly what <see cref="TaskbarComponentsMigration"/> produces,
    /// Start and window strip and tray and clock included — composes exactly ONE slot, the Stack,
    /// and that slot is live rather than the inert placeholder a failed factory would leave.
    /// </summary>
    [AvaloniaFact]
    public async Task A_stock_component_list_composes_the_stack_and_nothing_else()
    {
        var settings = new BevelSettings { TaskbarStacks = new[] { _dir } };
        settings.TaskbarComponents = TaskbarComponentsMigration.BuildDefaultList(settings);
        Assert.True(settings.TaskbarComponents.Select(i => i.TypeId).Distinct().Count() > 1,
            "the premise: the list the filter is handed really does contain more than one type");

        var (view, window) = await ShowBarAsync();

        var slot = Assert.Single(view.ComponentHost!.Slots);
        Assert.Equal(TaskbarComponentTypes.Stack, slot.TypeId);
        Assert.False(slot.IsInert,
            "the Stack instance fell back to the inert placeholder — the real StackComponent did not start");

        window.Close();
    }

    /// <summary>
    /// Parity, capability by capability, against what the deleted hand-built block rendered: a folder
    /// glyph on the bar, a new-item cue carrying its text alternative, a per-folder accessible name
    /// and tooltip (NOT the manifest's "Folder stack", which is bevel-k3pr's own defect), a flyout
    /// holding the preview surface, and an "Open folder" row.
    /// </summary>
    [AvaloniaFact]
    public async Task The_composed_slot_carries_every_capability_the_hand_built_block_had()
    {
        var (view, window) = await ShowBarAsync();
        var slot = Assert.Single(view.ComponentHost!.Slots);
        var strip = ComposedStackRig.Strip(slot);

        // 1. A folder glyph on the bar — one that actually paints, not an empty Canvas — and it is
        //    the FLYOUT'S OWN BUTTON, not a decoration beside one. An earlier version of this test
        //    asserted the opposite (`Assert.Null(glyph.Flyout)`) and so pinned the defect in place:
        //    clicking the folder icon did nothing, which is the feature's primary interaction.
        var glyph = Assert.IsType<Button>(strip.Children[0]);
        Assert.NotEmpty(Assert.IsType<Canvas>(
            Assert.IsType<Viewbox>(Assert.IsType<GlyphIcon>(glyph.Content).Child).Child).Children);

        // 3. A PER-FOLDER accessible name and tooltip, ON THE THING A USER LANDS ON. The folder is a
        //    GUID-suffixed temp directory, so this cannot pass by accident on a name the manifest
        //    could have supplied. The slot's host carries it for the automation tree; the focusable
        //    button carries it because an unreachable container's name is not an accessible name.
        var folderName = new DirectoryInfo(_dir).Name;
        Assert.Equal(folderName, AutomationProperties.GetName(slot.Content));
        Assert.Equal(folderName, ToolTip.GetTip(slot.Content));
        Assert.NotEqual(StackComponentManifest.Create().DisplayName, AutomationProperties.GetName(slot.Content));
        Assert.True(glyph.Focusable, "the premise: the anchor is the slot's tab stop");
        Assert.Equal(folderName, AutomationProperties.GetName(glyph));
        Assert.Equal(folderName, ToolTip.GetTip(glyph));

        // 4 + 5. The flyout, the preview surface inside it at the painter's own declared width, and
        //        the "Open folder" row — stacked in a COLUMN, as the legacy flyout stacked them.
        var flyout = Assert.IsType<Flyout>(glyph.Flyout);
        var panel = Assert.IsType<StackPanel>(flyout.Content);
        Assert.Equal(Avalonia.Layout.Orientation.Vertical, panel.Orientation);
        var image = Assert.Single(panel.Children.OfType<Image>());
        Assert.Equal(StackGridPainter.IntrinsicWidth, image.Width);
        Assert.Equal("Open folder",
            Assert.IsType<TextBlock>(Assert.Single(panel.Children.OfType<Button>()).Content).Text);

        // 2. The new-item cue, with BOTH halves of its text alternative — the legacy ellipse carried
        //    an automation name and a tooltip, and a sighted mouse user only ever got the tooltip.
        //    Flipped the way the shipped feature flips it: a real filesystem event through the
        //    component's own watcher.
        var cue = Assert.IsType<ContentControl>(strip.Children[1]);
        Assert.Equal("New items", AutomationProperties.GetName(cue));
        Assert.Equal("New items", ToolTip.GetTip(cue));
        Assert.False(cue.IsVisible, "the premise: the cue is hidden until the folder changes");
        Assert.True(await ComposedStackRig.PumpForCueAsync(cue, _dir),
            "the new-item cue never became visible");

        window.Close();
    }

    /// <summary>
    /// The surface really paints in the shell. This is the assertion that fails if
    /// <c>ComponentBarHost.FrameReader</c> is left unset — which is exactly what production did
    /// before this task: every other assertion in this file still passes with no reader attached,
    /// because the bar builds the bitmap from the declared size whether or not anything is ever
    /// blitted into it.
    /// </summary>
    [AvaloniaFact]
    public async Task The_preview_surface_is_painted_by_the_shell_not_just_sized_by_it()
    {
        var (view, window) = await ShowBarAsync();
        var slot = Assert.Single(view.ComponentHost!.Slots);

        var painted = await ComposedStackRig.PumpForPaintAsync(
            view.ComponentHost!, slot.InstanceId, minimum: 2000);
        Assert.True(painted > 2000,
            $"the previews surface shows {painted} painted pixels — a blank grid passes every "
            + "structural assertion above while being completely broken");

        window.Close();
    }

    /// <summary>
    /// The grid's filenames are ANTIALIASED and set in the shell's own face — the two things a
    /// detached painter silently loses, and both of which the before/after image comparison caught.
    ///
    /// <para>A surface paints into a <see cref="Avalonia.Media.Imaging.RenderTargetBitmap"/> with a
    /// transparent backdrop, where the unspecified text-rendering mode resolves to ALIASED, and its
    /// control tree has no parent to inherit the application's font family from. The legacy flyout
    /// had neither problem because it was a real control in a real window. CLAUDE.md forbids
    /// disabling antialiasing outright, so this is a constraint test, not only a parity one.</para>
    ///
    /// <para>Measured on the published frame, not on the painter in isolation: partially-transparent
    /// pixels can only come from antialiased glyph edges here, because every other thing the grid
    /// paints — the cell frames, the preview images, the focus ring — is axis-aligned and fully
    /// opaque. With antialiasing off the count collapses to near zero.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task The_grids_filenames_are_antialiased()
    {
        var (view, window) = await ShowBarAsync();
        var slot = Assert.Single(view.ComponentHost!.Slots);
        Assert.True(
            await ComposedStackRig.PumpForPaintAsync(view.ComponentHost!, slot.InstanceId, 2000) > 2000,
            "the premise: the grid painted something");

        var bitmap = view.ComponentHost!.Surfaces.BitmapFor(
            slot.InstanceId, StackComponentManifest.PreviewsKey);
        Assert.NotNull(bitmap);
        var soft = PartiallyTransparentPixels(bitmap!);
        Assert.True(soft > 200,
            $"only {soft} partially-transparent pixels in the painted grid — its text is rendering "
            + "aliased, which is both a regression against the legacy flyout and a CLAUDE.md violation");

        window.Close();
    }

    /// <summary>
    /// A settings change must not tear the stack down. Re-applying an IDENTICAL instance list keeps
    /// the channel, the slot control, the surface bitmap and the component's own state.
    ///
    /// <para>Before this, every settings change disposed every channel and rebuilt every slot —
    /// measured <c>channelsCreated=2 sameBitmap=False sameSlotControl=False</c> on an unchanged list.
    /// The user saw the grid blank, every thumbnail re-decode, an open flyout orphaned, and the
    /// "New items" cue CLEAR, because the cue lives in the view model the discarded channel owned.
    /// The legacy <c>StacksViewModel</c> persisted across settings changes; losing an unseen
    /// attention cue is data loss, not a flicker.</para>
    ///
    /// <para>The cue is the assertion that matters most here, and it is checked LAST on purpose: the
    /// other three can be satisfied by an implementation that keeps the controls and still rebuilds
    /// the component behind them.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task Re_applying_an_unchanged_list_keeps_the_stack_alive()
    {
        var settings = new BevelSettings { TaskbarStacks = new[] { _dir } };
        settings.TaskbarComponents = TaskbarComponentsMigration.BuildDefaultList(settings);

        var (view, window) = await ShowBarAsync();
        var host = view.ComponentHost!;
        var before = Assert.Single(host.Slots);
        await ComposedStackRig.PumpForPaintAsync(host, before.InstanceId, 2000);

        var cue = Assert.IsType<ContentControl>(ComposedStackRig.Strip(before).Children[1]);
        Assert.True(await ComposedStackRig.PumpForCueAsync(cue, _dir),
            "the premise: the folder has unseen new items before the settings change");

        var bitmapBefore = host.Surfaces.BitmapFor(before.InstanceId, StackComponentManifest.PreviewsKey);
        var contentBefore = before.Content;
        Assert.NotNull(bitmapBefore);

        // The SAME list again — exactly what every settings change does (ApplyLiveSettings calls
        // ApplyComponentRegion unconditionally, whatever the setting was).
        view.ApplyComponentRegion(settings);
        await ComposedStackRig.PumpAsync(() => false, TimeSpan.FromMilliseconds(600));   // let it land

        var after = Assert.Single(host.Slots);
        Assert.Equal(before.InstanceId, after.InstanceId);
        Assert.Same(contentBefore, after.Content);
        Assert.Same(bitmapBefore, host.Surfaces.BitmapFor(after.InstanceId, StackComponentManifest.PreviewsKey));
        Assert.Same(before, after);

        // The painted pixels are still there: a surviving bitmap that got blanked would pass every
        // reference assertion above.
        Assert.True(ComposedStackRig.Painted(bitmapBefore!) > 2000,
            "the grid blanked across the re-apply even though the bitmap survived");

        // And the component behind it was never rebuilt — a fresh StackComponent starts with
        // HasNew false, so a cleared cue is the signature of a teardown.
        Assert.True(Assert.IsType<ContentControl>(ComposedStackRig.Strip(after).Children[1]).IsVisible,
            "the unseen 'New items' cue was cleared by a settings change — the component was rebuilt");

        window.Close();
    }

    /// <summary>
    /// The half of the no-teardown fix a user actually NOTICES: an open flyout survives a settings
    /// change. Every other assertion about reuse (same slot, same control, same bitmap, cue intact)
    /// passed while the panel still cleared and re-added its children — measured, mutating the panel
    /// to always rebuild passed 780/780 — because detaching and reattaching the identical control is
    /// invisible to a reference comparison and fatal to an open popup.
    /// </summary>
    [AvaloniaFact]
    public async Task A_settings_change_does_not_close_an_open_stack_flyout()
    {
        var settings = new BevelSettings { TaskbarStacks = new[] { _dir } };
        settings.TaskbarComponents = TaskbarComponentsMigration.BuildDefaultList(settings);

        var (view, window) = await ShowBarAsync();
        var host = view.ComponentHost!;
        var slot = Assert.Single(host.Slots);
        var anchor = Assert.IsType<Button>(ComposedStackRig.Strip(slot).Children[0]);
        var flyout = Assert.IsType<Flyout>(anchor.Flyout);

        flyout.ShowAt(anchor);
        Dispatcher.UIThread.RunJobs();
        Assert.True(flyout.IsOpen, "the premise: the flyout really is open before the settings change");

        view.ApplyComponentRegion(settings);
        await ComposedStackRig.PumpAsync(() => false, TimeSpan.FromMilliseconds(600));

        Assert.True(flyout.IsOpen,
            "a settings change closed the open stack flyout — the panel rebuilt its children, which "
            + "detaches and reattaches even a slot that was reused unchanged");

        flyout.Hide();
        Dispatcher.UIThread.RunJobs();
        window.Close();
    }

    /// <summary>
    /// The other half: a settings change that REALLY changes this instance still rebuilds it. A
    /// reuse check that matched everything would pass the test above and silently freeze the bar
    /// against its own settings.
    /// </summary>
    [AvaloniaFact]
    public async Task Re_applying_a_changed_instance_rebuilds_it()
    {
        var (view, window) = await ShowBarAsync();
        var host = view.ComponentHost!;
        var before = Assert.Single(host.Slots);

        var other = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(other);
        var changed = new BevelSettings
        {
            TaskbarComponents = host.Slots
                .Select(s => new ComponentInstance(
                    s.InstanceId, TaskbarComponentTypes.Stack,
                    new Dictionary<string, string> { [StackComponentManifest.FolderSetting] = other },
                    Visible: true))
                .ToArray(),
        };

        view.ApplyComponentRegion(changed);
        await ComposedStackRig.PumpAsync(
            () => host.Slots.Count == 1 && !ReferenceEquals(host.Slots[0], before),
            TimeSpan.FromSeconds(10));

        var after = Assert.Single(host.Slots);
        Assert.NotSame(before, after);
        Assert.NotSame(before.Content, after.Content);

        window.Close();
    }

    /// <summary>
    /// CLICKING THE FOLDER ICON OPENS THE STACK. The feature's primary interaction on the legacy
    /// bar, and the one the migration lost: the glyph was declared as a SIBLING of the flyout, so it
    /// hot-tracked under the pointer and did nothing, while an invisible unlabelled 16x16 button
    /// beside it was the only way in.
    ///
    /// <para>Driven through a real <c>Click</c> on the real control, not by calling
    /// <c>Flyout.ShowAt</c> — the latter passes with the glyph wired to nothing at all, which is
    /// precisely how the defect survived a full suite.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task Clicking_the_folder_glyph_opens_the_stack()
    {
        var (view, window) = await ShowBarAsync();
        var slot = Assert.Single(view.ComponentHost!.Slots);
        var glyph = Assert.IsType<Button>(ComposedStackRig.Strip(slot).Children[0]);
        Assert.IsType<GlyphIcon>(glyph.Content);   // the premise: this IS the folder icon

        var flyout = Assert.IsType<Flyout>(glyph.Flyout);
        Assert.False(flyout.IsOpen, "the premise: nothing is open yet");

        // A REAL pointer press and release on the icon's own pixels, through the headless input
        // stack — not a raised ClickEvent, which bypasses Button's own click handling and so would
        // never open a flyout no matter how the manifest is wired, and not Flyout.ShowAt, which
        // passes with the icon connected to nothing at all.
        var topLeft = glyph.TranslatePoint(default, window)!.Value;
        var centre = topLeft + new Avalonia.Point(glyph.Bounds.Width / 2, glyph.Bounds.Height / 2);
        Assert.True(glyph.Bounds.Width > 0, "the premise: the icon has realized bounds to click on");
        window.MouseDown(centre, Avalonia.Input.MouseButton.Left);
        window.MouseUp(centre, Avalonia.Input.MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.True(flyout.IsOpen,
            "clicking the folder icon did not open the stack — the icon is not the flyout's anchor");

        window.Close();
    }

    /// <summary>
    /// A keyboard user moving the focus cursor across the painted grid is ANNOUNCED, not silent
    /// (bevel-km83). The cells are pixels, so the surface's own accessible name is the only thing a
    /// screen reader can read — and with it fixed at the manifest's "Recent items" literal, a blind
    /// user could arrow across the grid and launch a file with no idea which one, while the static
    /// name made the hole look filled.
    ///
    /// <para>Asserted end to end — a real <c>focus-right</c> through the bar's own key handling, out
    /// to the automation name on the control — and asserted to CHANGE between two cells, because a
    /// name that is merely non-empty would pass while naming the wrong file forever.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task Arrowing_across_the_painted_grid_announces_which_cell_is_focused()
    {
        var (view, window) = await ShowBarAsync();
        var slot = Assert.Single(view.ComponentHost!.Slots);
        await ComposedStackRig.PumpForPaintAsync(view.ComponentHost!, slot.InstanceId, 2000);

        // Everything below goes through the automation PEER, not AutomationProperties: the property
        // being right while the peer exposes nothing is the exact false positive this repository has
        // shipped twice (ComponentSlot.Inert and the attention cue both needed a ControlTypeOverride
        // and an AccessibilityView on top of the name, because the default peer reports
        // ControlType=None and is filtered out of both UIA views). A property assertion here would
        // keep passing if SurfaceHost.CreateView stopped setting those.
        var surface = ComposedStackRig.Surface(slot);
        var peer = ComposedStackRig.Peer(surface);
        Assert.Equal(AutomationControlType.List, peer.GetAutomationControlType());
        Assert.True(peer.IsControlElement(), "the grid is filtered out of UIA's control view");
        Assert.True(peer.IsContentElement(), "the grid is filtered out of UIA's content view");
        Assert.Equal("Recent items", peer.GetName());

        var first = await ComposedStackRig.PumpForNameChangeAsync(surface, Key.Right, "Recent items");
        Assert.False(string.IsNullOrWhiteSpace(first), "the surface never announced a focused cell");
        Assert.Contains(".png", first);                 // a real filename, not a placeholder
        Assert.Contains("1 of 6", first);               // and where in the grid it sits

        var second = await ComposedStackRig.PumpForNameChangeAsync(surface, Key.Right, first);
        Assert.NotEqual(first, second);
        Assert.Contains("2 of 6", second);

        window.Close();
    }

    /// <summary>
    /// The two layout fixes the by-eye comparison found, which nothing asserted: a flyout is a
    /// COLUMN (its children rendered in the bar's horizontal flow put "Open folder" in a tall empty
    /// column beside the grid), and a separator in that column is a horizontal RULE (a divider
    /// running parallel to the stack it divides separates nothing).
    /// </summary>
    [AvaloniaFact]
    public async Task A_flyouts_rows_stack_downward_and_its_divider_runs_across_them()
    {
        var (view, window) = await ShowBarAsync();
        var slot = Assert.Single(view.ComponentHost!.Slots);
        var panel = Assert.IsType<StackPanel>(
            Assert.IsType<Flyout>(Assert.IsType<Button>(ComposedStackRig.Strip(slot).Children[0]).Flyout).Content);

        Assert.Equal(Avalonia.Layout.Orientation.Vertical, panel.Orientation);

        // The divider: a 1px-TALL rule that stretches across, not a 1px-wide hairline running down.
        var rule = Assert.Single(panel.Children.OfType<Border>());
        Assert.Equal(1, rule.Height);
        Assert.True(double.IsNaN(rule.Width), $"the divider is {rule.Width}px wide — it is a vertical hairline");
        Assert.Equal(Avalonia.Layout.HorizontalAlignment.Stretch, rule.HorizontalAlignment);

        // The rows: full width and flush left, as a Win2000-era popup row is — not centred chips.
        var row = Assert.Single(panel.Children.OfType<Button>());
        Assert.Equal(Avalonia.Layout.HorizontalAlignment.Stretch, row.HorizontalAlignment);
        Assert.Equal(Avalonia.Layout.HorizontalAlignment.Left, row.HorizontalContentAlignment);

        window.Close();
    }

    /// <summary>
    /// Opening a composed stack's flyout makes the taskbar key, and closing it gives focus back
    /// (bevel-vk4n). The hand-built stacks button did this inline in its Click handler; a component
    /// slot has no such handler, so the wiring moved to <c>TaskbarView.ScopeComponentFlyouts</c>,
    /// which runs after every apply. Without it the flyout opens and takes no keystrokes — so the
    /// keyboard navigation the component paints a focus ring for would be unreachable by pointer
    /// users who then press a key.
    /// </summary>
    [AvaloniaFact]
    public async Task Opening_a_composed_stacks_flyout_makes_the_bar_key()
    {
        var (view, window) = await ShowBarAsync();
        var slot = Assert.Single(view.ComponentHost!.Slots);
        var flyout = Assert.IsType<Flyout>(
            Assert.IsType<Button>(ComposedStackRig.Strip(slot).Children[0]).Flyout);

        Assert.False(window.IsKeyFocusAllowed, "the premise: the bar is not key before the flyout opens");
        flyout.ShowAt(ComposedStackRig.Strip(slot));
        Dispatcher.UIThread.RunJobs();
        Assert.True(flyout.IsOpen, "the premise: the flyout really opened");
        Assert.True(window.IsKeyFocusAllowed,
            "the flyout is open but the taskbar never became key — its contents take no keystrokes");

        flyout.Hide();
        Dispatcher.UIThread.RunJobs();
        Assert.False(window.IsKeyFocusAllowed, "key focus was never handed back when the flyout closed");

        window.Close();
    }

    /// <summary>
    /// The shell's UI face reaches the painter, and the painter actually uses it. Two halves,
    /// because either alone passes while the feature is broken: the bar can push the token and the
    /// painter ignore it, or the painter can read a token the bar never sends.
    ///
    /// <para>The second half is measured on pixels rather than on a property, because a detached
    /// tree's <c>FontFamily</c> can be SET and still not be what Skia rasterizes with — the only
    /// honest evidence that a face took effect is that the glyphs came out different.</para>
    /// </summary>
    [AvaloniaFact]
    public async Task The_pushed_tokens_carry_the_shell_font_and_the_painter_paints_with_it()
    {
        var (view, window) = await ShowBarAsync();
        Assert.True(
            view.ComponentHost!.LastTokens.TryGetValue(ThemeTokens.FontUI, out var face)
            && !string.IsNullOrWhiteSpace(face),
            "the bar pushed no UI font, so a surface has nothing to set its labels in: "
            + string.Join(", ", view.ComponentHost!.LastTokens.Keys));
        window.Close();

        // Same cells, same colours, same scale — only the face differs. A painter that ignores the
        // token renders both identically.
        var cells = new[]
        {
            new StackCell("sunset.png", null, false),
            new StackCell("harbour.png", null, false),
        };
        var withShellFace = StackGridPainter.Render(
            cells, -1, 1.0, new Dictionary<string, string> { [ThemeTokens.FontUI] = face! });
        var withAnother = StackGridPainter.Render(
            cells, -1, 1.0, new Dictionary<string, string> { [ThemeTokens.FontUI] = "Courier New" });
        Assert.NotNull(withShellFace);
        Assert.NotNull(withAnother);
        Assert.False(withShellFace!.Bgra.AsSpan().SequenceEqual(withAnother!.Bgra),
            "the painted grid is byte-identical under two different font families — the painter is "
            + "not using the pushed face at all");
    }

    /// <summary>
    /// A thumbnail is downscaled with the GOOD filter. The legacy flyout's preview Image carried
    /// <c>RenderOptions.BitmapInterpolationMode="HighQuality"</c>; the migrated painter inherited
    /// nothing (a detached tree inherits no render options either) and so got the cheap default —
    /// the same class of defect as the aliased text, nine lines away in the same method, which is
    /// why both now have a test.
    ///
    /// <para>Measured on PIXELS, not on the attached property: a property assertion passes if the
    /// value is set on a control the painter never renders. A fine checkerboard downscaled by
    /// averaging produces intermediate greys; nearest-neighbour can only ever emit the two source
    /// colours, so counting distinct greys separates the two filters outright.</para>
    /// </summary>
    [AvaloniaFact]
    public void A_thumbnail_is_downscaled_with_the_good_filter()
    {
        // 256x256 of 1px checks — far above the 68x64 cell, so the frame really is a downscale.
        var source = new WriteableBitmap(
            new PixelSize(256, 256), new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        using (var buffer = source.Lock())
        {
            var row = new byte[buffer.RowBytes];
            for (var y = 0; y < 256; y++)
            {
                for (var x = 0; x < 256; x++)
                {
                    var on = ((x + y) & 1) == 0;
                    row[x * 4] = row[x * 4 + 1] = row[x * 4 + 2] = on ? (byte)255 : (byte)0;
                    row[x * 4 + 3] = 255;
                }
                System.Runtime.InteropServices.Marshal.Copy(row, 0, buffer.Address + y * buffer.RowBytes, row.Length);
            }
        }

        var painted = StackGridPainter.Render(
            new[] { new StackCell("check.png", source, IsContentPreview: true) }, -1, 1.0, null);
        Assert.NotNull(painted);

        // Counted as PIXELS, not as distinct levels: a regular checkerboard averages to a nearly
        // constant mid-grey, so a good filter produces very FEW distinct values — measured, two —
        // while covering thousands of pixels with them. Nearest neighbour can only ever emit the two
        // source colours, so its intermediate-pixel count is essentially zero. (The first version of
        // this test counted levels and failed against correct code for exactly that reason.)
        var middling = 0;
        for (var i = 0; i < painted!.Bgra.Length; i += 4)
        {
            var b = painted.Bgra[i];
            if (b is > 24 and < 231 && painted.Bgra[i + 3] == 255) middling++;
        }

        Assert.True(middling > 1000,
            $"only {middling} resampled pixels in the downscaled thumbnail — it is being resampled "
            + "with the cheap filter, which the legacy flyout explicitly opted out of");
    }

    /// <summary>Pixels whose alpha is strictly between fully transparent and fully opaque.</summary>
    private static int PartiallyTransparentPixels(WriteableBitmap bitmap)
    {
        using var buffer = bitmap.Lock();
        var row = new byte[buffer.RowBytes];
        var count = 0;
        for (var y = 0; y < bitmap.PixelSize.Height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(
                buffer.Address + y * buffer.RowBytes, row, 0, row.Length);
            for (var x = 0; x < bitmap.PixelSize.Width; x++)
            {
                var a = row[x * 4 + 3];
                if (a is > 8 and < 248) count++;
            }
        }
        return count;
    }

    // ── Harvest (stacks-switchover Task 7, step 4): the after-images ─────────────────────────────

    /// <summary>
    /// Writes the composed bar region and the composed flyout to PNG, for the by-eye comparison
    /// against the pre-switchover harvest. Env-gated output like every other harvesting test here;
    /// with no directory set it still runs and still asserts, it just writes to temp.
    /// </summary>
    [AvaloniaFact]
    public async Task Harvest_the_composed_region_and_flyout()
    {
        // The PLATFORM's own icon provider, not the Fake one the assertions use: the two cells with
        // no decodable preview fall back to the file's type icon, and a transparent Fake tile would
        // make the harvested image claim a blank where the shell shows a real icon. The thumbnail
        // side stays Fake so the image cells are deterministic on every platform.
        var (view, window) = await ComposedStackRig.ShowBarAsync(
            _dir, PlatformIcons(), new Bevel.Pal.Fake.FakeThumbnailProvider());
        var host = view.ComponentHost!;
        var slot = Assert.Single(host.Slots);
        var strip = ComposedStackRig.Strip(slot);

        Assert.True(
            await ComposedStackRig.PumpForCueAsync(
                Assert.IsType<ContentControl>(strip.Children[1]), _dir),
            "the new-item cue never became visible, so the harvested bar image would not be comparable");
        var painted = await ComposedStackRig.PumpForPaintAsync(host, slot.InstanceId, minimum: 2000);
        Assert.True(painted > 2000, $"only {painted} painted pixels in the grid");

        // The bar region, zoomed: a 16px glyph plus its cue is unreadable at 1x, and the comparison
        // is the whole point of the harvest.
        const int zoom = 6;
        var logical = ComposedStackRig.Capture(window).PixelSize;
        var tl = slot.Content.TranslatePoint(default, window)!.Value;
        var rect = new PixelRect(
            (int)((tl.X - 10) * zoom), 0,
            (int)((slot.Content.Bounds.Width + 20) * zoom), logical.Height * zoom);
        ComposedStackRig.Crop(ComposedStackRig.RenderScaled(window, logical, zoom), rect)
            .Save(Out("after-bar.png"));

        // The flyout at 1:1 — the surface is a BITMAP, so re-rendering its window at 2x would
        // upscale the component's own pixels and show blur the product does not have (at a real 2x
        // the bar pushes scale 2.0 and the painter rasterizes at device size).
        var flyoutWindow = ComposedStackRig.ShowFlyoutContent(slot);
        var frame = ComposedStackRig.Capture(flyoutWindow);
        frame.Save(Out("after-flyout.png"));
        Console.WriteLine($"[after] flyout size={frame.PixelSize} painted={painted}");
        Console.WriteLine($"[after] slot footprint={slot.Content.Bounds.Width}x{slot.Content.Bounds.Height} logical px; "
            + $"children={strip.Children.Count}, tab stops="
            + strip.Children.OfType<Control>().Count(c => c.Focusable));
        Console.WriteLine("[after] tokens=" + string.Join(", ", host.LastTokens.Select(kv => $"{kv.Key}={kv.Value}")));

        flyoutWindow.Close();
        window.Close();
    }

    /// <summary>The icon provider the shell would really bind on this platform (CompositionRoot's
    /// own choice), falling back to the Fake one where there is no native implementation.</summary>
    private static Bevel.Pal.Abstractions.IIconProvider PlatformIcons()
    {
        if (OperatingSystem.IsWindows()) return new Bevel.Pal.Windows.WindowsIconProvider();
        if (OperatingSystem.IsMacOS()) return new Bevel.Pal.MacOS.MacOSIconProvider();
        return new Bevel.Pal.Fake.FakeIconProvider();
    }

    private static string Out(string name)
    {
        var dir = Environment.GetEnvironmentVariable("BEVEL_SWITCHOVER_OUT") ?? Path.GetTempPath();
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }
}
