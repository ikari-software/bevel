using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Bevel.UI;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// The one place the primitive vocabulary is interpreted. Spec §3.3: a component declares a tree of
/// Bevel-provided primitives and the BAR renders them, so a theme switch recolours a third-party
/// component for free. Before this existed, every primitive was declarable, validated, and discarded.
/// </summary>
[Collection("TaskbarTheme")]
public class PrimitiveRendererTests
{
    private static ComponentState State(params (string Key, string Value)[] values)
    {
        var d = new Dictionary<string, string>();
        foreach (var (k, v) in values) d[k] = v;
        return new ComponentState("inst-1", d, Inert: false);
    }

    private static Control Render(ComponentPrimitive p, ComponentState? state = null)
        => PrimitiveRenderer.Render(p, state ?? State(), glyphSize: 16, onInput: (_, _, _) => { });

    /// <summary>
    /// Renders a surface of <paramref name="intrinsicWidth"/>x<paramref name="intrinsicHeight"/> at
    /// <paramref name="scale"/>, raises a REAL pointer click at <paramref name="logical"/> (relative
    /// to the Image, in logical/DIP units — the same space <see
    /// cref="PointerEventArgs.GetPosition"/> reports), and returns the position <see
    /// cref="ComponentInput"/> would have carried. Drives the production
    /// <c>PrimitiveRenderer.AttachSurfaceInput</c> path end to end, not the test-only
    /// <c>TryInvokeSurfaceInput</c> seam, so this actually exercises the mapping under test — shared
    /// by every scale-mapping theory in this file so each one only states its scale/point/expectation.
    /// </summary>
    private static SurfacePoint? ClickOnSurfaceAt(
        double scale, int intrinsicWidth, int intrinsicHeight, Avalonia.Point logical)
    {
        var host = new SurfaceHost(new SurfaceOwnership()) { Scale = scale };
        var primitive = new SurfacePrimitive("previews", intrinsicWidth, intrinsicHeight, "Recent items", "List");
        SurfacePoint? reported = null;
        var c = PrimitiveRenderer.Render(primitive, State(), 16, (_, kind, position) =>
        {
            if (kind == "tapped") reported = position;
        }, host);
        var image = Assert.IsType<Image>(c);

        var window = new Window { SystemDecorations = SystemDecorations.None, Content = image };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            image.RaiseEvent(new PointerPressedEventArgs(
                image, pointer, image, logical, 0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None));
            Assert.Null(reported);   // a press alone may still become a drag
            image.RaiseEvent(new PointerReleasedEventArgs(
                image, pointer, image, logical, 0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, MouseButton.Left));
            return reported;
        }
        finally { window.Close(); }
    }

    // Fix round 1: every interactive primitive's visual is now the Content of a borderless themed
    // Button wrapper (Finding 1), so these drill through Assert.IsType<Button>(c).Content to reach
    // the primitive's own visual, rather than asserting it's the Render() return value directly.

    [AvaloniaFact]
    public void A_label_shows_the_published_value_over_its_declared_default()
    {
        var c = Render(new LabelPrimitive("time", "Time"), State(("time", "14:32")));
        var text = Assert.IsType<TextBlock>(Assert.IsType<Button>(c).Content);
        Assert.Equal("14:32", text.Text);
    }

    [AvaloniaFact]
    public void A_label_falls_back_to_its_declared_text_when_nothing_is_published()
    {
        var c = Render(new LabelPrimitive("time", "Time"));
        var text = Assert.IsType<TextBlock>(Assert.IsType<Button>(c).Content);
        Assert.Equal("Time", text.Text);
    }

    // Review Focus 1
    [AvaloniaFact]
    public void A_label_with_neither_a_value_nor_a_default_renders_empty_rather_than_null()
    {
        var c = Render(new LabelPrimitive("x", ""));
        var text = Assert.IsType<TextBlock>(Assert.IsType<Button>(c).Content);
        Assert.Equal("", text.Text);
    }

    // Fix round 1, Finding 2: strengthened from Assert.NotNull (which a non-nullable return type
    // can never fail on) to actually assert the rendered shape.
    //
    // fix-wave item 2 (whole-branch review Finding 2): the glyph is now a GlyphIcon host around the same
    // Viewbox/Canvas, so that it REBUILDS on Glyphs.ThemeCacheInvalidated instead of holding the
    // brushes it was first built with. The inner shape assertions are unchanged.
    [AvaloniaFact]
    public void A_glyph_renders_a_control_for_a_known_semantic_id()
    {
        var c = Render(new GlyphPrimitive("icon", "folder"));
        new Window { Content = c }.Show();   // a GlyphIcon builds only while attached
        var icon = Assert.IsType<GlyphIcon>(Assert.IsType<Button>(c).Content);
        var box = Assert.IsType<Viewbox>(icon.Child);
        Assert.Equal(16, box.Width);
        var canvas = Assert.IsType<Canvas>(box.Child);
        Assert.NotEmpty(canvas.Children);
    }

    // Review Focus 5 — a third party WILL typo a glyph id. This pins behaviour Glyphs already
    // guarantees (BuildGlyph's final fall-through is DocGlyph), so the renderer must NOT add a
    // null-coalescing fallback of its own: Glyphs.Icon returns a non-nullable Control and never
    // returns null, so `?? something` would be dead code. The test exists because nothing currently
    // stops a future refactor of BuildGlyph from making an unknown id render empty.
    [AvaloniaFact]
    public void An_unknown_glyph_id_falls_back_to_a_visible_icon_rather_than_an_empty_hole()
    {
        var c = Render(new GlyphPrimitive("icon", "not.a.real.glyph"));
        new Window { Content = c }.Show();   // a GlyphIcon builds only while attached
        var box = Assert.IsType<Viewbox>(Assert.IsType<GlyphIcon>(Assert.IsType<Button>(c).Content).Child);
        Assert.Equal(16, box.Width);                      // sized, not collapsed
        var canvas = Assert.IsType<Canvas>(box.Child);
        Assert.NotEmpty(canvas.Children);                 // real geometry, not an empty hole
    }

    /// <summary>
    /// fix-wave item 2 (whole-branch review Finding 2) — the branch's headline claim, for glyphs. Spec §3.3:
    /// "A themable shell cannot let components ship their own pixels wholesale, or 'fidelity =
    /// colours + feel + function' stops holding the moment a user switches theme or re-hues a
    /// colourway. A foreign-rendered component is stale on the next switch." PrimitiveRenderer's own
    /// header repeats it: this is "what lets a theme or colourway switch recolour a third-party
    /// component for free".
    ///
    /// <para>It was FALSE for the glyph. <c>Glyphs.Icon</c> returns an already-BUILT Viewbox/Canvas
    /// whose shapes hold concrete brush instances (<c>Glyphs.cs</c>: "a built icon holds the brushes
    /// it was built with, and nothing else tells it they went stale"), and
    /// <c>ComponentBarHost.OnThemeChanged</c> pushes to channels without refreshing anything
    /// bar-side. Pre-fix measurement from this exact scenario: the rendered stroke stayed
    /// <c>#ff9c6b15</c> (same brush INSTANCE) after the token was repointed and the cache
    /// invalidated, while a fresh build returned Fuchsia.</para>
    ///
    /// <para>So the assertion is on the COLOUR actually rendered, not on a control still existing:
    /// repoint the folder-edge token, invalidate, and the glyph's stroke must become the new colour.
    /// In production the staleness was masked by an incidental full re-apply with no ordering
    /// guarantee against the theme engines; this test does not re-apply at all, which is why it
    /// isolates the refresh mechanism rather than the accident.</para>
    /// </summary>
    [AvaloniaFact]
    public void A_rendered_glyph_recolours_when_the_theme_cache_is_invalidated()
    {
        var c = Render(new GlyphPrimitive("icon", "folder"));

        // GlyphIcon subscribes Glyphs.ThemeCacheInvalidated on ATTACH (and unsubscribes on detach),
        // so the glyph has to be in a live visual tree for this to be a real test of the shell's
        // behaviour rather than of a detached control.
        var window = new Window { SystemDecorations = SystemDecorations.None, Content = c };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var app = Avalonia.Application.Current!;
        var hadToken = app.Resources.TryGetResource(ThemeTokens.ColorIconFolderEdge, null, out var original);
        try
        {
            var before = Assert.IsAssignableFrom<ISolidColorBrush>(FirstPath(c).Stroke).Color;

            // Exactly what the three recolour engines do: rewrite the token, then invalidate the
            // brush cache (ThemeService.cs, LunaVariant.cs and ColorSchemeService.cs all raise
            // ThemeCacheInvalidated this way), with no settings re-apply anywhere in sight.
            app.Resources[ThemeTokens.ColorIconFolderEdge] = Colors.Fuchsia;
            Glyphs.InvalidateThemeCache();
            Dispatcher.UIThread.RunJobs();

            var after = Assert.IsAssignableFrom<ISolidColorBrush>(FirstPath(c).Stroke).Color;
            Assert.NotEqual(before, after);
            Assert.Equal(Colors.Fuchsia, after);
        }
        finally
        {
            if (hadToken) app.Resources[ThemeTokens.ColorIconFolderEdge] = original;
            else app.Resources.Remove(ThemeTokens.ColorIconFolderEdge);
            Glyphs.InvalidateThemeCache();
            window.Close();
        }
    }

    /// <summary>The first vector shape inside a rendered glyph — read through the live visual tree,
    /// so a rebuild that replaced the Viewbox is followed rather than a stale reference held.</summary>
    private static Avalonia.Controls.Shapes.Path FirstPath(Control rendered)
        => rendered.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().First();

    [AvaloniaFact]
    public void A_badge_reads_its_count_from_state_and_hides_at_zero()
    {
        var shown = Render(new BadgePrimitive("unread", 0), State(("unread", "3")));
        Assert.True(shown.IsVisible);
        var hidden = Render(new BadgePrimitive("unread", 0), State(("unread", "0")));
        Assert.False(hidden.IsVisible);
    }

    [AvaloniaFact]
    public void A_badge_with_an_unparseable_count_hides_rather_than_throwing()
        => Assert.False(Render(new BadgePrimitive("unread", 0), State(("unread", "lots"))).IsVisible);

    // Task 3 (bevel-k3pr): AttentionPrimitive — a BOOLEAN cue, distinct from BadgePrimitive's count.
    // Not wrapped in the bar's interactive Button (same decision as SeparatorPrimitive, see Render()'s
    // own comment on that early return), so these read the Render() return value directly rather than
    // drilling through Assert.IsType<Button>(c).Content the way every wrapped primitive's tests do.

    [AvaloniaFact]
    public void An_attention_cue_is_visible_when_its_published_value_is_truthy()
        => Assert.True(Render(new AttentionPrimitive("hasNew", "New items"), State(("hasNew", "true"))).IsVisible);

    [AvaloniaFact]
    public void An_attention_cue_is_hidden_when_its_published_value_is_false()
        => Assert.False(Render(new AttentionPrimitive("hasNew", "New items"), State(("hasNew", "false"))).IsVisible);

    [AvaloniaFact]
    public void An_attention_cue_is_hidden_when_nothing_has_been_published()
        => Assert.False(Render(new AttentionPrimitive("hasNew", "New items")).IsVisible);

    [AvaloniaFact]
    public void An_attention_cue_with_an_unparseable_value_hides_rather_than_throwing()
        => Assert.False(
            Render(new AttentionPrimitive("hasNew", "New items"), State(("hasNew", "lots"))).IsVisible);

    [AvaloniaFact]
    public void An_attention_cue_carries_its_accessible_name()
    {
        var c = Render(new AttentionPrimitive("hasNew", "New items"), State(("hasNew", "true")));
        Assert.Equal("New items", AutomationProperties.GetName(c));
    }

    // Fix round 1 (BLOCKING): the test above reads back the attached property Build() just set, so
    // it passes whether or not anything is actually exposed to a screen reader — the exact anti-
    // pattern TaskbarAccessibilityTests.cs already called out once in this codebase
    // (Every_component_slot_exposes_an_automation_name_and_role_through_its_peer's own doc). A bare
    // ContentControl's default peer is NoneAutomationPeer, which reports ControlType=None with
    // IsControlElement=False and IsContentElement=False — filtered out of BOTH of UIA's control and
    // content views regardless of what AutomationProperties.GetName returns. This interrogates the
    // actual peer Avalonia creates, the way a screen reader would reach it.
    [AvaloniaFact]
    public void An_attention_cues_name_and_role_are_exposed_through_its_automation_peer()
    {
        var c = Render(new AttentionPrimitive("hasNew", "New items"), State(("hasNew", "true")));

        var peer = ControlAutomationPeer.CreatePeerForElement(c);
        Assert.NotNull(peer);
        Assert.Equal("New items", peer!.GetName());
        Assert.NotEqual(AutomationControlType.None, peer.GetAutomationControlType());
        Assert.True(peer.IsControlElement(), "filtered out of UIA's control view");
        Assert.True(peer.IsContentElement(), "filtered out of UIA's content view");
    }

    [AvaloniaFact]
    public void An_attention_cue_is_not_wrapped_in_a_button_and_carries_no_input_sink()
    {
        var c = Render(new AttentionPrimitive("hasNew", "New items"), State(("hasNew", "true")));
        Assert.IsType<ContentControl>(c);   // NOT Assert.IsType<Button>(c).Content
        Assert.False(PrimitiveRenderer.TryInvokeInput(c, "tapped"));
    }

    // Task 1 parity (bevel-4jmz): a published value updates the cue IN PLACE, re-applying the exact
    // same truthy rule a fresh build would — including hiding again on a later false/unparseable value.
    [AvaloniaFact]
    public void An_attention_cues_live_update_re_applies_the_same_truthy_rule()
    {
        var c = Render(new AttentionPrimitive("hasNew", "New items"), State(("hasNew", "false")));
        Assert.False(c.IsVisible);

        Assert.True(PrimitiveRenderer.TryApplyValue(c, "true"));
        Assert.True(c.IsVisible);

        Assert.True(PrimitiveRenderer.TryApplyValue(c, "nonsense"));
        Assert.False(c.IsVisible);
    }

    // The design obligation the token idiom doesn't discharge on its own: the brush must actually
    // resolve from Bevel.Brush.Highlight — the same key TaskBadge's pill uses — under BOTH skins, not
    // just whichever one happens to be active by default when this test runs.
    [AvaloniaFact]
    public void An_attention_cues_fill_resolves_from_the_highlight_token_under_both_skins()
    {
        foreach (var themeId in new[] { "win2000", "luna" })
        {
            Assert.True(Bevel.UI.ThemeService.Apply(themeId));
            try
            {
                var c = Assert.IsType<ContentControl>(
                    Render(new AttentionPrimitive("hasNew", "New items"), State(("hasNew", "true"))));

                // Bevel.Theme.TaskAttention is scoped to TaskbarView.axaml's own Resources (merged via
                // ResourceInclude, same as Bevel.Theme.TaskBadge) rather than Application-level, so a
                // bare Window needs the same ResourceInclude merged in before the Theme DynamicResource
                // on the control can resolve — exactly what TaskbarView.axaml does for the real bar.
                var window = new Window
                {
                    SystemDecorations = SystemDecorations.None,
                    Resources = new ResourceDictionary
                    {
                        MergedDictionaries =
                        {
                            new ResourceInclude(new Uri("avares://Bevel.Taskbar/"))
                            {
                                Source = new Uri("avares://Bevel.Taskbar/TaskAttention.axaml"),
                            },
                        },
                    },
                    Content = c,
                };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                Assert.True(Avalonia.Application.Current!.TryGetResource(
                    "Bevel.Brush.Highlight", Avalonia.Application.Current.ActualThemeVariant, out var token));
                var expected = Assert.IsAssignableFrom<ISolidColorBrush>(token);
                var actual = Assert.IsAssignableFrom<ISolidColorBrush>(c.Background);
                Assert.Equal(expected.Color, actual.Color);

                window.Close();
            }
            finally
            {
                Bevel.UI.ThemeService.Apply("win2000");
            }
        }
    }

    // Fix round 1, Finding 2: a separator is non-interactive (Finding 1, item 3), so Render() returns
    // it bare — no Button wrapper — and this now asserts its actual shape (type, width, and that its
    // brush is bound via DynamicResource rather than a literal) instead of just Assert.NotNull.
    [AvaloniaFact]
    public void A_separator_renders_a_themed_divider()
    {
        var c = Render(new SeparatorPrimitive("div"));
        var border = Assert.IsType<Border>(c);
        Assert.Equal(1, border.Width);

        // A DynamicResource binding only resolves once attached to a styled visual tree, so host it
        // (same pattern as DisconnectedIndicatorTests.Build) before reading the computed Background.
        var window = new Window { SystemDecorations = SystemDecorations.None, Content = border };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.True(Avalonia.Application.Current!.TryGetResource(
            "Bevel.Brush.ButtonShadow", Avalonia.Application.Current.ActualThemeVariant, out var token));
        var expected = Assert.IsAssignableFrom<ISolidColorBrush>(token);
        var actual = Assert.IsAssignableFrom<ISolidColorBrush>(border.Background);
        Assert.Equal(expected.Color, actual.Color);

        window.Close();
    }

    // Task 3 DECISION: a surface does NOT get the bar's interactive Button wrapper.
    // ComponentInput(InstanceId, PrimitiveKey, Kind) carries no coordinates (bevel-me9b), so a
    // single Click on a wrapper around a painted region could never say WHICH part of it was
    // tapped — a region that looks clickable but reports an uninterpretable gesture is worse than
    // one that is plainly not interactive. Render() must therefore hand back the placeholder BARE,
    // not wrapped in a Button, with no Tapped sink attached at all.
    [AvaloniaFact]
    public void A_surface_with_no_SurfaceHost_renders_the_bare_placeholder_not_wrapped_in_a_button()
    {
        var c = Render(new SurfacePrimitive("previews", 32, 16, "Recent items", "List"));
        var border = Assert.IsType<Border>(c);   // NOT Assert.IsType<Button>(c).Content
        Assert.Equal(32, border.Width);
        Assert.Equal(16, border.Height);
        Assert.Equal("Recent items", AutomationProperties.GetName(border));
    }

    [AvaloniaFact]
    public void A_surface_carries_no_input_sink_even_though_it_is_rendered()
    {
        var c = Render(new SurfacePrimitive("previews", 32, 16, "Recent items", "List"));
        Assert.False(PrimitiveRenderer.TryInvokeInput(c, "tapped"));
    }

    // With a real SurfaceHost, Render() hands back the live Image+WriteableBitmap pair a
    // SurfaceFrameReader blits into — still not wrapped in the bar's generic Button, but (Task 5,
    // bevel-me9b) no longer input-dead either: ComponentInput can now carry WHERE within the
    // painted region a gesture landed, so the whole reason a surface was kept non-interactive in
    // the predecessor plan no longer applies.
    [AvaloniaFact]
    public void A_surface_with_a_SurfaceHost_renders_its_real_view_still_unwrapped_but_now_interactive()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var c = PrimitiveRenderer.Render(
            new SurfacePrimitive("previews", 8, 8, "Recent items", "List"), State(), 16,
            (_, _, _) => { }, host);

        var image = Assert.IsType<Image>(c);   // NOT Assert.IsType<Button>(c).Content
        Assert.Same(host.BitmapFor("inst-1", "previews"), image.Source);
        Assert.True(image.Focusable, "a surface must be keyboard-reachable once it is interactive");
        Assert.True(PrimitiveRenderer.TryInvokeSurfaceInput(image, new SurfacePoint(1, 2), "tapped"));
    }

    /// <summary>
    /// Fix round 1 (BLOCKING). A focusable control with no perceivable focus indicator is worse
    /// than a non-focusable one — the same reasoning <see cref="ComponentSlot.Inert"/>'s own doc
    /// gives for why its placeholder must be visible AND reachable, applied here to the surface:
    /// Tab must not land somewhere a keyboard user cannot perceive. Interrogates the real
    /// <see cref="AdornerLayer"/> the way a reviewer would — not <c>Focusable == true</c>.
    ///
    /// <para>Fix round 2 correction: a re-reviewer settled, experimentally, that the BLOCKING
    /// framing in fix round 1 was wrong. At the pre-fix commit, real Tab navigation
    /// (<c>Focus(NavigationMethod.Tab)</c>) already produced ONE <see cref="AdornerLayer"/> child —
    /// <c>Classic.Avalonia.Theme</c>'s own <c>AdornerLayer</c> ControlTheme sets an app-wide
    /// <c>DefaultFocusAdorner</c> fallback for any <c>Focusable</c> control that does not customise
    /// its own, so "a keyboard user tabs into a void" was never true. Zero children appeared only
    /// under a bare <c>Focus()</c> call with no navigation method — the original reviewer's probe,
    /// not what a real Tab keypress produces. The fix in this file stands on DIFFERENT grounds,
    /// found by the re-reviewer: the ambient fallback leaves <c>IsHitTestVisible=true</c> — a real
    /// latent bug on a surface that is itself clickable — and under Luna its stroke is
    /// <c>SystemColors.ControlTextBrushKey</c> (always black), genuinely wrong against
    /// <c>Bevel.Brush.TrayText</c>'s <c>#EAF2FF</c>. Under Win2000 the two merely happen to
    /// coincide (both black), which is why the colour assertion below must run under BOTH skins —
    /// Win2000 alone cannot discriminate this.</para>
    ///
    /// <para>Focuses with <see cref="NavigationMethod.Tab"/> explicitly, not the parameterless
    /// <c>Focus()</c>, to drive the real production path (a real Tab keypress), not the
    /// non-representative probe above.</para>
    ///
    /// <para>Fix round 2, item 2: loops both skins, the same worked pattern Task 3's
    /// <c>An_attention_cues_fill_resolves_from_the_highlight_token_under_both_skins</c> already
    /// established for a theme-mutating assertion in this exact file's sibling class — joined to
    /// <c>[Collection("TaskbarTheme")]</c> at the class level, same as that test, so no other test
    /// can observe <c>Application.Current</c> mid-switch.</para>
    /// </summary>
    [AvaloniaFact]
    public void A_focused_surface_shows_a_themed_focus_adorner_in_the_bars_text_colour()
    {
        foreach (var themeId in new[] { "win2000", "luna" })
        {
            Assert.True(Bevel.UI.ThemeService.Apply(themeId));
            try
            {
                var host = new SurfaceHost(new SurfaceOwnership());
                var c = PrimitiveRenderer.Render(
                    new SurfacePrimitive("previews", 32, 16, "Recent items", "List"), State(), 16,
                    (_, _, _) => { }, host);
                var image = Assert.IsType<Image>(c);

                // VisualLayerManager, not a bare Window: a plain Window's content has no
                // AdornerLayer unless the active theme's own chrome template supplies one (which
                // this bare test host does not apply) — VisualLayerManager builds its
                // AdornerLayer/OverlayLayer directly, with no external ControlTheme dependency,
                // which is exactly the real machinery a focused control's FocusAdorner renders into
                // in production (ClassicWindow's own template wraps its content in one — see
                // Window.axaml).
                var layerManager = new VisualLayerManager { Child = image };
                var window = new Window { SystemDecorations = SystemDecorations.None, Content = layerManager };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                try
                {
                    image.Focus(NavigationMethod.Tab);
                    Dispatcher.UIThread.RunJobs();
                    var adornerLayer = Assert.Single(window.GetVisualDescendants().OfType<AdornerLayer>());
                    var adorner = Assert.IsType<Rectangle>(Assert.Single(adornerLayer.Children));

                    // The discriminator Fix round 2 adds: under LUNA, Bevel.Brush.TrayText is
                    // #EAF2FF while the ambient DefaultFocusAdorner fallback (Classic.Avalonia
                    // .Theme's AdornerLayer ControlTheme) stays SystemColors.ControlTextBrushKey —
                    // always black. Removing AttachSurfaceInput's FocusAdorner assignment therefore
                    // fails THIS assertion under Luna specifically, where under Win2000 alone the
                    // two tokens happen to coincide and this assertion would pass either way.
                    Assert.True(Avalonia.Application.Current!.TryGetResource(
                        "Bevel.Brush.TrayText", Avalonia.Application.Current.ActualThemeVariant, out var token));
                    var expected = Assert.IsAssignableFrom<ISolidColorBrush>(token);
                    var actual = Assert.IsAssignableFrom<ISolidColorBrush>(adorner.Stroke);
                    Assert.Equal(expected.Color, actual.Color);

                    // Real regardless of theme: the ambient fallback never sets this, so this is
                    // the assertion that discriminates under Win2000, where the colours coincide.
                    Assert.False(adorner.IsHitTestVisible, "a focus cue must not itself steal pointer input");
                }
                finally { window.Close(); }
            }
            finally
            {
                Bevel.UI.ThemeService.Apply("win2000");
            }
        }
    }

    /// <summary>
    /// Task 5 (bevel-me9b), Review Focus 3: a click at the SAME visual spot must resolve the SAME
    /// cell whether the bar is compositing at 1.0 or at 2.0 scale — this is the test that fails if
    /// the mapping is dropped (verified: deleting the `* bitmap.PixelSize... / layoutWidth` ratio in
    /// favour of a bare `(int)logical.X` makes the scale-2.0 case assert a wrong position while
    /// 1.0's happens to still pass, since at 1.0 the bug is invisible).
    /// </summary>
    [AvaloniaFact]
    public void A_surface_click_resolves_the_same_cell_at_scale_1_and_scale_2()
    {
        var atScale1 = ClickOnSurfaceAt(1.0, 32, 16, new Avalonia.Point(16, 8));
        var atScale2 = ClickOnSurfaceAt(2.0, 32, 16, new Avalonia.Point(16, 8));

        Assert.NotNull(atScale1);
        Assert.NotNull(atScale2);
        // Same visual spot (dead centre of a 32x16 surface, logically) — the painted-space position
        // at scale 2.0 must be exactly double the scale-1.0 position, per axis, not merely "some
        // position": the bitmap is 2x as many device pixels at scale 2.0, so the SAME logical click
        // must land on the SAME relative cell, which at double resolution is double the coordinate.
        Assert.Equal(atScale1!.Value.X * 2, atScale2!.Value.X);
        Assert.Equal(atScale1!.Value.Y * 2, atScale2!.Value.Y);
        // And pinned to the actual expected device pixel, not just the 2x relationship (guards
        // against both sides being wrong by the same factor).
        Assert.Equal(16, atScale1!.Value.X);
        Assert.Equal(8, atScale1!.Value.Y);
        Assert.Equal(32, atScale2!.Value.X);
        Assert.Equal(16, atScale2!.Value.Y);
    }

    /// <summary>
    /// Fix round 1, item 2: the brief named NON-integral scales (1.25, 1.5) by example — the case
    /// where <see cref="SurfaceHost"/>'s own <c>Math.Round(intrinsic*scale)</c> banker's rounding
    /// actually bites, since 1.0 and 2.0 both happen to produce an EXACT device size with nothing to
    /// round. Confirmed correct by probe before this test existed; this pins it so a future refactor
    /// cannot silently regress a case nothing else here exercises. Same 320x98 surface the Downloads
    /// stack's own manifest declares (<c>StackComponentManifest</c>), at three scales a real display
    /// can report.
    ///
    /// <para>Device sizes: scale 1.0 → 320x98 (exact); scale 1.25 → 400x122 (320*1.25=400 exact;
    /// 98*1.25=122.5, Math.Round to-even → 122, the even neighbour); scale 1.5 → 480x147 (both
    /// exact). The dead-centre logical click (160, 49) lands on Y=49/98=EXACTLY half the surface, so
    /// its mapped Y is itself a genuine Math.Round midpoint at scale 1.5 (49*147/98 = 73.5 → to-even
    /// → 74, the even neighbour) — the non-integral-scale case doubles as a second midpoint-rounding
    /// probe, on the READ side this time, not just <see cref="SurfaceHost"/>'s own WRITE side.</para>
    /// </summary>
    [AvaloniaFact]
    public void A_surface_click_resolves_the_same_cell_at_non_integral_scales_1_25_and_1_5()
    {
        var logical = new Avalonia.Point(160, 49);
        var at1 = ClickOnSurfaceAt(1.0, 320, 98, logical);
        var at125 = ClickOnSurfaceAt(1.25, 320, 98, logical);
        var at15 = ClickOnSurfaceAt(1.5, 320, 98, logical);

        Assert.NotNull(at1);
        Assert.NotNull(at125);
        Assert.NotNull(at15);
        Assert.Equal(160, at1!.Value.X);
        Assert.Equal(49, at1!.Value.Y);
        Assert.Equal(200, at125!.Value.X);
        Assert.Equal(61, at125!.Value.Y);
        Assert.Equal(240, at15!.Value.X);
        Assert.Equal(74, at15!.Value.Y);
    }

    /// <summary>
    /// Fix round 1, item 2 companion: the exact bottom-right corner of the SAME 320x98 surface at
    /// scale 1.25, where <see cref="Math.Clamp"/> and the rounding both matter at once. Device size
    /// is 400x122 (400 exact; 122 from 98*1.25=122.5 rounded to-even). A click at the surface's own
    /// logical bounds (320, 98) maps to (400, 122) before clamping — one pixel PAST the last valid
    /// device pixel on each axis — and must clamp down to the LAST valid pixel (399, 121), not stay
    /// at 400/122 (a coordinate no frame buffer of that size has) and not wrap to 0.
    /// </summary>
    [AvaloniaFact]
    public void A_click_at_the_surfaces_exact_bottom_right_corner_clamps_to_the_last_valid_pixel()
    {
        var corner = ClickOnSurfaceAt(1.25, 320, 98, new Avalonia.Point(320, 98));

        Assert.NotNull(corner);
        Assert.Equal(399, corner!.Value.X);
        Assert.Equal(121, corner!.Value.Y);
    }


    // Task 5: Position is populated ONLY for a surface primitive's gesture — every other primitive
    // must report null, so a label's or a glyph's activation never grows a meaningless coordinate.
    [AvaloniaFact]
    public void A_non_surface_primitives_input_always_reports_a_null_position()
    {
        SurfacePoint? reported = new SurfacePoint(-1, -1);   // sentinel, overwritten below
        var c = PrimitiveRenderer.Render(new LabelPrimitive("l", "L"), State(), 16,
            (_, _, position) => reported = position);
        Assert.True(PrimitiveRenderer.TryInvokeInput(c, "tapped"));
        Assert.Null(reported);
    }

    // Task 5: the keyboard path. Enter/Space activates with no position (the component resolves its
    // own notion of "the focused cell"); the arrow keys send the directional semantic Kind the
    // component is expected to move its own focus cursor by. Neither carries a position — see
    // PrimitiveRenderer.AttachSurfaceInput's own doc on why this, not a bar-synthesized coordinate,
    // is the keyboard contract.
    [AvaloniaFact]
    public void A_surfaces_keyboard_path_sends_semantic_kinds_with_no_position()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var events = new List<(string Kind, SurfacePoint? Position)>();
        var c = PrimitiveRenderer.Render(
            new SurfacePrimitive("previews", 32, 16, "Recent items", "List"), State(), 16,
            (_, kind, position) => events.Add((kind, position)), host);
        var image = Assert.IsType<Image>(c);

        var window = new Window { SystemDecorations = SystemDecorations.None, Content = image };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        image.Focus();
        Dispatcher.UIThread.RunJobs();

        foreach (var key in new[] { Key.Right, Key.Left, Key.Up, Key.Down, Key.Enter })
        {
            image.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = image });
        }
        window.Close();

        Assert.Equal(5, events.Count);
        Assert.Equal(("focus-right", (SurfacePoint?)null), events[0]);
        Assert.Equal(("focus-left", (SurfacePoint?)null), events[1]);
        Assert.Equal(("focus-up", (SurfacePoint?)null), events[2]);
        Assert.Equal(("focus-down", (SurfacePoint?)null), events[3]);
        Assert.Equal(("tapped", (SurfacePoint?)null), events[4]);
    }

    // Fix round 1, Finding 3: strengthened from only counting children to asserting the actual order.
    [AvaloniaFact]
    public void RenderAll_lays_the_tree_out_in_declared_order()
    {
        var panel = Assert.IsType<StackPanel>(PrimitiveRenderer.RenderAll(
            new ComponentPrimitive[] { new GlyphPrimitive("i", "folder"), new LabelPrimitive("l", "L") },
            State(), 16, (_, _, _) => { }));
        Assert.Equal(2, panel.Children.Count);
        Assert.IsType<GlyphIcon>(Assert.IsType<Button>(panel.Children[0]).Content);
        Assert.IsType<TextBlock>(Assert.IsType<Button>(panel.Children[1]).Content);
    }

    [AvaloniaFact]
    public void A_tapped_primitive_reports_its_own_key_and_kind()
    {
        string? key = null, kind = null;
        var c = PrimitiveRenderer.Render(new LabelPrimitive("l", "L"), State(), 16,
            (k, n, _) => { key = k; kind = n; });
        // Invokes the SAME delegate the gesture handlers call, read back off the control. Raising a
        // synthetic TappedEventArgs is avoided deliberately — its constructor wants a real
        // PointerEventArgs, so a test that fabricated one would be testing Avalonia, not this code.
        Assert.True(PrimitiveRenderer.TryInvokeInput(c, "tapped"));
        Assert.Equal("l", key);
        Assert.Equal("tapped", kind);
    }

    [AvaloniaFact]
    public void Each_primitive_in_a_tree_reports_its_OWN_key_not_the_roots()
    {
        string? key = null;
        var panel = Assert.IsType<StackPanel>(PrimitiveRenderer.RenderAll(
            new ComponentPrimitive[] { new GlyphPrimitive("i", "folder"), new LabelPrimitive("l", "L") },
            State(), 16, (k, _, _) => key = k));
        Assert.True(PrimitiveRenderer.TryInvokeInput((Control)panel.Children[1], "tapped"));
        Assert.Equal("l", key);
    }

    // Fix round 1, Finding 1 (BLOCKING). Goes through the PRODUCTION entry point —
    // ComponentSlot.Live, exactly as ComponentBarHost calls it — rather than TryInvokeInput, which is
    // the bypass that let the original bug ship with 605/605 green. Before the fix: the only
    // Focusable element in the assembled tree was the slot's host Border, and the input sink lived on
    // the unfocusable leaf control, so Tab never landed anywhere a KeyDown could reach it — there was
    // no Button anywhere in the tree at all. Assert.Single below throws on that tree, which is the
    // genuine pre-fix failure this test exists to catch.
    [AvaloniaFact]
    public void Keyboard_activation_of_a_live_slot_reaches_the_component()
    {
        var inst = new ComponentInstance("inst-1", "test.widget", new Dictionary<string, string>(), true);
        var manifest = new ComponentManifest(
            Id: "test.widget", ContractVersion: 1, DisplayName: "Widget", Description: "",
            MultiInstance: false, Sizing: ComponentSizing.Content, RequiresCapability: null,
            SettingsSchema: Array.Empty<ComponentSettingsField>(),
            View: new ComponentPrimitive[] { new LabelPrimitive("l", "Label"), new SeparatorPrimitive("sep") });

        var received = new List<ComponentInput>();
        var slot = ComponentSlot.Live(inst, manifest, State(), ComponentSizing.Content, glyphSize: 16,
            onInput: received.Add);

        var host = Assert.IsType<Border>(slot.Content);
        // Fix item 4: the host itself must no longer be the tab stop, or a one-primitive component
        // would yield two (the host AND its primitive), not one.
        Assert.False(host.Focusable);

        var window = new Window { SystemDecorations = SystemDecorations.None, Content = host };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // The interactive descendant — the label's themed Button wrapper. Locating it by type rather
        // than by a hardcoded tree index is itself load-bearing: pre-fix there is no Button in this
        // tree at all, so this throws before any keyboard assertion runs.
        var interactive = Assert.Single(host.GetVisualDescendants().OfType<Button>());

        // Fix item 3: a separator is never interactive, so it must never be a tab stop.
        var separator = Assert.Single(host.GetVisualDescendants().OfType<Border>());
        Assert.False(separator.Focusable);

        interactive.Focus();
        Dispatcher.UIThread.RunJobs();
        // This is the actual regression: pre-fix, Focus() here would have had to target the HOST
        // (the only focusable element), and the real descendant carrying the sink could never be
        // reached by Tab at all.
        Assert.True(interactive.IsFocused);

        // A real KeyDown, bubble-routed from the element that actually holds focus — exactly the
        // routing that was broken (pre-fix, the sink lived on an unfocused leaf, so a KeyDown
        // originating at whatever WAS focused — the host — never reached it, because bubble only
        // travels upward from the source, never down into children). Source is the focused element
        // itself, same pattern as this project's existing StartMenuSearchTests.Press.
        interactive.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Enter,
            Source = interactive,
        });
        Dispatcher.UIThread.RunJobs();

        var input = Assert.Single(received);
        Assert.Equal("inst-1", input.InstanceId);
        Assert.Equal("l", input.PrimitiveKey);
        Assert.Equal("tapped", input.Kind);

        window.Close();
    }
}
