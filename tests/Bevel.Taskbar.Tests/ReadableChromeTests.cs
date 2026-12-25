using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Bevel.UI;
using Bevel.UI.Blue2001;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>Text and symbols have to stand out from what they are drawn on, in every colourway of every
/// theme. White was built into several places, and vanished wherever a colourway turned the surface pale.</summary>
[Collection("TaskbarTheme")]
public class ReadableChromeTests
{
    public static TheoryData<string, string> Looks()
    {
        var looks = new TheoryData<string, string> { { ThemeIds.Industrial1999, "" }, { ThemeIds.Pastel, "" } };
        foreach (var (id, _) in FlatVariantService.Variants) looks.Add(ThemeIds.Flat, id);
        foreach (var (color, _) in Blue2001VariantService.Colors)
            foreach (var (gloss, _) in Blue2001VariantService.Glosses) looks.Add(ThemeIds.Blue2001, $"{color} {gloss}");
        return looks;
    }

    private static void Switch(string theme, string look)
    {
        var parts = look.Split(' ');
        ThemeService.Apply(theme);
        ThemeVariants.Apply(new BevelSettings
        {
            ThemeId = theme,
            ColorScheme = "StandardWindows",
            FlatVariant = theme == ThemeIds.Flat ? look : "Blue",
            Blue2001Color = theme == ThemeIds.Blue2001 ? parts[0] : "Blue",
            Blue2001Gloss = theme == ThemeIds.Blue2001 ? parts[1] : "Hybrid",
        });
    }

    private static IBrush Find(object key) =>
        Assert.IsAssignableFrom<IBrush>(Application.Current!.TryGetResource(key, null, out var v) ? v : null);

    private static void Reads(IBrush? ink, IBrush? surface, string what, double least = 3)
    {
        var ratio = ReadableOnBrush.Contrast(ReadableOnBrush.BandLuminance(ink)!.Value, ReadableOnBrush.BandLuminance(surface)!.Value);
        Assert.True(ratio >= least, $"{what}: contrast {ratio:0.0}");
    }

    private static void InLook(string theme, string look, Action check)
    {
        try { Switch(theme, look); check(); }
        finally { Switch(ThemeIds.Industrial1999, ""); }
    }

    [AvaloniaTheory, MemberData(nameof(Looks))]
    public void Start_menu_rows_and_places_read(string theme, string look) => InLook(theme, look, () =>
    {
        Reads(Find("Bevel.Brush.HighlightText"), Find("Bevel.Brush.Highlight"), "selected row");
        if (theme == ThemeIds.Industrial1999) return;   // its Start menu has a single column and no header
        Reads(Find("Bevel.Brush.StartMenuPlaceText"), Find("Bevel.Brush.StartMenuPlacesColumn"), "place");
        Reads(ReadableOnBrush.For(Find("Bevel.Brush.StartMenuHeader")), Find("Bevel.Brush.StartMenuHeader"), "user name");
    });

    [AvaloniaTheory, MemberData(nameof(Looks))]
    public void Caption_and_combo_symbols_read(string theme, string look) => InLook(theme, look, () =>
    {
        if (theme == ThemeIds.Blue2001)
        {
            Reads(Find("Blue2001.Brush.CaptionGlyph"), Find("Bevel.Brush.CaptionButton"), "caption symbol");
            Reads(Find("Blue2001.Brush.ComboGlyph"), Find("Bevel.Brush.TaskButton"), "combo arrow");
        }
        if (theme == ThemeIds.Flat) Reads(Find("Flat.Brush.CaptionGlyph"), Find("Flat.Brush.CaptionButton"), "caption symbol");
    });

    [AvaloniaTheory, InlineData("Blue"), InlineData("Ergonomic"), InlineData("Silver"), InlineData("Amber")]
    public void Flat_window_titles_read_in_front_and_behind(string look) => InLook(ThemeIds.Flat, look, () =>
    {
        var back = new BevelWindow { Title = "Documents", Width = 420, Height = 90 };
        var front = new BevelWindow { Title = "Downloads", Width = 420, Height = 90 };
        back.Show();
        front.Show();
        front.Activate();
        // The headless platform never deactivates a window, so say it as the window itself would.
        ((IPseudoClasses)back.Classes).Set(":active", false);
        ((IPseudoClasses)front.Classes).Set(":active", true);
        Dispatcher.UIThread.RunJobs();
        try
        {
            foreach (var window in new[] { back, front })
            {
                var title = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "PART_Title");
                var bar = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_GradientBar");
                Reads(title.Foreground, bar.Background, $"{window.Title} title");
                if (Environment.GetEnvironmentVariable("BEVEL_LOOK") is { Length: > 0 } folder)
                    window.CaptureRenderedFrame()!.Save(System.IO.Path.Combine(folder, $"flat-{look}-{window.Title}.png"));
            }

        }
        finally { front.Close(); back.Close(); }
    });

    [AvaloniaTheory, MemberData(nameof(Looks))]
    public void Flyout_text_reads_on_the_popup(string theme, string look) => InLook(theme, look, () =>
    {
        var button = new Button();
        var window = new Window { Content = button, Width = 200, Height = 100 };
        window.Show();
        var flyout = Assert.IsType<Button>(PrimitiveRenderer.Render(
            new FlyoutPrimitive("menu", [new LabelPrimitive("open", "Open folder")]),
            new ComponentState("i", new Dictionary<string, string>(), Inert: false), 16, (_, _, _) => { }));
        window.Content = flyout;
        Dispatcher.UIThread.RunJobs();
        flyout.Flyout!.ShowAt(flyout);
        Dispatcher.UIThread.RunJobs();
        try
        {
            var label = (Control)((Flyout)flyout.Flyout).Content!;
            var text = label.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Open folder");
            var popup = text.GetVisualAncestors().OfType<FlyoutPresenter>().First();
            Reads(text.Foreground, popup.Background, "flyout label", 4.5);
            Reads(Find(Classic.CommonControls.SystemColors.ControlTextBrushKey), popup.Background, "stack names", 4.5);
        }
        finally { flyout.Flyout.Hide(); window.Close(); }
    });
}
