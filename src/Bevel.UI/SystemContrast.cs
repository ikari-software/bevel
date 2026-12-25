using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Classic.CommonControls;

namespace Bevel.UI;

/// <summary>What to wear while the system asks for high contrast: a scheme, and on Windows the contrast
/// theme's own colours on top of it.</summary>
public sealed record ContrastLook(string Scheme, IReadOnlyDictionary<object, Color> Colors);

/// <summary>
/// The system's high contrast setting. While it is on, <see cref="ThemeService"/> and
/// <see cref="ThemeVariants"/> use Bevel 1999 Industrial in the contrast colours, whatever theme is saved:
/// that theme draws everything from the system colour roles, the others have fixed gradients. The saved
/// theme is not touched and comes back when the setting goes off.
/// </summary>
public static class SystemContrast
{
    /// <summary>Stands in for the system in tests.</summary>
    internal static Func<ContrastLook?>? Source;

    /// <summary>The look to use now, or null when high contrast is off. UI thread only. macOS does not
    /// report its Increase Contrast setting through Avalonia, so there it is always null.</summary>
    public static ContrastLook? Current
    {
        get
        {
            if (Source is { } source) return source();
            if (Application.Current?.PlatformSettings?.GetColorValues() is not { } values) return null;
            return Choose(values, OperatingSystem.IsWindows() ? GetSysColor : null);
        }
    }

    /// <summary><paramref name="sysColor"/> reads a Windows system colour (0x00BBGGRR); null elsewhere.</summary>
    internal static ContrastLook? Choose(PlatformColorValues values, Func<int, uint>? sysColor)
    {
        if (values.ContrastPreference != ColorContrastPreference.High) return null;
        if (sysColor is null)
            return new(values.ThemeVariant == PlatformThemeVariant.Dark
                ? ColorSchemeService.HighContrastBlack : ColorSchemeService.HighContrastWhite, new Dictionary<object, Color>());

        return new(ColorSchemeService.HighContrastBlack, Roles.ToDictionary(r => r.Key, r =>
        {
            var c = sysColor(r.Index);
            return Color.FromRgb((byte)c, (byte)(c >> 8), (byte)(c >> 16));
        }));
    }

    // The COLOR_* indices of winuser.h.
    private static readonly (object Key, int Index)[] Roles =
    {
        (SystemColors.ScrollBarColorKey, 0), (SystemColors.DesktopColorKey, 1),
        (SystemColors.ActiveCaptionColorKey, 2), (SystemColors.InactiveCaptionColorKey, 3),
        (SystemColors.MenuColorKey, 4), (SystemColors.WindowColorKey, 5),
        (SystemColors.WindowFrameColorKey, 6), (SystemColors.MenuTextColorKey, 7),
        (SystemColors.WindowTextColorKey, 8), (SystemColors.ActiveCaptionTextColorKey, 9),
        (SystemColors.ActiveBorderColorKey, 10), (SystemColors.InactiveBorderColorKey, 11),
        (SystemColors.AppWorkspaceColorKey, 12), (SystemColors.HighlightColorKey, 13),
        (SystemColors.HighlightTextColorKey, 14), (SystemColors.ControlColorKey, 15),
        (SystemColors.ControlDarkColorKey, 16), (SystemColors.GrayTextColorKey, 17),
        (SystemColors.ControlTextColorKey, 18), (SystemColors.InactiveCaptionTextColorKey, 19),
        (SystemColors.ControlLightLightColorKey, 20), (SystemColors.ControlDarkDarkColorKey, 21),
        (SystemColors.ControlLightColorKey, 22), (SystemColors.InfoTextColorKey, 23),
        (SystemColors.InfoColorKey, 24), (SystemColors.HotTrackColorKey, 26),
        (SystemColors.GradientActiveCaptionColorKey, 27), (SystemColors.GradientInactiveCaptionColorKey, 28),
        (SystemColors.MenuHighlightColorKey, 29), (SystemColors.MenuBarColorKey, 30),
    };

    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int index);
}
