using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Bevel.UI;

/// <summary>
/// Picks a text brush that reads on a given background brush: whichever of near-black or white has the
/// higher WCAG contrast ratio against the band the text actually sits on.
///
/// <para>For text on a surface whose colour is NOT a fixed theme token: the Luna Start-menu footer is
/// regenerated at runtime by both recolour engines (Blue2001Variant per colour x gloss, FlatVariantService
/// per colourway), and the shipped themes range from Blue2001's dark blue band to Flat's beige and
/// Pastel's mint. A static text colour is wrong on some of them; binding the text to the surface it sits
/// on is right on all of them, including future themes and variants.</para>
///
/// <para>"The band the text sits on" is the MIDDLE of the gradient (<see cref="TextSpanFrom"/>..
/// <see cref="TextSpanTo"/>), sampled with each stop's real offset, and averaged as luminance. Averaging
/// the raw stops was wrong: the Gloss "bead" carries a near-white highlight above a hard edge at 0.5, and
/// its stop mean read light enough to pick dark text on a visibly saturated blue band, while the
/// vertically centred text sits on the body below the highlight.</para>
/// </summary>
public sealed class ReadableOnBrush : IValueConverter
{
    public static ReadableOnBrush Instance { get; } = new();

    public static readonly Color Dark = Color.FromRgb(0x1E, 0x24, 0x30);
    public static readonly Color Light = Colors.White;

    /// <summary>The part of the gradient axis a vertically centred line of text covers.</summary>
    public const double TextSpanFrom = 0.25, TextSpanTo = 0.75;
    private const int Samples = 33;

    private static readonly IBrush DarkBrush = new ImmutableSolidColorBrush(Dark);
    private static readonly IBrush LightBrush = new ImmutableSolidColorBrush(Light);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BandLuminance(value as IBrush) is { } l && PrefersDark(l) ? DarkBrush : LightBrush;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    /// <summary>True when near-black text contrasts better than white on <paramref name="bg"/>.</summary>
    public static bool PrefersDark(Color bg) => PrefersDark(RelativeLuminance(bg));

    /// <summary>True when near-black text contrasts better than white on a background of this luminance.</summary>
    public static bool PrefersDark(double luminance) =>
        Contrast(luminance, RelativeLuminance(Dark)) > Contrast(luminance, RelativeLuminance(Light));

    /// <summary>WCAG contrast ratio between two relative luminances.</summary>
    public static double Contrast(double a, double b) => (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);

    /// <summary>Mean relative luminance of the band text sits on: a solid colour's own, or a gradient's
    /// sampled across <see cref="TextSpanFrom"/>..<see cref="TextSpanTo"/> of its axis. Null for brushes
    /// with no colour to read (images, empty gradients, null) — the converter then keeps white. Alpha and
    /// brush opacity are ignored: the footers are opaque.</summary>
    public static double? BandLuminance(IBrush? brush)
    {
        switch (brush)
        {
            case ISolidColorBrush solid:
                return RelativeLuminance(solid.Color);
            case IGradientBrush { GradientStops.Count: > 0 } gradient:
                var stops = gradient.GradientStops.OrderBy(s => s.Offset).ToArray();   // stable: hard edges keep order
                double sum = 0;
                for (var i = 0; i < Samples; i++)
                    sum += RelativeLuminance(ColorAt(stops, TextSpanFrom + (TextSpanTo - TextSpanFrom) * i / (Samples - 1)));
                return sum / Samples;
            default:
                return null;
        }
    }

    /// <summary>The gradient's colour at <paramref name="t"/>, interpolated in sRGB between the stops that
    /// bracket it the way the renderer does. A hard edge (two stops at one offset) resolves to the later
    /// stop at that exact offset; t outside the stops clamps to the end stop.</summary>
    public static Color ColorAt(IReadOnlyList<IGradientStop> stops, double t)
    {
        if (t <= stops[0].Offset) return stops[0].Color;
        for (var i = 0; i < stops.Count - 1; i++)
        {
            var a = stops[i];
            var b = stops[i + 1];
            if (t >= b.Offset) continue;
            var span = b.Offset - a.Offset;
            var f = span <= 0 ? 1.0 : (t - a.Offset) / span;
            return Color.FromRgb(Lerp(a.Color.R, b.Color.R, f), Lerp(a.Color.G, b.Color.G, f), Lerp(a.Color.B, b.Color.B, f));
        }
        return stops[^1].Color;
    }

    private static byte Lerp(byte a, byte b, double f) => (byte)Math.Round(a + (b - a) * f);

    /// <summary>The brush <see cref="Convert"/> picks, for code that writes theme resources.</summary>
    public static IBrush For(IBrush background) => (IBrush)Instance.Convert(background, typeof(IBrush), null, CultureInfo.InvariantCulture);

    /// <summary>The dark shadow behind white text on a surface; none behind dark text, which it would smudge.</summary>
    public static IValueConverter Shadow { get; } = new FuncValueConverter<IBrush?, IEffect?>(bg =>
        BandLuminance(bg) is { } l && PrefersDark(l) ? null
            : new ImmutableDropShadowEffect(0, 1, 3, Color.Parse("#123A8F"), 0.55));

    public static double RelativeLuminance(Color c) =>
        0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

    private static double Channel(byte v)
    {
        var s = v / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }
}
