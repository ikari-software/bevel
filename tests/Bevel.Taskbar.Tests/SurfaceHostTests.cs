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
