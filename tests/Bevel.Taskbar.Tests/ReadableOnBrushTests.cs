using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>The Luna Start-menu version line must read on whatever colour the footer band has — the
/// band is re-tinted per theme and per variant at runtime, so a fixed white was unreadable on Flat's
/// beige and Pastel's mint.</summary>
public class ReadableOnBrushTests
{
    private static LinearGradientBrush Gradient(params string[] hex)
    {
        var b = new LinearGradientBrush();
        for (var i = 0; i < hex.Length; i++)
            b.GradientStops.Add(new GradientStop(Color.Parse(hex[i]), hex.Length == 1 ? 0 : i / (double)(hex.Length - 1)));
        return b;
    }

    private static Color Pick(IBrush bg) =>
        ((ISolidColorBrush)ReadableOnBrush.Instance.Convert(bg, typeof(IBrush), null, null!)).Color;

    // The footer stops each shipped theme actually uses (Blue2001Variant, FlatTheme, PastelTheme).
    [AvaloniaFact] public void Blue2001_dark_blue_band_keeps_white() =>
        Assert.Equal(ReadableOnBrush.Light, Pick(Gradient("#3F8CE8", "#245EDC", "#1A4FBE")));

    [AvaloniaFact] public void Flat_beige_band_gets_dark_text() =>
        Assert.Equal(ReadableOnBrush.Dark, Pick(Gradient("#ECE9D8", "#DCD7C8")));

    [AvaloniaFact] public void Pastel_mint_band_gets_dark_text() =>
        Assert.Equal(ReadableOnBrush.Dark, Pick(Gradient("#BFE3C4", "#8FC79A")));

    [AvaloniaFact] public void Solid_brushes_and_unknown_brushes()
    {
        Assert.Equal(ReadableOnBrush.Dark, Pick(new SolidColorBrush(Colors.White)));
        Assert.Equal(ReadableOnBrush.Light, Pick(new SolidColorBrush(Color.Parse("#202020"))));
        Assert.Equal(ReadableOnBrush.Light,
            ((ISolidColorBrush)ReadableOnBrush.Instance.Convert(null, typeof(IBrush), null, null!)).Color);
    }

    /// <summary>The binding is live: a variant engine swapping the footer brush flips the text with it.</summary>
    [AvaloniaFact]
    public void Version_text_follows_the_footer_band_when_it_is_retinted()
    {
        var menu = new StartMenu();
        var footer = menu.FindControl<Border>("Blue2001Footer")!;
        var text = menu.FindControl<TextBlock>("Blue2001VersionText")!;

        footer.Background = Gradient("#ECE9D8", "#DCD7C8");                    // Flat
        Assert.Equal(ReadableOnBrush.Dark, ((ISolidColorBrush)text.Foreground!).Color);

        footer.Background = Gradient("#3F8CE8", "#245EDC", "#1A4FBE");         // Blue2001
        Assert.Equal(ReadableOnBrush.Light, ((ISolidColorBrush)text.Foreground!).Color);
    }
}
