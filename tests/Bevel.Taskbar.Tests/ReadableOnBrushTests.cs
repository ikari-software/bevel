using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Bevel.Core;
using Bevel.UI;
using Bevel.UI.Blue2001;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>The Luna Start-menu version line must read on whatever colour the footer band has — the
/// band is re-tinted per theme and per variant at runtime, so a fixed white was unreadable on Flat's
/// beige and Pastel's mint.</summary>
public class ReadableOnBrushTests
{
    private static LinearGradientBrush Gradient(params (string Hex, double Offset)[] stops)
    {
        var b = new LinearGradientBrush();
        foreach (var (hex, offset) in stops) b.GradientStops.Add(new GradientStop(Color.Parse(hex), offset));
        return b;
    }

    private static Color Pick(IBrush bg) =>
        ((ISolidColorBrush)ReadableOnBrush.Instance.Convert(bg, typeof(IBrush), null, null!)).Color;

    // Footer stops the shipped themes declare statically (Blue2001Theme/Variant Hybrid, FlatTheme, PastelTheme).
    [AvaloniaFact] public void Blue2001_dark_blue_band_keeps_white() =>
        Assert.Equal(ReadableOnBrush.Light, Pick(Gradient(("#3F8CE8", 0), ("#245EDC", 0.5), ("#1A4FBE", 1))));

    [AvaloniaFact] public void Flat_beige_band_gets_dark_text() =>
        Assert.Equal(ReadableOnBrush.Dark, Pick(Gradient(("#ECE9D8", 0), ("#DCD7C8", 1))));

    [AvaloniaFact] public void Pastel_mint_band_gets_dark_text() =>
        Assert.Equal(ReadableOnBrush.Dark, Pick(Gradient(("#BFE3C4", 0), ("#8FC79A", 1))));

    /// <summary>The Gloss "bead": a near-white highlight above a hard edge at 0.5, saturated body below.
    /// Averaging the four stops read light enough to pick dark text on a visibly dark blue band; the
    /// centred text sits on the body, so it must stay white.</summary>
    [AvaloniaFact] public void A_bright_highlight_above_the_text_does_not_flip_it_dark() =>
        Assert.Equal(ReadableOnBrush.Light, Pick(Gradient(
            ("#96B2EE", 0), ("#507EE3", 0.5), ("#1F51BD", 0.5), ("#4375E1", 1))));

    [AvaloniaFact] public void Hard_edge_resolves_to_the_later_stop()
    {
        var stops = Gradient(("#FFFFFF", 0), ("#FFFFFF", 0.5), ("#000000", 0.5), ("#000000", 1)).GradientStops.ToArray();
        Assert.Equal(Colors.Black, ReadableOnBrush.ColorAt(stops, 0.5));
        Assert.Equal(Colors.White, ReadableOnBrush.ColorAt(stops, 0.49));
        Assert.Equal(Colors.Black, ReadableOnBrush.ColorAt(stops, 2));
    }

    [AvaloniaFact] public void Solid_brushes_and_unknown_brushes()
    {
        Assert.Equal(ReadableOnBrush.Dark, Pick(new SolidColorBrush(Colors.White)));
        Assert.Equal(ReadableOnBrush.Light, Pick(new SolidColorBrush(Color.Parse("#202020"))));
        Assert.Equal(ReadableOnBrush.Light,
            ((ISolidColorBrush)ReadableOnBrush.Instance.Convert(null, typeof(IBrush), null, null!)).Color);
        Assert.Equal(ReadableOnBrush.Light, Pick(new LinearGradientBrush()));   // no stops: nothing to read
    }

    /// <summary>The binding is live: a variant engine swapping the footer brush flips the text with it.</summary>
    [AvaloniaFact]
    public void Version_text_follows_the_footer_band_when_it_is_retinted()
    {
        var menu = new StartMenu();
        var footer = menu.FindControl<Border>("Blue2001Footer")!;
        var text = menu.FindControl<TextBlock>("Blue2001VersionText")!;

        footer.Background = Gradient(("#ECE9D8", 0), ("#DCD7C8", 1));                          // Flat
        Assert.Equal(ReadableOnBrush.Dark, ((ISolidColorBrush)text.Foreground!).Color);

        footer.Background = Gradient(("#3F8CE8", 0), ("#245EDC", 0.5), ("#1A4FBE", 1));        // Blue2001
        Assert.Equal(ReadableOnBrush.Light, ((ISolidColorBrush)text.Foreground!).Color);
    }
}

/// <summary>Every footer the recolour ENGINES actually produce — not copied stops — must get version text
/// that clears 3:1 (WCAG's floor for UI text of this weight) against the band it sits on. Copied stops
/// missed the Gloss bead; this walks every Blue2001 colour x gloss and every Flat colourway.</summary>
[Collection("TaskbarTheme")]
public class ReadableOnRealFootersTests
{
    private static double TextContrast(IBrush footer)
    {
        var band = ReadableOnBrush.BandLuminance(footer)!.Value;
        var text = ((ISolidColorBrush)ReadableOnBrush.Instance.Convert(footer, typeof(IBrush), null, null!)).Color;
        return ReadableOnBrush.Contrast(band, ReadableOnBrush.RelativeLuminance(text));
    }

    private static IBrush Footer() =>
        Assert.IsAssignableFrom<IBrush>(Application.Current!.Resources["Bevel.Brush.StartMenuFooter"]);

    public static TheoryData<string, string> Blue2001Variants()
    {
        var data = new TheoryData<string, string>();
        foreach (var (color, _) in Blue2001VariantService.Colors)
            foreach (var (gloss, _) in Blue2001VariantService.Glosses)
                data.Add(color, gloss);
        return data;
    }

    [AvaloniaTheory]
    [MemberData(nameof(Blue2001Variants))]
    public void Every_Blue2001_footer_gets_readable_version_text(string color, string gloss)
    {
        try
        {
            Blue2001VariantService.Apply(color, gloss);
            var contrast = TextContrast(Footer());
            Assert.True(contrast >= 3.0, $"{color}/{gloss}: version text contrast {contrast:F2} < 3:1");
        }
        finally { Blue2001VariantService.Clear(); }
    }

    [AvaloniaFact]
    public void The_Luna_Blue_gloss_footer_keeps_white_text()
    {
        try
        {
            Blue2001VariantService.Apply("Blue", "Gloss");
            var text = ((ISolidColorBrush)ReadableOnBrush.Instance.Convert(Footer(), typeof(IBrush), null, null!)).Color;
            Assert.Equal(ReadableOnBrush.Light, text);
        }
        finally { Blue2001VariantService.Clear(); }
    }

    public static TheoryData<string> FlatColourways()
    {
        var data = new TheoryData<string>();
        // "Blue" is theme-native (FlatTheme.axaml's own footer, covered by the static case above): the engine
        // injects nothing for it, so only the re-tinting colourways are exercised here.
        foreach (var (id, _) in FlatVariantService.Variants)
            if (id != FlatVariantService.Default) data.Add(id);
        return data;
    }

    [AvaloniaTheory]
    [MemberData(nameof(FlatColourways))]
    public void Every_Flat_colourway_footer_gets_readable_version_text(string colourway)
    {
        try
        {
            FlatVariantService.Apply(new BevelSettings { FlatVariant = colourway });
            var contrast = TextContrast(Footer());
            Assert.True(contrast >= 3.0, $"Flat {colourway}: version text contrast {contrast:F2} < 3:1");
        }
        finally { FlatVariantService.Clear(); }
    }
}
