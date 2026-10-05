using Bevel.Core.Components;

namespace Bevel.Taskbar.Components;

/// <summary>
/// The Downloads stack as a component, and the contract's first proof. Chosen as the precursor because
/// it already exercises every hard part: multi-instance (TaskbarStacks was a string[]), per-instance
/// runtime state (one PreviewLoader per stack, so caches never evict each other), a real flyout, and
/// decoded content previews as the natural first `surface`.
///
/// <para>Stacks-switchover Task 6 completed the declared tree against what the legacy
/// <c>TaskbarView.axaml</c> stacks block used to render (the four gaps bevel-5nx3 enumerated): the
/// folder glyph, the boolean "New items" attention cue the legacy 6px ellipse became, the preview
/// surface, and the "Open folder" row. Task 7 then deleted that block — this declaration is now the
/// ONLY description of what a stack looks like on the bar. <see cref="StackComponent"/> is the component that fills it;
/// the keys below are shared between the two so a published value and the primitive it lands on can
/// never drift apart.</para>
/// </summary>
public static class StackComponentManifest
{
    /// <summary>The folder glyph. Vector, per CLAUDE.md — the legacy block's per-folder
    /// <c>IIconProvider</c> bitmap was the exception, and losing per-folder visual distinction is a
    /// design question rather than a regression (bevel-5nx3's own note).</summary>
    public const string GlyphKey = "icon";

    /// <summary>The boolean attention cue. Published as "true"/"false" — <c>PrimitiveRenderer</c>'s
    /// single definition of truthy is <c>bool.TryParse</c>.</summary>
    public const string AttentionKey = "hasNew";

    /// <summary>The flyout anchor. Tapping it is also the stack's "mark seen + refresh" signal, which
    /// is exactly what opening the legacy flyout did.</summary>
    public const string FlyoutKey = "grid";

    /// <summary>The preview grid's surface — the one primitive whose pixels the component paints.</summary>
    public const string PreviewsKey = "previews";

    /// <summary>The "Open folder" row inside the flyout.</summary>
    public const string OpenFolderKey = "open";

    public const string FolderSetting = "folder";
    public const string MaxItemsSetting = "maxItems";

    public static ComponentManifest Create() => new(
        Id: TaskbarComponentTypes.Stack,
        ContractVersion: ManifestValidator.CurrentContractVersion,
        DisplayName: "Folder stack",
        Description: "A folder's most recent contents, as a grid flyout.",
        MultiInstance: true,
        Sizing: ComponentSizing.Content,
        RequiresCapability: null,
        SettingsSchema: new[]
        {
            new ComponentSettingsField(FolderSetting, ComponentFieldKind.Path, "Folder", "", null, null),
            new ComponentSettingsField(MaxItemsSetting, ComponentFieldKind.Int, "Items shown", "16", null, (1, 64)),
        },
        View: new ComponentPrimitive[]
        {
            // The folder glyph is the flyout's ANCHOR, not a sibling of it (Task 7 fix round 1):
            // clicking the folder icon is how you open a stack, and that only works if the icon is
            // the popup's own button. Declared as a sibling — which is how the migration first
            // shipped — the icon hot-tracked and did nothing, while an invisible unlabelled 16x16
            // button beside it was the only way in. One button, the icon inside it, the popup
            // hanging off it: the legacy arrangement exactly.
            new FlyoutPrimitive(FlyoutKey, new ComponentPrimitive[]
            {
                // Intrinsic size comes from the painter's own cell geometry, not a literal: the grid
                // is 4 columns x 4 rows of 78x98 cells (StackViewModel.MaxItems items), and a surface
                // whose declared box disagrees with what the component paints has every frame refused.
                new SurfacePrimitive(
                    PreviewsKey, StackGridPainter.IntrinsicWidth, StackGridPainter.IntrinsicHeight,
                    "Recent items", "List"),
                new SeparatorPrimitive("divider"),
                // A label, which PrimitiveRenderer wraps in the bar's own themed Button — so the row
                // gets the active skin's hover, focus adorner and Space/Enter activation for free,
                // rather than the component shipping a second button treatment of its own.
                new LabelPrimitive(OpenFolderKey, "Open folder"),
            },
            Anchor: new GlyphPrimitive(GlyphKey, "folder")),
            // The legacy cue's text alternative, verbatim: AT users hear "New items" today and the
            // migration must not take that away (ManifestValidator enforces a non-empty name here).
            // Still a sibling, as the legacy dot was a sibling of the icon inside the button — it is
            // a passive indicator, never a click target, so it must not be the thing a click lands on.
            new AttentionPrimitive(AttentionKey, "New items"),
        });
}
