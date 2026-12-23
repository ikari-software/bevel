using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Bevel.Core.Components;

namespace Bevel.Taskbar.Components;

/// <summary>
/// One instance's place on the bar. An INERT slot renders a placeholder instead of vanishing, so
/// uninstalling and reinstalling a component does not silently reshuffle the bar, and a failed
/// component is visible rather than a gap.
/// </summary>
public sealed class ComponentSlot
{
    public string InstanceId { get; }
    public string TypeId { get; }
    public bool IsInert { get; }
    public Control Content { get; }

    private ComponentSlot(string instanceId, string typeId, bool inert, Control content)
    {
        InstanceId = instanceId;
        TypeId = typeId;
        IsInert = inert;
        Content = content;
    }

    /// <summary>
    /// A live slot rendering the component's DECLARED view (spec §3.3) — not a stringified state
    /// value, which is what this did before the renderer existed. Input is forwarded to the
    /// component as a semantic <see cref="ComponentInput"/>; the bar has already handled the gesture.
    /// </summary>
    /// <param name="effectiveSizing">The sizing to lay this slot out with — from <see
    /// cref="Bevel.Core.Components.NormalizedList.EffectiveSizing"/>, NOT <paramref name="type"/>'s
    /// declared <c>Sizing</c> (whole-branch review Fix 3). The normalizer demotes a SECOND greedy
    /// component to content sizing (spec §4.2's one-greedy rule); reading <c>type.Sizing</c> here
    /// instead silently discarded that demotion and let two greedy components both lay out greedy.
    /// </param>
    internal static ComponentSlot Local(ComponentInstance instance, Control control) =>
        new(instance.InstanceId, instance.TypeId, inert: false, control);

    /// <param name="glyphSize">The bar's current task-icon size, from <c>BarGeometry.TaskIconSize</c>,
    /// so a glyph tracks the configured button size instead of a hardcoded 16.</param>
    /// <param name="surfaces">Where a declared <c>SurfacePrimitive</c> gets its real pixel region
    /// from (Task 3). Optional — and defaulted to null rather than threaded through every existing
    /// caller — because the ONE production caller that has a bar-wide <see cref="SurfaceHost"/> is
    /// <see cref="ComponentBarHost"/>; every test that builds a slot without one still gets the
    /// honest Task 3 placeholder for any surface in the tree instead of a missing argument error.
    /// </param>
    /// <param name="targets">Where this build records which control renders which published key
    /// (Task 1), so a later <c>StateChanged</c> publish can update that control in place instead of
    /// rebuilding this slot. Optional for the same reason <paramref name="surfaces"/> is: the ONE
    /// production caller that owns a bar-wide <see cref="SlotRenderTargets"/> is
    /// <see cref="ComponentBarHost"/>; a test that builds a slot without one just gets no live
    /// updates, not a missing argument error.</param>
    public static ComponentSlot Live(
        ComponentInstance inst, ComponentManifest type, ComponentState state,
        ComponentSizing effectiveSizing, int glyphSize, Action<ComponentInput> onInput,
        SurfaceHost? surfaces = null, SlotRenderTargets? targets = null)
    {
        var content = PrimitiveRenderer.RenderAll(
            type.View, state, glyphSize,
            // Task 5 (bevel-me9b): `position` is non-null ONLY when PrimitiveRenderer's own surface
            // input handling computed one — see ComponentInput.Position's own doc. Forwarded
            // verbatim, never synthesized here: this is the ONE place a ComponentInput is actually
            // constructed, so it must not re-derive or discard what the renderer already resolved.
            (primitiveKey, kind, position) =>
                onInput(new ComponentInput(inst.InstanceId, primitiveKey, kind, position)),
            surfaces, targets);

        var host = new Border
        {
            Child = content,
            Padding = new Avalonia.Thickness(3, 1),
            VerticalAlignment = VerticalAlignment.Center,
            // NOT Focusable (fix round 1, Finding 1): each interactive primitive is now its own
            // Button inside `content`, so making the host focusable too would give a one-primitive
            // component two tab stops — one that does nothing (the host had no KeyDown/Tapped handler
            // of its own) and one that works. The host is a layout/automation-name container only.
        };
        ApplyIdentity(host, state, type);
        TaskbarComponentsPanel.SetSizing(host, effectiveSizing);
        return new ComponentSlot(inst.InstanceId, inst.TypeId, inert: false, host);
    }

    /// <summary>
    /// Sets a live slot host's accessible name and tooltip from <paramref name="state"/> — shared by
    /// <see cref="Live"/> (build time) and <c>ComponentBarHost.ApplyState</c> (a later publish, Task
    /// 1/Review Focus 4: a component may rename itself, e.g. a stack whose folder was renamed).
    ///
    /// <para>Review Focus 4: when <see cref="ComponentState.AccessibleName"/> is null or empty, the
    /// name falls back to <paramref name="type"/>'s <c>DisplayName</c> — never empty, never the raw
    /// reverse-DNS <c>TypeId</c>, for the identical reason <see cref="Inert"/>'s own fallback prefers
    /// a display name over a string like <c>run.bevel.stack</c> a screen reader should not read
    /// aloud. Unlike <see cref="Inert"/>, <paramref name="type"/> here is never null — <see
    /// cref="Live"/> is only ever called with an already-resolved manifest — so there is no further
    /// fallback to a raw id.</para>
    ///
    /// <para>The tooltip is set only when <see cref="ComponentState.Tooltip"/> is non-empty — absent
    /// rather than present-but-empty when nothing was published, so a slot with no tooltip shows
    /// none at all instead of an empty bubble.</para>
    /// </summary>
    internal static void ApplyIdentity(Control host, ComponentState state, ComponentManifest type)
    {
        var name = string.IsNullOrEmpty(state.AccessibleName) ? type.DisplayName : state.AccessibleName;
        AutomationProperties.SetName(host, name);

        if (string.IsNullOrEmpty(state.Tooltip)) ToolTip.SetTip(host, null);
        else ToolTip.SetTip(host, state.Tooltip);

        // ... and onto the thing a user actually LANDS on (Task 7 fix round 1). The host is not
        // focusable by design (see Live), so a name here alone names a container nobody can reach:
        // probed, the slot's tab stops reported an automation name of "" while the invisible
        // container held "Downloads". The legacy stacks block had no such split — the one button was
        // the one named thing, carrying both the name and the tooltip.
        //
        // Applied only where the primitive supplied no name of its own, so a self-describing
        // primitive keeps its own (the "New items" cue must not be renamed to the folder). A
        // component declaring several unnamed tab stops gets the slot's name on each, which is
        // imprecise but strictly better than several unnamed ones; a per-primitive accessible name
        // is a vocabulary question, not this fix's.
        //
        // RENAMES WORK (fix round 3). The first version skipped any child that already had a name,
        // which meant it could set a name exactly once: a folder renamed while the bar is live kept
        // its old spoken name on the only element a user can actually reach, while the unreachable
        // host container updated correctly. The marker below records which controls the SLOT named,
        // so a later publish can update exactly those and still never touch a name a primitive
        // supplied for itself.
        foreach (var child in host.GetSelfAndLogicalDescendants().OfType<Control>())
        {
            if (!child.Focusable) continue;
            var ours = child.GetValue(IdentityOwnedProperty);
            if (!ours && !string.IsNullOrEmpty(AutomationProperties.GetName(child))) continue;

            child.SetValue(IdentityOwnedProperty, true);
            AutomationProperties.SetName(child, name);
            // Symmetric with the host above: an absent tooltip is absent, not an empty bubble.
            if (string.IsNullOrEmpty(state.Tooltip)) ToolTip.SetTip(child, null);
            else ToolTip.SetTip(child, state.Tooltip);
        }
    }

    /// <summary>
    /// Marks a control whose accessible name and tooltip belong to the SLOT rather than to the
    /// primitive that built it — so <see cref="ApplyIdentity"/> can rewrite them on a later publish
    /// without ever overwriting a name a primitive supplied for itself (the attention cue's
    /// "New items"). Attached rather than a side table because the controls are rebuilt with the
    /// slot and must not outlive it in a dictionary.
    /// </summary>
    private static readonly AttachedProperty<bool> IdentityOwnedProperty =
        AvaloniaProperty.RegisterAttached<ComponentSlot, Control, bool>("IdentityOwned");

    /// <summary>
    /// A placeholder for an unresolvable, failed or quarantined component. It must be VISIBLE and
    /// keyboard-reachable, not merely present in the automation tree: a failure a sighted user
    /// cannot see and a keyboard user cannot reach is worse than a visible gap, because nobody
    /// discovers it. Hence the explicit border, the themed fill, and Focusable.
    /// </summary>
    /// <param name="type">The resolved manifest, when the type resolves (whole-branch review
    /// Fix 8). When given, the accessible name announces its <c>DisplayName</c> instead of
    /// <paramref name="inst"/>'s raw <c>TypeId</c> — a reverse-DNS string like
    /// <c>com.example.widget</c> is not something a screen reader should read aloud. Null only when
    /// the type itself could not be resolved (truly not installed), where no manifest exists to
    /// read a display name from.</param>
    public static ComponentSlot Inert(ComponentInstance inst, string reason, ComponentManifest? type = null)
    {
        var c = new Border
        {
            Width = 12,
            Height = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Avalonia.Thickness(2, 0),
            [ToolTip.TipProperty] = reason,
            // Visible, and themed — never a hardcoded colour. Bevel.Brush.ButtonShadow is the
            // existing sunken-edge token, so the placeholder reads as a recess in the bar.
            BorderThickness = new Avalonia.Thickness(1),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension(Bevel.UI.ThemeTokens.BrushButtonShadow),
            [!Border.BackgroundProperty] = new DynamicResourceExtension("Bevel.Brush.TrayWell"),
            // Tab-reachable, so a keyboard user can discover the failure and read its tooltip.
            Focusable = true,
        };
        AutomationProperties.SetName(c, $"Component unavailable: {type?.DisplayName ?? inst.TypeId}");

        // fix-wave item 4 (whole-branch review Finding 4): the name above was being SET and then filtered
        // out. A bare Border's Avalonia peer is NoneAutomationPeer, which reports
        // ControlType=None with IsControlElement=False and IsContentElement=False — probe:
        //   INERT: peer=NoneAutomationPeer ctrl=None isControl=False isContent=False
        // — and standard UIA control/content views drop such an element, so a screen reader walking
        // the tree never saw this placeholder at all. That defeats the entire purpose stated in this
        // method's own doc: a failure a sighted user cannot see and a keyboard user cannot reach is
        // worse than a visible gap, because nobody discovers it. Spec §7 ("every instance, surfaces
        // included, exposes name and role") and §6's discoverable "component failed" affordance both
        // require it to be IN the tree.
        //
        // Two attached properties, not a Border subclass: NoneAutomationPeer already consults both
        // overrides (ControlTypeOverride for the role, AccessibilityView for the control/content
        // views), verified by probe —
        //   OVERRIDE: ctrl=Text isControl=True isContent=True
        // — so the peer Avalonia already creates becomes exposed, with no new control type to keep
        // in sync. Text is the honest role: the placeholder carries a name and a tooltip and is
        // tab-reachable so the failure is discoverable, but it activates nothing, so Button would
        // promise an invoke pattern that does not exist.
        AutomationProperties.SetControlTypeOverride(c, AutomationControlType.Text);
        AutomationProperties.SetAccessibilityView(c, AccessibilityView.Content);

        TaskbarComponentsPanel.SetSizing(c, ComponentSizing.Content);
        return new ComponentSlot(inst.InstanceId, inst.TypeId, inert: true, c);
    }
}
