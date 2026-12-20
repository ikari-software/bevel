namespace Bevel.Themes.Industrial1999;

/// <summary>
/// Marker for the Win2000 theme assembly. The theme itself is data
/// (<c>Industrial1999Theme.axaml</c>); this type just anchors the assembly reference and
/// documents the fork plan.
/// </summary>
/// <remarks>
/// Classic.Avalonia (MIT) is vendored in-tree under <c>third_party/classic-avalonia</c> rather than
/// referenced as the NuGet package, so the resource-key refactor, metrics extraction and DPI
/// snapping can land in its source (05 §11).
/// </remarks>
public static class Industrial1999Theme
{
    public const string ResourceUri = "avares://Bevel.Themes.Industrial1999/Industrial1999Theme.axaml";
}
