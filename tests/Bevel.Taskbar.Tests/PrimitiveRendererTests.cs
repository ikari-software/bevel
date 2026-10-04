using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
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

    [AvaloniaFact]
    public void A_label_shows_the_published_value_over_its_declared_default()
    {
        var c = Render(new LabelPrimitive("time", "Time"), State(("time", "14:32")));
        Assert.Equal("14:32", Assert.IsType<TextBlock>(c).Text);
    }

    [AvaloniaFact]
    public void A_label_falls_back_to_its_declared_text_when_nothing_is_published()
        => Assert.Equal("Time", Assert.IsType<TextBlock>(Render(new LabelPrimitive("time", "Time"))).Text);

    // Review Focus 1
    [AvaloniaFact]
    public void A_label_with_neither_a_value_nor_a_default_renders_empty_rather_than_null()
        => Assert.Equal("", Assert.IsType<TextBlock>(Render(new LabelPrimitive("x", ""))).Text);

    [AvaloniaFact]
    public void A_glyph_renders_a_control_for_a_known_semantic_id()
        => Assert.NotNull(Render(new GlyphPrimitive("icon", "folder")));

    // Review Focus 5 — a third party WILL typo a glyph id. This pins behaviour Glyphs already
    // guarantees (BuildGlyph's final fall-through is DocGlyph), so the renderer must NOT add a
    // null-coalescing fallback of its own: Glyphs.Icon returns a non-nullable Control and never
    // returns null, so `?? something` would be dead code. The test exists because nothing currently
    // stops a future refactor of BuildGlyph from making an unknown id render empty.
    [AvaloniaFact]
    public void An_unknown_glyph_id_falls_back_to_a_visible_icon_rather_than_an_empty_hole()
    {
        var c = Render(new GlyphPrimitive("icon", "not.a.real.glyph"));
        var box = Assert.IsType<Viewbox>(c);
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

    [AvaloniaFact]
    public void A_separator_renders_a_themed_divider()
        => Assert.NotNull(Render(new SeparatorPrimitive("div")));

    [AvaloniaFact]
    public void RenderAll_lays_the_tree_out_in_declared_order()
    {
        var panel = Assert.IsType<StackPanel>(PrimitiveRenderer.RenderAll(
            new ComponentPrimitive[] { new GlyphPrimitive("i", "folder"), new LabelPrimitive("l", "L") },
            State(), 16, (_, _) => { }));
        Assert.Equal(2, panel.Children.Count);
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
}
