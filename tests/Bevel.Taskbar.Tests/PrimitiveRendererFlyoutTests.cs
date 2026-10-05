using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Bevel.UI;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// A flyout's CHROME is Bevel's, so a theme switch recolours it; its CONTENT is whatever the
/// component declared, which may include a surface. Spec §3.3 calls that combination the useful case,
/// and it is exactly what the Downloads stack declares.
/// </summary>
[Collection("TaskbarTheme")]
public class PrimitiveRendererFlyoutTests
{
    private static ComponentState Empty() => new("inst-1", new Dictionary<string, string>(), false);

    private static Control Render(ComponentPrimitive p)
        => PrimitiveRenderer.Render(p, Empty(), 16, (_, _, _) => { });

    [AvaloniaFact]
    public void A_flyout_primitive_renders_a_button_carrying_a_flyout()
    {
        var c = Render(new FlyoutPrimitive("grid", new ComponentPrimitive[] { new LabelPrimitive("l", "L") }));
        var button = Assert.IsType<Button>(c);
        Assert.NotNull(button.Flyout);

        // This direct cast is only correct because the flyout arm opts out of the interactive
        // wrapper (Render() recognises the Button it already returns and does not wrap it a
        // second time). If that rule regressed, `c` would be a wrapper Button whose Content is
        // ANOTHER Button — so asserting the content is not itself a Button is what actually pins
        // the no-double-wrap rule; the IsType<Button> cast above would still pass either way.
        Assert.IsNotType<Button>(button.Content);
    }

    [AvaloniaFact]
    public void The_flyout_content_is_the_declared_children_rendered_in_order()
    {
        var c = Render(new FlyoutPrimitive("grid", new ComponentPrimitive[]
        {
            new LabelPrimitive("a", "A"), new LabelPrimitive("b", "B"),
        }));
        var flyout = Assert.IsType<Flyout>(Assert.IsType<Button>(c).Flyout);
        var panel = Assert.IsType<StackPanel>(flyout.Content);
        Assert.Equal(2, panel.Children.Count);
    }

    // fix-wave item 6 (whole-branch review Finding 9): this was Assert.NotNull(Render(...)) on a
    // non-nullable Control return, which cannot fail. The test's value is "does not throw" — which
    // its name states — plus the actual shape a null child list must produce: a real anchor Button
    // with a real, EMPTY flyout panel, not a collapsed or null-content flyout.
    [AvaloniaFact]
    public void A_flyout_with_null_children_renders_an_empty_flyout_rather_than_throwing()
    {
        var button = Assert.IsType<Button>(Render(new FlyoutPrimitive("grid", null!)));
        var flyout = Assert.IsType<Flyout>(button.Flyout);
        Assert.Empty(Assert.IsType<StackPanel>(flyout.Content).Children);
        Assert.Equal(16, button.MinWidth);   // still a real hit target, not zero-width
    }

    [AvaloniaFact]
    public void A_flyout_nested_in_a_flyout_still_renders_its_depth()
    {
        var inner = new FlyoutPrimitive("inner", new ComponentPrimitive[] { new LabelPrimitive("l", "L") });
        var c = Render(new FlyoutPrimitive("outer", new ComponentPrimitive[] { inner }));
        var panel = Assert.IsType<StackPanel>(Assert.IsType<Flyout>(Assert.IsType<Button>(c).Flyout).Content);
        Assert.IsType<Button>(panel.Children[0]);
    }

    /// <summary>
    /// Stacks-switchover Task 6b (bevel-pka3): the bar owns the <c>Flyout</c>, so a component asking
    /// to dismiss it has to land on something that can actually close it. A REAL shown window and a
    /// REAL open flyout, not an assertion about the sink's existence — the legacy behaviour this
    /// restores was "the popup goes away when a file opens", and <c>FlyoutBase.IsOpen</c> is the only
    /// thing that says whether it did.
    /// </summary>
    [AvaloniaFact]
    public void A_dismissal_closes_the_flyout_the_bar_opened()
    {
        var anchor = Assert.IsType<Button>(
            Render(new FlyoutPrimitive("grid", new ComponentPrimitive[] { new LabelPrimitive("l", "L") })));
        var flyout = Assert.IsType<Flyout>(anchor.Flyout);

        var window = new Window { Width = 400, Height = 300, Content = anchor };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        flyout.ShowAt(anchor);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(flyout.IsOpen, "the premise: the flyout really is open before the dismissal");

        Assert.True(PrimitiveRenderer.TryDismissFlyout(anchor));
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.False(flyout.IsOpen);

        window.Close();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// The two ways a dismissal must decline rather than fail (Task 6b). A component can ask for
    /// anything: a primitive key that names no flyout at all, or a flyout that simply is not open —
    /// the bar refuses both silently, the same way <c>TryApplyValue</c> silently misses a key with no
    /// primitive behind it. Returning false for the first is what lets <c>ComponentBarHost</c> stay
    /// free of a type-switch on primitives.
    /// </summary>
    [AvaloniaFact]
    public void A_dismissal_declines_for_a_non_flyout_primitive_and_is_a_no_op_when_nothing_is_open()
    {
        var label = Render(new LabelPrimitive("l", "L"));
        Assert.False(PrimitiveRenderer.TryDismissFlyout(label));

        var anchor = Assert.IsType<Button>(Render(new FlyoutPrimitive("grid", null!)));
        var flyout = Assert.IsType<Flyout>(anchor.Flyout);
        Assert.False(flyout.IsOpen);
        Assert.True(PrimitiveRenderer.TryDismissFlyout(anchor));   // sink found, nothing to close
        Assert.False(flyout.IsOpen);
    }

    // The stack's real declared shape: a glyph beside a flyout containing a surface. Strengthened
    // from the brief's version (which only checked Children[1] is a Button): now that every
    // interactive primitive is wrapped in a Button, the glyph at Children[0] is ALSO a Button, so
    // "Children[1] is a Button" alone no longer distinguishes a glyph from a flyout — it would pass
    // even if the two arms were swapped. Pinning the glyph's wrapper to have a null Flyout and a
    // Viewbox Content (the shape Task 1's glyph tests assert), and the flyout's own Button to have
    // a non-null Flyout, is what actually proves each arm renders the primitive it was given.
    [AvaloniaFact]
    public void The_stack_manifests_declared_tree_renders_a_glyph_and_a_flyout()
    {
        var manifest = StackComponentManifest.Create();
        var strip = Assert.IsType<StackPanel>(
            PrimitiveRenderer.RenderAll(manifest.View, Empty(), 16, (_, _, _) => { }));
        // Three arms as of stacks-switchover Task 6, which completed the declared tree: the glyph,
        // the boolean attention cue the legacy "New items" dot became, and the flyout.
        Assert.Equal(3, strip.Children.Count);

        var glyphButton = Assert.IsType<Button>(strip.Children[0]);
        Assert.IsType<Viewbox>(Assert.IsType<GlyphIcon>(glyphButton.Content).Child);
        Assert.Null(glyphButton.Flyout);

        // The cue is NOT a Button: PrimitiveRenderer excludes an AttentionPrimitive from the
        // interactive wrapper by primitive type, so "tapped the dot" is a gesture that cannot exist.
        Assert.IsType<ContentControl>(strip.Children[1]);

        var flyoutButton = Assert.IsType<Button>(strip.Children[2]);
        Assert.NotNull(flyoutButton.Flyout);
    }
}
