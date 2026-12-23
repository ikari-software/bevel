using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Bevel.Core.Vfs;
using Bevel.Pal.Abstractions;

namespace Bevel.FileManager.Components;

/// <summary>
/// Callbacks that context menu items invoke. The file-manager view implements
/// these and passes them in so the menus stay decoupled from the host window.
/// </summary>
public sealed class ContextMenuActions
{
    public Action? Open { get; init; }
    /// <summary>Browses inside a package (a macOS app), whose Open starts it.</summary>
    public Action? ShowPackageContents { get; init; }
    /// <summary>Lazily enumerates the apps that can open the selected item (populated when the
    /// "Open With" submenu is first opened, so the LaunchServices query never delays the menu).</summary>
    public Func<Task<IReadOnlyList<OpenWithHandler>>>? GetOpenWithHandlers { get; init; }
    /// <summary>Opens the selected item with the chosen handler app.</summary>
    public Action<OpenWithHandler>? OpenWithApp { get; init; }
    /// <summary>Reveals the selected item in the system file browser.</summary>
    public Action? RevealInFileBrowser { get; init; }
    /// <summary>The system browser those two verbs open, as the user knows it.</summary>
    public string FileBrowserName { get; init; } = "File Browser";
    /// <summary>Opens the CURRENT folder in the system file browser — folder-background menu.</summary>
    public Action? OpenLocationInFileBrowser { get; init; }
    public Action? SendTo { get; init; }
    public Action? Cut { get; init; }
    public Action? Copy { get; init; }
    public Action? Paste { get; init; }
    public Action? PasteShortcut { get; init; }
    public Action? CreateShortcut { get; init; }
    public Action? Delete { get; init; }
    public Action? Rename { get; init; }
    public Action? Properties { get; init; }
    /// <summary>bevel-j905: "Empty Trash…" — folder-background menu, offered only while InTrash().</summary>
    public Action? EmptyTrash { get; init; }
    /// <summary>bevel-j905: "Restore…" — item menu, offered only for trash:// items.</summary>
    public Action? Restore { get; init; }
    /// <summary>bevel-j905: true while the current folder is inside the Trash.</summary>
    public Func<bool>? InTrash { get; init; }
    public Action? Undo { get; init; }
    public Action? Refresh { get; init; }
    public Func<bool>? CanPaste { get; init; }
    public Func<bool>? CanUndo { get; init; }
    public Action<string>? ViewChanged { get; init; }
    /// <summary>The key of the view in use, as passed to <see cref="ViewChanged"/>.</summary>
    public Func<string>? CurrentView { get; init; }
    /// <summary>Sorts by a column. Picking the current one again changes nothing.</summary>
    public Action<string>? ArrangeIcons { get; init; }
    /// <summary>True for ascending.</summary>
    public Action<bool>? SortDirection { get; init; }
    public Func<(string Key, bool Ascending)>? CurrentSort { get; init; }
    public Action<string>? NewItem { get; init; }
}

/// <summary>
/// Builds Win2000 Explorer-style context menus from VFS node capabilities.
/// FM-080 (item context menu), FM-081 (folder background menu).
/// </summary>
public static class ContextMenuBuilder
{
    private static readonly FontWeight BoldWeight = FontWeight.Bold;

    // ── FM-080: Item context menu ──────────────────────────────────────
    //
    // Order: default verb (bold) → other verbs → Open With → ---
    //        Send To → --- → Cut / Copy → --- → Create Shortcut /
    //        Delete / Rename → --- → Properties

    public static ContextMenu BuildItemMenu(IVfsNode node, ContextMenuActions actions)
    {
        var menu = new ContextMenu();
        var caps = node.Caps;
        var isFolder = !node.IsPackage && node.Kind is (VfsNodeKind.Folder or VfsNodeKind.Volume or VfsNodeKind.VirtualRoot);

        // 1) Default verb – bold "Open" for files, "Explore" for folders
        var defaultVerb = isFolder ? "E_xplore" : "_Open";
        var defaultItem = MakeItem(defaultVerb, actions.Open, bold: true);
        defaultItem.IsEnabled = actions.Open is not null;
        menu.Items.Add(defaultItem);

        if (node.IsPackage && actions.ShowPackageContents is not null)
            menu.Items.Add(MakeItem("Show Package _Contents", actions.ShowPackageContents));

        // bevel-j905: trash items get "Restore" right after the default verb.
        if (node.Path.Scheme == "trash" && actions.Restore is not null)
            menu.Items.Add(MakeItem("_Restore…", actions.Restore));

        // 2) Open With submenu (FM-080 / bevel-wxt) — handler list enumerated lazily on first open.
        var openWith = new MenuItem { Header = "Open _With…" };
        PopulateOpenWith(openWith, isFolder, actions, repopulateEachOpen: false);
        menu.Items.Add(openWith);

        // Reveal in the system file browser — reveals + selects the item (bevel-wxt).
        var reveal = MakeItem($"Reveal in _{actions.FileBrowserName}", actions.RevealInFileBrowser);
        reveal.IsEnabled = actions.RevealInFileBrowser is not null;
        menu.Items.Add(reveal);

        menu.Items.Add(new Separator());

        // 3) Send To submenu (FM-080)
        var sendTo = new MenuItem { Header = "Sen_d To" };
        sendTo.IsEnabled = actions.SendTo is not null;
        if (actions.SendTo is not null)
            sendTo.Click += (_, _) => actions.SendTo();
        menu.Items.Add(sendTo);

        menu.Items.Add(new Separator());

        // 4) Cut / Copy
        var cut = MakeItem("Cu_t", actions.Cut, gesture: "Ctrl+X");
        cut.IsEnabled = caps.HasFlag(VfsCapabilities.CopySource) && actions.Cut is not null;
        menu.Items.Add(cut);

        var copy = MakeItem("_Copy", actions.Copy, gesture: "Ctrl+C");
        copy.IsEnabled = caps.HasFlag(VfsCapabilities.CopySource) && actions.Copy is not null;
        menu.Items.Add(copy);

        menu.Items.Add(new Separator());

        // 5) Create Shortcut / Delete / Rename
        var shortcut = MakeItem("Create _Shortcut", actions.CreateShortcut);
        shortcut.IsEnabled = actions.CreateShortcut is not null && node.Path.Scheme == "file";
        menu.Items.Add(shortcut);

        var del = MakeItem("_Delete", actions.Delete, gesture: "Delete");
        del.IsEnabled = (caps.HasFlag(VfsCapabilities.Delete) || caps.HasFlag(VfsCapabilities.Trash))
                        && actions.Delete is not null;
        menu.Items.Add(del);

        var rename = MakeItem("R_name", actions.Rename, gesture: "F2");
        rename.IsEnabled = caps.HasFlag(VfsCapabilities.Rename) && actions.Rename is not null;
        menu.Items.Add(rename);

        menu.Items.Add(new Separator());

        // 6) Properties
        var props = MakeItem("Propertie_s", actions.Properties, gesture: "Alt+Enter");
        props.IsEnabled = caps.HasFlag(VfsCapabilities.Properties) && actions.Properties is not null;
        menu.Items.Add(props);

        return menu;
    }

    /// <summary>Fill an "Open With" submenu from the handler source in <paramref name="actions"/> — shared by
    /// the item context menu and the menu-bar File menu (bevel-onyp item 4). <paramref name="repopulateEachOpen"/>
    /// is for long-lived menus (the File menu outlives the selection, so it must re-query each open); the
    /// context menu is built per selection and populates once. Disabled when there is nothing to query.</summary>
    public static void PopulateOpenWith(MenuItem openWith, bool isFolder, ContextMenuActions actions, bool repopulateEachOpen)
    {
        if (!isFolder && actions.GetOpenWithHandlers is not null && actions.OpenWithApp is not null)
        {
            openWith.Items.Add(new MenuItem { Header = "(loading…)", IsEnabled = false }); // keeps the submenu arrow
            var populated = false;
            var generation = 0;
            openWith.SubmenuOpened += async (_, _) =>
            {
                if (populated && !repopulateEachOpen) return;
                populated = true;

                // The File menu outlives the selection (bevel-onyp item 4): a slow LaunchServices
                // query for the previous selection must not repopulate the menu for the new one.
                var request = ++generation;
                IReadOnlyList<OpenWithHandler> handlers;
                try { handlers = await actions.GetOpenWithHandlers(); }
                catch { handlers = Array.Empty<OpenWithHandler>(); }

                void Apply()
                {
                    if (request != generation) return;
                    openWith.Items.Clear();
                    if (handlers.Count == 0)
                    {
                        openWith.Items.Add(new MenuItem { Header = "(no applications)", IsEnabled = false });
                        return;
                    }
                    foreach (var handler in handlers)
                    {
                        var item = new MenuItem { Header = handler.IsDefault ? $"{handler.AppName} (default)" : handler.AppName };
                        if (handler.IsDefault) item.FontWeight = BoldWeight;
                        var captured = handler;
                        item.Click += (_, _) => actions.OpenWithApp(captured);
                        openWith.Items.Add(item);
                    }
                }

                if (Dispatcher.UIThread.CheckAccess()) Apply();
                else Dispatcher.UIThread.Post(Apply);
            };
        }
        else openWith.IsEnabled = false;
    }

    // ── FM-081: Folder background context menu ─────────────────────────

    //
    // Order: View → Arrange Icons → Refresh → --- → Paste /
    //        Paste Shortcut / Undo → --- → New → --- → Properties

    public static ContextMenu BuildFolderBackgroundMenu(ContextMenuActions actions)
    {
        var menu = new ContextMenu();

        // bevel-j905: inside the Trash the background menu leads with Empty Trash.
        if (actions.InTrash?.Invoke() == true && actions.EmptyTrash is not null)
        {
            menu.Items.Add(MakeItem($"_Empty {Bevel.Core.Vfs.TrashProvider.DisplayName}…", actions.EmptyTrash));
            menu.Items.Add(new Separator());
        }

        // 1) View submenu
        var currentView = actions.CurrentView?.Invoke();
        var view = new MenuItem { Header = "_View" };
        foreach (var (label, key) in new[]
        {
            ("Lar_ge Icons", "large-icons"),
            ("S_mall Icons", "small-icons"),
            ("_List", "list"),
            ("_Details", "details"),
            ("Th_umbnails", "thumbnails"),
        })
        {
            var item = MakeRadio(label, "View", key == currentView);
            var capturedKey = key;
            if (actions.ViewChanged is not null)
                item.Click += (_, _) => actions.ViewChanged(capturedKey);
            view.Items.Add(item);
        }
        menu.Items.Add(view);

        // 2) Arrange Icons submenu
        var arrange = new MenuItem { Header = "Arrange _Icons" };
        FillArrangeIcons(arrange, actions);
        menu.Items.Add(arrange);

        // 3) Refresh + Open this folder in the system file browser — bevel-wxt.
        var refresh = MakeItem("_Refresh", actions.Refresh, gesture: "F5");
        menu.Items.Add(refresh);

        var openInBrowser = MakeItem($"_Open in {actions.FileBrowserName}", actions.OpenLocationInFileBrowser);
        openInBrowser.IsEnabled = actions.OpenLocationInFileBrowser is not null;
        menu.Items.Add(openInBrowser);

        menu.Items.Add(new Separator());

        // 4) Paste / Paste Shortcut / Undo
        var paste = MakeItem("_Paste", actions.Paste, gesture: "Ctrl+V");
        paste.IsEnabled = actions.CanPaste?.Invoke() == true && actions.Paste is not null;
        menu.Items.Add(paste);

        var pasteShortcut = MakeItem("Paste S_hortcut", actions.PasteShortcut);
        pasteShortcut.IsEnabled = actions.CanPaste?.Invoke() == true && actions.PasteShortcut is not null
            && actions.InTrash?.Invoke() != true;
        menu.Items.Add(pasteShortcut);

        var undo = MakeItem("_Undo", actions.Undo, gesture: "Ctrl+Z");
        undo.IsEnabled = actions.CanUndo?.Invoke() == true && actions.Undo is not null;
        menu.Items.Add(undo);

        menu.Items.Add(new Separator());

        // 5) New submenu
        var newMenu = new MenuItem { Header = "_New" };
        foreach (var (label, kind) in new[]
        {
            ("_Folder", "folder"),
            ("_Text Document", "text-document"),
        })
        {
            var item = new MenuItem { Header = label };
            var capturedKind = kind;
            if (actions.NewItem is not null)
                item.Click += (_, _) => actions.NewItem(capturedKind);
            newMenu.Items.Add(item);
        }
        menu.Items.Add(newMenu);

        menu.Items.Add(new Separator());

        // 6) Properties
        var props = MakeItem("Propertie_s", actions.Properties, gesture: "Alt+Enter");
        props.IsEnabled = actions.Properties is not null;
        menu.Items.Add(props);

        return menu;
    }

    /// <summary>Fills "Arrange Icons" with the sort columns and directions, the ones in use marked. The View menu
    /// shares it and refills it each time it opens.</summary>
    public static void FillArrangeIcons(MenuItem arrange, ContextMenuActions actions)
    {
        var sort = actions.CurrentSort?.Invoke();
        arrange.Items.Clear();
        foreach (var (label, key) in new[] { ("by _Name", "name"), ("by _Type", "type"), ("by _Size", "size"), ("by _Date", "date") })
        {
            var item = MakeRadio(label, "SortColumn", key == sort?.Key);
            item.Click += (_, _) => actions.ArrangeIcons?.Invoke(key);
            arrange.Items.Add(item);
        }
        arrange.Items.Add(new Separator());
        foreach (var (label, ascending) in new[] { ("_Ascending", true), ("D_escending", false) })
        {
            var item = MakeRadio(label, "SortDirection", ascending == sort?.Ascending);
            item.Click += (_, _) => actions.SortDirection?.Invoke(ascending);
            arrange.Items.Add(item);
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private static MenuItem MakeRadio(string header, string group, bool isChecked) => new()
        { Header = header, ToggleType = MenuItemToggleType.Radio, GroupName = group, IsChecked = isChecked };

    private static MenuItem MakeItem(
        string header,
        Action? action,
        string? gesture = null,
        bool bold = false)
    {
        var item = new MenuItem { Header = header };

        if (bold)
            item.FontWeight = BoldWeight;

        if (gesture is not null)
            item.InputGesture = Bevel.UI.CommandKey.Gesture(KeyGesture.Parse(gesture)); // display-only; the real key binding is wired in the window

        if (action is not null)
            item.Click += (_, _) => action();

        return item;
    }
}
