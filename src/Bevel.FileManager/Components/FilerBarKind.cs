namespace Bevel.FileManager.Components;

/// <summary>Which Explorer Bar the Filer shows in its left column (bevel-o6cc).
/// <see cref="None"/> is not an empty pane: it shows the classic web-view InfoPane unless the
/// InfoPane style is Off, exactly as the pre-bar Filer did.</summary>
public enum FilerBarKind
{
    None,
    Folders,
    Search,
    History,
    Favorites,
}
