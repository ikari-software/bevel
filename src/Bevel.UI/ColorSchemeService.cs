using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Classic.CommonControls;

namespace Bevel.UI;

/// <summary>
/// Runtime Win2000 colour-scheme switching (W2K-01 / bevel-9js). Each scheme is a generated
/// <c>Colors/&lt;Name&gt;.axaml</c> ResourceDictionary in the Classic theme assembly that redefines the
/// <c>SystemColors.*ColorKey</c> colour resources; the theme's brushes derive from those keys via
/// <c>{DynamicResource}</c> (Classic <c>Accents/Base.axaml</c>), so merging a scheme dictionary at the
/// Application level recolours every control live (ENG-05) — no per-element engine work needed.
///
/// <para>v1 ships scheme <b>presets</b> only (per-element editing is deferred, spec §8.1); this is the
/// runtime + selection surface over the existing generated palette dictionaries.</para>
/// </summary>
public static class ColorSchemeService
{
    /// <summary>Selectable schemes as (persisted id, display name). The id is the generated axaml name
    /// under Classic's <c>Colors/</c> dir; the display names are the Win2000 scheme labels.</summary>
    public static readonly IReadOnlyList<(string Id, string Display)> Schemes = new[]
    {
        ("StandardWindows", "Windows Standard"),
        ("ClassicWindows", "Windows Classic"),
        ("Brick", "Brick"),
        ("Desert", "Desert"),
        ("Eggplant", "Eggplant"),
        (HighContrastBlack, "High Contrast Black"),
        (HighContrastWhite, "High Contrast White"),
        ("Maple", "Maple"),
        ("Marine", "Marine"),
        ("Plum", "Plum"),
        ("Pumpkin", "Pumpkin"),
        ("Rose", "Rose"),
        ("Sprouce", "Spruce"),
        ("StarsAndStripes", "Red, White and Blue"),
        ("Storm", "Storm"),
        ("Wheat", "Wheat"),
    };

    /// <summary>The default scheme id (Win2000 "Windows Standard"). An empty/unknown persisted value
    /// resolves to this.</summary>
    public const string DefaultScheme = "StandardWindows";
    public const string HighContrastBlack = "HighContrastBlack";
    public const string HighContrastWhite = "HighContrastWhite";

    // The scheme dictionary we merged last, so a switch replaces rather than stacks.
    private static ResourceDictionary? _applied;
    private static string _appliedId = DefaultScheme;
    private static IReadOnlyDictionary<object, Color> _appliedColors = NoColors;
    // The Application resources _applied was merged into. These statics outlive an Application (every headless
    // test gets a fresh one); a guard that ignored WHICH resources would skip a fresh Application (bevel-yfkw).
    private static IResourceDictionary? _owner;

    private static IReadOnlyDictionary<object, Color> NoColors { get; } = new Dictionary<object, Color>();
    private static readonly Uri BaseUri = new("avares://Bevel.App/App.axaml");
    private static IResourceDictionary? _aliasesMergedInto;
    private static ResourceInclude? _aliases;

    /// <summary>Merges the Bevel semantic-brush alias layer once (bevel-9js). Tokens.axaml's
    /// <c>Bevel.Brush.*</c> are <c>StaticResource</c>-frozen and can't follow a scheme change; this
    /// aliases the palette ones to the Classic <c>SystemColors</c> keys via DynamicResource, at
    /// Application level (outranks Tokens), so Bevel-owned chrome (Start menu, etc.) recolours too.</summary>
    private static void EnsureAliases(IResourceDictionary appResources)
    {
        if (ReferenceEquals(_aliasesMergedInto, appResources)) return;
        _aliases = new ResourceInclude(BaseUri)
        {
            Source = new Uri("avares://Bevel.Themes.Industrial1999/SchemeAliases.axaml"),
        };
        appResources.MergedDictionaries.Add(_aliases);
        _aliasesMergedInto = appResources;
    }

    /// <summary>True if <paramref name="id"/> is a known scheme.</summary>
    public static bool IsKnown(string id)
    {
        foreach (var (schemeId, _) in Schemes)
            if (schemeId == id) return true;
        return false;
    }

    /// <summary>Applies the named scheme to the running app by swapping the merged colour dictionary.
    /// Unknown/empty ids fall back to <see cref="DefaultScheme"/>. Safe to call before or after the UI
    /// is up; no-op if the scheme is already applied. Must be called on the UI thread.</summary>
    public static void Apply(string? id)
    {
        Apply(string.IsNullOrWhiteSpace(id) || !IsKnown(id!) ? DefaultScheme : id!, NoColors);
    }

    /// <summary>Applies the system's high contrast look: its scheme, with its own colours over it.</summary>
    public static void Apply(ContrastLook look) => Apply(look.Scheme, look.Colors);

    private static void Apply(string scheme, IReadOnlyDictionary<object, Color> colors)
    {
        if (Application.Current?.Resources is not { } appResources) return;
        if (scheme == _appliedId && _applied is not null && ReferenceEquals(_owner, appResources)
            && colors.Count == _appliedColors.Count && !colors.Except(_appliedColors).Any()) return;

        EnsureAliases(appResources);

        var dict = new ResourceDictionary();
        dict.MergedDictionaries.Add(new ResourceInclude(BaseUri)
        {
            Source = new Uri($"avares://Classic.Avalonia.Theme/Colors/{scheme}.axaml"),
        });
        foreach (var (key, color) in colors) dict[key] = color;
        if (scheme is HighContrastBlack or HighContrastWhite)
        {
            // The ordinary schemes rely here on shades that a contrast scheme does not have.
            dict["Bevel.Metric.DisabledEmboss"] = 0.0;
            Role("DiagonalBrush", SystemColors.ControlColorKey);        // the dither under a pressed button's text
            Role("DiagonalBrushLight", SystemColors.ControlColorKey);
            Role("Bevel.Brush.CaptionTextInactive", SystemColors.InactiveCaptionTextColorKey);
            Role(SystemColors.InactiveSelectionHighlightBrushKey, SystemColors.HighlightColorKey);
            Role(SystemColors.InactiveSelectionHighlightTextBrushKey, SystemColors.HighlightTextColorKey);
            // The Start menu's brand strip: its fixed blue would be the only colour left outside the scheme.
            dict["Bevel.Color.ActiveTitle"] = Shade(SystemColors.ActiveCaptionColorKey);
            dict["Bevel.Color.GradientActiveTitle"] = Shade(SystemColors.ActiveCaptionColorKey);
            Color Shade(object color) => (Color)(dict.TryGetResource(color, null, out var c) ? c : null)!;
            void Role(object brush, object color) => dict[brush] = new SolidColorBrush(Shade(color));
        }

        // Replace the previously-applied scheme (if any) so schemes don't stack in the merge list.
        if (_applied is not null && ReferenceEquals(_owner, appResources))
            appResources.MergedDictionaries.Remove(_applied);
        appResources.MergedDictionaries.Add(dict);
        _applied = dict;
        _owner = appResources;
        _appliedId = scheme;
        _appliedColors = colors;
        Glyphs.InvalidateThemeCache();   // AFTER the swap: subscribers rebuild from the new scheme (bevel-yfkw)
    }

    /// <summary>Removes the merged Win2000 colour-scheme dictionary. Call when switching AWAY from the
    /// Win2000 theme (symmetric to <see cref="Blue2001VariantService.Clear"/>) — otherwise the scheme's
    /// Application-level values (e.g. WindowCaptionHeightKey=18) LINGER and outrank the incoming theme's,
    /// which is what shrank Luna's title bar after a Win2000 round-trip (bevel-p3va). The alias layer goes
    /// too: it is NOT inert. It redefines the Bevel.Brush.* palette at Application level, which outranks a
    /// Styles-set theme's own tokens, so after one Industrial1999 visit Flat and Pastel resolved
    /// Bevel.Brush.WindowFrame to the classic SystemColors black (black Filer borders). Idempotent.</summary>
    public static void Clear()
    {
        if (Application.Current?.Resources is not { } appResources) return;
        if (_aliases is not null)
        {
            var aliasesOwned = ReferenceEquals(_aliasesMergedInto, appResources);
            if (aliasesOwned) appResources.MergedDictionaries.Remove(_aliases);
            _aliases = null;
            _aliasesMergedInto = null;
            if (aliasesOwned && _applied is null) Glyphs.InvalidateThemeCache();   // the alias palette just left
        }
        if (_applied is not null)
        {
            // A dictionary merged into a previous Application is not in this one: forget it, announce nothing.
            var owned = ReferenceEquals(_owner, appResources);
            if (owned) appResources.MergedDictionaries.Remove(_applied);
            _applied = null;
            _owner = null;
            if (owned) Glyphs.InvalidateThemeCache();   // the scheme's colours just left (bevel-yfkw); a no-op Clear stays silent
        }
        // Leave _appliedId as-is: Apply's guard also checks `_applied is not null`, so a later
        // Apply(sameScheme) still re-merges after a Clear.
    }
}
