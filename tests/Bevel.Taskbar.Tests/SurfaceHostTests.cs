using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// bevel-aqr7 Task 15: a surface degrades ONLY inside its own region, and only if it still carries
/// its accessible identity and repaints on a theme switch. Without the theme push a surface goes
/// stale on every switch — which is bevel-voqo exactly.
/// </summary>
[Collection("TaskbarTheme")]
public class SurfaceHostTests
{
    private static SurfacePrimitive Face() =>
        new("face", 32, 16, AccessibleName: "Clock face", AccessibleRole: "Image");

    [AvaloniaFact]
    public void A_surface_view_carries_its_declared_accessible_name()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var view = host.CreateView(Face(), "inst-a");
        Assert.Equal("Clock face", AutomationProperties.GetName(view));
    }

    /// <summary>
    /// fix-wave item 3 (whole-branch review Finding 3). Spec §3.3 makes "must declare accessible NAME AND
    /// ROLE" mandatory and validation-enforced on every surface; the renderer collapsed every role
    /// that was not the literal string <c>"Image"</c> to <c>Custom</c>, so the one manifest that
    /// ships — <c>StackComponentManifest</c>, whose surface declares <c>"List"</c> — lost its role.
    /// No test anywhere asserted a surface's role before this one: <c>SurfaceHostTests</c>,
    /// <c>SurfaceFrameTests</c> and <c>TaskbarAccessibilityTests</c> all asserted only the NAME.
    ///
    /// <para>Asserted through the real automation peer, not the attached property, so a mapping that
    /// set the property but could not be read back by UIA would still fail.</para>
    /// </summary>
    [AvaloniaTheory]
    [InlineData("Image", AutomationControlType.Image)]
    [InlineData("List", AutomationControlType.List)]          // the shipped manifest's role
    [InlineData("list", AutomationControlType.List)]          // manifests are hand-authored text
    [InlineData("Group", AutomationControlType.Group)]
    [InlineData("Text", AutomationControlType.Text)]
    [InlineData("DataGrid", AutomationControlType.DataGrid)]
    // Unrecognised, and the three shapes Enum.TryParse would otherwise wave through. Custom is the
    // deliberate fallback (see SurfaceHost.RoleOf): the validator already rejects an EMPTY role, so
    // anything here is a typo or a newer contract version, and Custom is UIA's own "type this client
    // does not model" while keeping the surface in the control view.
    [InlineData("Nonsense", AutomationControlType.Custom)]
    [InlineData("11", AutomationControlType.Custom)]
    // Enum.TryParse combines a comma list BITWISE even on a non-flags enum, and Enum.IsDefined then
    // accepts the result: this one really did resolve to ListItem (Image | Button == 9) before the
    // letters-only narrowing. Not a privilege escalation — "ListItem" is a declarable role anyway —
    // but a typo must not silently land on an UNRELATED role, and the comma form would otherwise
    // route around the "None" refusal below.
    [InlineData("Image,Button", AutomationControlType.Custom)]
    [InlineData(" List", AutomationControlType.Custom)]
    // "None" is the refusal with real teeth. ControlType=None is what makes UIA filter an element out
    // of the control AND content views entirely (fix-wave item 4 measured that for the inert
    // placeholder), so declaring it would let a surface make itself invisible to assistive technology
    // while still painting pixels — precisely the §3.3-rule-1 hole.
    [InlineData("None", AutomationControlType.Custom)]
    public void A_surfaces_declared_role_reaches_its_automation_peer(string declared, AutomationControlType expected)
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var view = host.CreateView(
            new SurfacePrimitive("previews", 8, 8, "Recent items", declared), "inst-role-" + declared);

        var peer = ControlAutomationPeer.CreatePeerForElement(view);
        Assert.NotNull(peer);
        Assert.Equal(expected, peer!.GetAutomationControlType());
    }

    /// <summary>
    /// Finding 3, through the SHIPPED manifest rather than a literal — the regression that actually
    /// happened. <c>StackComponentManifest</c> declares <c>SurfacePrimitive("previews", 320, 98,
    /// "Recent items", "List")</c>; a mapping that handles only "Image" renders this as Custom.
    /// </summary>
    [AvaloniaFact]
    public void The_shipped_stack_manifests_surface_keeps_its_declared_List_role()
    {
        var surface = StackComponentManifest.Create().View
            .OfType<FlyoutPrimitive>().Single()
            .Children.OfType<SurfacePrimitive>().Single();
        Assert.Equal("List", surface.AccessibleRole);   // the manifest really does declare it

        var host = new SurfaceHost(new SurfaceOwnership());
        var peer = ControlAutomationPeer.CreatePeerForElement(host.CreateView(surface, "inst-stack"));
        Assert.NotNull(peer);
        Assert.Equal(AutomationControlType.List, peer!.GetAutomationControlType());
        Assert.Equal("Recent items", peer.GetName());
        Assert.True(peer.IsControlElement());   // and still in UIA's control view
    }

    [AvaloniaFact]
    public void A_surface_view_honours_its_declared_intrinsic_size()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var view = host.CreateView(Face(), "inst-a");
        Assert.Equal(32, view.Width);
        Assert.Equal(16, view.Height);
    }

    // Stacks-switchover Task 4, closing the scale bead: spec §3.3 rule 3 — a surface "declares
    // intrinsic size, honours the scale it is handed, never positions itself." Regression guard for
    // every EXISTING caller that never sets Scale: before this task CreateView hardcoded 96 dpi,
    // which is exactly what Scale's 1.0 default reproduces.
    [AvaloniaFact]
    public void A_default_scale_of_one_builds_the_bitmap_at_the_previously_hardcoded_1x_size()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        host.CreateView(Face(), "inst-a");

        var bitmap = host.BitmapFor("inst-a", "face")!;
        Assert.Equal(32, bitmap.PixelSize.Width);
        Assert.Equal(16, bitmap.PixelSize.Height);
    }

    /// <summary>
    /// The core of Task 4: at a non-1.0 scale, the component paints <c>intrinsic * scale</c> DEVICE
    /// pixels (<see cref="SurfaceHost.BitmapFor"/>'s <c>PixelSize</c>) while the BAR still lays out
    /// <c>intrinsic</c> LOGICAL units (the view's own <c>Width</c>/<c>Height</c> — what
    /// <c>ComponentBarHost</c>/<c>BarGeometry</c> measure against). Get the two backwards — scale
    /// the LOGICAL size instead of the device one, or leave the bitmap at 1x — and either this
    /// surface is laid out at the wrong size on screen, or it paints soft on a HiDPI display, which
    /// is the exact regression this task exists to close.
    /// </summary>
    [AvaloniaFact]
    public void A_surface_bitmap_is_built_at_intrinsic_times_scale_device_pixels()
    {
        var host = new SurfaceHost(new SurfaceOwnership()) { Scale = 2.0 };
        var view = host.CreateView(Face(), "inst-a");   // Face(): 32x16 intrinsic

        Assert.Equal(32, view.Width);    // logical — unchanged by scale
        Assert.Equal(16, view.Height);

        var bitmap = host.BitmapFor("inst-a", "face")!;
        Assert.Equal(64, bitmap.PixelSize.Width);    // device — intrinsic * scale
        Assert.Equal(32, bitmap.PixelSize.Height);
    }

    // A non-integer intrinsic*scale product (98 * 1.25 == 122.5) must still produce a buildable
    // bitmap rather than throwing, and must round by a rule a third-party component can replicate
    // exactly (the .proto's own doc on ThemePush.scale names it: Math.Round's default, banker's/
    // to-even rounding — 122.5 rounds to 122, the nearer EVEN integer, not 123).
    [AvaloniaFact]
    public void A_non_integer_device_size_rounds_to_even_rather_than_throwing()
    {
        var host = new SurfaceHost(new SurfaceOwnership()) { Scale = 1.25 };
        host.CreateView(new SurfacePrimitive("previews", 98, 16, "Recent items", "List"), "inst-a");

        var bitmap = host.BitmapFor("inst-a", "previews")!;
        Assert.Equal(122, bitmap.PixelSize.Width);     // 98 * 1.25 == 122.5 -> 122 (round-to-even)
        Assert.Equal(20, bitmap.PixelSize.Height);     // 16 * 1.25 == 20, exact
    }

    /// <summary>
    /// Fix round 1, item 1 — the bitmap-rebuild half. A surface created at the OLD scale has a
    /// bitmap built at the OLD device size; a later scale change must REBUILD it, or the component
    /// — now told the new scale via the same PushThemeAsync a theme switch uses — paints a frame at
    /// the new size that <see cref="SurfaceFrameReader"/>'s size check refuses forever, silently.
    /// <see cref="SurfaceHost.PushTheme"/> is the hook: it already runs on the UI thread (the same
    /// contract <see cref="SurfaceHost.CreateView"/> has) on every theme/colourway/scale change.
    /// </summary>
    [AvaloniaFact]
    public void Pushing_a_theme_after_a_scale_change_rebuilds_an_already_created_surfaces_bitmap()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var view = host.CreateView(Face(), "inst-a");   // Face(): 32x16 intrinsic, built at scale 1.0
        var before = host.BitmapFor("inst-a", "face")!;
        Assert.Equal(32, before.PixelSize.Width);
        Assert.Equal(16, before.PixelSize.Height);

        host.Scale = 2.0;
        host.PushTheme(new Dictionary<string, string>());   // the call OnThemeChanged already makes

        var after = host.BitmapFor("inst-a", "face")!;
        Assert.NotSame(before, after);                 // a NEW bitmap, not the old one resized in place
        Assert.Equal(64, after.PixelSize.Width);
        Assert.Equal(32, after.PixelSize.Height);

        // The Image control itself stays the SAME instance (rebuilding a slot would discard focus,
        // close an open flyout — ComponentBarHost's own doc on this) — only its Source changes, and
        // its logical Width/Height (what the bar's layout measures against) are untouched by scale.
        Assert.Same(host.ImageFor("inst-a", "face"), view);
        Assert.Same(after, ((Image)view).Source);
        Assert.Equal(32, view.Width);
        Assert.Equal(16, view.Height);
    }

    // The common-path counterpart: an ORDINARY theme switch (scale unchanged) must NOT replace an
    // already-correctly-sized bitmap — rebuilding on every push, not just a scale change, would be
    // wasted allocation on every theme/colourway switch for zero behavioural gain.
    [AvaloniaFact]
    public void Pushing_a_theme_with_no_scale_change_leaves_an_existing_bitmap_alone()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        host.CreateView(Face(), "inst-a");
        var before = host.BitmapFor("inst-a", "face")!;

        host.PushTheme(new Dictionary<string, string>());   // same scale (default 1.0) as CreateView

        Assert.Same(before, host.BitmapFor("inst-a", "face"));
    }

    [AvaloniaFact]
    public void Only_the_owning_instance_may_publish_a_frame()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        host.CreateView(Face(), "inst-a");
        host.CreateView(Face(), "inst-b");

        Assert.True(host.TryAcceptFrame("inst-a", host.SlotOf("inst-a", "face"), 1));
        Assert.False(host.TryAcceptFrame("inst-b", host.SlotOf("inst-a", "face"), 1));
    }

    [AvaloniaFact]
    public void A_stale_frame_number_is_refused()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        host.CreateView(Face(), "inst-a");
        var slot = host.SlotOf("inst-a", "face");

        Assert.True(host.TryAcceptFrame("inst-a", slot, 5));
        Assert.False(host.TryAcceptFrame("inst-a", slot, 4));   // out-of-order delivery
    }

    // Spec §6: a component dying mid-frame must not leave its last image on screen forever.
    [AvaloniaFact]
    public void Marking_inert_refuses_further_frames_from_that_instance()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        host.CreateView(Face(), "inst-a");
        var slot = host.SlotOf("inst-a", "face");

        host.MarkInert("inst-a");
        Assert.False(host.TryAcceptFrame("inst-a", slot, 1));
    }

    // The bevel-voqo regression guard: a theme switch must bump the revision components observe,
    // or every surface keeps painting the old palette.
    [AvaloniaFact]
    public void Pushing_a_theme_bumps_the_revision_components_observe()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var before = host.Revision;
        host.PushTheme(new Dictionary<string, string> { ["Bevel.Brush.TaskbarBackground"] = "#FFD4D0C8" });
        Assert.True(host.Revision > before);
    }

    [AvaloniaFact]
    public void Pushing_a_theme_twice_bumps_twice_so_a_colourway_re_hue_is_not_coalesced_away()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        host.PushTheme(new Dictionary<string, string> { ["x"] = "#FF000000" });
        var mid = host.Revision;
        host.PushTheme(new Dictionary<string, string> { ["x"] = "#FFFFFFFF" });
        Assert.True(host.Revision > mid);
    }
}
