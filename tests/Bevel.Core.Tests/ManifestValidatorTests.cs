using System.Collections.Generic;
using System.Linq;
using Bevel.Core.Components;
using Xunit;

namespace Bevel.Core.Tests;

/// <summary>
/// bevel-aqr7 Task 2: validation rejects the COMPONENT, never the bar. Every case here must
/// produce errors rather than an exception, because an invalid third-party manifest must not be
/// able to take the shell down.
/// </summary>
public class ManifestValidatorTests
{
    private static ComponentManifest Clock(params ComponentPrimitive[] view) => new(
        Id: "run.bevel.clock",
        ContractVersion: ManifestValidator.CurrentContractVersion,
        DisplayName: "Clock",
        Description: "Shows the time",
        MultiInstance: true,
        Sizing: ComponentSizing.Content,
        RequiresCapability: null,
        SettingsSchema: new[]
        {
            new ComponentSettingsField("showSeconds", ComponentFieldKind.Bool, "Show seconds", "false", null, null),
        },
        View: view.Length == 0 ? new ComponentPrimitive[] { new LabelPrimitive("time", "Time") } : view);

    [Fact]
    public void A_well_formed_manifest_validates()
        => Assert.True(ManifestValidator.Validate(Clock()).IsValid);

    [Fact]
    public void A_future_contract_version_is_rejected()
    {
        var m = Clock() with { ContractVersion = ManifestValidator.CurrentContractVersion + 1 };
        var r = ManifestValidator.Validate(m);
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("contractVersion"));
    }

    [Fact]
    public void A_surface_without_an_accessible_name_is_rejected()
    {
        var m = Clock(new SurfacePrimitive("face", 32, 16, AccessibleName: "", AccessibleRole: "Image"));
        var r = ManifestValidator.Validate(m);
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("accessible name"));
    }

    [Fact]
    public void A_surface_without_an_accessible_role_is_rejected()
    {
        var m = Clock(new SurfacePrimitive("face", 32, 16, AccessibleName: "Clock face", AccessibleRole: ""));
        var r = ManifestValidator.Validate(m);
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("accessible role"));
    }

    // Task 3 (bevel-k3pr): AttentionPrimitive carries the same mandatory-accessible-name obligation
    // as SurfacePrimitive, and for the same reason — a purely visual cue is invisible to assistive
    // technology, and the legacy "New items" dot it replaces has a text alternative today.
    [Fact]
    public void An_attention_cue_without_an_accessible_name_is_rejected()
    {
        var m = Clock(new AttentionPrimitive("hasNew", AccessibleName: ""));
        var r = ManifestValidator.Validate(m);
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("accessible name"));
    }

    [Fact]
    public void An_attention_cue_with_an_accessible_name_validates()
        => Assert.True(ManifestValidator.Validate(Clock(new AttentionPrimitive("hasNew", "New items"))).IsValid);

    // Stacks-switchover Task 7: a flyout may declare the presentation of its own anchor, so that
    // clicking the icon opens the popup rather than a separate invisible button beside it.
    [Fact]
    public void A_flyout_anchor_carries_its_own_types_obligations()
    {
        // An unnamed attention cue is exactly as inaccessible as an anchor as it is as a sibling —
        // a validator that only walked Children would wave this through.
        var m = Clock(new FlyoutPrimitive(
            "grid",
            new ComponentPrimitive[] { new LabelPrimitive("l", "L") },
            Anchor: new AttentionPrimitive("cue", AccessibleName: "")));

        var r = ManifestValidator.Validate(m);
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("accessible name"));
    }

    [Fact]
    public void A_flyout_cannot_anchor_itself_on_another_flyout()
    {
        var m = Clock(new FlyoutPrimitive(
            "outer",
            new ComponentPrimitive[] { new LabelPrimitive("l", "L") },
            Anchor: new FlyoutPrimitive("inner", new ComponentPrimitive[] { new LabelPrimitive("m", "M") })));

        var r = ManifestValidator.Validate(m);
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("anchor"));
    }

    // Key uniqueness across the WHOLE view. A key is the address a published value is routed to —
    // the bar keeps one render target per (instance, key) — so a duplicate means the second
    // registration silently replaces the first and one primitive stops responding to publishes
    // entirely. The anchor made this newly reachable: an anchor is declared INSIDE its own flyout,
    // so sharing the flyout's key reads naturally and used to validate clean, after which the
    // flyout's dismiss sink was the one that lost.
    [Fact]
    public void An_anchor_sharing_its_own_flyouts_key_is_rejected()
    {
        var m = Clock(new FlyoutPrimitive(
            "grid",
            new ComponentPrimitive[] { new LabelPrimitive("l", "L") },
            Anchor: new GlyphPrimitive("grid", "folder")));

        var r = ManifestValidator.Validate(m);
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("duplicate primitive key") && e.Contains("grid"));
    }

    [Fact]
    public void Two_siblings_sharing_a_key_are_rejected()
    {
        var m = Clock(new LabelPrimitive("dup", "A"), new LabelPrimitive("dup", "B"));
        var r = ManifestValidator.Validate(m);
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("duplicate primitive key") && e.Contains("dup"));
    }

    [Fact]
    public void A_key_reused_inside_a_nested_flyout_is_rejected()
    {
        var m = Clock(
            new LabelPrimitive("dup", "A"),
            new FlyoutPrimitive("grid", new ComponentPrimitive[] { new LabelPrimitive("dup", "B") }));

        var r = ManifestValidator.Validate(m);
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, e => e.Contains("duplicate primitive key"));
    }

    // The shipping manifest must satisfy the rule it motivated, not merely be able to.
    [Fact]
    public void The_stack_manifests_own_keys_are_unique()
        => Assert.DoesNotContain(
            ManifestValidator.Validate(Clock(new FlyoutPrimitive(
                "grid",
                new ComponentPrimitive[]
                {
                    new SurfacePrimitive("previews", 10, 10, "Recent items", "List"),
                    new SeparatorPrimitive("divider"),
                    new LabelPrimitive("open", "Open folder"),
                },
                Anchor: new GlyphPrimitive("icon", "folder")))).Errors,
            e => e.Contains("duplicate"));

    [Fact]
    public void A_flyout_with_a_well_formed_anchor_validates()
        => Assert.True(ManifestValidator.Validate(Clock(new FlyoutPrimitive(
            "grid",
            new ComponentPrimitive[] { new LabelPrimitive("l", "L") },
            Anchor: new GlyphPrimitive("icon", "folder")))).IsValid);

    [Fact]
    public void An_empty_id_is_rejected()
        => Assert.False(ManifestValidator.Validate(Clock() with { Id = "" }).IsValid);

    [Fact]
    public void Duplicate_settings_field_keys_are_rejected()
    {
        var dup = new ComponentSettingsField("showSeconds", ComponentFieldKind.Bool, "Again", "true", null, null);
        var m = Clock() with { SettingsSchema = Clock().SettingsSchema.Append(dup).ToArray() };
        Assert.False(ManifestValidator.Validate(m).IsValid);
    }

    [Fact]
    public void Validation_never_throws_on_a_null_view_or_schema()
    {
        var m = Clock() with { View = null!, SettingsSchema = null! };
        var r = ManifestValidator.Validate(m);   // must not throw
        Assert.False(r.IsValid);
    }
}
