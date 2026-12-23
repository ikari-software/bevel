using Avalonia;
using Avalonia.Media;
using static Bevel.UI.Blue2001.Blue2001ColorMath;

namespace Bevel.UI.Blue2001;

/// <summary>The Luna colour axis. Blue is the reference (identity transform); the others re-hue the
/// chrome family via HSL so the tuned light→dark relationships are preserved.</summary>
public enum Blue2001ColorVariant { Blue, Silver, Black, Purple }

/// <summary>The Luna gloss axis. Hybrid = the ratified look (glossy dialog/task/caption controls, matte
/// bar + Start). Gloss = wet everywhere; Matte = flat/authentic everywhere.</summary>
public enum Blue2001Gloss { Matte, Gloss, Hybrid }

/// <summary>How the colour axis re-hues the chrome family. Applied per gradient stop, so a variant is
/// the reference (Blue) chrome with its hue rotated / desaturated / darkened.</summary>
internal readonly record struct ColorXform(double HueShift, double SatMul, double LightMul, double LightShift)
{
    public static readonly ColorXform Identity = new(0, 1, 1, 0);

    /// <summary>Gradient-contrast gain for the chrome bands (taskbar + caption): expands each stop's
    /// lightness around the band's mean by this factor (1.0 = unchanged). A low-lightMul axis compresses
    /// the light→dark spread, and eyes resolve violet lightness steps poorly, so Purple's bands read flat
    /// without a boost here. Applies only to the surfaces in <see cref="Blue2001VariantService.ContrastBands"/>.</summary>
    public double BandContrast { get; init; } = 1.0;

    public Color Apply(Color c) => this == Identity ? c : Transform(c, HueShift, SatMul, LightMul, LightShift);

    /// <summary>Hue of the reference chrome family (Luna blue). <see cref="HueShift"/> is a rotation OF THIS hue
    /// (blue 220 + 46 = violet), so it is meaningless for a surface that does not start blue.</summary>
    public const double ReferenceHue = 225.0;

    /// <summary>When set, light control surfaces (<see cref="Surface.Control"/>) keep their lightness instead of
    /// taking <see cref="LightMul"/>: Purple's 0.6 compresses DEEP chrome, and on a near-white well it would
    /// paint a dark purple slab.</summary>
    public bool KeepControlLight { get; init; }

    /// <summary>Progress-bar fill hue override (degrees). Null = the reference Luna green in every colourway.
    /// Re-hues the fill's own stops and boosts saturation (<see cref="ProgressSatMul"/>), keeping their lightness
    /// ramp, so the glossy sheen survives.</summary>
    public double? ProgressHue { get; init; }
    public double ProgressSatMul { get; init; } = 1.0;

    /// <summary>Exact colours for control surfaces whose family must NOT follow the chrome tint (Purple's orange
    /// progress sits on a warm cream well: orange on a lavender well turns muddy).</summary>
    public System.Collections.Generic.IReadOnlyDictionary<string, string>? ControlOverrides { get; init; }

    public Color ApplyProgress(Color c)
    {
        var (_, s, l) = ToHsl(c);
        return FromHsl(ProgressHue ?? 0, Math.Clamp(s * ProgressSatMul, 0, 1), l, c.A);
    }

    /// <summary>Re-tints a beige control surface (progress well, group frame, tab faces) toward the colourway.
    /// The beige sits at ~49 degrees, so rotating it by the chrome's <see cref="HueShift"/> lands Purple on GREEN
    /// (49 + 46 = 95). Anchor the hue to the blue family first, then rotate: blue-family hue + shift is the
    /// colourway's own hue, at the surface's own (low) saturation.</summary>
    public Color ApplyControl(Color c)
    {
        if (this == Identity) return c;
        var (_, s, l) = ToHsl(c);
        var h = (ReferenceHue + HueShift) % 360.0; if (h < 0) h += 360.0;
        s = Math.Clamp(s * SatMul, 0, 1);
        if (!KeepControlLight) l = Math.Clamp(l * LightMul + LightShift, 0, 1);
        return FromHsl(h, s, l, c.A);
    }
}

/// <summary>A gloss role: how a surface reacts to the gloss axis. Control = glossy under Gloss/Hybrid,
/// matte under Matte. Chrome = matte under Matte/Hybrid, glossy under Gloss. Inert = gloss-independent.</summary>
internal enum GlossRole { Control, Chrome, Inert }

/// <summary>One factory-generated surface: its reference (Blue + current-gloss) stops, whether the colour
/// axis re-hues it, and its gloss role.</summary>
internal sealed record Surface(string Key, bool Chromatic, GlossRole Role, (double Off, string Hex)[] Stops, bool Horizontal = false, bool LightLocked = false, double MaxLight = 1.0, bool Control = false)
{
    public static Surface Solid(string key, bool chromatic, string hex, double maxLight = 1.0) =>
        new(key, chromatic, GlossRole.Inert, new[] { (0.0, hex) }, MaxLight: maxLight);
    /// <summary>A beige control surface that follows the colourway by TINT, not by the chrome rotation
    /// (see <see cref="ColorXform.ApplyControl"/>).</summary>
    public static Surface ControlSolid(string key, string hex) =>
        new(key, true, GlossRole.Inert, new[] { (0.0, hex) }, Control: true);
    public bool IsSolid => Stops.Length == 1;
}

/// <summary>
/// Runtime Luna variant engine (bevel-luna-variants). Every Luna chrome surface is a code-computable
/// vector gradient, so a look = colour transform × gloss profile, combined here and injected into
/// <see cref="Application"/>.Resources — which outranks the theme's Styles-set resources, so the XAML
/// brushes remain a safe fallback while these drive the selected variant. Only the surfaces that vary
/// by colour and/or gloss are generated; the constant neutrals/greens/semantics stay in the theme.
/// </summary>
public static class Blue2001VariantService
{

    public static readonly IReadOnlyList<(string Id, string Display)> Colors = new[]
    {
        ("Blue", "Luna Blue"), ("Silver", "Silver"), ("Black", "Black"), ("Purple", "Purple"),
    };
    public static readonly IReadOnlyList<(string Id, string Display)> Glosses = new[]
    {
        ("Hybrid", "Hybrid"), ("Gloss", "Glossy"), ("Matte", "Matte"),
    };
    public const string DefaultColor = "Blue";
    public const string DefaultGloss = "Hybrid";

    private static ColorXform Xform(Blue2001ColorVariant v) => v switch
    {
        // Silver: drain the blue to a warm slate-grey, lift slightly. Black: near-grey + darken.
        // Purple: rotate blue(~220°) toward violet(~275°). Tuned against the reference chrome.
        Blue2001ColorVariant.Silver => new ColorXform(HueShift: -6, SatMul: 0.22, LightMul: 1.4, LightShift: 0.05),
        Blue2001ColorVariant.Black => new ColorXform(HueShift: 0, SatMul: 0.22, LightMul: 0.45, LightShift: 0.0),
        // BandContrast re-expands the taskbar/caption gradient the LightMul:0.6 compression flattens —
        // violet lightness steps read weakly, so the bands need a punchier light→dark spread than blue.
        Blue2001ColorVariant.Purple => new ColorXform(HueShift: 46, SatMul: 1.18, LightMul: 0.6, LightShift: -0.02) {
            BandContrast = 2.2, KeepControlLight = true,
            // Orange blocks (violet's complement) on a warm cream well. The lavender tint the other control
            // surfaces take would turn orange muddy, so the well is pinned warm. Hue 30 / sat x1.5: at the
            // green's own saturation the same ramp reads as tan.
            ProgressHue = 30, ProgressSatMul = 1.5,
            ControlOverrides = new System.Collections.Generic.Dictionary<string, string>
            {
                ["Blue2001.Brush.ProgressWell"] = "F7EEE2",
                ["Blue2001.Brush.ProgressWellBorder"] = "B59A7C",
            },
        },
        _ => ColorXform.Identity,
    };

    // ── Reference surfaces: exact current (Blue + ratified-hybrid) values, moved out of Blue2001Theme.axaml
    //    for the ones that vary. Chromatic=true → re-hued by the colour axis. ────────────────────────
    private static readonly Surface[] Surfaces =
    {
        // Chrome bands / bars (matte in Hybrid, beadified under Gloss)
        new("Bevel.Brush.CaptionActive", true, GlossRole.Chrome, new[]{
            (0.0,"3F88EC"),(0.06,"1E6EE7"),(0.28,"0D5CE3"),(0.62,"0A51DF"),(1.0,"003EC9")}),
        new("Bevel.Brush.CaptionInactive", true, GlossRole.Chrome, new[]{
            (0.0,"9EBBEA"),(0.5,"7FA0D2"),(1.0,"5E82B8")}),
        new("Bevel.Brush.TaskbarBackground", true, GlossRole.Chrome, new[]{
            (0.0,"4E95F2"),(0.02,"3A84EA"),(0.10,"2358C6"),(0.5,"2054BE"),(0.90,"2358C6"),(0.98,"3A84EA"),(1.0,"4E95F2")}),
        new("Bevel.Brush.TrayWell", true, GlossRole.Chrome, new[]{
            (0.0,"1E9AE8"),(0.5,"1585DF"),(1.0,"1F97E6")}),
        new("Bevel.Brush.StartMenuHeader", true, GlossRole.Chrome, new[]{
            (0.0,"4F97EE"),(0.5,"2F7EE6"),(1.0,"1E63D6")}),
        new("Bevel.Brush.StartMenuFooter", true, GlossRole.Chrome, new[]{
            (0.0,"3F8CE8"),(0.5,"245EDC"),(1.0,"1A4FBE")}),
        // Right "places" column stays a LIGHT panel across every variant (XP keeps it light regardless of
        // the blue/silver/black/purple chrome) so the dark place-text always reads. It must NOT be re-hued:
        // the colour axis darkens (Purple/Black use LightMul<1), which turned it into a dark purple panel
        // with unreadable dark text. chromatic:false pins it to these pale stops.
        new("Bevel.Brush.StartMenuPlacesColumn", false, GlossRole.Inert, new[]{ (0.0,"E7F0FC"),(1.0,"D6E4F7") }, Horizontal: true),

        // Filer info-pane (XP task pane), derived through per-role transforms (see TransformInfoPane).
        // Blue is the semantic source; each variant independently tunes surfaces, borders, text, links and
        // arrows so the hierarchy survives Silver/Black/Purple instead of inheriting the harsher chrome math.
        new("Bevel.Brush.InfoPaneWatermark", true, GlossRole.Inert, new[]{ (0.0,"6787D9"),(0.5,"5075CE"),(1.0,"4A6FC9") }, LightLocked: true),
        new("Bevel.Brush.InfoPaneHeader",    true, GlossRole.Inert, new[]{ (0.0,"EBF2FD"),(1.0,"C7D9F4") }, LightLocked: true),
        new("Bevel.Brush.InfoPaneBorder",    true, GlossRole.Inert, new[]{ (0.0,"D6E3F5") }, LightLocked: true),
        new("Bevel.Brush.InfoPaneHeadingText", true, GlossRole.Inert, new[]{ (0.0,"24437A") }, LightLocked: true),
        new("Bevel.Brush.InfoPaneBodyText",    true, GlossRole.Inert, new[]{ (0.0,"3F5278") }, LightLocked: true),
        new("Bevel.Brush.InfoPaneLinkText",    true, GlossRole.Inert, new[]{ (0.0,"1B3E86") }, LightLocked: true),
        new("Bevel.Brush.InfoPaneArrow",       true, GlossRole.Inert, new[]{ (0.0,"315F9D") }, LightLocked: true),
        new("Bevel.Brush.InfoPaneMutedText",   true, GlossRole.Inert, new[]{ (0.0,"68799A") }, LightLocked: true),

        // Glossy chrome controls (bead in Gloss/Hybrid, flattened under Matte)
        new("Bevel.Brush.TaskButton", true, GlossRole.Control, new[]{
            (0.0,"5A97F0"),(0.5,"2F6FE0"),(0.5,"215FD8"),(1.0,"4483EC")}),
        new("Bevel.Brush.TaskButtonHover", true, GlossRole.Control, new[]{
            (0.0,"79ABF2"),(0.5,"4384E4"),(1.0,"5695EC")}),
        // Active window's task button: XP-authentic PRESSED-IN (bevel-zk4a) — the darker inset
        // gradient, darker than both the resting and the hover button, matching the Win2000 sunken
        // semantics. (An earlier design made this LIT/brighter-than-hover for dark-variant contrast;
        // that read as "hovered", indistinguishable from the pointer state — the user-facing symptom
        // that reopened the bead. Dark variants keep readability via the checked BORDER + the Band
        // contrast machinery; the bar stays visibly lighter than the pressed-in button.)
        new("Bevel.Brush.TaskButtonChecked", true, GlossRole.Control, new[]{
            (0.0,"1B4EA8"),(0.5,"2559BC"),(0.5,"2559BC"),(1.0,"2E63C8")}),
        new("Bevel.Brush.CaptionButton", true, GlossRole.Control, new[]{
            (0.0,"5AA6FF"),(0.5,"1E70EF"),(0.5,"0D57E6"),(1.0,"3F8BF3")}),

        // Beige control face (neutral colour, but glossy in Gloss/Hybrid, concave under Matte)
        new("Blue2001.Brush.Button", false, GlossRole.Control, new[]{
            (0.0,"FFFFFF"),(0.48,"F4F2E9"),(0.52,"ECE9D8"),(1.0,"E2DDC9")}),
        new("Blue2001.Brush.ButtonPressed", false, GlossRole.Inert, new[]{
            (0.0,"DED9C6"),(0.5,"E6E1D0"),(1.0,"EFEBDC")}),

        // Green Start pill (accent colour is constant across variants; matte in Hybrid, bead under Gloss)
        new("Blue2001.Brush.Start", false, GlossRole.Chrome, new[]{ (0.0,"5CB44A"),(0.5,"2C831F"),(1.0,"46A035") }),
        new("Blue2001.Brush.StartHover", false, GlossRole.Chrome, new[]{ (0.0,"7ED16C"),(0.5,"48AE38"),(1.0,"379B29") }),

        // Green progress (accent constant; glossy control)
        new("Blue2001.Brush.Progress", false, GlossRole.Control, new[]{
            (0.0,"B6F0A8"),(0.5,"5CC24A"),(0.5,"3BA32F"),(1.0,"63C94E")}),

        // Beige control chrome that must follow the colourway (bevel-quif): the progress well + its border,
        // the group-box frame, and the tab faces. Chromatic so Silver/Black/Purple re-hue them; gloss-inert.
        Surface.ControlSolid("Blue2001.Brush.ProgressWell", "F4F2E9"),
        Surface.ControlSolid("Blue2001.Brush.ProgressWellBorder", "8A887A"),
        Surface.ControlSolid("Blue2001.Brush.GroupFrame", "D0CDBF"),
        Surface.ControlSolid("Blue2001.Brush.TabFace", "D7D1BC"),
        new("Blue2001.Brush.TabFaceSelected", true, GlossRole.Inert, new[]{
            (0.0,"FFFFFF"),(1.0,"ECE9D8")}, Control: true),

        // Chrome solids (re-hued, gloss-inert)
        Surface.Solid("Bevel.Brush.WindowFrame", true, "0831D9"),
        Surface.Solid("Bevel.Brush.WindowFrameInactive", true, "7FA0D2"),
        Surface.Solid("Bevel.Brush.TaskButtonBorder", true, "1C4D9C"),
        Surface.Solid("Bevel.Brush.TaskButtonCheckedBorder", true, "0B2456"),
        Surface.Solid("Bevel.Brush.CaptionButtonBorder", true, "0A3EA8"),
        Surface.Solid("Blue2001.Brush.ButtonBorder", true, "7B9EBD", maxLight: 0.62),
        Surface.Solid("Blue2001.Brush.ButtonBorderDefault", true, "2C628B"),
        Surface.Solid("Blue2001.Brush.Arrow", true, "1B3A6B"),
        Surface.Solid("Bevel.Brush.StartMenuBorder", true, "1857C9"),
        Surface.Solid("Bevel.Brush.StartMenuFooterHover", true, "4E93EC"),
        Surface.Solid("Bevel.Brush.StartMenuDivider", true, "C9D2E4"),
        Surface.Solid("Bevel.Brush.StartMenuPlacesDivider", true, "AEBFDB"),
        // StartMenuComputerIcon / StartMenuHelpIcon deliberately NOT re-hued: their inner glyphs (monitor
        // screen, "?", Search/Run) are hardcoded blue and don't follow the variant, so a re-hued tile would
        // fight them (and wash the white glyph out under Silver). Shell icons are theme-independent in XP —
        // the static XAML fallbacks keep them constant blue like the yellow folder.
        Surface.Solid("Bevel.Brush.Highlight", true, "316AC5"),
    };

    // Colour tokens (Bevel.Color.* + SystemColors caption keys) that must follow the colour axis too.
    private static readonly (string Key, string Hex)[] ColorTokens =
    {
        ("Bevel.Color.WindowFrame", "0831D9"),
        ("Bevel.Color.Highlight", "316AC5"),
        ("Bevel.Color.HotTracking", "0A51DF"),
        ("Bevel.Color.ActiveTitle", "0A51DF"),
        ("Bevel.Color.GradientActiveTitle", "3F88EC"),
    };

    private static string _appliedColor = DefaultColor;
    private static string _appliedGloss = DefaultGloss;
    // Keys can be strings (Bevel.Brush.*) or object keys (SystemColors.*), so track as object.
    private static readonly List<object> _injected = new();
    // The Application resources _injected went into. These statics outlive an Application (every headless test
    // gets a fresh one); a guard that ignored WHICH resources would skip a fresh Application (bevel-yfkw).
    private static Avalonia.Controls.IResourceDictionary? _owner;

    /// <summary>Chrome bands whose gradient contrast is amplified per-variant (see
    /// <see cref="ColorXform.BandContrast"/>): the taskbar and the window caption (active + inactive).
    /// Scoped to these so the boost lands on the large flat purple surfaces the user reads, not every band.</summary>
    internal static readonly HashSet<string> ContrastBands = new()
    {
        "Bevel.Brush.TaskbarBackground",
        "Bevel.Brush.CaptionActive",
        "Bevel.Brush.CaptionInactive",
    };

    public static bool IsKnownColor(string id) { foreach (var (i, _) in Colors) if (i == id) return true; return false; }
    public static bool IsKnownGloss(string id) { foreach (var (i, _) in Glosses) if (i == id) return true; return false; }

    /// <summary>Applies a (colour, gloss) Luna look live by regenerating the varying chrome brushes and
    /// injecting them into Application.Resources. Unknown ids fall back to the defaults. UI thread only.</summary>
    public static void Apply(string? colorId, string? glossId)
    {
        var color = string.IsNullOrWhiteSpace(colorId) || !IsKnownColor(colorId!) ? DefaultColor : colorId!;
        var gloss = string.IsNullOrWhiteSpace(glossId) || !IsKnownGloss(glossId!) ? DefaultGloss : glossId!;
        if (Application.Current?.Resources is not { } res) return;
        if (color == _appliedColor && gloss == _appliedGloss && _injected.Count > 0 && ReferenceEquals(_owner, res)) return;

        var variant = Enum.Parse<Blue2001ColorVariant>(color);
        var g = Enum.Parse<Blue2001Gloss>(gloss);
        var xform = Xform(variant);

        // Drop the previous injection so looks don't stack (only if it went into THIS Application's resources).
        if (ReferenceEquals(_owner, res))
            foreach (var key in _injected) res.Remove(key);
        _injected.Clear();
        _owner = res;

        // Every override goes in through Put, so Clear() can take exactly these keys back out.
        void Put(object key, object value)
        {
            res[key] = value;
            _injected.Add(key);
        }

        foreach (var s in Surfaces)
            Put(s.Key, BuildBrush(s, xform, g, variant));
        foreach (var (key, hex) in ColorTokens)
            Put(key, xform.Apply(Hex(hex)));

        // Selection highlight must stay saturated enough to read on the beige field for ALL variants — a
        // light variant's uniform lightening (Silver) lifts #316AC5 to ~L0.72, ghosting the selected radio
        // dot / list selection. Clamp its lightness so selection stays crisp without darkening the chrome.
        var hl = xform.Apply(Hex("316AC5"));
        var hsl = ToHsl(hl);
        if (hsl.L > 0.55) hl = FromHsl(hsl.H, hsl.S, 0.55, hl.A);
        res["Bevel.Color.Highlight"] = hl;
        res["Bevel.Brush.Highlight"] = new SolidColorBrush(hl);   // keys already tracked from the loops
        Put(Classic.CommonControls.SystemColors.HighlightBrushKey, new SolidColorBrush(hl));   // Classic list, combo and tree rows
        var selectText = ReadableOnBrush.For(new SolidColorBrush(hl));   // white, except on Silver's mid grey
        Put("Bevel.Brush.HighlightText", selectText);
        Put(Classic.CommonControls.SystemColors.HighlightTextBrushKey, selectText);

        // On-chrome text: a light chrome (Silver) needs DARK text on the taskbar buttons, caption and
        // clock; a dark chrome (Blue/Black/Purple) needs light text. Decide from the transformed taskbar
        // base luminance so every variant's chrome text stays readable (XP's Silver used dark text too).
        var barBase = xform.Apply(Hex("2054BE"));
        var onChrome = ToHsl(barBase).L > 0.52 ? Hex("16171F") : Hex("EAF2FF");
        var onChromeBrush = new SolidColorBrush(onChrome);
        Put("Bevel.Brush.TrayText", onChromeBrush);           // tray arrows, clock, task-button + chevron text
        Put(Classic.CommonControls.SystemColors.ActiveCaptionTextBrushKey, onChromeBrush);   // caption title
        Put("Bevel.Brush.CaptionTextInactive", onChromeBrush);

        // The symbols sit on buttons whose own lightness varies, so each takes the ink its button needs.
        Put("Blue2001.Brush.CaptionGlyph", ReadableOnBrush.For((IBrush)res["Bevel.Brush.CaptionButton"]!));
        Put("Blue2001.Brush.ComboGlyph", ReadableOnBrush.For((IBrush)res["Bevel.Brush.TaskButton"]!));

        // White specular sheen overlays for the glossy controls, scaled by the gloss axis: Gloss brings
        // back the strong wet "Royale" sheen the matte design dropped; Hybrid keeps the restrained sheen;
        // Matte nearly none.
        var (sheenTop, sheenMid) = g switch
        {
            Blue2001Gloss.Matte => ((byte)0x12, (byte)0x04),
            Blue2001Gloss.Gloss => ((byte)0xB0, (byte)0x34),
            _ => ((byte)0x60, (byte)0x14), // Hybrid (current)
        };
        Put("Blue2001.Brush.Gloss", VSheen((sheenTop, 0.0), (sheenMid, 0.5), ((byte)0x00, 1.0)));
        var capTop = g switch { Blue2001Gloss.Matte => (byte)0x28, Blue2001Gloss.Gloss => (byte)0xCE, _ => (byte)0xA0 };
        Put("Bevel.Brush.CaptionButtonGloss", VSheen((capTop, 0.0), ((byte)0x10, 1.0)));

        _appliedColor = color;
        _appliedGloss = gloss;
        Bevel.UI.Glyphs.InvalidateThemeCache();   // AFTER the writes (bevel-yfkw)
    }

    /// <summary>Vertical white-alpha sheen overlay from the given (alpha, offset) stops.</summary>
    private static IBrush VSheen(params (byte A, double Off)[] stops)
    {
        var gs = new GradientStops();
        foreach (var (a, off) in stops) gs.Add(new GradientStop(Color.FromArgb(a, 255, 255, 255), off));
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = gs,
        };
    }

    /// <summary>Removes the factory's injected brushes so the shared chrome keys (CaptionActive,
    /// WindowFrame, Highlight, …) fall back to the non-Luna defaults. Call when switching away from the
    /// Luna theme, otherwise a Luna variant's chrome would bleed into Win2000. UI thread only.</summary>
    public static void Clear()
    {
        if (_injected.Count == 0) return;
        if (Application.Current?.Resources is not { } res) return;
        // Keys injected into a previous Application's resources are not in this one: forget them, announce nothing.
        var owned = ReferenceEquals(_owner, res);
        if (owned)
            foreach (var key in _injected) res.Remove(key);
        _injected.Clear();
        _owner = null;
        _appliedColor = DefaultColor;
        _appliedGloss = DefaultGloss;
        if (!owned) return;
        Bevel.UI.Glyphs.InvalidateThemeCache();   // the variant's colours just left (bevel-yfkw)
    }

    private static IBrush BuildBrush(Surface s, ColorXform xform, Blue2001Gloss gloss, Blue2001ColorVariant variant)
    {
        // Re-hue first (chrome only), then let the gloss profile reshape the arrangement.
        Color C(string hex)
        {
            var reference = Hex(hex);
            var col = s.LightLocked ? TransformInfoPane(reference, variant, s.Key)
                    : s.Control && xform.ControlOverrides is { } ov && ov.TryGetValue(s.Key, out var fixedHex) ? Hex(fixedHex)
                    : s.Key == "Blue2001.Brush.Progress" && xform.ProgressHue is not null ? xform.ApplyProgress(reference)
                    : s.Control ? xform.ApplyControl(reference)
                    : s.Chromatic ? xform.Apply(reference)
                    : reference;
            // Cap lightness (control edges): Silver's LightMul 1.4 washes borders to near the window grey,
            // erasing the edge. Blue's border already sits at the cap, so only Silver is pulled back.
            if (s.MaxLight < 1.0)
            {
                var hsl = ToHsl(col);
                if (hsl.L > s.MaxLight) col = FromHsl(hsl.H, hsl.S, s.MaxLight, col.A);
            }
            return col;
        }

        if (s.IsSolid) return new SolidColorBrush(C(s.Stops[0].Hex));

        // Does the requested look want THIS surface glossy? Hybrid = glossy controls, matte chrome.
        bool targetGlossy = gloss switch
        {
            Blue2001Gloss.Gloss => true,
            Blue2001Gloss.Matte => false,
            _ => s.Role == GlossRole.Control, // Hybrid
        };

        List<GradientStop> stops;
        if (s.Role == GlossRole.Inert || targetGlossy == IsReferenceGlossy(s.Role))
        {
            // Reference arrangement already matches the requested gloss — keep the tuned stored stops
            // (e.g. the 7-stop concave taskbar, the 5-stop caption band), just re-hued.
            stops = new List<GradientStop>();
            foreach (var (off, hex) in s.Stops) stops.Add(new GradientStop(C(hex), off));
        }
        else
        {
            stops = targetGlossy
                ? Bead(BaseColor(s, C), gloss == Blue2001Gloss.Gloss)
                // Flattening to matte must KEEP the authored ramp's direction. A pressed/active face is
                // authored dark-at-top (shadowed inner edge, lifting toward the bottom); the plain
                // Matte() ramp is lit from above, so using it for a sunken surface draws the active task
                // button RAISED — the Matte-only symptom in bevel-eu0c. Hybrid/Gloss never hit this
                // branch for Control surfaces, which is why only Matte inverted.
                : IsSunkenRamp(s) ? MatteSunken(BaseColor(s, C)) : Matte(BaseColor(s, C));
        }

        // Per-variant contrast boost for the big flat chrome bands (taskbar/caption): widen the light→dark
        // spread the re-hue may have compressed. No-op unless this variant sets BandContrast (only Purple).
        if (s.Chromatic && xform.BandContrast != 1.0 && ContrastBands.Contains(s.Key))
            ExpandContrast(stops, xform.BandContrast);

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = s.Horizontal ? new RelativePoint(1, 0, RelativeUnit.Relative)
                                    : new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops().Also(stops),
        };
    }

    private enum InfoPaneTone { Watermark, Header, Border, Heading, Body, Link, Arrow, Muted }

    /// <summary>Derives each XP task-pane semantic role from the Blue source palette. One universal chrome
    /// transform was not sufficient: Silver/Black need restrained surfaces but recognizable blue actions,
    /// while Purple needs a quieter watermark than its caption. These are transformations, not alternate
    /// palettes, so Blue remains the only set of stored role colours.</summary>
    private static Color TransformInfoPane(Color reference, Blue2001ColorVariant variant, string resourceKey)
    {
        if (variant == Blue2001ColorVariant.Blue) return reference;

        var tone = resourceKey switch
        {
            "Bevel.Brush.InfoPaneWatermark" => InfoPaneTone.Watermark,
            "Bevel.Brush.InfoPaneHeader" => InfoPaneTone.Header,
            "Bevel.Brush.InfoPaneBorder" => InfoPaneTone.Border,
            "Bevel.Brush.InfoPaneHeadingText" => InfoPaneTone.Heading,
            "Bevel.Brush.InfoPaneBodyText" => InfoPaneTone.Body,
            "Bevel.Brush.InfoPaneLinkText" => InfoPaneTone.Link,
            "Bevel.Brush.InfoPaneArrow" => InfoPaneTone.Arrow,
            _ => InfoPaneTone.Muted,
        };
        // Hue is a separate axis: today it comes from the selected variant; a free accent picker can feed
        // the same base rotation later without replacing any semantic-role source colours.
        var baseHueShift = variant switch
        {
            Blue2001ColorVariant.Silver => -6.0,
            Blue2001ColorVariant.Black => -4.0,
            Blue2001ColorVariant.Purple => 46.0,
            _ => 0.0,
        };
        var (roleHueOffset, saturationScale, lightnessShift) = (variant, tone) switch
        {
            (Blue2001ColorVariant.Silver, InfoPaneTone.Watermark) => (0.0, 0.30, 0.10),
            (Blue2001ColorVariant.Silver, InfoPaneTone.Header) => (0.0, 0.25, 0.02),
            (Blue2001ColorVariant.Silver, InfoPaneTone.Border) => (0.0, 0.25, -0.06),
            (Blue2001ColorVariant.Silver, InfoPaneTone.Heading) => (2.0, 0.50, -0.03),
            (Blue2001ColorVariant.Silver, InfoPaneTone.Body) => (1.0, 0.55, 0.01),
            (Blue2001ColorVariant.Silver, InfoPaneTone.Link) => (1.0, 0.80, 0.02),
            (Blue2001ColorVariant.Silver, InfoPaneTone.Arrow) => (1.0, 0.72, 0.03),
            (Blue2001ColorVariant.Silver, InfoPaneTone.Muted) => (2.0, 0.55, -0.01),

            (Blue2001ColorVariant.Black, InfoPaneTone.Watermark) => (0.0, 0.25, -0.10),
            (Blue2001ColorVariant.Black, InfoPaneTone.Header) => (0.0, 0.30, -0.04),
            (Blue2001ColorVariant.Black, InfoPaneTone.Border) => (0.0, 0.30, -0.08),
            (Blue2001ColorVariant.Black, InfoPaneTone.Heading) => (2.0, 0.62, -0.05),
            (Blue2001ColorVariant.Black, InfoPaneTone.Body) => (2.0, 0.55, 0.00),
            (Blue2001ColorVariant.Black, InfoPaneTone.Link) => (0.0, 0.78, 0.07),
            (Blue2001ColorVariant.Black, InfoPaneTone.Arrow) => (0.0, 0.70, 0.03),
            (Blue2001ColorVariant.Black, InfoPaneTone.Muted) => (2.0, 0.65, -0.03),

            (Blue2001ColorVariant.Purple, InfoPaneTone.Watermark) => (0.0, 0.72, 0.00),
            (Blue2001ColorVariant.Purple, InfoPaneTone.Header) => (0.0, 0.62, -0.01),
            (Blue2001ColorVariant.Purple, InfoPaneTone.Border) => (0.0, 0.60, -0.05),
            (Blue2001ColorVariant.Purple, InfoPaneTone.Heading) => (8.0, 0.65, -0.01),
            (Blue2001ColorVariant.Purple, InfoPaneTone.Body) => (2.0, 0.65, 0.01),
            (Blue2001ColorVariant.Purple, InfoPaneTone.Link) => (-2.0, 0.64, 0.06),
            (Blue2001ColorVariant.Purple, InfoPaneTone.Arrow) => (0.0, 0.72, 0.04),
            (Blue2001ColorVariant.Purple, InfoPaneTone.Muted) => (4.0, 0.65, -0.03),
            _ => (0.0, 1.0, 0.0),
        };
        return Transform(reference, baseHueShift + roleHueOffset, saturationScale, 1.0, lightnessShift);
    }

    // The reference (stored) arrangement: Control surfaces are glossy, Chrome surfaces are matte.
    private static bool IsReferenceGlossy(GlossRole role) => role == GlossRole.Control;

    /// <summary>Representative mid colour of a surface's reference stops (drop pure-white sheen stops so
    /// the beige button's base is its body, not the highlight).</summary>
    private static Color BaseColor(Surface s, Func<string, Color> c)
    {
        // Prefer the deepest stop's neighbour: the stop nearest offset 0.55 that isn't near-white.
        (double Off, string Hex) best = s.Stops[^1];
        foreach (var st in s.Stops)
            if (Math.Abs(st.Off - 0.55) < Math.Abs(best.Off - 0.55)) best = st;
        return c(best.Hex);
    }

    /// <summary>Glossy "shiny bead": bright top sheen, hard 50% split, lighter bottom. <paramref name="wet"/>
    /// pushes the aftermarket "Royale" wet-glass look for the full Gloss mode.</summary>
    private static List<GradientStop> Bead(Color b, bool wet = false) => new()
    {
        new GradientStop(Lighten(b, wet ? 0.52 : 0.34), 0.0),
        new GradientStop(Lighten(b, wet ? 0.20 : 0.08), 0.5),
        new GradientStop(Darken(b, wet ? 0.14 : 0.10), 0.5),
        new GradientStop(Lighten(b, wet ? 0.14 : 0.10), 1.0),
    };

    /// <summary>Expands the lightness spread of a band's stops around their mean by <paramref name="gain"/>,
    /// keeping each stop's hue AND its actual chroma (colourfulness) — so the band gets a wider light→dark
    /// gradient while staying vividly purple instead of washing toward white on the highlights. Mutates in
    /// place; clamps lightness to [0.02, 0.98] so nothing crushes to pure black/white.
    ///
    /// <para>Chroma-aware because plain HSL lightness expansion desaturates: HSL chroma is
    /// C = (1 − |2L − 1|)·S, so raising L toward 1 collapses C to 0 (white) regardless of S. We therefore
    /// capture each stop's chroma first, expand L, then re-solve S = C / (1 − |2L − 1|) to hold that chroma
    /// at the new lightness. Answers "is it HSV/saturation aware?" — yes: hue + chroma are preserved,
    /// only lightness is spread.</para></summary>
    private static void ExpandContrast(List<GradientStop> stops, double gain)
    {
        if (gain == 1.0 || stops.Count < 2) return;
        var hsl = new (double H, double S, double L)[stops.Count];
        double mean = 0;
        for (var i = 0; i < stops.Count; i++) { hsl[i] = ToHsl(stops[i].Color); mean += hsl[i].L; }
        mean /= stops.Count;
        for (var i = 0; i < stops.Count; i++)
        {
            var (h, s, l0) = hsl[i];
            var chroma = (1.0 - Math.Abs(2.0 * l0 - 1.0)) * s;   // colourfulness this stop currently carries
            var l = Math.Clamp(mean + (l0 - mean) * gain, 0.02, 0.98);
            var denom = 1.0 - Math.Abs(2.0 * l - 1.0);           // HSL chroma envelope at the new lightness
            var sNew = denom <= 1e-4 ? s : Math.Clamp(chroma / denom, 0.0, 1.0);
            stops[i] = new GradientStop(FromHsl(h, sNew, l, stops[i].Color.A), stops[i].Offset);
        }
    }

    /// <summary>Matte RAISED: soft light top edge, dim body, faint lighter bottom — no hard split.
    /// Lit from above, so it reads as a face standing proud of the bar.</summary>
    private static List<GradientStop> Matte(Color b) => new()
    {
        new GradientStop(Lighten(b, 0.20), 0.0),
        new GradientStop(Darken(b, 0.03), 0.55),
        new GradientStop(Lighten(b, 0.05), 1.0),
    };

    /// <summary>Matte SUNKEN: <see cref="Matte"/> inverted — shadowed top inner edge, body lifting
    /// toward the bottom. This is what a pressed-in control looks like with the same light source, and
    /// it is the matte counterpart of the authored checked ramp (dark top → lighter bottom).</summary>
    private static List<GradientStop> MatteSunken(Color b) => new()
    {
        new GradientStop(Darken(b, 0.16), 0.0),
        new GradientStop(Darken(b, 0.04), 0.55),
        new GradientStop(Lighten(b, 0.10), 1.0),
    };

    /// <summary>
    /// True when the surface's AUTHORED stops get lighter downward — the signature of a sunken/pressed
    /// face. Read from the stored reference stops rather than a hand-set flag, so any surface authored
    /// sunken keeps its direction through a matte flatten without anyone remembering to mark it.
    /// </summary>
    private static bool IsSunkenRamp(Surface s)
    {
        if (s.Stops.Length < 2) return false;
        return ToHsl(Hex(s.Stops[0].Hex)).L < ToHsl(Hex(s.Stops[^1].Hex)).L;
    }
}

internal static class GradientStopsExt
{
    /// <summary>Fills a fresh GradientStops with the given stops (small ergonomic helper).</summary>
    public static GradientStops Also(this GradientStops gs, List<GradientStop> stops)
    {
        foreach (var s in stops) gs.Add(s);
        return gs;
    }
}
