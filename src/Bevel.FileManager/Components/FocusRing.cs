using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Bevel.UI;

namespace Bevel.FileManager.Components;

/// <summary>The dotted rectangle that shows keyboard focus on a row or tab that is not a themed control.</summary>
internal static class FocusRing
{
    public static void Attach(Control target) => target.FocusAdorner = new FuncTemplate<Control?>(() =>
    {
        var ring = new Rectangle
        {
            IsHitTestVisible = false,
            Margin = new Thickness(1),
            StrokeThickness = 1,
            StrokeDashArray = new AvaloniaList<double> { 1, 2 },
        };
        ring[!Shape.StrokeProperty] = new DynamicResourceExtension(ThemeTokens.BrushWindowText);
        return ring;
    });
}
