using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Bevel.Taskbar;

/// <summary>
/// Picks a text brush that reads on a given background brush: whichever of near-black or white has the
/// higher WCAG contrast ratio against the background's mean colour (a gradient's stops are averaged).
///
/// <para>For text on a surface whose colour is NOT a fixed theme token: the Luna Start-menu footer is
/// regenerated at runtime by both recolour engines (Blue2001Variant per Blue/Silver/Black/Purple,
/// FlatVariantService per colourway), and the shipped themes range from Blue2001's dark blue band to
/// Flat's beige and Pastel's mint. A static text colour is wrong on some of them; binding the text to
/// the surface it sits on is right on all of them, including future themes and variants.</para>
/// </summary>
public sealed class ReadableOnBrush : IValueConverter
{
    public static ReadableOnBrush Instance { get; } = new();

    public static readonly Color Dark = Color.FromRgb(0x1E, 0x24, 0x30);
    public static readonly Color Light = Colors.White;

    private static readonly IBrush DarkBrush = new ImmutableSolidColorBrush(Dark);
    private static readonly IBrush LightBrush = new ImmutableSolidColorBrush(Light);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        MeanColor(value as IBrush) is { } bg && PrefersDark(bg) ? DarkBrush : LightBrush;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    /// <summary>True when near-black text contrasts better than white on <paramref name="bg"/>.</summary>
    public static bool PrefersDark(Color bg)
    {
        var l = RelativeLuminance(bg);
        var vsDark = (l + 0.05) / (RelativeLuminance(Dark) + 0.05);
        var vsLight = (RelativeLuminance(Light) + 0.05) / (l + 0.05);
        return vsDark > vsLight;
    }

    /// <summary>The brush's representative colour: a solid colour, or the mean of a gradient's stops.
    /// Null for brushes with no colour to read (images, null) — the converter then keeps white.</summary>
    public static Color? MeanColor(IBrush? brush)
    {
        switch (brush)
        {
            case ISolidColorBrush solid:
                return solid.Color;
            case IGradientBrush { GradientStops.Count: > 0 } gradient:
                double r = 0, g = 0, b = 0;
                foreach (var stop in gradient.GradientStops) { r += stop.Color.R; g += stop.Color.G; b += stop.Color.B; }
                var n = gradient.GradientStops.Count;
                return Color.FromRgb((byte)Math.Round(r / n), (byte)Math.Round(g / n), (byte)Math.Round(b / n));
            default:
                return null;
        }
    }

    private static double RelativeLuminance(Color c) =>
        0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

    private static double Channel(byte v)
    {
        var s = v / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }
}
