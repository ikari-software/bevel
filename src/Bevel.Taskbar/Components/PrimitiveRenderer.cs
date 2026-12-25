using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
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
    /// Renders one primitive. <paramref name="onInput"/> receives (primitiveKey, kind, position) —
    /// <c>position</c> is Task 5's addition (bevel-me9b) and is non-null ONLY for a gesture on a
    /// real <see cref="SurfacePrimitive"/>'s painted pixels; every other primitive always passes
    /// null, which is what keeps a label's or a glyph's activation from growing a meaningless
    /// coordinate.
    /// <paramref name="surfaces"/> is where a <see cref="SurfacePrimitive"/>'s real pixel region
    /// comes from; null renders the Task 3 placeholder instead (every existing caller that does not
    /// yet have a <see cref="SurfaceHost"/> to pass, kept compiling on purpose) — and, as of Task 5,
    /// also means the surface stays non-interactive, because there is no painted bitmap to map a
    /// gesture into.
    /// </summary>
    /// <param name="orientation">How the panel this visual is going into stacks its children. Only
    /// a <see cref="SeparatorPrimitive"/> reads it — a divider has to run ACROSS the flow, so the
    /// same declared primitive is a vertical hairline in the bar's strip and a horizontal rule in a
    /// flyout's column. Nothing else in the vocabulary is direction-dependent.</param>
    public static Control Render(
        ComponentPrimitive primitive, ComponentState state, int glyphSize,
        Action<string, string, SurfacePoint?> onInput,
        SurfaceHost? surfaces = null, SlotRenderTargets? targets = null,
        Orientation orientation = Orientation.Horizontal)
    {
        var visual = Build(primitive, state, glyphSize, onInput, surfaces, targets, orientation);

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
            // made it (SurfacePrimitive, as of Task 5) is NOT missing a sink — Build() already wired
            // its own, position-aware one (AttachSurfaceInput) before returning it NotWrapped — it
            // simply does not go through THIS method's generic Button-wrapping sink at all.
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
        //
        // In a VERTICAL strip (a flyout's column) the wrapper is a ROW, not a bar item: full width,
        // content flush left, with the legacy stacks flyout's own "Open folder" padding — a menu row
        // centring its label is not what any Win2000-era popup did, and a row narrower than the
        // popup leaves dead space that is not clickable.
        var column = orientation == Orientation.Vertical;
        var wrapper = new Button
        {
            Content = visual,
            Background = null,
            BorderThickness = default,
            Padding = column ? new Avalonia.Thickness(6, 3) : new Avalonia.Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = visual.IsVisible,
        };
        if (column)
        {
            wrapper.HorizontalAlignment = HorizontalAlignment.Stretch;
            wrapper.HorizontalContentAlignment = HorizontalAlignment.Left;
        }
        Attach(wrapper, primitive.Key, onInput);
        return wrapper;
    }

    /// <summary>Renders a whole tree in declared order into a strip — horizontal by default (the
    /// bar's own flow), vertical for a flyout's column (see the <c>FlyoutPrimitive</c> arm).</summary>
    public static Control RenderAll(
        IReadOnlyList<ComponentPrimitive> primitives, ComponentState state, int glyphSize,
        Action<string, string, SurfacePoint?> onInput, SurfaceHost? surfaces = null,
        SlotRenderTargets? targets = null, Orientation orientation = Orientation.Horizontal)
    {
        var panel = new StackPanel
        {
            Orientation = orientation,
            Spacing = 3,
            // A horizontal strip centres on the bar's row; a vertical column must NOT also centre
            // itself vertically, or a flyout taller than its content floats its rows in the middle.
            VerticalAlignment = orientation == Orientation.Horizontal
                ? VerticalAlignment.Center : VerticalAlignment.Top,
        };
        foreach (var p in primitives ?? Array.Empty<ComponentPrimitive>())
            panel.Children.Add(Render(p, state, glyphSize, onInput, surfaces, targets, orientation));
        return panel;
    }

    /// <summary>The text colour for where a primitive stands. The bar's own ink is chosen for the bar, and a
    /// theme with a dark bar and pale popups (Bevel 2001) would make it vanish in a flyout, which is painted
    /// in the control colour. A vertical strip is always a flyout's.</summary>
    private static DynamicResourceExtension Ink(Orientation orientation) => orientation == Orientation.Vertical
        ? new(Classic.CommonControls.SystemColors.ControlTextBrushKey)
        : new("Bevel.Brush.TrayText");

    private static Control Build(
        ComponentPrimitive primitive, ComponentState state, int glyphSize,
        Action<string, string, SurfacePoint?> onInput, SurfaceHost? surfaces, SlotRenderTargets? targets,
        Orientation orientation)
    {
        switch (primitive)
        {
            case LabelPrimitive label:
            {
                var text = Value(state, label.Key) ?? label.Text ?? "";
                var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
                t[!TextBlock.ForegroundProperty] = Ink(orientation);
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
                // The legacy dot carried ToolTip.Tip="New items" BESIDE its automation name, and the
                // migration kept only the name — so a sighted mouse user lost the one explanation of
                // what the dot means. Same string, both channels, as the legacy ellipse had it.
                ToolTip.SetTip(host, attention.AccessibleName);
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
                // ACROSS the flow, not along it: a 1px vertical hairline between two bar items, a 1px
                // horizontal rule between two flyout rows. The legacy stacks flyout drew exactly the
                // latter above its "Open folder" row, and a divider that runs parallel to the stack
                // it is dividing separates nothing.
                var d = orientation == Orientation.Horizontal
                    ? new Border { Width = 1, Margin = new Avalonia.Thickness(2, 2) }
                    : new Border
                    {
                        Height = 1,
                        Margin = new Avalonia.Thickness(2, 2),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                    };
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

                // DECISION (Task 3, superseded by Task 5 below): a surface does NOT get the bar's
                // GENERIC interactive Button wrapper. A 320x98 region of painted pixels has internal
                // structure — individual thumbnails in the Downloads stack's case — and the bar's
                // normal wrapper could only ever report "the surface as a whole was tapped", which
                // no component could interpret. It is marked NotWrapped the same as Flyout, but —
                // unlike Flyout — it is not a Button.
                SetNotWrapped(view, true);

                // Task 5 (bevel-me9b): a surface IS interactive now that ComponentInput can carry
                // WHERE a gesture landed, in the component's own painted space — see
                // AttachSurfaceInput's own doc for the exact mapping and the keyboard decision. Only
                // wired when a REAL SurfaceHost built this view: the Task 3 placeholder (surfaces is
                // null) has no bitmap to map a click into, so it stays exactly as non-interactive as
                // it was before this task — a region that looks clickable but reports an
                // uninterpretable gesture is worse than one that plainly is not.
                if (surfaces is not null) AttachSurfaceInput(view, surface, state.InstanceId, surfaces, onInput, orientation);

                // The surface's accessible name is LIVE (bevel-km83, Task 7 fix round 1). Everything
                // inside a surface is painted pixels, so the cells a keyboard user arrows between
                // expose no elements of their own — and with a name fixed at the manifest's literal,
                // a blind user could move the focus cursor across the grid and launch a file with no
                // idea which one, while "Recent items" made the hole look filled. A control that
                // silently does the wrong thing is worse than one that is plainly unavailable.
                //
                // No contract addition was needed: every other primitive already takes its live value
                // from ComponentState.Values, and this arm was the ONLY one that registered neither a
                // render target nor a sink. The component publishes the focused cell's name under the
                // surface's own key; an empty or missing value falls back to the declared name, so a
                // component that publishes nothing is exactly as it was.
                view.SetValue(ValueSinkProperty, MakeSink(v =>
                    AutomationProperties.SetName(
                        view, string.IsNullOrWhiteSpace(v) ? surface.AccessibleName : v)));
                targets?.Record(state.InstanceId, surface.Key, view);
                if (Value(state, surface.Key) is { Length: > 0 } published)
                    AutomationProperties.SetName(view, published);
                return view;
            }

            case FlyoutPrimitive flyout:
            {
                // Chrome is Bevel's (so a theme switch recolours it); content is the component's
                // declared children, which may themselves include a surface — spec §3.3's "useful
                // case". The content lives in the Flyout's own popup visual tree, not inside this
                // Button, so a Button rendered among those children (a nested interactive primitive)
                // is not the nested-button problem the wrapper rule below guards against.
                // VERTICAL (stacks-switchover Task 7). A flyout is a popup read top to bottom, not a
                // strip of bar items: the legacy stacks flyout stacked its preview grid, a rule, and
                // the "Open folder" row in a column, and rendering the same declared children in the
                // bar's horizontal flow put "Open folder" in a tall empty column BESIDE the grid —
                // a wider-than-the-screen flyout for any component declaring more than two children.
                var content = RenderAll(
                    flyout.Children ?? Array.Empty<ComponentPrimitive>(), state, glyphSize, onInput, surfaces,
                    targets, Orientation.Vertical);

                // The anchor's own presentation (stacks-switchover Task 7, fix round 1): a declared
                // Anchor primitive is BUILT, not Render()ed, so it becomes this button's content
                // rather than being wrapped in a second button — one control, one tab stop, and a
                // click on the icon opens the popup because the icon IS the popup's button. That is
                // the legacy stacks arrangement exactly; declaring the glyph as a SIBLING instead
                // produced an icon that hot-tracked and did nothing. Build() still records the
                // anchor's own value sink and render target, so a published value for the anchor's
                // key updates it in place like any other primitive.
                //
                // With no declared anchor the content falls back to the component's published value
                // for the flyout's own key. An anchor with neither — nothing published and no
                // declared presentation — would be a zero-width invisible click target, a usability
                // bug on a taskbar rather than a cosmetic one, so MinWidth/MinHeight stay pinned to
                // glyphSize (the size every sibling primitive renders at, not a literal).
                var anchorContent = flyout.Anchor is { } anchor
                    ? Build(anchor, state, glyphSize, onInput, surfaces, targets, orientation)
                    : (object?)Value(state, flyout.Key);
                var button = new Button
                {
                    Content = anchorContent,
                    MinWidth = glyphSize,
                    MinHeight = glyphSize,
                    Padding = new Avalonia.Thickness(1),
                    BorderThickness = default,
                    Background = null,
                    VerticalAlignment = VerticalAlignment.Center,
                    Flyout = new Flyout { Content = content, Placement = PlacementMode.Top },
                };
                // Stacks-switchover Task 6b (bevel-pka3): HOW to dismiss this flyout, stored on the
                // control that owns it — the same sink idiom as ValueSinkProperty and
                // InputSinkProperty, and for the same reason. ComponentBarHost can then honour a
                // component's DismissFlyoutRequest without type-switching on primitives, which
                // keeps this renderer the ONLY place the vocabulary is interpreted (spec §3.3).
                button.SetValue(DismissSinkProperty, MakeDismissSink(() => button.Flyout?.Hide()));
                // Already interactive on its own (its OWN Click opens the Flyout) — see
                // NotWrappedProperty's doc. Behaviour identical to before this task: Render() still
                // calls Attach() on this exact Button because it IS one.
                SetNotWrapped(button, true);
                // Task 1: the anchor's own published label can change live too — e.g. the stack's
                // "N new" cue — same sink mechanism as every other value-bearing primitive. ONLY
                // when the anchor has no declared presentation: with one, this key's sink belongs to
                // the anchor primitive (Build already installed it), and a second sink here would
                // replace the drawn glyph with a string on the next publish.
                if (flyout.Anchor is null)
                    button.SetValue(ValueSinkProperty, MakeSink(v => button.Content = v));
                // Recorded UNCONDITIONALLY, sink or no sink: this is also how ComponentBarHost
                // resolves a DismissFlyoutRequest back to the control that owns the popup
                // (ApplyRequest → _renderTargets.TryGet → TryDismissFlyout). Dropping the record for
                // an anchored flyout would silently break "opening a file closes the flyout".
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
    private static void Attach(Button control, string key, Action<string, string, SurfacePoint?> onInput)
    {
        // A Button wrapper's own activation never carries a position — only a SurfacePrimitive's
        // gesture does (see AttachSurfaceInput) — so this leg of onInput always passes null.
        Action<string> sink = kind => onInput(key, kind, null);
        control.SetValue(InputSinkProperty, sink);
        control.Click += (_, _) => sink("tapped");
    }

    /// <summary>
    /// The position-bearing counterpart of <see cref="InputSinkProperty"/>, stored on a surface's
    /// view so the pointer/keyboard handlers <see cref="AttachSurfaceInput"/> installs and the test
    /// seam <see cref="TryInvokeSurfaceInput"/> invoke the same delegate.
    /// </summary>
    private static readonly AttachedProperty<Action<SurfacePoint?, string>?> SurfaceInputSinkProperty =
        AvaloniaProperty.RegisterAttached<Control, Action<SurfacePoint?, string>?>(
            "SurfaceInputSink", typeof(PrimitiveRenderer));

    /// <summary>
    /// Wires a real surface's view to forward BOTH a pointer gesture — with a position mapped into
    /// the component's own PAINTED pixel space, Review Focus 3's whole point — and a keyboard
    /// activation, which carries no position at all. Only called when <paramref name="surfaces"/> is
    /// a real <see cref="SurfaceHost"/> (Build()'s own caller already guards this: the Task 3
    /// placeholder path, with no bitmap to map a click into, is never passed here).
    ///
    /// <para><b>THE MAPPING (Review Focus 3, contract decision 3):</b> a pointer position arrives
    /// relative to <paramref name="view"/> — <see cref="PointerEventArgs.GetPosition"/> already
    /// returns it in the SAME logical/DIP units the bar lays out in, i.e. <paramref
    /// name="view"/>'s own arranged <see cref="Visual.Bounds"/> (or, before any arrange pass has
    /// run, <paramref name="surface"/>'s declared intrinsic size — the same LOGICAL size
    /// <see cref="SurfaceHost.CreateView"/> sets <c>Image.Width</c>/<c>Height</c> to). <see
    /// cref="MapToPaintedSpace"/> converts that into the component's PAINTED space by dividing by
    /// THAT logical layout size and multiplying by the bitmap's actual device <c>PixelSize</c> —
    /// never by multiplying the logical position by <see cref="SurfaceHost.Scale"/> directly, which
    /// disagrees with <see cref="SurfaceHost"/>'s own <c>Math.Round(intrinsic*scale)</c> device size
    /// by up to one device pixel whenever the product is not an integer (e.g. 98*1.25=122.5) — the
    /// exact cross-process rounding contract the .proto's own <c>ThemePush.scale</c> doc states, now
    /// honoured on the READ side too. This is what makes a click at the SAME visual spot resolve the
    /// SAME cell at scale 1.0 and at scale 2.0 (Review Focus 3): the ratio-based conversion is exact
    /// at both, where a bare <c>* scale</c> would merely happen to agree at integral scales.</para>
    ///
    /// <para><b>KEYBOARD DECISION (stacks-switchover Task 5):</b> the bar does not know a surface's
    /// internal structure — only the component does (spec §3.3: "the component declares intrinsic
    /// size and never positions itself, and must never learn where it sits on the bar"). The bar
    /// therefore cannot synthesize a coordinate for "the third thumbnail" the way it could for a
    /// pointer click landing directly on one. Of the options the brief raised — (a) a semantic,
    /// non-positional activation the component resolves against its OWN focused-cell notion, (b) the
    /// component publishing cell geometry back to the bar, (c) a bar-drawn keyboard-navigable
    /// overlay — this picks (a): Enter/Space sends <c>Kind="tapped"</c> with <c>Position=null</c>
    /// ("activate whichever cell you consider focused"), and the arrow keys send
    /// <c>Kind="focus-left"/"focus-right"/"focus-up"/"focus-down"</c>, also with no position ("move
    /// your own focus cursor this way"). (b) and (c) both require the bar to learn or render cell
    /// geometry it has no business owning — exactly the §3.3 rule this task is built around — and
    /// would duplicate, in bar-owned layout data, structure only the component's own paint logic
    /// actually has. (a) costs nothing beyond this small Kind vocabulary and leaves the component
    /// free to render its own focus highlight into the pixels it already owns painting, the same
    /// mechanism it would use for hover/selection chrome anywhere else in the grid.</para>
    ///
    /// <para>What a keyboard user CAN do after this: Tab to the surface (now <see
    /// cref="InputElement.Focusable"/>), move a focus cursor the COMPONENT tracks and renders with
    /// the arrow keys, and activate the focused cell with Enter/Space — the same three operations
    /// (move attention, see where it is, activate) a pointer user has, with the bar knowing nothing
    /// about cell geometry at any point. What they CANNOT do: jump straight to an arbitrary cell by
    /// coordinate, or discover a cell's position without moving focus onto it one step at a time —
    /// only the component could resolve either, and the component this task ships alongside (the
    /// Downloads stack migration, a later task) has no more than 16 cells to traverse this way.</para>
    /// </summary>
    private static void AttachSurfaceInput(
        Control view, SurfacePrimitive surface, string instanceId, SurfaceHost surfaces,
        Action<string, string, SurfacePoint?> onInput, Orientation orientation)
    {
        view.Focusable = true;
        // Fix round 1 (BLOCKING): Focusable alone gives a keyboard user no way to perceive that Tab
        // landed here at all -- the reviewer measured zero AdornerLayer children after focus without
        // this. BuildSurfaceFocusAdorner is the period-correct answer AND the accessible one: a
        // dotted focus rectangle is exactly what a Windows 2000 control shows, bound to the SAME
        // ink (see Ink) every sibling primitive's text already uses, so it recolours
        // with the rest of the bar on a theme switch instead of freezing on whatever colour it was
        // built with.
        view.FocusAdorner = new FuncTemplate<Control?>(() => BuildSurfaceFocusAdorner(orientation));

        Action<SurfacePoint?, string> sink = (position, kind) => onInput(surface.Key, kind, position);
        view.SetValue(SurfaceInputSinkProperty, sink);
        // The kind-only seam every other interactive primitive's keyboard path already uses
        // (Attach's own InputSinkProperty) — kept here too so a caller that only has a semantic
        // Kind (no gesture to read a position from) can raise it without going through
        // TryInvokeSurfaceInput's position parameter at all.
        view.SetValue(InputSinkProperty, kind => sink(null, kind));

        // "pressed" on the way down, then "tapped" on release or an OS file drag (bevel-aop4).
        view.SetValue(SurfaceGestureProperty, new SurfaceGesture(
            view, p => MapToPaintedSpace(view, surface, instanceId, surfaces, p), sink,
            (e, items) => surfaces.StartFileDrag(e, items)));

        view.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            string? kind = e.Key switch
            {
                Key.Enter or Key.Space => "tapped",
                Key.Left => "focus-left",
                Key.Right => "focus-right",
                Key.Up => "focus-up",
                Key.Down => "focus-down",
                _ => null,
            };
            if (kind is null) return;
            sink(null, kind);
            e.Handled = true;
        });
    }

    /// <summary>
    /// A dotted focus rectangle for a surface's view, built fresh each time it is requested (the
    /// <c>ITemplate&lt;Control?&gt;</c> contract <see cref="AttachSurfaceInput"/> hands <c>FocusAdorner</c>) —
    /// the SAME visual language <c>ItemView.axaml</c>'s own <c>FocusCue</c> already uses for the
    /// identical reason (a focused element with nothing selected still needs a perceivable cue),
    /// and the period-correct answer for a Windows 2000-era control besides: a dashed outline is
    /// exactly what stock Win32 chrome drew for a focused, unselected control. Stroke is bound via
    /// <c>DynamicResource</c> to <c>Bevel.Brush.TrayText</c> — never a literal colour — so it
    /// recolours on a theme or colourway switch the same as every sibling primitive's text.
    /// Deliberately NOT <c>RenderOptions.SetEdgeMode(..., EdgeMode.Aliased)</c>, unlike
    /// <c>Classic.Avalonia.Theme</c>'s own <c>ClassicalFocusAdorner</c> for an ordinary <c>Button</c>:
    /// CLAUDE.md's "never disable antialiasing, even for authenticity" applies to code Bevel itself
    /// authors, and a crisp dashed line reads identically at any zoom without it.
    /// </summary>
    private static Control BuildSurfaceFocusAdorner(Orientation orientation)
    {
        var rect = new Rectangle
        {
            IsHitTestVisible = false,
            Margin = new Thickness(1),
            StrokeThickness = 1,
            StrokeDashArray = new AvaloniaList<double> { 1, 2 },
        };
        rect[!Shape.StrokeProperty] = Ink(orientation);
        return rect;
    }

    /// <summary>
    /// Converts <paramref name="logical"/> — a pointer position relative to <paramref name="view"/>,
    /// in the bar's logical/DIP units — into the component's PAINTED device-pixel space. See
    /// <see cref="AttachSurfaceInput"/>'s own doc for why this divides by the LAYOUT size and
    /// multiplies by the bitmap's actual <c>PixelSize</c> rather than multiplying by <see
    /// cref="SurfaceHost.Scale"/> directly. Null when there is no painted space to map into at all —
    /// no bitmap built yet for this surface — or the layout size is degenerate (zero or negative,
    /// which a real arranged control never reports, but a synthetic one in a test might before its
    /// first layout pass).
    /// </summary>
    private static SurfacePoint? MapToPaintedSpace(
        Control view, SurfacePrimitive surface, string instanceId, SurfaceHost surfaces, Point logical)
    {
        var bitmap = surfaces.BitmapFor(instanceId, surface.Key);
        if (bitmap is null) return null;

        // The Image's own ARRANGED size when one exists (the honest "layout size" a real click is
        // always measured against); its declared intrinsic size otherwise — the same logical value
        // SurfaceHost.CreateView set Image.Width/Height to, for a control no arrange pass has
        // reached yet (e.g. a test that raises a pointer event with no prior layout).
        var layoutWidth = view.Bounds.Width > 0 ? view.Bounds.Width : surface.IntrinsicWidth;
        var layoutHeight = view.Bounds.Height > 0 ? view.Bounds.Height : surface.IntrinsicHeight;
        if (layoutWidth <= 0 || layoutHeight <= 0) return null;

        var x = (int)Math.Round(logical.X * bitmap.PixelSize.Width / layoutWidth);
        var y = (int)Math.Round(logical.Y * bitmap.PixelSize.Height / layoutHeight);
        return new SurfacePoint(
            Math.Clamp(x, 0, bitmap.PixelSize.Width - 1), Math.Clamp(y, 0, bitmap.PixelSize.Height - 1));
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

    /// <summary>
    /// Delivers <paramref name="kind"/> and <paramref name="position"/> through a surface's position-
    /// bearing input binding (<see cref="AttachSurfaceInput"/>). Returns false when the control
    /// carries none — every primitive but a real, SurfaceHost-backed surface. Used by tests that need
    /// to assert the EXACT mapped position a gesture produced, which <see cref="TryInvokeInput"/>
    /// cannot carry.
    /// </summary>
    internal static bool TryInvokeSurfaceInput(Control control, SurfacePoint? position, string kind)
    {
        var sink = control.GetValue(SurfaceInputSinkProperty);
        if (sink is null) return false;
        sink(position, kind);
        return true;
    }

    /// <summary>The pointer gesture of a real surface, so a component's drag payload can reach it.</summary>
    private static readonly AttachedProperty<SurfaceGesture?> SurfaceGestureProperty =
        AvaloniaProperty.RegisterAttached<Control, SurfaceGesture?>("SurfaceGesture", typeof(PrimitiveRenderer));

    internal static SurfaceGesture? GestureOf(Control control) => control.GetValue(SurfaceGestureProperty);

    /// <summary>
    /// Stacks-switchover Task 6b (bevel-pka3): how to dismiss the flyout a
    /// <see cref="FlyoutPrimitive"/>'s anchor owns, stored on that anchor the same way its value and
    /// input sinks are. A component asks (<see cref="DismissFlyoutRequest"/>); the BAR still owns the
    /// <c>Flyout</c> and performs the dismissal, so a component never touches a control.
    /// </summary>
    private static readonly AttachedProperty<Action?> DismissSinkProperty =
        AvaloniaProperty.RegisterAttached<Control, Action?>("DismissSink", typeof(PrimitiveRenderer));

    /// <summary>Boxes a lambda as the attached property's declared delegate type — see
    /// <see cref="MakeSink"/>'s own note on the overload ambiguity this avoids.</summary>
    private static Action MakeDismissSink(Action sink) => sink;

    /// <summary>
    /// Dismisses the flyout <paramref name="control"/> owns, through the sink <see cref="Build"/>
    /// attached. Returns false when it carries none — every primitive but a flyout anchor — so a
    /// component's dismissal request for a non-flyout key, or for a flyout that is not open (Avalonia's
    /// own <c>Flyout.Hide</c> is a no-op then), is a silent, deliberate miss rather than an error.
    /// </summary>
    internal static bool TryDismissFlyout(Control control)
    {
        var sink = control.GetValue(DismissSinkProperty);
        if (sink is null) return false;
        sink();
        return true;
    }
}
