using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Bevel.Core.Components;
using Bevel.Core.Vfs;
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
    /// <summary>Renders one primitive. <paramref name="onInput"/> receives (primitiveKey, kind).</summary>
    public static Control Render(
        ComponentPrimitive primitive, ComponentState state, int glyphSize, Action<string, string> onInput)
    {
        var control = Build(primitive, state, glyphSize, onInput);
        Attach(control, primitive.Key, onInput);
        return control;
    }

    /// <summary>Renders a whole tree in declared order into a horizontal strip.</summary>
    public static Control RenderAll(
        IReadOnlyList<ComponentPrimitive> primitives, ComponentState state, int glyphSize,
        Action<string, string> onInput)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3,
                                     VerticalAlignment = VerticalAlignment.Center };
        foreach (var p in primitives ?? Array.Empty<ComponentPrimitive>())
            panel.Children.Add(Render(p, state, glyphSize, onInput));
        return panel;
    }

    private static Control Build(
        ComponentPrimitive primitive, ComponentState state, int glyphSize, Action<string, string> onInput)
    {
        switch (primitive)
        {
            case LabelPrimitive label:
            {
                var text = Value(state, label.Key) ?? label.Text ?? "";
                var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
                t[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Bevel.Brush.TrayText");
                return t;
            }

            case GlyphPrimitive glyph:
                // The manifest's glyphId IS the semantic id, so a third party names icons in the same
                // vocabulary Bevel's own themes map. No fallback is written here on purpose:
                // Glyphs.Icon returns a non-nullable Control, and BuildGlyph's final fall-through is
                // already DocGlyph, so an unknown id renders the generic document glyph rather than
                // an empty hole. A `??` here would be dead code.
                return Glyphs.Icon(glyphSize, new IconKey(SemanticId: glyph.GlyphId, Size: glyphSize));

            case BadgePrimitive badge:
            {
                var raw = Value(state, badge.Key);
                var count = int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                    ? n : badge.Count;
                var host = new ContentControl { Content = count, VerticalAlignment = VerticalAlignment.Center };
                host[!ContentControl.ThemeProperty] = new DynamicResourceExtension("Bevel.Theme.TaskBadge");
                // Hidden at zero, and hidden for an unparseable value — a badge is a count or nothing.
                host.IsVisible = count > 0;
                return host;
            }

            case SeparatorPrimitive:
            {
                var d = new Border { Width = 1, Margin = new Avalonia.Thickness(2, 2) };
                d[!Border.BackgroundProperty] = new DynamicResourceExtension("Bevel.Brush.ButtonShadow");
                return d;
            }

            // Flyout and surface are Task 2 and Task 3. Until then a declared one renders a themed
            // placeholder at its intrinsic size rather than vanishing, so layout stays honest.
            case SurfacePrimitive surface:
                return Placeholder(surface.IntrinsicWidth, surface.IntrinsicHeight, surface.AccessibleName);

            case FlyoutPrimitive:
                return Placeholder(glyphSize, glyphSize, "Flyout");

            default:
                // An unrecognised primitive — a third party deriving from the open hierarchy — renders
                // a placeholder rather than nothing, so the gap is visible instead of silent.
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
    /// The input binding for one primitive, stored ON the control so the gesture handlers and the
    /// test seam invoke the same delegate. An attached property rather than a closure-only handler
    /// because a test cannot fabricate a TappedEventArgs without a real PointerEventArgs.
    /// </summary>
    private static readonly AttachedProperty<Action<string>?> InputSinkProperty =
        AvaloniaProperty.RegisterAttached<Control, Action<string>?>("InputSink", typeof(PrimitiveRenderer));

    private static void Attach(Control control, string key, Action<string, string> onInput)
    {
        Action<string> sink = kind => onInput(key, kind);
        control.SetValue(InputSinkProperty, sink);
        control.Tapped += (_, _) => sink("tapped");
        control.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space) { sink("tapped"); e.Handled = true; }
        };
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
