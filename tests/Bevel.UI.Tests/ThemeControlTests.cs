using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.UI.Blue2001;
using Classic.Avalonia.Theme;
using Classic.CommonControls;
using Xunit;

namespace Bevel.UI.Tests;

/// <summary>What the skins draw on ordinary controls: menus, buttons, text boxes, captions, selection.
/// Set BEVEL_LOOK to a folder to get a picture of each look.</summary>
public class ThemeControlTests
{
    public static TheoryData<string, string> Looks()
    {
        var looks = new TheoryData<string, string> { { ThemeIds.Pastel, "" } };
        foreach (var scheme in new[] { "StandardWindows", "Brick", "HighContrastBlack", "HighContrastWhite" }) looks.Add(ThemeIds.Industrial1999, scheme);
        foreach (var (id, _) in FlatVariantService.Variants) looks.Add(ThemeIds.Flat, id);
        foreach (var (id, _) in Blue2001VariantService.Colors) looks.Add(ThemeIds.Blue2001, id);
        return looks;
    }

    private static BevelSettings Settings(string theme, string look) => new()
    {
        ThemeId = theme,
        ColorScheme = theme == ThemeIds.Industrial1999 ? look : "",
        FlatVariant = theme == ThemeIds.Flat ? look : "",
        Blue2001Color = theme == ThemeIds.Blue2001 ? look : "",
    };

    private static void Switch(BevelSettings s)
    {
        Assert.True(ThemeService.Apply(s.ThemeId));
        ThemeVariants.Apply(s);
    }

    private static void InLook(string theme, string look, Action check)
    {
        try { Switch(Settings(theme, look)); check(); }
        finally { Switch(Settings(ThemeIds.Industrial1999, "")); }
    }

    private static IBrush Brush(object key) =>
        Assert.IsAssignableFrom<IBrush>(Application.Current!.TryGetResource(key, null, out var v) ? v : null);

    private static Color Top(IBrush? brush) => brush switch
    {
        ISolidColorBrush s => s.Color,
        IGradientBrush g => g.GradientStops[0].Color,
        _ => throw new Xunit.Sdk.XunitException($"no colour in {brush}"),
    };

    private static void Reads(IBrush? ink, IBrush? surface, string what, double least)
    {
        var ratio = ReadableOnBrush.Contrast(ReadableOnBrush.BandLuminance(ink)!.Value, ReadableOnBrush.BandLuminance(surface)!.Value);
        Assert.True(ratio >= least, $"{what}: contrast {ratio:0.0}");
    }

    private static T Part<T>(Visual root, string name) where T : StyledElement =>
        root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    private static void Shot(TopLevel top, string name)
    {
        if (Environment.GetEnvironmentVariable("BEVEL_LOOK") is not { Length: > 0 } folder) return;
        top.CaptureRenderedFrame();   // the first can still be the previous frame
        top.CaptureRenderedFrame()!.Save(System.IO.Path.Combine(folder, name + ".png"));
    }

    private static T Shown<T>(T window) where T : Window
    {
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [AvaloniaTheory, MemberData(nameof(Looks))]
    public void Selection_in_lists_and_combo_boxes_uses_the_looks_own_colour(string theme, string look) => InLook(theme, look, () =>
    {
        Assert.Equal(Top(Brush("Bevel.Brush.Highlight")), Top(Brush(SystemColors.HighlightBrushKey)));
        Assert.Equal(Top(Brush("Bevel.Brush.HighlightText")), Top(Brush(SystemColors.HighlightTextBrushKey)));
        if (look != "Brick") Reads(Brush(SystemColors.HighlightTextBrushKey), Brush(SystemColors.HighlightBrushKey), "selected row", 4);
    });

    [AvaloniaTheory, MemberData(nameof(Looks))]
    public void Every_look_draws_its_controls(string theme, string look) => InLook(theme, look, () =>
    {
        var file = new MenuItem { Header = "_File", ItemsSource = new object[]
        {
            new MenuItem { Header = "Open", InputGesture = new KeyGesture(Key.O, KeyModifiers.Control) },
            new MenuItem { Header = "Details", ToggleType = MenuItemToggleType.Radio, IsChecked = true },
            new MenuItem { Header = "Status Bar", ToggleType = MenuItemToggleType.CheckBox, IsChecked = true },
            new Separator(),
            new MenuItem { Header = "Send To", ItemsSource = new[] { new MenuItem { Header = "Desktop" } } },
            new MenuItem { Header = "Paste", IsEnabled = false },
        } };
        var list = new ListBox { ItemsSource = new[] { "Documents", "Pictures" }, SelectedIndex = 1, Height = 50 };
        var body = new StackPanel { Margin = new Thickness(10), Spacing = 8, Children =
        {
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children =
            {
                new Button { Content = "OK", Width = 80, IsDefault = true }, new Button { Content = "Cancel", Width = 80 },
                new Button { Content = "Apply", Width = 80, IsEnabled = false }, new ToggleButton { Content = "Toggle", Width = 80 },
            } },
            new TextBox { Watermark = "e.g. *.txt or report" },
            new ComboBox { ItemsSource = new[] { "Details", "List" }, SelectedIndex = 0, Width = 150 },
            new CheckBox { Content = "Hide file name extensions", IsChecked = true },
            list,
        } };
        var menu = new Menu { Items = { file, new MenuItem { Header = "_Edit" } } };
        DockPanel.SetDock(menu, Dock.Top);
        var window = Shown(new BevelWindow { Title = "Documents", Width = 400, Height = 270, Content = new DockPanel { Children = { menu, body } } });
        var bar = window.GetVisualDescendants().OfType<Control>().First(c => c.GetType().Name == "AutoAttachTitleBar");
        ((IPseudoClasses)bar.Classes).Set(":active", true);
        list.ContainerFromIndex(1)!.Focus();
        Dispatcher.UIThread.RunJobs();
        var name = $"{theme}-{look}";
        Shot(window, name);
        try
        {
            file.Open();
            Dispatcher.UIThread.RunJobs();
            var first = (MenuItem)file.Items[0]!;
            first.IsSelected = true;
            Dispatcher.UIThread.RunJobs();
            Shot(window, name + "-menu");   // headless popups are drawn inside the window
            var raised = first.GetVisualAncestors().OfType<ClassicBorderDecorator>().Any(b => b.BorderStyle == ClassicBorderStyle.AltRaised);
            Assert.Equal(theme == ThemeIds.Industrial1999, raised);

            ((IPseudoClasses)bar.Classes).Set(":active", false);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Top(Brush("Bevel.Brush.CaptionInactive")), Top(Part<Border>(bar, "PART_GradientBar").Background));
            Shot(window, name + "-behind");
        }
        finally { file.Close(); window.Close(); }
    });

    [AvaloniaTheory, InlineData(ThemeIds.Flat), InlineData(ThemeIds.Pastel)]
    public void Right_click_menus_have_a_flat_border(string theme) => InLook(theme, "Blue", () =>
    {
        var target = new Border { Background = Brushes.White };
        var window = Shown(new Window { Width = 200, Height = 100, Content = target });
        try
        {
            var context = new ContextMenu { ItemsSource = new[] { new MenuItem { Header = "Open" } } };
            var flyout = new MenuFlyout { ItemsSource = new[] { new MenuItem { Header = "Open" } } };
            target.ContextMenu = context;
            context.Open(target);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(context.GetVisualDescendants().OfType<ClassicBorderDecorator>());
            context.Close();
            flyout.ShowAt(target);
            Dispatcher.UIThread.RunJobs();
            var presenter = ((MenuItem)flyout.Items[0]!).FindAncestorOfType<MenuFlyoutPresenter>()!;
            Assert.Empty(presenter.GetVisualDescendants().OfType<ClassicBorderDecorator>());
            flyout.Hide();
        }
        finally { window.Close(); }
    });

    [AvaloniaTheory, InlineData(ThemeIds.Flat), InlineData(ThemeIds.Pastel)]
    public void Text_box_hints_show_until_there_is_text(string theme) => InLook(theme, "Blue", () =>
    {
        var box = new TextBox { Watermark = "Names, separated by commas" };
        var window = Shown(new Window { Content = box });
        try
        {
            var hint = Part<TextBlock>(box, "watermark");
            Assert.True(hint.IsVisible);
            Assert.Equal(box.Watermark, hint.Text);
            box.Text = "a";
            Assert.False(hint.IsVisible);
        }
        finally { window.Close(); }
    });

    [AvaloniaTheory, InlineData(ThemeIds.Flat), InlineData(ThemeIds.Pastel)]
    public async Task Dialogs_offer_only_close_and_maximized_windows_offer_restore(string theme)
    {
        try
        {
            Switch(Settings(theme, "Blue"));
            var owner = Shown(new BevelWindow { Width = 300, Height = 200 });
            var dialog = new BevelWindow { Width = 200, Height = 100, CanResize = false };
            var closed = dialog.ShowDialog(owner);
            Dispatcher.UIThread.RunJobs();
            Assert.False(Part<Button>(dialog, "PART_MinimizeButton").IsVisible);
            Assert.False(Part<Button>(dialog, "PART_RestoreButton").IsVisible);
            Assert.True(Part<Button>(dialog, "PART_CloseButton").IsVisible);
            dialog.Close();
            await closed;

            var glyph = Part<Avalonia.Controls.Shapes.Path>(owner, "RestoreButtonPath");
            var maximize = glyph.Data;
            var buttons = owner.GetVisualDescendants().OfType<CaptionButtons>().First();
            ((IPseudoClasses)buttons.Classes).Set(":maximized", true);
            Dispatcher.UIThread.RunJobs();
            Assert.NotSame(maximize, glyph.Data);
            Shot(owner, theme + "-maximized");
            owner.Close();
        }
        finally { Switch(Settings(ThemeIds.Industrial1999, "")); }
    }

    [AvaloniaTheory, InlineData(ThemeIds.Flat), InlineData(ThemeIds.Pastel)]
    public void The_default_button_is_ringed_and_labels_are_centred(string theme) => InLook(theme, "Blue", () =>
    {
        var ok = new Button { Content = "OK", Width = 90, IsDefault = true };
        var cancel = new Button { Content = "Cancel", Width = 90 };
        var toggle = new ToggleButton { Content = "On", Width = 90 };
        var window = Shown(new Window { Width = 400, Height = 80, Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { ok, cancel, toggle } } });
        try
        {
            Assert.NotNull(Part<Border>(ok, "DefaultRing").BorderBrush);
            Assert.Null(Part<Border>(cancel, "DefaultRing").BorderBrush);
            Assert.Equal(cancel.Bounds.Size, ok.Bounds.Size);
            foreach (var button in new ContentControl[] { ok, cancel, toggle })
            {
                var text = button.GetVisualDescendants().OfType<TextBlock>().First();
                var middle = text.TranslatePoint(new Point(text.Bounds.Width / 2, 0), button)!.Value.X;
                Assert.Equal(45, middle, 1.0);
            }
        }
        finally { window.Close(); }
    });

    [AvaloniaFact]
    public void Pastel_start_button_looks_pressed() => InLook(ThemeIds.Pastel, "", () =>
    {
        Assert.True(Application.Current!.TryGetResource("Bevel.Theme.StartButton", null, out var look));
        var start = new Button { Content = "Bevel", Theme = (Avalonia.Styling.ControlTheme)look! };
        var window = Shown(new Window { Content = start });
        var resting = Part<Border>(start, "Face").Background;
        ((IPseudoClasses)start.Classes).Set(":pressed", true);
        Assert.NotEqual(Top(resting), Top(Part<Border>(start, "Face").Background));
        window.Close();
    });

    [AvaloniaTheory, InlineData("Ergonomic"), InlineData("Silver"), InlineData("Amber")]
    public void Flat_looks_leave_no_blue_behind_and_clear_away_fully(string look)
    {
        object[] keys = ["Bevel.Brush.CaptionInactive", "Bevel.Brush.WindowFrameInactive", "Bevel.Brush.StartMenuBorder",
            "Bevel.Brush.StartMenuHeaderRule", "Bevel.Brush.StartMenuHeaderRuleLight", "Flat.Brush.BorderHover",
            SystemColors.HighlightBrushKey, SystemColors.HighlightTextBrushKey];
        InLook(ThemeIds.Flat, "Blue", () =>
        {
            var blue = keys.Select(k => Top(Brush(k))).ToArray();
            ThemeVariants.Apply(Settings(ThemeIds.Flat, look));
            foreach (var key in keys[..^2])
            {
                var c = Top(Brush(key));
                Assert.True(c.B <= Math.Max(c.R, c.G) + 1, $"{key} is still blue: {c}");
            }
            Reads(Brush(SystemColors.InactiveCaptionTextBrushKey), Brush("Bevel.Brush.CaptionInactive"), "background title", 4.5);
            ThemeVariants.Apply(Settings(ThemeIds.Flat, "Blue"));
            Assert.Equal(blue, keys.Select(k => Top(Brush(k))));
        });
    }

    [AvaloniaFact]
    public void Bevel_2001_column_headers_match_its_window_face() => InLook(ThemeIds.Blue2001, "Blue", () =>
        Assert.Equal(Top(Brush("Bevel.Brush.ButtonFace")), Top(Brush("Bevel.Brush.ColumnHeader"))));

    [AvaloniaTheory, InlineData(ThemeIds.Industrial1999), InlineData(ThemeIds.Flat)]
    public void The_chosen_font_reaches_windows_menus_and_titles_and_goes_away_again(string theme) => InLook(theme, "", () =>
    {
        var item = new MenuItem { Header = "Open" };
        var flyout = new MenuFlyout { ItemsSource = new[] { item } };
        var text = new TextBlock { Text = "Hello" };
        var window = Shown(new BevelWindow { Title = "Title", Width = 200, Height = 100, Content = text });
        var title = Part<TextBlock>(window, "PART_Title");
        var before = (text.FontFamily, title.FontFamily);
        Assert.Equal("Noto Sans", text.FontFamily.Name);
        try
        {
            FontService.Apply("Courier New");
            flyout.ShowAt(text);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Courier New", text.FontFamily.Name);
            Assert.Equal("Courier New", title.FontFamily.Name);
            Assert.Equal("Courier New", item.FontFamily.Name);
        }
        finally { flyout.Hide(); FontService.Apply(""); }
        Assert.Equal(before, (text.FontFamily, title.FontFamily));
        window.Close();
    });

    // ── High contrast ─────────────────────────────────────────────────────────────────

    [AvaloniaTheory, InlineData("HighContrastBlack"), InlineData("HighContrastWhite")]
    public void High_contrast_schemes_read_everywhere(string scheme) => InLook(ThemeIds.Industrial1999, scheme, () =>
    {
        ColorSchemeService.Apply(scheme);
        Assert.True(Avalonia.Application.Current!.Resources.TryGetResource("Bevel.Color.ActiveTitle", null, out var strip));
        Assert.True(Avalonia.Application.Current.Resources.TryGetResource(Classic.CommonControls.SystemColors.ActiveCaptionColorKey, null, out var caption));
        Assert.Equal(caption, strip);   // the Start menu's brand strip
        foreach (var (ink, surface) in new (object, object)[]
        {
            ("Bevel.Brush.WindowText", "Bevel.Brush.Window"), ("Bevel.Brush.MenuText", "Bevel.Brush.Menu"),
            (SystemColors.ControlTextBrushKey, SystemColors.ControlBrushKey), ("Bevel.Brush.GrayText", "Bevel.Brush.Window"),
            ("Bevel.Brush.TrayText", "Bevel.Brush.TaskbarBackground"), ("Bevel.Brush.TrayText", "Bevel.Brush.TrayWell"),
            ("Bevel.Brush.WindowText", "Bevel.Brush.ColumnHeader"), ("Bevel.Brush.InfoText", "Bevel.Brush.InfoWindow"),
            (SystemColors.ActiveCaptionTextBrushKey, "Bevel.Brush.CaptionActive"), ("Bevel.Brush.CaptionTextInactive", "Bevel.Brush.CaptionInactive"),
            (SystemColors.InactiveSelectionHighlightTextBrushKey, SystemColors.InactiveSelectionHighlightBrushKey),
        })
            Reads(Brush(ink), Brush(surface), $"{ink} on {surface}", 4.5);
    });

    [Fact]
    public void Windows_contrast_colours_are_read_by_role_and_ignored_when_off()
    {
        static uint Sys(int index) => index switch { 5 => 0x00332211, 8 => 0x00FFEEDD, _ => 0 };
        Assert.Null(SystemContrast.Choose(new PlatformColorValues(), Sys));

        var high = new PlatformColorValues { ContrastPreference = ColorContrastPreference.High };
        var look = SystemContrast.Choose(high, Sys)!;
        Assert.Equal(Color.Parse("#112233"), look.Colors[SystemColors.WindowColorKey]);
        Assert.Equal(Color.Parse("#DDEEFF"), look.Colors[SystemColors.WindowTextColorKey]);

        Assert.Equal("HighContrastWhite", SystemContrast.Choose(high, null)!.Scheme);
        Assert.Equal("HighContrastBlack", SystemContrast.Choose(high with { ThemeVariant = PlatformThemeVariant.Dark }, null)!.Scheme);
    }

    [AvaloniaFact]
    public void The_system_contrast_theme_overrides_the_saved_theme_until_it_is_off()
    {
        var saved = Settings(ThemeIds.Flat, "Amber");
        try
        {
            Switch(saved);
            var amber = Top(Brush("Bevel.Brush.TaskbarBackground"));

            static ContrastLook Desert(Color back, Color ink) => new("HighContrastBlack", new Dictionary<object, Color>
                { [SystemColors.ControlColorKey] = back, [SystemColors.ControlTextColorKey] = ink });
            SystemContrast.Source = () => Desert(Color.Parse("#FFFAEF"), Color.Parse("#3D3D3D"));
            Switch(saved);
            Assert.Equal(ThemeIds.Industrial1999, ThemeService.Current);
            Assert.Equal(Color.Parse("#FFFAEF"), Top(Brush("Bevel.Brush.TaskbarBackground")));
            Assert.Equal(Color.Parse("#3D3D3D"), Top(Brush("Bevel.Brush.TrayText")));

            // Another contrast theme, without turning the setting off in between.
            SystemContrast.Source = () => Desert(Colors.Black, Colors.White);
            Switch(saved);
            Assert.Equal(Colors.Black, Top(Brush("Bevel.Brush.TaskbarBackground")));

            SystemContrast.Source = null;
            Switch(saved);
            Assert.Equal(ThemeIds.Flat, ThemeService.Current);
            Assert.Equal(amber, Top(Brush("Bevel.Brush.TaskbarBackground")));
        }
        finally { SystemContrast.Source = null; Switch(Settings(ThemeIds.Industrial1999, "")); }
    }
}
