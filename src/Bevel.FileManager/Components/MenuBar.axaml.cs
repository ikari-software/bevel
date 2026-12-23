using Avalonia.Controls;

namespace Bevel.FileManager.Components;

public partial class MenuBar : UserControl
{
    public MenuBar()
    {
        InitializeComponent();
        Bevel.UI.CommandKey.Localize(this);
    }

    // File menu
    public MenuItem File => FileMenuItem;
    public MenuItem NewWindow => NewWindowItem;
    public MenuItem NewTab => NewTabItem;
    public MenuItem Open => OpenItem;
    public MenuItem MoveToFolder => MoveToFolderItem;
    public MenuItem CopyToFolder => CopyToFolderItem;
    public MenuItem CreateShortcut => CreateShortcutItem;
    public MenuItem Delete => DeleteItem;
    public MenuItem Rename => RenameItem;
    public MenuItem EmptyTrash => EmptyTrashItem;   // bevel-j905: enabled only inside the Trash
    public MenuItem Properties => PropertiesItem;
    public MenuItem CloseWindow => CloseWindowItem;

    // Edit menu
    public MenuItem Edit => EditMenu;
    public MenuItem Undo => UndoItem;
    public MenuItem Cut => CutItem;
    public MenuItem Copy => CopyItem;
    public MenuItem Paste => PasteItem;
    public MenuItem PasteShortcut => PasteShortcutItem;
    public MenuItem SelectAll => SelectAllItem;
    public MenuItem InvertSelection => InvertSelectionItem;
    public MenuItem FindFiles => FindFilesItem;

    // View menu
    public MenuItem View => ViewMenuItem;
    public MenuItem ShowToolbar => ToolbarMenuItem;
    public MenuItem ShowStatusBar => StatusBarMenuItem;
    public MenuItem ArrangeIcons => ArrangeIconsItem;
    public MenuItem Options => OptionsItem;
    public MenuItem ViewLargeIcons => LargeIconsItem;
    public MenuItem ViewSmallIcons => SmallIconsItem;
    public MenuItem ViewList => ListItem;
    public MenuItem ViewDetails => DetailsItem;
    public MenuItem FilerBarMenu => FilerBarMenuItem;
    public MenuItem ViewThumbnails => ThumbnailsItem;
    public MenuItem Refresh => RefreshItem;

    // Go menu
    public MenuItem Go => GoMenuItem;
    public MenuItem GoMyDocuments => MyDocumentsItem;
    public MenuItem RecentLocations => RecentLocationsItem;
    public MenuItem GoBack => BackItem;
    public MenuItem GoForward => ForwardItem;
    public MenuItem GoUp => UpItem;
    public MenuItem GoHome => HomeItem;
    public MenuItem GoMyComputer => MyComputerItem;

    // Tools menu
    public MenuItem FolderOptions => FolderOptionsItem;

    // Help menu
    public MenuItem About => AboutItem;

    // Favorites menu (bevel-4pgk)
    public MenuItem FavoritesMenu => FavoritesMenuItem;
    public MenuItem AddToFavorites => AddToFavoritesItem;
    public MenuItem OrganizeFavorites => OrganizeFavoritesItem;

    /// <summary>Rebuild the Favorites submenu's saved-list section (everything after the separator) from
    /// <paramref name="paths"/> (VfsPath.ToString() values); clicking an entry calls
    /// <paramref name="onOpen"/> with the raw path string. Called on SubmenuOpened so the list is always
    /// current when the menu drops down.</summary>
    public void RebuildFavorites(IReadOnlyList<string> paths, Action<string> onOpen)
    {
        var items = FavoritesMenuItem.Items;
        var sep = items.IndexOf(FavoritesSeparator);
        if (sep < 0) return;
        while (items.Count > sep + 1)
            items.RemoveAt(items.Count - 1);

        if (paths.Count == 0)
        {
            items.Add(new MenuItem { Header = "(no favorites yet)", IsEnabled = false });
            return;
        }
        var folders = paths.Select(Core.Vfs.VfsPath.Parse).ToArray();
        var labels = Navigation.FilerPaths.LabelsFor(folders);
        for (var i = 0; i < folders.Length; i++)
        {
            var captured = paths[i];
            // "_" is the access-key marker in menu headers; favorite labels are file names, so double any.
            var entry = new MenuItem { Header = labels[i].Replace("_", "__") };
            ToolTip.SetTip(entry, Navigation.FilerPaths.Full(folders[i]));
            entry.Click += (_, _) => onOpen(captured);
            items.Add(entry);
        }
    }
}