using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Bevel.Core.Components;
using Bevel.UI;

namespace Bevel.Taskbar.Components;

/// <summary>
/// Turns a component's declared primitive tree into themed Avalonia controls. This is the ONLY place
/// the vocabulary is interpreted, which is what lets a theme or colourway switch recolour a
/// third-party component for free — the component ships data, the bar ships pixels (spec §3.3).
///
/// A primitive's declared content is its FALLBACK; the live value comes from
/// <c>state.Values[primitive.Key]</c> when published. That is what makes the manifest declarative
/// and the component's state the thing that changes.
/// </summary>
public static class PrimitiveRenderer
{
    /// <summary>
    /// Renders one primitive. <paramref name="onInput"/> receives (primitiveKey, kind).
    /// <paramref name="surfaces"/> is where a <see cref="SurfacePrimitive"/>'s real pixel region
    /// comes from; null renders the Task 3 placeholder instead (every existing caller that does not
    /// yet have a <see cref="SurfaceHost"/> to pass, kept compiling on purpose).
    /// </summary>
    public static Control Render(
        ComponentPrimitive primitive, ComponentState state, int glyphSize, Action<string, string> onInput,
        SurfaceHost? surfaces = null, SlotRenderTargets? targets = null)
    {
        var visual = Build(primitive, state, glyphSize, onInput, surfaces, targets);

        // Fix round 1, Finding 1: a separator is never interactive — no sink, no wrapper, no focus,
        // no tab stop. A divider that can be tabbed to and activated is wrong regardless of what the
        // contract permits.
        //
        // Task 3 DECISION: an AttentionPrimitive gets the identical bare treatment, for the same
        // reason, not a new one. The legacy "New items" dot it generalizes was never clickable
        // itself — it is a passive indicator that happened to sit visually on top of the stack's
        // already-clickable button (TaskBadge's own IsHitTestVisible="False" on the unread pill is
        // the same call for the same reason). Wrapping it in its own Button would invent a gesture
        // ("tapped the dot") that no component has ever had a reason to handle, purely because the
        // wrapper rule defaults to "interactive unless told otherwise". So it is excluded here by
        // PRIMITIVE type, same as Separator — not via NotWrappedProperty, which exists for the
        // different problem of a visual whose TYPE alone can't say whether Build() already made it
        // interactive (Flyout, Surface). An attention cue never needs that: it is non-interactive
        // regardless of what Build() returns for it.
        if (primitive is SeparatorPrimitive or AttentionPrimitive) return visual;

        if (GetNotWrapped(visual))
        {
            // Build() declared this visual already handles (or deliberately forgoes) interaction —
            // see NotWrappedProperty's own doc for why that is now an explicit marker rather than a
            // `visual is Button` type test. A Button that made the declaration (FlyoutPrimitive
            // today) still needs its OWN Attach so input forwarding keeps working; a non-Button that
            // made it (SurfacePrimitive) does not get one, which IS the point — it has no sink.
            if (visual is Button ownButton) Attach(ownButton, primitive.Key, onInput);
            return visual;
        }

        // Every other primitive's visual becomes the CONTENT of a borderless themed Button. That
        // inherits hover, pressed, the focus adorner, and Space/Enter activation from whichever
        // skin is active — the bar renders with the bar's OWN themed controls, same as everywhere
        // else, instead of hand-authoring a :focus/:pointerover ControlTheme per primitive type.
        //
        // Before this wrapper existed, the sink lived on the bare leaf control (TextBlock, the
        // glyph Viewbox, ...), none of which is Focusable, while the slot's host Border was the
        // only focusable element in the tree. KeyDown bubbles UP from the focused element — it
        // never descends into children — so Tab-then-Enter/Space reached no sink at all; only
        // pointer taps worked (fix round 1, Finding 1).
        var wrapper = new Button
        {
            Content = visual,
            Background = null,
            BorderThickness = default,
            Padding = new Avalonia.Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = visual.IsVisible,
        };
        Attach(wrapper, primitive.Key, onInput);
        return wrapper;
    }

    /// <summary>Renders a whole tree in declared order into a horizontal strip.</summary>
    public static Control RenderAll(
        IReadOnlyList<ComponentPrimitive> primitives, ComponentState state, int glyphSize,
        Action<string, string> onInput, SurfaceHost? surfaces = null, SlotRenderTargets? targets = null)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3,
                                     VerticalAlignment = VerticalAlignment.Center };
        foreach (var p in primitives ?? Array.Empty<ComponentPrimitive>())
            panel.Children.Add(Render(p, state, glyphSize, onInput, surfaces, targets));
        return panel;
    }

    private static Control Build(
        ComponentPrimitive primitive, ComponentState state, int glyphSize, Action<string, string> onInput,
        SurfaceHost? surfaces, SlotRenderTargets? targets)
    {
        switch (primitive)
        {
            case LabelPrimitive label:
            {
                var text = Value(state, label.Key) ?? label.Text ?? "";
                var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
                t[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Bevel.Brush.TrayText");
                // Task 1 (bevel-4jmz): the live-update half of "state updates replace it" (see
                // LabelPrimitive's own doc). The sink lives on the control, same mechanism as
                // InputSinkProperty below, so ComponentBarHost never has to know this is a
                // TextBlock — only that SOMETHING here knows how to take a published value.
                t.SetValue(ValueSinkProperty, MakeSink(v => t.Text = v ?? label.Text ?? ""));
                targets?.Record(state.InstanceId, label.Key, t);
                return t;
            }

            case GlyphPrimitive glyph:
                // The manifest's glyphId IS the semantic id, so a third party names icons in the same
                // vocabulary Bevel's own themes map. No fallback is written here on purpose:
                // Glyphs.Icon returns a non-nullable Control, and BuildGlyph's final fall-through is
                // already DocGlyph, so an unknown id renders the generic document glyph rather than
                // an empty hole. A `??` here would be dead code.
                //
                // GlyphIcon, not a bare Glyphs.Icon(...) (fix-wave item 2 (whole-branch review Finding 2) —
                // the branch's headline claim was FALSE for glyphs). Glyphs.Icon returns an
                // already-BUILT Viewbox/Canvas whose shapes hold concrete brush instances, and
                // Glyphs' own doc says so: "a built icon holds the brushes it was built with, and
                // nothing else tells it they went stale". Label, badge and separator honour §3.3's
                // premise — "A themable shell cannot let components ship their own pixels wholesale,
                // or 'fidelity = colours + feel + function' stops holding the moment a user switches
                // theme or re-hues a colourway" — by binding DynamicResource; the glyph could not,
                // because its colours live inside already-constructed geometry. The probe: render a
                // folder glyph, repoint Bevel.Color.IconFolderEdge, invalidate the cache —
                // sameBrushInstanceAfterInvalidate=True while a fresh build differed. GlyphIcon is
                // the control that exists precisely to close that: it subscribes
                // Glyphs.ThemeCacheInvalidated on attach, unsubscribes on detach, and rebuilds. It is
                // reused here rather than teaching the bar a second refresh mechanism (an
                // OnThemeChanged slot sweep), because that would duplicate attach/detach-scoped
                // lifetime management the rest of the shell already gets right in one place.
                return new GlyphIcon
                {
                    Glyph = glyph.GlyphId,
                    Size = glyphSize,
                    VerticalAlignment = VerticalAlignment.Center,
                };

            case BadgePrimitive badge:
            {
                var count = ParseCount(Value(state, badge.Key), badge.Count);
                var host = new ContentControl { Content = count, VerticalAlignment = VerticalAlignment.Center };
                host[!ContentControl.ThemeProperty] = new DynamicResourceExtension("Bevel.Theme.TaskBadge");
                // Hidden at zero, and hidden for an unparseable value — a badge is a count or nothing.
                host.IsVisible = count > 0;
                // Task 1: live updates must re-apply the SAME zero-hides rule a fresh build would —
                // dropping back to hidden at zero is Review Focus 1's second half, not just "the
                // number changed".
                host.SetValue(ValueSinkProperty, MakeSink(v =>
                {
                    var c = ParseCount(v, badge.Count);
                    host.Content = c;
                    host.IsVisible = c > 0;
                }));
                targets?.Record(state.InstanceId, badge.Key, host);
                return host;
            }

            case AttentionPrimitive attention:
            {
                // A boolean cue, not a count — deliberately a DIFFERENT shape from TaskBadge's pill
                // (a plain filled dot, no content) so the two affordances stay visually distinct at
                // a glance even sitting in the same row of primitives: a pill with a number inside
                // reads as "N of something"; a bare dot reads as "look here", which is exactly what
                // the legacy 6px "New items" dot communicated. Built the SAME way the pill is built —
                // a ContentControl whose ControlTheme templates a Border and clamps CornerRadius past
                // any plausible half-height — just with no ContentPresenter, because there is never a
                // number to show inside it.
                var diameter = AttentionDiameter(glyphSize);
                var host = new ContentControl
                {
                    Width = diameter,
                    Height = diameter,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsVisible = IsTruthy(Value(state, attention.Key)),
                };
                host[!ContentControl.ThemeProperty] = new DynamicResourceExtension("Bevel.Theme.TaskAttention");
                AutomationProperties.SetName(host, attention.AccessibleName);
                // Fix round 1 (BLOCKING): SetName alone is not enough on a bare ContentControl. Its
                // default Avalonia peer is NoneAutomationPeer, which reports ControlType=None with
                // IsControlElement=False and IsContentElement=False — probe confirmed it, matching
                // the identical defect already diagnosed and fixed in ComponentSlot.Inert (fix-wave
                // item 4, whole-branch review Finding 4): the name was being SET and then filtered
                // straight out of both UIA's control and content views, so a screen reader walking
                // the tree never saw this element at all. Same two attached properties, same remedy:
                // NoneAutomationPeer already consults both overrides, so the peer Avalonia creates
                // becomes exposed with no new control type to keep in sync. Text is the honest role —
                // same choice ComponentSlot.Inert makes — for the same reason: a name-carrying,
                // non-interactive element with no further structure and no invoke pattern.
                AutomationProperties.SetControlTypeOverride(host, AutomationControlType.Text);
                AutomationProperties.SetAccessibilityView(host, AccessibilityView.Content);
                // Task 1 parity (same obligation BadgePrimitive honours below): a later publish must
                // re-apply the EXACT same truthy rule a fresh build would, including hiding again
                // when the flag goes false.
                host.SetValue(ValueSinkProperty, MakeSink(v => host.IsVisible = IsTruthy(v)));
                targets?.Record(state.InstanceId, attention.Key, host);
                return host;
            }

            case SeparatorPrimitive:
            {
                var d = new Border { Width = 1, Margin = new Avalonia.Thickness(2, 2) };
                d[!Border.BackgroundProperty] = new DynamicResourceExtension("Bevel.Brush.ButtonShadow");
                return d;
            }

            case SurfacePrimitive surface:
            {
                // surfaces is null for every caller that has no SurfaceHost yet (existing tests, and
                // any future primitive tree rendered outside a real bar) — the Task 3 placeholder at
                // the declared intrinsic size keeps layout honest for them. A real SurfaceHost hands
                // back the live Image+WriteableBitmap pair SurfaceFrameReader blits into.
                var view = surfaces?.CreateView(surface, state.InstanceId)
                    ?? Placeholder(surface.IntrinsicWidth, surface.IntrinsicHeight, surface.AccessibleName);

                // DECISION (Task 3): a surface does NOT get the interactive wrapper. A 320x98 region
                // of painted pixels has internal structure — individual thumbnails in the Downloads
                // stack's case — and ComponentInput(InstanceId, PrimitiveKey, Kind) carries no
                // coordinates (filed separately as bevel-me9b; not this task's to fix, and
                // ComponentInput must not be widened to work around it here). A single wrapper Click
                // could only ever report "the surface as a whole was tapped", which is not a click
                // ANY component could interpret — a region that looks clickable but reports an
                // uninterpretable gesture is worse than one that is plainly not interactive yet. So
                // it is marked NotWrapped the same as Flyout, but — unlike Flyout — it is not a
                // Button, so Render() attaches no input sink to it at all.
                SetNotWrapped(view, true);
                return view;
            }

            case FlyoutPrimitive flyout:
            {
                // Chrome is Bevel's (so a theme switch recolours it); content is the component's
                // declared children, which may themselves include a surface — spec §3.3's "useful
                // case". The content lives in the Flyout's own popup visual tree, not inside this
                // Button, so a Button rendered among those children (a nested interactive primitive)
                // is not the nested-button problem the wrapper rule below guards against.
                var content = RenderAll(
                    flyout.Children ?? Array.Empty<ComponentPrimitive>(), state, glyphSize, onInput, surfaces,
                    targets);

                // An anchor with nothing published to it and no visible chrome would be a zero-width,
                // invisible click target — a usability bug on a taskbar, not a cosmetic one. MinWidth/
                // MinHeight pinned to glyphSize (the same size every sibling primitive in this tree
                // renders at — not a literal) keep the anchor a real, always-present hit target even
                // when Value() is null, rather than collapsing to nothing. The Downloads stack's own
                // manifest pairs this primitive with a GlyphPrimitive sibling that supplies the
                // visible affordance, so staying content-empty there is a deliberate choice, not an
                // oversight: the fallback is "stay a real hit target", never conjured text or colour.
                var button = new Button
                {
                    Content = Value(state, flyout.Key),
                    MinWidth = glyphSize,
                    MinHeight = glyphSize,
                    Padding = new Avalonia.Thickness(1),
                    BorderThickness = default,
                    Background = null,
                    VerticalAlignment = VerticalAlignment.Center,
                    Flyout = new Flyout { Content = content, Placement = PlacementMode.Top },
                };
                // Already interactive on its own (its OWN Click opens the Flyout) — see
                // NotWrappedProperty's doc. Behaviour identical to before this task: Render() still
                // calls Attach() on this exact Button because it IS one.
                SetNotWrapped(button, true);
                // Task 1: the anchor's own published label (Value(state, flyout.Key) above) can
                // change live too — e.g. the stack's "N new" cue — same sink mechanism as every
                // other value-bearing primitive.
                button.SetValue(ValueSinkProperty, MakeSink(v => button.Content = v));
                targets?.Record(state.InstanceId, flyout.Key, button);
                return button;
            }

            default:
                // Verified against ManifestValidator.ValidateView (Bevel.Core.Components): it has no
                // default arm either, so it does not specifically reject an unrecognised primitive
                // type — and today nothing CAN produce one anyway, since ComponentPrimitive is a
                // closed seven-variant hierarchy and no manifest is deserialized from external data yet
                // (every manifest is built in C#, e.g. StackComponentManifest). This arm is therefore
                // unreachable in production today. It stays as defence-in-depth: if a future
                // contract version adds a seventh primitive, or an older build reads a manifest from
                // a newer one, nothing between the validator and this switch would stop it reaching
                // here — so it renders a visible placeholder instead of silently vanishing.
                return Placeholder(glyphSize, glyphSize, "Unsupported component element");
        }
    }

    private static Control Placeholder(int w, int h, string accessibleName)
    {
        var b = new Border { Width = w, Height = h, VerticalAlignment = VerticalAlignment.Center };
        b[!Border.BackgroundProperty] = new DynamicResourceExtension("Bevel.Brush.TrayWell");
        b[!Border.BorderBrushProperty] = new DynamicResourceExtension("Bevel.Brush.ButtonShadow");
        b.BorderThickness = new Avalonia.Thickness(1);
        AutomationProperties.SetName(b, accessibleName);
        return b;
    }

    private static string? Value(ComponentState state, string key)
        => state.Values is not null && state.Values.TryGetValue(key, out var v) ? v : null;

    /// <summary>
    /// A badge's count: the published value when it parses, the manifest's declared fallback
    /// otherwise (missing key, or an unparseable one). Shared by the initial Build() and the live
    /// <see cref="ValueSinkProperty"/> update so a later publish applies the exact same rule a fresh
    /// build would — including dropping back to hidden at zero (Review Focus 1).
    /// </summary>
    private static int ParseCount(string? raw, int fallback)
        => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : fallback;

    /// <summary>
    /// The ONE place "truthy" is defined for the component vocabulary (Task 3 brief: define it once,
    /// explicitly, not as scattered <c>== "true"</c> comparisons). <c>bool.TryParse</c> matches how
    /// components already publish booleans (<c>TaskbarComponentsMigration.B</c>: "true"/"false",
    /// case-insensitively parseable), and mirrors <see cref="ParseCount"/>'s own choice for an
    /// <see cref="AttentionPrimitive"/>'s bad-data case: nothing published, an empty string, or
    /// anything that fails to parse is NOT truthy, so the cue hides rather than throwing — the same
    /// decision a badge makes for an unparseable count.
    /// </summary>
    private static bool IsTruthy(string? raw) => bool.TryParse(raw, out var b) && b;

    /// <summary>
    /// An <see cref="AttentionPrimitive"/>'s dot diameter, proportional to the SAME glyphSize every
    /// sibling primitive renders at (GlyphPrimitive already ties its own size to it) — so a
    /// Large-icons bar grows the dot too, instead of a literal pixel size fighting that lever. The
    /// floor keeps it from vanishing at the smallest configured icon size; the ratio is close to the
    /// legacy dot's 6px against its 16px icon.
    /// </summary>
    private static double AttentionDiameter(int glyphSize) => Math.Max(6.0, glyphSize / 3.0);

    /// <summary>
    /// Declares that a primitive's Build() visual must NOT be wrapped in the bar's interactive
    /// Button — stamped by Build() itself, on the visual it is about to return, rather than
    /// inferred afterwards from what TYPE that visual happens to be.
    ///
    /// This replaces a `visual is Button` check (fix round 1's flyout work): that test happened to
    /// work only because the one primitive that needs to opt out (FlyoutPrimitive) also happens to
    /// render as a Button, which conflates "renders as a Button" with "is already interactive" — an
    /// accident of shape, not a declared fact. SurfacePrimitive (Task 3) breaks the coincidence: its
    /// visual is an Image, which is JUST AS "not a Button" as any ordinary wrap-me primitive, yet it
    /// must answer the opt-out question the opposite way. A type test cannot express that; this
    /// property lets Build() say it directly, for whichever reason applies to that primitive.
    /// </summary>
    private static readonly AttachedProperty<bool> NotWrappedProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("NotWrapped", typeof(PrimitiveRenderer));

    private static void SetNotWrapped(Control control, bool value) => control.SetValue(NotWrappedProperty, value);
    private static bool GetNotWrapped(Control control) => control.GetValue(NotWrappedProperty);

    /// <summary>
    /// The input binding for one primitive, stored ON the control so the gesture handlers and the
    /// test seam invoke the same delegate. An attached property rather than a closure-only handler
    /// because a test cannot fabricate a TappedEventArgs without a real PointerEventArgs.
    /// </summary>
    private static readonly AttachedProperty<Action<string>?> InputSinkProperty =
        AvaloniaProperty.RegisterAttached<Control, Action<string>?>("InputSink", typeof(PrimitiveRenderer));

    /// <summary>
    /// Wires one interactive primitive's wrapper <see cref="Button"/> to <paramref name="onInput"/>.
    /// Hooks <see cref="Button.Click"/> rather than reconstructing Tapped+KeyDown by hand (fix round
    /// 1 follow-up, found while writing the keyboard regression test): Button's OWN internal key
    /// handling marks a Key.Enter/Key.Space KeyEventArgs Handled before a plain
    /// <c>control.KeyDown += ...</c> instance handler ever sees it, so that shape would have
    /// silently reintroduced the exact bug this fix exists to close — just one layer deeper, and
    /// invisible to a test that only checked pointer taps. Click already fires uniformly for a
    /// pointer click AND for Enter/Space while focused, which is the whole point of wrapping in a
    /// themed Button in the first place: it inherits the skin's own activation, not a hand-rolled one.
    /// </summary>
    private static void Attach(Button control, string key, Action<string, string> onInput)
    {
        Action<string> sink = kind => onInput(key, kind);
        control.SetValue(InputSinkProperty, sink);
        control.Click += (_, _) => sink("tapped");
    }

    /// <summary>
    /// Task 1 (bevel-4jmz): the live-update counterpart of <see cref="InputSinkProperty"/>. A
    /// value-bearing primitive stores HOW to re-render itself on the control it built, the same way
    /// an interactive one stores how to forward input — so <see cref="ComponentBarHost"/> can apply
    /// a published value to a control without knowing or switching on what primitive type produced
    /// it. That keeps this renderer the ONLY place the primitive vocabulary is interpreted (spec
    /// §3.3): a type-switch in <c>ComponentBarHost</c> would duplicate the one here.
    /// </summary>
    private static readonly AttachedProperty<Action<string?>?> ValueSinkProperty =
        AvaloniaProperty.RegisterAttached<Control, Action<string?>?>("ValueSink", typeof(PrimitiveRenderer));

    /// <summary>Boxes a lambda as the attached property's declared delegate type — a plain lambda
    /// assignment resolves ambiguously against <see cref="AvaloniaProperty.RegisterAttached"/>'s
    /// generic overloads without this.</summary>
    private static Action<string?> MakeSink(Action<string?> sink) => sink;

    /// <summary>
    /// Applies a freshly published value to the control that renders it, via whatever sink
    /// <see cref="Build"/> attached. Returns false when <paramref name="control"/> carries none —
    /// e.g. a <see cref="SeparatorPrimitive"/> or <see cref="GlyphPrimitive"/>, neither of which has
    /// a live value to take. Used by <see cref="ComponentBarHost"/>'s state-apply job; also the seam
    /// a test can use to apply a value without going through a whole publish.
    /// </summary>
    internal static bool TryApplyValue(Control control, string? value)
    {
        var sink = control.GetValue(ValueSinkProperty);
        if (sink is null) return false;
        sink(value);
        return true;
    }

    /// <summary>
    /// Delivers <paramref name="kind"/> through the control's own input binding. Returns false when
    /// the control carries none. Used by tests, and by any caller that must raise input without a
    /// pointer gesture.
    /// </summary>
    internal static bool TryInvokeInput(Control control, string kind)
    {
        var sink = control.GetValue(InputSinkProperty);
        if (sink is null) return false;
        sink(kind);
        return true;
    }
}
