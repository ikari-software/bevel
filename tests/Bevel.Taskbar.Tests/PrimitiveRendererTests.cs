using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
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
        => PrimitiveRenderer.Render(p, state ?? State(), glyphSize: 16, onInput: (_, _) => { });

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
    [AvaloniaFact]
    public void A_glyph_renders_a_control_for_a_known_semantic_id()
    {
        var c = Render(new GlyphPrimitive("icon", "folder"));
        var box = Assert.IsType<Viewbox>(Assert.IsType<Button>(c).Content);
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
        var box = Assert.IsType<Viewbox>(Assert.IsType<Button>(c).Content);
        Assert.Equal(16, box.Width);                      // sized, not collapsed
        var canvas = Assert.IsType<Canvas>(box.Child);
        Assert.NotEmpty(canvas.Children);                 // real geometry, not an empty hole
    }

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
    // SurfaceFrameReader blits into — still not wrapped, still with no input sink.
    [AvaloniaFact]
    public void A_surface_with_a_SurfaceHost_renders_its_real_view_also_unwrapped()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var c = PrimitiveRenderer.Render(
            new SurfacePrimitive("previews", 8, 8, "Recent items", "List"), State(), 16,
            (_, _) => { }, host);

        var image = Assert.IsType<Image>(c);
        Assert.Same(host.BitmapFor("inst-1", "previews"), image.Source);
        Assert.False(PrimitiveRenderer.TryInvokeInput(image, "tapped"));
    }

    // Fix round 1, Finding 3: strengthened from only counting children to asserting the actual order.
    [AvaloniaFact]
    public void RenderAll_lays_the_tree_out_in_declared_order()
    {
        var panel = Assert.IsType<StackPanel>(PrimitiveRenderer.RenderAll(
            new ComponentPrimitive[] { new GlyphPrimitive("i", "folder"), new LabelPrimitive("l", "L") },
            State(), 16, (_, _) => { }));
        Assert.Equal(2, panel.Children.Count);
        Assert.IsType<Viewbox>(Assert.IsType<Button>(panel.Children[0]).Content);
        Assert.IsType<TextBlock>(Assert.IsType<Button>(panel.Children[1]).Content);
    }

    [AvaloniaFact]
    public void A_tapped_primitive_reports_its_own_key_and_kind()
    {
        string? key = null, kind = null;
        var c = PrimitiveRenderer.Render(new LabelPrimitive("l", "L"), State(), 16,
            (k, n) => { key = k; kind = n; });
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
            State(), 16, (k, _) => key = k));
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
