using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Bevel.FileManager.FileOperations;
using Bevel.FileManager.Navigation;
using Avalonia.VisualTree;
using Bevel.UI;

namespace Bevel.FileManager;

/// <summary>
/// Thin view adapter over <see cref="FileManagerController"/> (bevel-o2t): it renders the tree
/// and directory listing and forwards UI gestures (toolbar/menu/keyboard/drag-drop/rename) to
/// the controller, which owns navigation, selection, the clipboard, and all mutations. The
/// controller raises <see cref="FileManagerController.CurrentDirectoryChanged"/> when the
/// location changes and the window reloads in response.
/// </summary>
public partial class FileManagerWindow : BevelWindow
{
    private readonly System.Diagnostics.Stopwatch _treeTypeClock = System.Diagnostics.Stopwatch.StartNew();
    private VfsRoot? _vfsRoot;
    private FileManagerController? _controller;
    private Core.ISettingsService? _settings;
    private Bevel.Pal.Abstractions.IFileOpener? _fileOpener;

    /// <summary>Wire the OS default-handler opener (set by the window factory). Activating a FILE
    /// (double-click / Enter / context Open) opens it with the OS default app.</summary>
    public void SetFileOpener(Bevel.Pal.Abstractions.IFileOpener opener)
    {
        _fileOpener = opener;
        SetContextActions();   // the menus name the opener's file browser
    }

    private readonly ItemContextMenu _itemMenu = new();
    private readonly FolderContextMenu _folderMenu = new();
    private ContextMenuActions? _contextActions;

    /// <summary>
    /// One open browsing session (bevel-6j9): its own <see cref="FileManagerController"/> (hence
    /// its own navigation history, selection, and undo stack — mirroring how
    /// FileManagerWindowFactory gives each New Window its own controller) plus the id of its
    /// button in <see cref="TabStrip"/>. Exactly one tab's controller is "attached" (wired to
    /// this window's event handlers) at a time — the active one; the shared ItemView/StatusBar/
    /// InfoPane/AddressBar always reflect whichever tab is active.
    /// </summary>
    private sealed class TabSession
    {
        public required FileManagerController Controller { get; init; }
        public required Guid StripId { get; init; }
    }

    private readonly List<TabSession> _tabs = new();
    private TabSession? _activeTab;

    private CancellationTokenSource? _enumerateCts;
    private VfsPath? _loadedPath;
    private VfsPath? _infoPath;
    private int _infoCount;
    private long _infoTotalSize;
    private CancellationTokenSource? _treeCts;
    private IDirectoryWatcher? _directoryWatcher;
    // Captured on the UI thread (the window is constructed there). The watcher callbacks below run on pool
    // threads and can outlive the window; resolving the lazy Dispatcher.UIThread from there could build a
    // dispatcher in the middle of the next headless test's setup (bevel-2nn2).
    private readonly Dispatcher _uiDispatcher = Dispatcher.UIThread;
    private IDisposable? _watcherSubscription;

    private VfsPath CurrentPath => _controller?.CurrentDirectory ?? VfsPath.Root("file");

    /// <summary>The active tab's controller — the automation seam's handle on this window's current
    /// directory and selection (M4-B / <see cref="Bevel.Interop.IShellSurface"/>). Null before
    /// <see cref="SetController"/> has run.</summary>
    public FileManagerController? ActiveController => _controller;

    /// <summary>Raised for File &gt; New Window (Ctrl+N), carrying this window's current directory.
    /// App/CompositionRoot wires this to FileManagerWindowFactory (the window can't reference
    /// Bevel.App directly). New Tab (Ctrl+T) opens within THIS window instead — see
    /// <see cref="NewTab"/> — and needs no cross-window event.</summary>
    public static event Action<VfsPath>? NewWindowRequested;

    /// <summary>Request a new independent window opened at this window's current directory.</summary>
    public void NewWindow() => NewWindowRequested?.Invoke(CurrentPath);

    /// <summary>Raised for Help &gt; Help and About, carrying this window. The app shows the dialog, which this
    /// module cannot reference.</summary>
    public static event Action<Window>? AboutRequested;

    private void SetContextActions()
    {
        _contextActions = BuildContextActions();
        _itemMenu.SetActions(_contextActions);
        _folderMenu.SetActions(_contextActions);
    }

    public FileManagerWindow()
    {
        InitializeComponent();

        // Navigation (delegated to the controller)
        Toolbar.BackButton.Click += (_, _) => _controller?.GoBack();
        Toolbar.ForwardButton.Click += (_, _) => _controller?.GoForward();
        Toolbar.UpButton.Click += (_, _) => _controller?.GoUp();
        Toolbar.History.Click += (_, _) => ToggleBar(FilerBarKind.History);
        Toolbar.MoveTo.Click += (_, _) => _ = MoveToFolderAsync();
        Toolbar.CopyTo.Click += (_, _) => _ = CopyToFolderAsync();

        // View mode switching via toolbar
        Toolbar.ViewLargeIcons.Click += (_, _) => SetView(ViewMode.LargeIcons);
        Toolbar.ViewSmallIcons.Click += (_, _) => SetView(ViewMode.SmallIcons);
        Toolbar.ViewList.Click += (_, _) => SetView(ViewMode.List);
        Toolbar.ViewDetails.Click += (_, _) => SetView(ViewMode.Details);
        Toolbar.ViewThumbnails.Click += (_, _) => SetView(ViewMode.Thumbnails);

        // Mutating actions (bevel-o2t): toolbar + item view -> controller
        Toolbar.Cut.Click += (_, _) => CutSelection();
        Toolbar.Copy.Click += (_, _) => CopySelection();
        Toolbar.Paste.Click += (_, _) => _ = PasteAsync();
        Toolbar.Undo.Click += (_, _) => _ = UndoFromUiAsync();
        Toolbar.Delete.Click += (_, _) => _ = DeleteSelectionAsync(toTrash: true);
        Toolbar.Properties.Click += (_, _) => ShowProperties();
        ItemView.DropRequested += OnDropRequested;
        ItemView.RenameCommitted += OnRenameCommitted;

        // Right-click context menus (FM-080/081) share one action set wired to the controller.
        ItemView.ItemContextRequested += OnItemContextRequested;
        SetContextActions();

        // Address bar. MRU is this tab's session history, newest first, de-duplicated (bevel-c11a);
        // a persisted log lives in the History bar, so the dropdown needs no second store.
        AddressBar.RecentProvider = () => (_controller?.HistoryMenu
                .Select(e => e.Path)
                .Reverse()
                .Distinct()
                .Take(25)
                .Select(p => p.ToString())
                .ToArray())
            ?? Array.Empty<string>();
        AddressBar.AddressNavigated += (_, path) => NavigateTo(path);

        // Folders bar (bevel-o6cc child 2): the tree is a self-contained component; navigation and
        // type-ahead are the only things the window adds.
        FolderTree.NavigateRequested += path => _controller?.NavigateTo(ToNavigablePath(path));
        Components.TreeTypeAhead.Attach(FolderTree.TreeView, new Bevel.Core.Input.TypeToFind(() => _treeTypeClock.ElapsedMilliseconds));
        _favoritesBar.NavigateRequested += path => _controller?.NavigateTo(path);
        _favoritesBar.RenameRequested += (path, name) => _ = RenameFavoriteAsync(path, name);
        _historyBar.NavigateRequested += path => _controller?.NavigateTo(path);

        // Search bar: the same SearchPane the old top dock hosted, now a bar. Its own header is
        // hidden because the FilerBar title bar supplies "Search" and the close button.
        SearchPane.ShowHeader = false;
        SearchPane.SearchRequested += OnSearchRequested;
        SearchPane.CloseRequested += (_, _) => ShowBar(FilerBarKind.None);

        // Item activation (double-click / Enter on folder)
        ItemView.ItemActivated += OnItemActivated;
        ItemView.PreviewRequested += OnItemPreview;
        ItemView.SelectionChanged += OnItemSelectionChanged;
        ItemView.PropertyChanged += (_, e) => { if (e.Property == ItemView.ViewModeProperty) MarkCurrentView(); };
        MarkCurrentView();

        // Keyboard shortcuts (FM-070)
        KeyDown += OnWindowKeyDown;
        // On the way down: Avalonia's own Tab and arrow handling and the file list's paging would take these keys first.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        WireMenuBar();

        // Tab strip (bevel-6j9): New Tab / switch / close. Ctrl+T / Ctrl+W are wired in
        // OnWindowKeyDown below, and File > New Tab in WireMenuBar.
        TabStrip.NewTabRequested += NewTab;
        TabStrip.TabSelected += SwitchToTabId;
        TabStrip.TabCloseRequested += CloseTabId;

        // Bar toggles: each toolbar button shows its bar, or closes it back to the info pane.
        Toolbar.Folders.Click += (_, _) => ToggleBar(FilerBarKind.Folders);
        Toolbar.Search.Click += (_, _) => ToggleSearchPane();
        // bevel-ze3o: persist the per-folder view+sort whenever the user changes the sort.
        ItemView.SortChanged += SaveFolderViewState;
        FilerPane.CloseClicked += (_, _) => ShowBar(FilerBarKind.None);
        BuildFilerBarMenu();

        // Left-pane splitter (bevel-xw12): drag to resize the pane; the width is persisted.
        LeftSplitter.PointerPressed += OnSplitterPressed;
        LeftSplitter.PointerMoved += OnSplitterMoved;
        LeftSplitter.PointerReleased += OnSplitterReleased;
    }

    // The bar currently shown in the left column (bevel-o6cc). None means the InfoPane, matching
    // the pre-bar Filer; the info pane's own Off style still collapses the whole column.
    FilerBarKind _bar = FilerBarKind.None;
    private readonly FolderTreeView FolderTree = new();
    private readonly FavoritesBar _favoritesBar = new();
    private readonly HistoryBar _historyBar = new();
    private readonly Dictionary<FilerBarKind, MenuItem> _barMenuItems = new();
    /// <summary>The one SearchPane; hosted by the Search bar (bevel-o6cc child 4). Kept as a field
    /// so existing tests and the window's search code have the same seam as before.</summary>
    private readonly SearchPane SearchPane = new();
    int _leftPaneWidth = 200;
    bool _draggingSplitter;
    double _dragStartX;
    int _dragStartWidth;
    const int LeftPaneMinWidth = 120;
    const int MinItemViewWidth = 200;   // px always kept for the item view when sizing the left pane
    // The (hidden, ext) the current on-screen listing reflects; a settings fan-out re-lists ONLY when this
    // changes — so a layout-only write (pane width, Folders toggle, info-pane style) never resets a sibling
    // window's items/scroll/selection to a full reload. (bevel-xw12, Opus review)
    (bool Hidden, bool Ext)? _lastListingInputs;

    private SearchService? _searchService;
    private CancellationTokenSource? _searchCts;
    // True while search RESULTS own the item list (bevel-onyp item 3). Set on every search request,
    // cleared when the pane closes or the directory changes. The watcher debounce checks this (not just
    // SearchPane.IsVisible) so a search started without toggling the pane is still protected.
    private bool _searchActive;

    /// <summary>Injected by the composition root / window factory so search shares the app VfsRoot.</summary>
    public void SetSearchService(SearchService searchService) => _searchService = searchService;

    /// <summary>Real icons and content previews (bevel-ioxx). Both providers come from DI; a window
    /// without them keeps the theme's vector glyphs everywhere.</summary>
    public void SetImageProviders(Bevel.Pal.Abstractions.IIconProvider icons,
        Bevel.Pal.Abstractions.IThumbnailProvider thumbnails)
        => ItemView.SetImageLoaders(new Bevel.UI.IconLoader(icons), thumbnails);

    /// <summary>Opens the Search bar and focuses it — the target for the Start menu's "Search ▸ For
    /// Files or Folders" (bevel-x6pv). Idempotent: if it's already showing this just refocuses it.</summary>
    public void BeginSearch()
    {
        ShowBar(FilerBarKind.Search);
        SearchPane.Focus();
    }

    /// <summary>Toggle the Search bar (Search toolbar button, F3, Ctrl+F, Edit&gt;Find Files).
    /// Closing cancels any running search and restores the normal directory listing.</summary>
    void ToggleSearchPane() => ToggleBar(FilerBarKind.Search);

    /// <summary>Show a Filer Bar (bevel-o6cc). Leaving the Search bar cancels the search and restores
    /// the folder listing; the chosen bar is persisted per user. Calling with the current bar is
    /// harmless and just re-syncs the pane.</summary>
    public void ShowBar(FilerBarKind kind) => SetBar(kind, persist: true);

    /// <summary>Toolbar/menu toggle: re-selecting the active bar closes it back to the info pane.</summary>
    void ToggleBar(FilerBarKind kind) => SetBar(_bar == kind ? FilerBarKind.None : kind, persist: true);

    void SetBar(FilerBarKind kind, bool persist)
    {
        var changed = _bar != kind;
        if (changed && _bar == FilerBarKind.Search)
        {
            _searchActive = false;
            _searchCts?.Cancel();
            SearchPane.Reset();
            _controller?.Refresh();   // drop search results, reload the current folder
        }
        _bar = kind;
        if (kind != FilerBarKind.None)
        {
            FilerPane.Title = kind.ToString();
            FilerPane.Content = kind switch
            {
                FilerBarKind.Folders => FolderTree,
                FilerBarKind.Search => SearchPane,
                FilerBarKind.History => _historyBar,
                FilerBarKind.Favorites => _favoritesBar,
                _ => null,
            };
        }
        foreach (var (k, item) in _barMenuItems) item.IsChecked = k == kind;
        UpdateLeftColumn();
        if (persist && changed && _settings is not null)
            _ = _settings.UpdateAsync(s => s.FilerBar = kind.ToString());
    }

    async void OnSearchRequested(object? sender, string query)
    {
        if (_searchService is null || _controller is null) return;
        _searchActive = true;
        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;

        SearchPane.SetStatus("Searching...");
        var resultCount = 0;
        var limits = new SearchLimits();
        ItemView.ResetItems();
        var batch = new List<IVfsNode>(64);
        try
        {
            await foreach (var node in _searchService.SearchAsync(_controller.CurrentDirectory, query, limits: limits, ct: ct))
            {
                // A match already in flight when the search was cancelled (pane closed, new query,
                // navigation) must not paint: it would replace the refreshed listing with stale results.
                if (ct.IsCancellationRequested) return;
                resultCount++;
                batch.Add(node);
                if (batch.Count == 64)
                {
                    ItemView.AddItems(batch.ToArray());   // bevel-onyp item 3: batch, not one Reset per match
                    batch.Clear();
                }
            }
        }
        catch (OperationCanceledException) { return; }
        if (ct.IsCancellationRequested) return;
        if (batch.Count > 0) ItemView.AddItems(batch.ToArray());
        SearchPane.SetResultCount(resultCount, limits);
    }

    private bool _infoPaneOff;

    /// <summary>Shows the chosen Filer Bar, or the info pane for <see cref="FilerBarKind.None"/>
    /// (nothing when the info style is Off), collapsing the whole left column + splitter when the
    /// info style is Off so the item view gets the full width.</summary>
    void UpdateLeftColumn()
    {
        var showBar = _bar != FilerBarKind.None;
        var showInfo = !showBar && !_infoPaneOff;
        var showLeft = showBar || showInfo;
        InfoPane.IsVisible = showInfo;
        FilerPane.IsVisible = showBar;
        LeftSplitter.IsVisible = showLeft;
        // Clamp a persisted width against the live window so a value saved in a wide window can't crush the
        // item view in a narrower one. Bounds is 0 before the first layout — skip until it has been measured.
        if (ContentGrid.Bounds.Width > 0)
            _leftPaneWidth = System.Math.Clamp(_leftPaneWidth, LeftPaneMinWidth, MaxLeftPaneWidth());
        ContentGrid.ColumnDefinitions[0].Width = showLeft ? new GridLength(_leftPaneWidth) : new GridLength(0);
        ContentGrid.ColumnDefinitions[1].Width = showLeft ? new GridLength(4) : new GridLength(0);
    }

    /// <summary>The widest the left pane may get: a usable item view stays on the right, and the result
    /// is never below the pane minimum.</summary>
    private int MaxLeftPaneWidth()
        => System.Math.Max(LeftPaneMinWidth, (int)ContentGrid.Bounds.Width - MinItemViewWidth);

    private void OnSplitterPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        _draggingSplitter = true;
        _dragStartX = e.GetPosition(ContentGrid).X;
        _dragStartWidth = _leftPaneWidth;
        e.Pointer.Capture(LeftSplitter);
    }

    private void OnSplitterMoved(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        if (!_draggingSplitter) return;
        var delta = e.GetPosition(ContentGrid).X - _dragStartX;
        _leftPaneWidth = System.Math.Clamp(_dragStartWidth + (int)delta, LeftPaneMinWidth, MaxLeftPaneWidth());
        ContentGrid.ColumnDefinitions[0].Width = new GridLength(_leftPaneWidth);
    }

    private void OnSplitterReleased(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
    {
        if (!_draggingSplitter) return;
        _draggingSplitter = false;
        e.Pointer.Capture(null);
        _ = _settings?.UpdateAsync(s => s.FilerLeftPaneWidth = _leftPaneWidth);
    }

    /// <summary>Auto → the info-pane style that matches the active theme (the XP Luna task-pane under Luna,
    /// the Win2000 banner under Win2000); any concrete style passes through. Resolved here rather than in the
    /// InfoPane control, so the control is only ever handed a real, renderable style.</summary>
    private static Bevel.Core.InfoPaneStyle ResolveInfoPaneStyle(Bevel.Core.InfoPaneStyle style)
        => style == Bevel.Core.InfoPaneStyle.Auto
            ? (Bevel.UI.ThemeService.Current == Bevel.Core.ThemeIds.Blue2001 ? Bevel.Core.InfoPaneStyle.Tasks2001 : Bevel.Core.InfoPaneStyle.WebView1999)
            : style;

    /// <summary>Applies the current Folder Options to this window: the info-pane style + column visibility,
    /// and a fresh re-list (hidden files / extension hiding). Called on load and on live changes.</summary>
    public void ApplyFolderOptions()
    {
        var style = ResolveInfoPaneStyle(_settings?.Current.InfoPaneStyle ?? Bevel.Core.InfoPaneStyle.Auto);
        InfoPane.Style = style;
        _infoPaneOff = style == Bevel.Core.InfoPaneStyle.Off;
        _historyBar.Refresh();   // visits from sibling windows arrive via the settings fan-out
        // Set the app-wide extension flag HERE too, not only in App's settings.Changed handler — so the
        // reload below always sees the right value regardless of handler ordering (and so a window without
        // that App handler, e.g. in tests, still applies it). Idempotent.
        Components.ItemViewModel.HideKnownExtensions = _settings?.Current.HideKnownExtensions ?? false;
        UpdateLeftColumn();
        ApplyChrome();
        // bevel-4pgk: favorites edits fan out to every open Filer window
        if (!_shownFavorites.AsSpan().SequenceEqual(_settings?.Current.FilerFavorites)) RefreshFavorites();

        // Re-list ONLY when an input the listing actually depends on changed — the hidden-file filter and
        // extension hiding (see ReloadWithCurrentOptions). Info-pane style and pure layout writes (left-pane
        // width, Folders toggle) fan out through the SAME settings.Changed handler but must not drop a
        // sibling window's items. (bevel-xw12, Opus review — also fixes the pre-existing "any change re-lists".)
        var inputs = (_settings?.Current.ShowHiddenFiles ?? false,
                      _settings?.Current.HideKnownExtensions ?? false);
        if (_lastListingInputs != inputs)
        {
            _lastListingInputs = inputs;
            ReloadWithCurrentOptions();
        }
    }

    /// <summary>Shows or hides the toolbar and status bar as set in the View menu.</summary>
    private void ApplyChrome()
    {
        MenuBar.ShowToolbar.IsChecked = Toolbar.IsVisible = _settings?.Current.FilerShowToolbar ?? true;
        MenuBar.ShowStatusBar.IsChecked = StatusBar.IsVisible = _settings?.Current.FilerShowStatusBar ?? true;
    }

    private void ToggleChrome(MenuItem item, Control part, Action<Core.BevelSettings, bool> store)
    {
        var show = !part.IsVisible;
        item.IsChecked = part.IsVisible = show;
        _ = _settings?.UpdateAsync(s => store(s, show));
    }

    private void WireMenuBar()
    {
        // File
        MenuBar.File.SubmenuOpened += (_, e) =>
        {
            if (e.Source == MenuBar.File)
                MenuBar.CreateShortcut.IsEnabled = CurrentPath.Scheme == "file" && ItemView.SelectedItems.Count > 0;
        };
        MenuBar.CreateShortcut.Click += (_, _) => _ = CreateShortcutsAsync(ItemView.SelectedItems.Select(i => i.Path).ToArray());
        MenuBar.NewWindow.Click += (_, _) => NewWindow();
        MenuBar.NewTab.Click += (_, _) => NewTab();
        MenuBar.Open.Click += (_, _) => { if (ItemView.SelectedItem is { } item) OnItemActivated(this, new ItemActivatedEventArgs(item)); };
        // bevel-onyp item 4: menu-bar Open With shares the context menu's PopulateOpenWith; the File
        // menu outlives selections, so it repopulates on every open.
        ContextMenuBuilder.PopulateOpenWith(MenuBar.OpenWithItem, isFolder: false, _contextActions!, repopulateEachOpen: true);
        MenuBar.MoveToFolder.Click += (_, _) => _ = MoveToFolderAsync();
        MenuBar.CopyToFolder.Click += (_, _) => _ = CopyToFolderAsync();
        MenuBar.Delete.Click += (_, _) => _ = DeleteSelectionAsync(toTrash: true);
        MenuBar.Rename.Click += (_, _) => ItemView.BeginRenameSelected();
        MenuBar.EmptyTrash.Click += (_, _) => _ = EmptyTrashAsync();   // bevel-j905
        MenuBar.EmptyTrash.Header = OperatingSystem.IsWindows() ? "Empty Recycle _Bin…" : "Empty _Trash…";
        MenuBar.Properties.Click += (_, _) => ShowProperties();
        MenuBar.CloseWindow.Click += (_, _) => Close();

        // Tools → Folder Options: a focused folder/view dialog (NOT the app theme settings, which live on
        // the taskbar's Properties). Re-list this window immediately on close so changes apply live even
        // before the cross-window fan-out (App's settings.Changed) runs.
        MenuBar.FolderOptions.Click += (_, _) => _ = ShowFolderOptionsAsync();
        MenuBar.Options.Click += (_, _) => _ = ShowFolderOptionsAsync();
        MenuBar.About.Click += (_, _) => AboutRequested?.Invoke(this);

        // Edit
        MenuBar.Undo.Click += async (_, _) => await UndoFromUiAsync();
        MenuBar.Edit.SubmenuOpened += (_, _) =>
        {
            var kind = _controller?.UndoKind;
            MenuBar.Undo.Header = kind is { } k ? $"_Undo {k}" : "_Undo";
            MenuBar.Undo.IsEnabled = kind is not null;
            MenuBar.PasteShortcut.IsEnabled = CurrentPath.Scheme == "file" && _controller?.HasClipboard == true;
        };
        MenuBar.Cut.Click += (_, _) => CutSelection();
        MenuBar.Copy.Click += (_, _) => CopySelection();
        MenuBar.Paste.Click += (_, _) => _ = PasteAsync();
        MenuBar.PasteShortcut.Click += (_, _) => _ = PasteShortcutAsync();
        MenuBar.SelectAll.Click += (_, _) => { ItemView.Focus(); ItemView.SelectAll(); };
        MenuBar.InvertSelection.Click += (_, _) => { ItemView.Focus(); ItemView.InvertSelection(); };
        MenuBar.FindFiles.Click += (_, _) => ToggleSearchPane();

        // View
        ContextMenuBuilder.FillArrangeIcons(MenuBar.ArrangeIcons, _contextActions!);
        MenuBar.View.SubmenuOpened += (_, e) =>
        {
            if (e.Source == MenuBar.View) ContextMenuBuilder.FillArrangeIcons(MenuBar.ArrangeIcons, _contextActions!);
        };
        MenuBar.ShowToolbar.Click += (_, _) => ToggleChrome(MenuBar.ShowToolbar, Toolbar, (s, on) => s.FilerShowToolbar = on);
        MenuBar.ShowStatusBar.Click += (_, _) => ToggleChrome(MenuBar.ShowStatusBar, StatusBar, (s, on) => s.FilerShowStatusBar = on);
        MenuBar.ViewLargeIcons.Click += (_, _) => SetView(ViewMode.LargeIcons);
        MenuBar.ViewSmallIcons.Click += (_, _) => SetView(ViewMode.SmallIcons);
        MenuBar.ViewList.Click += (_, _) => SetView(ViewMode.List);
        MenuBar.ViewDetails.Click += (_, _) => SetView(ViewMode.Details);
        MenuBar.ViewThumbnails.Click += (_, _) => SetView(ViewMode.Thumbnails);
        MenuBar.Refresh.Click += (_, _) => _controller?.Refresh();

        // Go
        MenuBar.GoBack.Click += (_, _) => _controller?.GoBack();
        MenuBar.GoForward.Click += (_, _) => _controller?.GoForward();
        MenuBar.GoUp.Click += (_, _) => _controller?.GoUp();
        MenuBar.GoHome.Click += (_, _) => NavigateTo(VfsPath.Home);
        MenuBar.GoMyDocuments.Click += (_, _) => NavigateTo(FilerPaths.Documents);
        MenuBar.Go.SubmenuOpened += (_, e) => { if (e.Source == MenuBar.Go) FillRecentLocations(); };
        FillRecentLocations();
        MenuBar.GoMyComputer.Click += (_, _) => NavigateTo(VfsPath.Root("computer"));

        // Favorites (bevel-4pgk): the saved list rebuilds every time the submenu opens.
        MenuBar.FavoritesMenu.SubmenuOpened += (_, _) => RebuildFavoritesMenu();
        MenuBar.AddToFavorites.Click += (_, _) => AddCurrentToFavorites();
        MenuBar.OrganizeFavorites.Click += async (_, _) =>
        {
            if (_settings is null) return;
            await new Components.OrganizeFavoritesDialog(_settings).ShowDialog(this);
            RefreshFavorites();
        };
    }

    private async System.Threading.Tasks.Task ShowFolderOptionsAsync()
    {
        if (_settings is null) return;
        await new FolderOptionsWindow(_settings).ShowDialog(this);
        ApplyFolderOptions();
    }

    /// <summary>This tab's other folders, newest first.</summary>
    private void FillRecentLocations()
    {
        var recent = MenuBar.RecentLocations;
        recent.Items.Clear();
        foreach (var path in (_controller?.HistoryMenu ?? []).Select(h => h.Path).Reverse().Distinct()
                     .Where(p => p != CurrentPath).Take(15))
        {
            var item = new MenuItem { Header = FilerPaths.Full(path).Replace("_", "__") };
            item.Click += (_, _) => NavigateTo(path);
            recent.Items.Add(item);
        }
        recent.IsEnabled = recent.Items.Count > 0;
    }

    /// <summary>bevel-4pgk: add the active tab's current directory to the favorites.</summary>
    private void AddCurrentToFavorites()
    {
        if (_settings is null || _controller is null) return;
        var path = _controller.CurrentDirectory.ToString();
        _ = _settings.UpdateAsync(s => s.FilerFavorites = Core.FilerFavorites.Add(s.FilerFavorites, path));
        RefreshFavorites();
    }

    private void RebuildFavoritesMenu()
        => MenuBar.RebuildFavorites(ValidStoredFavorites().ToList(),
            path => { if (VfsPath.TryParse(path, out var parsed)) NavigateTo(parsed); });

    /// <summary>bevel-4pgk: stored favorites are hand-editable settings, so parse tolerantly and skip
    /// malformed entries (missing/corrupt → empty) instead of throwing in every open window.</summary>
    private IEnumerable<string> ValidStoredFavorites()
    {
        foreach (var fav in _settings?.Current.FilerFavorites ?? Array.Empty<string>())
            if (VfsPath.TryParse(fav, out _))
                yield return fav;
    }

    private string[] _shownFavorites = [];

    /// <summary>Refresh every favorites surface in this window (menu + info-pane links) — also called from
    /// <see cref="ApplyFolderOptions"/> so the settings fan-out reaches every open Filer window.</summary>
    private void RefreshFavorites()
    {
        _shownFavorites = _settings?.Current.FilerFavorites.ToArray() ?? [];
        RebuildFavoritesMenu();
        RefreshInfoPaneLinks();
        _favoritesBar.Refresh();
    }

    /// <summary>
    /// Wires the controller (bevel-o2t) and kicks off the initial navigation. Replaces the
    /// former SetFileOperationService — the controller wraps FileOperationService plus the
    /// navigation/selection/clipboard state the window used to own. Becomes tab 0 (bevel-6j9);
    /// additional tabs are opened via <see cref="NewTab"/>.
    /// </summary>
    public void SetController(FileManagerController controller) => SetController(controller, null);

    /// <summary>Wires the controller and navigates ONCE to <paramref name="startDirectory"/> (or Home).
    /// The factory previously navigated to Home here and then again to the real start dir, so a
    /// places-spawned Filer kicked off a wasted Home enumeration on the fresh window before the
    /// second nav superseded it (bevel-hvce). Passing the start dir here fires a single load.</summary>
    public void SetController(FileManagerController controller, VfsPath? startDirectory)
    {
        var start = startDirectory ?? VfsPath.Home;
        var stripId = TabStrip.AddTab(HistoryEntry.LabelFor(start), FilerPaths.Full(start));
        var session = new TabSession { Controller = controller, StripId = stripId };
        _tabs.Add(session);
        _activeTab = session;
        AttachController(controller);
        TabStrip.SetActive(stripId);
        controller.NavigateTo(start);
    }

    // ── Tabbed browsing (bevel-6j9) ─────────────────────────────────────

    /// <summary>Number of open tabs (1 in the common, pre-tabs-parity case).</summary>
    public int TabCount => _tabs.Count;

    /// <summary>Index of the active tab within <see cref="TabCount"/>, or -1 if none (shouldn't
    /// happen once <see cref="SetController"/> has run).</summary>
    public int ActiveTabIndex => _activeTab is null ? -1 : _tabs.IndexOf(_activeTab);

    /// <summary>
    /// Opens a new tab (Ctrl+T / the tab strip's "+" button) at the active tab's current
    /// directory, with its OWN <see cref="FileManagerController"/> — independent navigation
    /// history, selection, and undo stack — mirroring FileManagerWindowFactory's
    /// per-window construction, including the "Confirm File Replace" prompt over this window.
    /// </summary>
    public void NewTab()
    {
        if (_vfsRoot is null) return;
        var startDir = _activeTab?.Controller.CurrentDirectory ?? VfsPath.Home;

        var fileOps = new FileOperationService(_vfsRoot, new PromptingConflictHandler(AskToReplaceAsync));
        var controller = new FileManagerController(_vfsRoot, fileOps);
        controller.NavigateTo(startDir); // seeds this tab's history; no handlers attached yet, so this is silent

        var stripId = TabStrip.AddTab(HistoryEntry.LabelFor(startDir), FilerPaths.Full(startDir));
        var session = new TabSession { Controller = controller, StripId = stripId };
        _tabs.Add(session);
        SwitchTo(session);
    }

    /// <summary>Makes the tab at <paramref name="index"/> the active one (no-op if out of range).</summary>
    public void SwitchToTab(int index)
    {
        if (index < 0 || index >= _tabs.Count) return;
        SwitchTo(_tabs[index]);
    }

    /// <summary>Closes the tab at <paramref name="index"/>; a no-op if it is the last remaining
    /// tab (last-tab guard — see class docs) or the index is out of range.</summary>
    public void CloseTabAt(int index)
    {
        if (index < 0 || index >= _tabs.Count) return;
        CloseTab(_tabs[index]);
    }

    private void SwitchToTabId(Guid stripId)
    {
        var idx = _tabs.FindIndex(t => t.StripId == stripId);
        if (idx >= 0) SwitchToTab(idx);
    }

    private void CloseTabId(Guid stripId)
    {
        var idx = _tabs.FindIndex(t => t.StripId == stripId);
        if (idx >= 0) CloseTabAt(idx);
    }

    /// <summary>Ctrl+Tab and Ctrl+Page Down go to the next tab, Ctrl+Shift+Tab and Ctrl+Page Up to the previous
    /// one. Ctrl on macOS too, as in Finder.</summary>
    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        // Not from a text box, where Option+arrow moves by a word on macOS.
        if (e.KeyModifiers == KeyModifiers.Alt && e.Key is (Key.Up or Key.Left or Key.Right) && e.Source is not TextBox)
        {
            GoByKey(e);
            return;
        }

        var step = (e.Key, e.KeyModifiers) switch
        {
            (Key.Tab, KeyModifiers.Control) or (Key.PageDown, KeyModifiers.Control) => 1,
            (Key.Tab, KeyModifiers.Control | KeyModifiers.Shift) or (Key.PageUp, KeyModifiers.Control) => -1,
            _ => 0,
        };
        if (step == 0) return;
        e.Handled = true;
        if (_tabs.Count > 1) SwitchToTab((ActiveTabIndex + step + _tabs.Count) % _tabs.Count);
    }

    private void GoByKey(KeyEventArgs e)
    {
        e.Handled = true;
        if (e.Key == Key.Up) _controller?.GoUp();
        else if (e.Key == Key.Left) _controller?.GoBack();
        else _controller?.GoForward();
    }

    private void CloseActiveTab()
    {
        if (_activeTab is { } tab) CloseTab(tab);
    }

    /// <summary>
    /// Rebinds the shared ItemView/StatusBar/InfoPane/AddressBar (via the window's existing
    /// controller-event handlers) from whichever tab was active to <paramref name="session"/>,
    /// then forces a fresh load of its current directory. A plain <c>NavigateTo</c> on the
    /// target controller would be a no-op here (it's already "at" that directory from its own
    /// perspective), so this bypasses that and drives <see cref="OnCurrentDirectoryChanged"/>
    /// directly — with <c>_loadedPath</c> cleared so it takes the full-load path rather than the
    /// differential one (which would otherwise reconcile against the OUTGOING tab's listing).
    /// </summary>
    private void SwitchTo(TabSession session)
    {
        if (_activeTab is { } current && current != session)
            DetachController(current.Controller);

        _activeTab = session;
        AttachController(session.Controller);
        TabStrip.SetActive(session.StripId);
        UpdateNavigationButtons();

        _loadedPath = null;
        OnCurrentDirectoryChanged(session.Controller.CurrentDirectory);
    }

    /// <summary>
    /// Closes <paramref name="session"/>'s tab, disposing its controller — which cancels the
    /// tab's still-running file operations (they drain as Cancelled) and tears down its
    /// FileOperationService (bevel-c8g / bevel-70g) — without touching any other tab's or
    /// window's operations. Keeps at least one tab open: closing the last remaining tab is a
    /// no-op (Ctrl+W / the tab's close button do nothing then — closing the whole window is
    /// still Cmd+W / Alt+F4 / File &gt; Close Window).
    /// </summary>
    private void CloseTab(TabSession session)
    {
        if (_tabs.Count <= 1) return;

        var idx = _tabs.IndexOf(session);
        if (idx < 0) return;
        var wasActive = session == _activeTab;

        session.Controller.Dispose();

        _tabs.RemoveAt(idx);
        TabStrip.RemoveTab(session.StripId);

        if (wasActive)
        {
            var next = _tabs[Math.Min(idx, _tabs.Count - 1)];
            SwitchTo(next);
        }
    }

    private void AttachController(FileManagerController controller)
    {
        if (FileClipboard is { } files) controller.Clipboard = files;
        controller.CurrentDirectoryChanged += OnCurrentDirectoryChanged;
        controller.NavigationStateChanged += OnNavigationStateChanged;
        controller.OperationCompleted += OnOperationCompleted;
        controller.OperationRunner = (request, op) => RunWithProgressAsync(controller, request, op);
        _controller = controller;
        UpdateUndoButton();
    }

    private void DetachController(FileManagerController controller)
    {
        controller.CurrentDirectoryChanged -= OnCurrentDirectoryChanged;
        controller.NavigationStateChanged -= OnNavigationStateChanged;
        controller.OperationCompleted -= OnOperationCompleted;
        controller.OperationRunner = null;
    }

    // An agent may run an operation from another thread.
    private void OnOperationCompleted(FileOpResult _) => _uiDispatcher.Post(UpdateUndoButton);

    private void UpdateUndoButton() => Toolbar.Undo.IsEnabled = _controller?.CanUndo ?? false;

    public void SetSettingsService(Core.ISettingsService settings)
    {
        _settings = settings;
        // Restore the persisted left-pane state (bevel-xw12): which bar is showing + its width.
        _bar = System.Enum.TryParse<FilerBarKind>(settings.Current.FilerBar, out var bar) ? bar : FilerBarKind.None;
        _leftPaneWidth = System.Math.Max(LeftPaneMinWidth, settings.Current.FilerLeftPaneWidth);
        // The initial listing reflects these inputs, so a later layout-only fan-out is correctly a no-op.
        _lastListingInputs = (settings.Current.ShowHiddenFiles, settings.Current.HideKnownExtensions);
        // Open with the persisted info-pane style + column layout (Folder Options). A fresh window has no
        // directory listed yet, so this only sets the style/visibility, not a reload.
        var style = ResolveInfoPaneStyle(settings.Current.InfoPaneStyle);
        InfoPane.Style = style;
        _infoPaneOff = style == Bevel.Core.InfoPaneStyle.Off;
        _favoritesBar.SetSettingsService(settings);
        _historyBar.SetSettingsService(settings);
        if (_vfsRoot is not null) SetTreeRoot(_vfsRoot);
        SetBar(_bar, persist: false);
        ApplyChrome();
    }

    /// <summary>Catches up with settings saved since this window was built. A pre-warmed window can wait
    /// hidden for hours while the user changes the bar, pane width, view or folder options elsewhere.</summary>
    public void ReapplySettings()
    {
        if (_settings is null) return;
        _leftPaneWidth = System.Math.Max(LeftPaneMinWidth, _settings.Current.FilerLeftPaneWidth);
        SetBar(System.Enum.TryParse<FilerBarKind>(_settings.Current.FilerBar, out var bar) ? bar : FilerBarKind.None,
            persist: false);
        if (_loadedPath is { } path) ApplyFolderViewState(path);
        ApplyFolderOptions();
    }

    public void SetVfsRoot(VfsRoot root)
    {
        _vfsRoot = root;
        AddressBar.SetVfsRoot(root);   // address path completion (bevel-c11a)
        // Per-window token so tree expansions bind to THIS window's root and can be
        // cancelled when the root changes or the window closes (replaces the global
        // VfsRootLocator, which broke with more than one window — bevel-ee9).
        _treeCts?.Cancel();
        _treeCts?.Dispose();
        _treeCts = new CancellationTokenSource();
        SetTreeRoot(root);
        // Initial navigation is driven by SetController so it flows through the controller.
    }

    private void SetTreeRoot(VfsRoot root)
        => FolderTree.SetRoot(root, CurrentEnumerateOptions);

    /// <summary>Lazily populates a tree node's folder children on first expand. The listing is read on
    /// the pool (<see cref="VfsBatchReader"/> via <see cref="FolderTreeLoader"/>) and lands here one
    /// batch at a time, so expanding a huge folder never stalls the UI thread (bevel-so27). Returns
    /// the load so tests can wait on it. The tree's own expansion goes through
    /// <see cref="FolderTreeView.ExpandNodeAsync(TreeViewItem)"/>; this is the window-level seam.</summary>
    internal Task ExpandTreeNodeAsync(TreeViewItem node)
    {
        if (_vfsRoot is null) return Task.CompletedTask;
        return FolderTreeView.ExpandNodeAsync(node, _vfsRoot, CurrentEnumerateOptions(), onCreate: null,
            _treeCts?.Token ?? CancellationToken.None);
    }

    /// <summary>Set once the window has torn itself down. A finishing file operation or a queued watcher
    /// event can still arrive after that, and would crash the process by using what was disposed.</summary>
    private bool _closed;

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        // Dispose every tab's controller: cancels this window's transfers (they drain as
        // Cancelled) and tears down each per-tab FileOperationService, without touching other
        // windows' operations (bevel-70g). Covers tab 0's factory-created controller too — the
        // window is its only owner.
        foreach (var tab in _tabs)
            tab.Controller.Dispose();

        _searchCts?.Cancel();
        _treeCts?.Cancel();
        _treeCts?.Dispose();
        _enumerateCts?.Cancel();
        _enumerateCts?.Dispose();
        _watcherSubscription?.Dispose();
        _directoryWatcher?.Dispose();
        base.OnClosed(e);
    }

    /// <summary>
    /// Asks the provider where navigation into <paramref name="path"/> should go
    /// (<see cref="IVfsProvider.ResolveNavigationTarget"/>): a computer:// volume → its file:// mount
    /// (bevel-d3b); everything else — including folders inside the Trash, whose effective native path
    /// exists for open/copy but must NOT reroute navigation (bevel-cq7g) — passes through unchanged.
    /// No scheme string checks here; the provider decides. Shared by tree selection and list-item
    /// activation. Internal for tests.
    /// </summary>
    internal VfsPath ToNavigablePath(VfsPath path)
        => _vfsRoot?.GetProvider(path).ResolveNavigationTarget(path) ?? path;

    private void OnItemActivated(object? sender, ItemActivatedEventArgs e)
    {
        // Volumes under My Computer (and virtual roots like My Computer itself on the desktop
        // listing) open like folders — previously only Folder kinds navigated, so double-
        // clicking a drive in the list did nothing (bevel-d3b).
        // A macOS app is a folder too, but opening it means starting it.
        if (e.Item.Node is { IsPackage: false, Kind: VfsNodeKind.Folder or VfsNodeKind.Volume or VfsNodeKind.VirtualRoot })
        {
            NavigateTo(ToNavigablePath(e.Item.Path));
            return;
        }

        // A file: open it with the OS default handler (bevel-wqus). Resolve the on-disk path via the
        // provider (a file-scheme path's Value is already the real path; a mounted node resolves too).
        string? local = null;
        try { local = _vfsRoot?.GetProvider(e.Item.Path).ResolveEffectivePath(e.Item.Path); } catch { }
        local ??= e.Item.Path.Scheme == "file" ? e.Item.Path.Value : null;
        if (!string.IsNullOrEmpty(local) && _fileOpener is not null)
            _ = OpenFileAsync(local!);
    }

    private System.Threading.Tasks.Task OpenFileAsync(string localPath)
        => RunOpenerAsync("Cannot Open File", o => o.OpenPathAsync(localPath));

    /// <summary>Runs one file-opener call, reporting a failure in a message box titled
    /// <paramref name="errorTitle"/>.</summary>
    private async System.Threading.Tasks.Task RunOpenerAsync(
        string errorTitle, Func<Bevel.Pal.Abstractions.IFileOpener, System.Threading.Tasks.Task> call)
    {
        try { await call(_fileOpener!); }
        catch (Exception ex)
        {
            await ShowProblemAsync(errorTitle, ex.Message);
        }
    }

    private void OnItemPreview(object? sender, ItemActivatedEventArgs e)
    {
        // Space = Quick Look preview (macOS), for a file or a folder — resolve the on-disk path and
        // preview it rather than opening/navigating (that's Enter / double-click).
        string? local = null;
        try { local = _vfsRoot?.GetProvider(e.Item.Path).ResolveEffectivePath(e.Item.Path); } catch { }
        local ??= e.Item.Path.Scheme == "file" ? e.Item.Path.Value : null;
        if (!string.IsNullOrEmpty(local) && _fileOpener is not null)
            _ = PreviewFileAsync(local!);
    }

    private System.Threading.Tasks.Task PreviewFileAsync(string localPath)
        => RunOpenerAsync("Cannot Preview", o => o.PreviewAsync(localPath));

    /// <summary>Resolves a VFS path to the on-disk path the local file opener needs (the provider's
    /// effective path, or a file-scheme path's own value), or null when it maps to nothing native.</summary>
    private string? LocalPathOf(VfsPath path)
    {
        string? local = null;
        try { local = _vfsRoot?.GetProvider(path).ResolveEffectivePath(path); } catch { }
        return string.IsNullOrEmpty(local) ? (path.Scheme == "file" ? path.Value : null) : local;
    }

    private string? LocalPathOfSelected()
        => ItemView.SelectedItem is { } i ? LocalPathOf(i.Path) : null;

    /// <summary>Enumerates handler apps for the selected item — feeds the "Open With" submenu (bevel-wxt).</summary>
    private async System.Threading.Tasks.Task<IReadOnlyList<Bevel.Pal.Abstractions.OpenWithHandler>> GetOpenWithHandlersAsync()
    {
        var local = LocalPathOfSelected();
        if (string.IsNullOrEmpty(local) || _fileOpener is null)
            return System.Array.Empty<Bevel.Pal.Abstractions.OpenWithHandler>();
        return await _fileOpener.GetHandlersAsync(local!);
    }

    private System.Threading.Tasks.Task OpenWithAsync(string localPath, string appPath)
        => RunOpenerAsync("Cannot Open File", o => o.OpenWithAsync(localPath, appPath));

    private System.Threading.Tasks.Task RevealAsync(string localPath)
        => RunOpenerAsync("Cannot Reveal", o => o.RevealAsync(localPath));

    // ── Navigation (thin delegators to the controller) ─────────────────

    private void NavigateTo(string pathString)
    {
        // A canonical "vfs://scheme/value" string parses via VfsPath; anything else is
        // treated as a bare local filesystem path.
        var path = VfsPath.TryParse(pathString, out var parsed)
            ? parsed
            : new VfsPath("file", pathString);
        _controller?.NavigateTo(path);
    }

    private void NavigateTo(VfsPath path) => _controller?.NavigateTo(path);

    /// <summary>Select a list item by path (used by tests and the render harness).</summary>
    public void SelectInList(VfsPath path) => ItemView.SelectPath(path);

    private IReadOnlyList<VfsPath>? _pendingSelection;

    /// <summary>Select these items once the folder they live in has loaded — the model→view half of
    /// reveal/select (bevel-nwo). If that folder is already shown, applies immediately; otherwise
    /// <see cref="LoadDirectory"/> applies it when the listing finishes.</summary>
    public void SelectAfterLoad(IReadOnlyList<VfsPath> paths)
    {
        _pendingSelection = paths.Count > 0 ? paths : null;
        if (_loadedPath is { } loaded && ItemView.HasItems)
            ApplyPendingSelection(loaded);
    }

    private void ApplyPendingSelection(VfsPath loadedPath, bool discardIfStale = false)
    {
        if (_pendingSelection is not { Count: > 0 } sel) return;
        if (sel[0].Parent == loadedPath)
        {
            ItemView.SelectPaths(sel);
            _pendingSelection = null;
        }
        else if (discardIfStale)
        {
            // A fresh listing finished for a folder that isn't the reveal target — the navigation the
            // pending selection was waiting for isn't coming. Drop it so it can't re-apply on a later,
            // unrelated navigation back to its parent (REL-6 review). The speculative call from
            // SelectAfterLoad passes false: there, a mismatch just means "not there yet — keep waiting."
            _pendingSelection = null;
        }
    }

    /// <summary>The controller reached a new directory — render it, retitle, update the address.</summary>
    private async void OnCurrentDirectoryChanged(VfsPath path)
    {
        if (_closed) return;
        // A directory change supersedes any in-flight search — otherwise its late results would
        // paint the OLD folder's matches over the NEW folder's listing (ce-review: frontend-races).
        _searchActive = false;
        _searchCts?.Cancel();
        UpdateTitle(path);
        AddressBar.SetAddress(path.Scheme == "file" ? FilerPaths.Native(path.Value) : path.Value);
        if (_activeTab is { } tab) TabStrip.SetHeader(tab.StripId, HistoryEntry.LabelFor(path), FilerPaths.Full(path));
        MenuBar.EmptyTrash.IsEnabled = path.Scheme == "trash";   // bevel-j905: only inside the Trash
        FolderTree.SelectPath(path);   // bevel-o6cc child 2: the tree follows navigation
        ApplyFolderViewState(path);   // bevel-ze3o: restore this folder's view+sort before the listing streams
        // Re-landing on the directory already shown (F5, or a controller Refresh) is a
        // differential update — reconcile in place rather than clearing and rebuilding, so the
        // list doesn't flash. A genuine navigation streams a fresh listing.
        if (_loadedPath is { } loaded && loaded == path && ItemView.HasItems)
            await ReloadDifferential(path);
        else
            await LoadDirectory(path);
    }

    // A folder that opened while the window was still hidden: a visit once the user sees it there.
    private VfsPath? _hiddenVisit;

    /// <summary>A folder opened. A window prepared in advance waits hidden at Home, which nobody visited.</summary>
    private void RecordVisit(VfsPath path)
    {
        if (_opened) _ = RecordHistoryAsync(path);
        else _hiddenVisit = path;
    }

    /// <summary>Append the visit to the persisted History log (bevel-o6cc child 5). Same-path repeats
    /// collapse inside <see cref="Core.FilerHistory.Add"/>, so refresh/reload loops do not spam the
    /// log; failures are ignored because history is a nicety, never a reason to break navigation.</summary>
    private async Task RecordHistoryAsync(VfsPath path)
    {
        if (_settings is null) return;
        try
        {
            if (!_settings.Current.FilerRememberHistory) return;
            await _settings.UpdateAsync(s =>
            {
                if (s.FilerRememberHistory)
                    s.FilerHistory = Core.FilerHistory.Add(s.FilerHistory, path, DateTimeOffset.Now);
            });
            _historyBar.Refresh();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"history write failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Rename the folder behind a favorite (bevel-o6cc child 3). Favorites and tabs at or under it
    /// follow it to the new path.</summary>
    private async Task RenameFavoriteAsync(VfsPath path, string newName)
    {
        if (_controller is null) return;
        // Windows refuses to rename a folder while something watches a folder inside it.
        var inside = CurrentPath.IsAtOrUnder(path);
        if (inside) DropWatcher();
        try
        {
            var result = await _controller.RenameAsync(path, newName);
            if (result.Status is not (FileOpStatus.Completed or FileOpStatus.PartiallyCompleted))
            {
                if (inside) _ = LoadDirectory(CurrentPath);   // watches again
                await ShowProblemAsync("Rename", result.ErrorMessage ?? "The folder could not be renamed.");
                return;
            }
            if (_closed) return;
            var moved = VfsPath.Combine(path.Parent, newName);
            foreach (var tab in _tabs)
            {
                tab.Controller.Repoint(path, moved);
                var at = tab.Controller.CurrentDirectory;
                TabStrip.SetHeader(tab.StripId, HistoryEntry.LabelFor(at), FilerPaths.Full(at));
            }
            if (_settings is not null)
                await _settings.UpdateAsync(s => s.FilerFavorites = s.FilerFavorites
                    .Select(f => VfsPath.TryParse(f, out var favorite) ? FilerPaths.Rebase(favorite, path, moved).ToString() : f)
                    .ToArray());
            RefreshFavorites();
            _controller.Refresh();
        }
        catch (OperationCanceledException) { /* the tab was closed */ }
        catch (Exception ex)
        {
            if (inside) _ = LoadDirectory(CurrentPath);
            await ShowProblemAsync("Rename", ex.Message);
        }
    }

    private bool _applyingFolderViewState;

    /// <summary>bevel-ze3o: apply the persisted per-folder view mode + sort for <paramref name="path"/>
    /// before the listing streams, so sorted insert uses the right order from the first batch. Falls back
    /// to DefaultViewMode + Name ascending when the folder has no entry. Runs under
    /// <see cref="_applyingFolderViewState"/> so the SortChanged event it may raise is not saved back.</summary>
    private void ApplyFolderViewState(VfsPath path)
    {
        var entries = _settings?.Current.FilerFolderViews;
        var stored = entries is { Length: > 0 } ? Core.FolderViewStates.Find(entries, path.ToString()) : null;
        _applyingFolderViewState = true;
        try
        {
            var mode = stored is { } s && Enum.TryParse<Components.ViewMode>(s.ViewMode, out var vm)
                ? vm
                : Enum.TryParse<Components.ViewMode>(_settings?.Current.DefaultViewMode ?? "LargeIcons", out var dm) ? dm : Components.ViewMode.LargeIcons;
            ItemView.ViewMode = mode;
            ItemView.SetSort(stored?.SortColumn ?? "Name", stored?.Ascending ?? true);
        }
        finally { _applyingFolderViewState = false; }
    }

    /// <summary>bevel-ze3o: persist the current folder's view mode + sort into FilerFolderViews (MRU-last,
    /// capped). Skipped while a search is showing (the list is search results, not the folder) and while
    /// a stored state is being applied (avoids writing back what was just read).</summary>
    private void SaveFolderViewState()
    {
        if (_applyingFolderViewState || _searchActive) return;
        if (_settings is null || _loadedPath is not { } path) return;
        var sort = ItemView.SortState;
        var state = new Core.FolderViewStates.FolderViewState(ItemView.ViewMode.ToString(), sort.Column, sort.Ascending);
        _ = _settings.UpdateAsync(s => s.FilerFolderViews = Core.FolderViewStates.Upsert(s.FilerFolderViews, path.ToString(), state));
    }

    private void OnNavigationStateChanged() => UpdateNavigationButtons();

    /// <summary>Force a fresh re-list of the current directory — re-runs the hidden-file filter AND rebuilds
    /// every ItemViewModel (so Folder Options' Show-Hidden / Hide-Extensions apply live). Deliberately uses
    /// LoadDirectory, not the differential reconcile, which keeps existing VMs and wouldn't pick up the
    /// extension-hiding change.</summary>
    public void ReloadWithCurrentOptions()
    {
        if (_loadedPath is { } path) _ = LoadDirectory(path);
    }

    /// <summary>Item-list listing batch size: the UI thread yields (Background) before painting each batch of this many rows (bevel-so27).</summary>
    // FM-180 specifies 512-row chunks. Measured on the 100k path (bevel-b8t):
    // 32-row batches take 1.73 s and allocate 1.25 GB for the sorted merge; 512-row batches take
    // 120 ms and 79 MB. Internal so the enumeration tests can size their fixtures to one/two batches.
    internal const int ListBatchSize = 512;

    // A Reset re-realizes the viewport, so coalescing several producer batches into one AddItems is
    // much cheaper than one Reset per 512 rows: measured 5.07 s for 196 flushes vs 0.42 s for 13
    // flushes on a 100k folder (bevel-b8t). The first batch is always flushed immediately (the
    // first-200-rows target), then batches coalesce up to this row count or one 60 Hz frame of
    // accumulated work, whichever comes first.
    private const int UiCoalesceRows = 8192;
    private const int UiFlushBudgetMs = 16;

    /// <summary>Cancels the listing in flight and starts a new one's token. The superseded source is disposed:
    /// it was leaked per navigation (ce-review).</summary>
    private CancellationToken NewEnumerationToken()
    {
        _enumerateCts?.Cancel();
        _enumerateCts?.Dispose();
        _enumerateCts = new CancellationTokenSource();
        return _enumerateCts.Token;
    }

    private EnumerateOptions CurrentEnumerateOptions()
        => new() { IncludeHidden = _settings?.Current.ShowHiddenFiles ?? false };

    /// <summary>The listing failures a load reports in the status bar instead of letting them escape its
    /// async-void caller and crash the process (bevel-y67f): a protected directory, a path (typed into the
    /// address bar, or on an ejected volume) that no longer exists, or an I/O failure mid-enumeration.</summary>
    private static bool IsListingFault(System.Exception ex) =>
        ex is System.UnauthorizedAccessException
           or System.IO.DirectoryNotFoundException
           or System.IO.FileNotFoundException
           or System.IO.IOException
           or System.Security.SecurityException;

    /// <summary>Says why the listing failed — unless the load was superseded: its message would land on
    /// the newer folder.</summary>
    private void ReportListingFault(System.Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        StatusBar.ShowMessage(ex switch
        {
            System.UnauthorizedAccessException => "Access is denied.",
            System.IO.DirectoryNotFoundException or System.IO.FileNotFoundException => "This folder no longer exists.",
            _ => "This folder can't be opened.",
        });
    }

    private async System.Threading.Tasks.Task LoadDirectory(VfsPath path)
    {
        if (_vfsRoot is null || _closed) return;

        _loadedPath = path;
        _folderChanged = false;   // the new listing includes whatever was waiting
        var ct = NewEnumerationToken();

        ItemView.ResetItems();
        StatusBar.UpdateObjectCount(0);
        StatusBar.UpdateTotalSize(0);
        StatusBar.UpdateNamespaceZone(FilerPaths.ZoneFor(path));

        try
        {
            long totalSize = 0;
            int count = 0;
            var listed = true;

            // Directory watcher — CreateWatcher may perform synchronous I/O (Directory.Exists), so it is
            // created off the UI thread (bevel-2vls). It is NOT awaited here: the listing must start in
            // this same dispatcher turn (an await in front of it hands the start to a later job, which
            // the existing so27 tests, and anything blocking the UI thread on a load, rely on not
            // happening), and the watcher attaches on the UI thread once ready — unless a newer
            // navigation has taken over by then (AttachWatcher).
            DropWatcher();
            var vfsRoot = _vfsRoot;
            _ = Task.Run(() =>
            {
                try { return vfsRoot.CreateWatcher(path); } catch { return null; }
            }).ContinueWith(
                t => _uiDispatcher.Post(() => AttachWatcher(t.Result, ct)),
                TaskScheduler.Default);

            // Stream the listing in batches — read on the pool by VfsBatchReader, painted here as each
            // batch arrives (bevel-so27). The loop body runs on the UI thread, but the await does NOT
            // guarantee a dispatcher turn per batch: when the reader is ahead, buffered batches are
            // handed over synchronously and would all be painted inside one job. So yield explicitly
            // at Background priority before painting each batch — input and render run in between.
            try
            {
                var pending = new List<IVfsNode>(UiCoalesceRows);
                var flushClock = System.Diagnostics.Stopwatch.StartNew();
                var firstFlush = true;

                async Task FlushAsync()
                {
                    if (pending.Count == 0) return;
                    // Discard a stale batch: a newer navigation cancelled ct and reset the view while
                    // this one was in flight (or while we yielded) — painting it would put THIS folder's
                    // items into the NEW folder's list (ce-review: adversarial+frontend-races).
                    ct.ThrowIfCancellationRequested();
                    ItemView.AddItems(pending);
                    count += pending.Count;
                    foreach (var node in pending)
                        if (node.Size.HasValue) totalSize += node.Size.Value;
                    if (ItemView.SelectedItems.Count == 0) StatusBar.UpdateObjectCount(count);
                    pending.Clear();
                    firstFlush = false;
                    flushClock.Restart();

                    // Yield to render/input after each flush. The test suite pins that a marker job
                    // posted while one flush paints runs before the next flush.
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                    ct.ThrowIfCancellationRequested();
                }

                await using var batches = VfsBatchReader
                    .ReadBatchesAsync(_vfsRoot, path, CurrentEnumerateOptions(), ListBatchSize, ct)
                    .GetAsyncEnumerator(ct);

                // A single async enumerator must never have two MoveNextAsync calls in flight: hold
                // the pending move across a deadline flush instead of starting another one.
                Task<bool>? next = null;
                while (true)
                {
                    // The budget needs a TIMER, not just a check when the next batch lands: a slow
                    // volume that stalls after a small batch used to leave those rows invisible
                    // indefinitely (ce-review). Race the next batch against the remaining budget.
                    next ??= batches.MoveNextAsync().AsTask();
                    var remainingMs = firstFlush ? 0 : UiFlushBudgetMs - flushClock.ElapsedMilliseconds;
                    if (remainingMs > 0)
                    {
                        var deadline = Task.Delay((int)remainingMs, ct);
                        if (await Task.WhenAny(next, deadline) == deadline && !next.IsCompleted)
                        {
                            await FlushAsync();
                            continue;   // still awaiting the SAME move on the next iteration
                        }
                    }
                    var hasNext = await next;
                    next = null;
                    if (!hasNext) break;

                    pending.AddRange(batches.Current);
                    // First flush is one producer batch (the first-200-rows target). After that,
                    // coalesce: a Reset re-realizes the visible rows, and 196 of them cost 12x one
                    // coalesced flush (bevel-b8t).
                    if (!firstFlush && pending.Count < UiCoalesceRows && flushClock.ElapsedMilliseconds < UiFlushBudgetMs)
                        continue;
                    await FlushAsync();
                }
                await FlushAsync();   // final partial batch
            }
            catch (KeyNotFoundException)
            {
                // An unknown scheme (e.g. typed into the address bar) — say so in the status bar
                // instead of silently emptying the list (bevel-lkib).
                listed = false;
                StatusBar.ShowMessage("This location isn't available.");
            }
            catch (System.Exception ex) when (IsListingFault(ex))
            {
                listed = false;
                ReportListingFault(ex, ct);
            }

            ct.ThrowIfCancellationRequested();
            SetFolderSummary(path, count, totalSize);
            if (listed)
            {
                OnItemSelectionChanged();
                RecordVisit(path);   // bevel-o6cc child 5: only a folder that opened was visited
            }
            else UpdateInfoPane(path, count);   // the status bar keeps the message
            ApplyPendingSelection(path, discardIfStale: true);   // model→view reveal highlight, now that items exist (bevel-nwo)
        }
        catch (OperationCanceledException) { }
    }

    private void DropWatcher()
    {
        _watcherSubscription?.Dispose();
        _directoryWatcher?.Dispose();
        _watcherSubscription = null;
        _directoryWatcher = null;
    }

    /// <summary>Takes ownership of a freshly created watcher on the UI thread. A newer navigation cancels
    /// <paramref name="ct"/> and has already disposed the previous watcher, so a watcher that arrives for
    /// a superseded load is disposed here instead of overwriting the current one.</summary>
    private void AttachWatcher(IDirectoryWatcher? watcher, CancellationToken ct)
    {
        if (watcher is null) return;
        if (ct.IsCancellationRequested) { watcher.Dispose(); return; }
        _directoryWatcher = watcher;
        _watcherSubscription = watcher.Changes.Subscribe(OnDirectoryChanged);
    }

    /// <summary>What the info pane and status bar say about the folder when nothing is selected.</summary>
    void SetFolderSummary(VfsPath path, int count, long totalSize)
    {
        _infoPath = path;
        _infoCount = count;
        _infoTotalSize = totalSize;
    }

    void UpdateInfoPane(VfsPath path, int count)
    {
        InfoPane.Title = HistoryEntry.LabelFor(path);
        Avalonia.Automation.AutomationProperties.SetName(ItemView.ItemsControl, InfoPane.Title);
        InfoPane.Description = path.Scheme switch
        {
            "computer" => "Displays the drives and folders on your computer.",
            _ => "Displays the files and folders in this location.",
        };
        InfoPane.ObjectCount = $"{count} object(s)";
        InfoPane.ClearTasks();
        InfoPane.AddTask("Make a new folder", () => _ = NewFolderAsync());
        InfoPane.AddTask("View folder properties", ShowProperties);
        RefreshInfoPaneLinks();
    }

    /// <summary>bevel-4pgk: the info pane's link section = the two fixed links + one per favorite
    /// (clicking navigates). Rebuilt wholesale so repeated refreshes never duplicate.</summary>
    private void RefreshInfoPaneLinks()
    {
        InfoPane.ClearLinks();
        InfoPane.AddLink("My Documents", () => NavigateTo(FilerPaths.Documents));
        InfoPane.AddLink("My Computer", () => NavigateTo(VfsPath.Root("computer")));
        var favorites = ValidStoredFavorites().Select(VfsPath.Parse).ToArray();
        foreach (var (path, label) in favorites.Zip(FilerPaths.LabelsFor(favorites)))
            InfoPane.AddLink(label, () => NavigateTo(path), FilerPaths.Full(path));
    }

    /// <summary>Mirror the selection into the info pane — a single item shows its type/size/date,
    /// several show a count, none restores the folder summary. Matches Win2000's Web View pane.</summary>
    void OnItemSelectionChanged()
    {
        var sel = ItemView.SelectedItems;
        if (sel.Count == 0)
        {
            if (_infoPath is { } p) UpdateInfoPane(p, _infoCount);
            StatusBar.UpdateObjectCount(_infoCount);
            StatusBar.UpdateTotalSize(_infoTotalSize);
            return;
        }

        var selectedBytes = sel.Sum(s => s.Size ?? 0);
        StatusBar.UpdateSelection(sel.Count, selectedBytes);

        if (sel.Count == 1)
        {
            var vm = sel[0];
            InfoPane.Title = vm.DisplayName;
            var lines = new List<string> { vm is { IsFolder: true, IsPackage: false } ? "File Folder" : vm.TypeDescription };
            if (!vm.IsFolder && vm.Size is not null) lines.Add($"Size: {vm.SizeDisplay}");
            if (!string.IsNullOrEmpty(vm.ModifiedDisplay)) lines.Add($"Modified: {vm.ModifiedDisplay}");
            InfoPane.Description = string.Join("\n", lines);
            InfoPane.ClearTasks();
            InfoPane.AddTask("Rename this item", ItemView.BeginRenameSelected);
            InfoPane.AddTask("Delete this item", () => _ = DeleteSelectionAsync(toTrash: true));
            InfoPane.AddTask("View item properties", ShowProperties);
            return;
        }
        InfoPane.Title = $"{sel.Count} items";
        InfoPane.Description = "Multiple items selected";
        InfoPane.ClearTasks();
        InfoPane.AddTask("Delete selected items", () => _ = DeleteSelectionAsync(toTrash: true));
        InfoPane.AddTask("View item properties", ShowProperties);
    }

    /// <summary>View &gt; Filer Bar is a radio submenu (bevel-o6cc child 1): one checked entry per
    /// bar, including None (the info pane). The items are rebuilt once at startup and their checks
    /// follow <see cref="ShowBar"/>.</summary>
    private void BuildFilerBarMenu()
    {
        var menu = MenuBar.FilerBarMenu;
        menu.Items.Clear();
        foreach (var (label, kind) in new[]
        {
            ("N_one", FilerBarKind.None),
            ("_Folders", FilerBarKind.Folders),
            ("_Search", FilerBarKind.Search),
            ("_History", FilerBarKind.History),
            ("Fa_vorites", FilerBarKind.Favorites),
        })
        {
            var item = new MenuItem { Header = label, ToggleType = MenuItemToggleType.Radio };
            var captured = kind;
            item.Click += (_, _) => SetBar(captured, persist: true);
            _barMenuItems[kind] = item;
            menu.Items.Add(item);
        }
    }

    private void SetView(ViewMode mode)
    {
        ItemView.ViewMode = mode;
        SaveFolderViewState();   // bevel-ze3o: persist the view mode for the current folder
    }

    /// <summary>Set the list view mode (used by tests and the render harness).</summary>
    public void SetViewMode(ViewMode mode) => SetView(mode);

    private void MarkCurrentView()
    {
        var mode = ItemView.ViewMode;
        foreach (var (item, itsMode) in new[]
        {
            (MenuBar.ViewLargeIcons, ViewMode.LargeIcons), (Toolbar.ViewLargeIcons, ViewMode.LargeIcons),
            (MenuBar.ViewSmallIcons, ViewMode.SmallIcons), (Toolbar.ViewSmallIcons, ViewMode.SmallIcons),
            (MenuBar.ViewList, ViewMode.List), (Toolbar.ViewList, ViewMode.List),
            (MenuBar.ViewDetails, ViewMode.Details), (Toolbar.ViewDetails, ViewMode.Details),
            (MenuBar.ViewThumbnails, ViewMode.Thumbnails), (Toolbar.ViewThumbnails, ViewMode.Thumbnails),
        })
            item.IsChecked = itsMode == mode;
    }

    private void UpdateNavigationButtons()
    {
        Toolbar.BackButton.IsEnabled = _controller?.CanGoBack ?? false;
        Toolbar.ForwardButton.IsEnabled = _controller?.CanGoForward ?? false;
    }

    private void UpdateTitle(VfsPath path)
    {
        Title = $"Filer - {FilerPaths.Full(path)}";
    }

    // ── Mutating commands (bevel-o2t) ──────────────────────────────────

    void SyncSelection() => _controller?.SetSelection(ItemView.SelectedItems.Select(i => i.Path).ToArray());

    void CopySelection() => _ = ToClipboardAsync(c => c.CopySelectionToClipboard());
    void CutSelection() => _ = ToClipboardAsync(c => c.CutSelectionToClipboard());

    async System.Threading.Tasks.Task ToClipboardAsync(Func<FileManagerController, System.Threading.Tasks.Task> put)
    {
        if (_controller is null) return;
        SyncSelection();
        try { await put(_controller); }
        catch (Exception) { StatusBar.ShowMessage("The clipboard is in use by another program. Try again."); }
    }

    private SystemFileClipboard? _fileClipboard;

    /// <summary>One view of the system clipboard for all tabs. Null on a platform without a clipboard.</summary>
    private SystemFileClipboard? FileClipboard =>
        _fileClipboard ??= Clipboard is { } clipboard ? new SystemFileClipboard(clipboard, StorageProvider) : null;

    private bool _opened;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _opened = true;
        if (_hiddenVisit is { } visit && visit == CurrentPath) _ = RecordHistoryAsync(visit);
        _hiddenVisit = null;
        Activated += (_, _) => _ = FileClipboard?.RefreshAsync();
        _ = FileClipboard?.RefreshAsync();
    }

    async System.Threading.Tasks.Task DeleteSelectionAsync(bool toTrash)
    {
        if (_controller is null) return;
        SyncSelection();
        var paths = _controller.Selection;
        if (paths.Count == 0) return;
        // Deleting inside the Trash is permanent whichever key was used.
        if (!toTrash || CurrentPath.Scheme == "trash")
        {
            var what = paths.Count == 1 ? $"'{paths[0].FileName}'" : $"these {paths.Count} items";
            if (!await new Bevel.UI.ConfirmDialog("Confirm Delete",
                    $"Are you sure you want to permanently delete {what}?\n\nThis cannot be undone.",
                    confirmLabel: "Delete", destructive: true).ConfirmAsync(this))
                return;
        }
        await RunOpAsync(() => _controller.DeleteAsync(paths, toTrash));
    }

    /// <summary>Completes when no replace prompt is open. The progress dialog waits for it, because it
    /// would otherwise open on top of the question.</summary>
    private System.Threading.Tasks.Task _replacePrompt = System.Threading.Tasks.Task.CompletedTask;

    /// <summary>Shows "Confirm File Replace" over this window. Called by the engine from pool threads.</summary>
    public System.Threading.Tasks.Task<ConflictResolution> AskToReplaceAsync(FileConflict conflict, CancellationToken ct)
        => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_closed || !IsVisible) return ConflictResolution.Cancel;
            var dialog = new Components.ReplaceDialog(conflict);
            using var _ = ct.Register(() => Dispatcher.UIThread.Post(dialog.Close));
            var owner = OwnedWindows.OfType<ProgressDialog>().FirstOrDefault(d => d.IsVisible) ?? (Window)this;
            var closed = dialog.ShowDialog(owner);
            _replacePrompt = closed;
            await closed;
            ct.ThrowIfCancellationRequested();
            return dialog.Choice;
        });

    async System.Threading.Tasks.Task PasteAsync()
    {
        if (_controller is null) return;
        await RunOpAsync(() => _controller.PasteAsync());
    }

    async System.Threading.Tasks.Task PasteShortcutAsync()
    {
        if (_controller is { } controller && await controller.Clipboard.GetAsync() is { } clip)
            await CreateShortcutsAsync(clip.Paths);
    }

    /// <summary>Creates shortcuts to <paramref name="targets"/> in the current folder.</summary>
    async System.Threading.Tasks.Task CreateShortcutsAsync(IReadOnlyList<VfsPath> targets)
    {
        if (_controller is null || _fileOpener is null || CurrentPath.Scheme != "file") return;
        var local = targets.Select(LocalPathOf).OfType<string>().Select(FilerPaths.Native).ToArray();
        if (local.Length == 0) return;
        try { await ShortcutCreator.CreateAsync(_fileOpener, local, LocalPathOf(CurrentPath)!); }
        catch (Exception ex) { await ShowProblemAsync("Create Shortcut", ex.Message); }
        finally { _controller?.Refresh(); }
    }

    async System.Threading.Tasks.Task NewFolderAsync()
    {
        if (_controller is null) return;
        await RunNewItemAsync(() => _controller.NewFolderAsync());
    }

    async System.Threading.Tasks.Task NewFileAsync()
    {
        if (_controller is null) return;
        await RunNewItemAsync(() => _controller.NewFileAsync());
    }

    async System.Threading.Tasks.Task RunNewItemAsync(Func<System.Threading.Tasks.Task<VfsPath?>> create)
    {
        try
        {
            if (await create() is null)
                await ShowProblemAsync("Operation Failed", "You can't create new items in this location.");
        }
        catch (Exception ex) { await ShowProblemAsync("Operation Failed", ex.Message); }
        finally { _controller?.Refresh(); }
    }

    // File > Move To / Copy To Folder: pick a destination via the Browse-For-Folder dialog,
    // then run the op on the current selection through the same seam as drag-drop.
    async System.Threading.Tasks.Task MoveToFolderAsync() => await MoveOrCopyToFolderAsync(isCopy: false);
    async System.Threading.Tasks.Task CopyToFolderAsync() => await MoveOrCopyToFolderAsync(isCopy: true);

    /// <summary>bevel-j905: Empty Trash — count first so the confirm text can name N and an empty Trash
    /// no-ops with a status message, then confirm DESTRUCTIVELY (Cancel is the default button) and run the
    /// permanent delete through the normal progress/cancel pipeline.</summary>
    private async System.Threading.Tasks.Task EmptyTrashAsync()
    {
        if (_controller is null || _vfsRoot is null) return;
        var count = (await _controller.TrashItemsAsync()).Count;
        if (count == 0)
        {
            StatusBar.ShowMessage($"The {TrashProvider.DisplayName} is already empty.");
            return;
        }
        var empty = $"Empty {TrashProvider.DisplayName}";
        var ok = await new Bevel.UI.ConfirmDialog(empty,
            $"Permanently delete all {count} item(s) in the {TrashProvider.DisplayName}?\n\nThis cannot be undone.",
            confirmLabel: empty, destructive: true).ConfirmAsync(this);
        if (!ok) return;
        await RunOpAsync(() => _controller.EmptyTrashAsync());
    }

    /// <summary>bevel-j905: Restore — put the selection back where it was deleted from. Where nobody
    /// recorded that (macOS), pick a destination folder. A same-volume restore is a native rename via
    /// TrashProvider.CanFastMoveWithin.</summary>
    private async System.Threading.Tasks.Task RestoreSelectionAsync()
    {
        if (_controller is null || _vfsRoot is null) return;
        SyncSelection();
        if (_controller.Selection.Count == 0) return;

        foreach (var from in await _controller.OriginalFoldersAsync(_controller.Selection))
        {
            var destination = from.Key
                ?? await FolderPickerDialog.ForDestination(_vfsRoot, VfsPath.Home, "Restore Items").PickAsync(this);
            if (destination is { } folder)
                await RunOpAsync(() => _controller.MoveAsync(from.ToArray(), folder));
        }
    }

    async System.Threading.Tasks.Task MoveOrCopyToFolderAsync(bool isCopy)
    {
        if (_controller is null || _vfsRoot is null) return;
        SyncSelection();
        if (_controller.Selection.Count == 0) return;

        var dialog = FolderPickerDialog.ForDestination(_vfsRoot, _controller.CurrentDirectory, isCopy ? "Copy Items" : "Move Items");
        if (await dialog.PickAsync(this) is not { } destination) return;

        var paths = _controller.Selection;
        await RunOpAsync(() => isCopy ? _controller.CopyAsync(paths, destination) : _controller.MoveAsync(paths, destination));
    }

    void OnDropRequested(object? sender, DropEventArgs e)
    {
        if (_controller is null) return;
        var dest = e.TargetFolder ?? _controller.CurrentDirectory;
        var paths = DropSources(e.Paths, dest);
        if (paths.Count == 0) return;
        _ = RunOpAsync(() => e.Operation == DropOperation.Move
            ? _controller.MoveAsync(paths, dest)
            : _controller.CopyAsync(paths, dest));
    }

    /// <summary>The dropped paths a file operation into <paramref name="dest"/> should act on. Leaves
    /// out the destination itself (a folder dragged onto its own row) and anything already directly
    /// inside it (a drag released where it started): moving or copying an item onto itself is a
    /// name conflict with itself, never something the user asked for.</summary>
    internal static List<VfsPath> DropSources(IReadOnlyList<VfsPath> paths, VfsPath dest)
        => paths.Where(p => !SameLocation(p, dest) && !SameLocation(p.Parent, dest)).ToList();

    private static bool SameLocation(VfsPath a, VfsPath b)
        => string.Equals(a.Scheme, b.Scheme, StringComparison.Ordinal)
           && (string.Equals(a.Value, b.Value, StringComparison.Ordinal) || (a.IsRoot && b.IsRoot));

    async void OnRenameCommitted(object? sender, RenameCommittedEventArgs e)
    {
        if (_controller is null) return;
        await RunOpAsync(() => _controller.RenameAsync(e.Path, e.NewName));
    }

    async void ShowProperties()
    {
        if (_vfsRoot is null || _controller is null) return;

        IReadOnlyList<IVfsNode> items;
        var selected = ItemView.SelectedItems;
        if (selected.Count > 0)
        {
            items = selected.Select(s => s.Node).ToArray();
        }
        else
        {
            // Nothing selected — mirror Filer and show the current folder's Properties.
            try { items = new[] { await _vfsRoot.ResolveAsync(_controller.CurrentDirectory, CancellationToken.None) }; }
            catch { return; }   // current directory raced away / couldn't resolve — nothing to show
        }

        var dialog = new Components.PropertiesDialog(_vfsRoot, items);
        await dialog.ShowAsync(this);
        if (dialog.CommittedChange) _controller?.Refresh();   // a rename/attribute edit committed — reload the listing (bevel-iuh)
    }

    // ── Context menus (FM-080/081) ─────────────────────────────────────

    void OnItemContextRequested(object? sender, FileContextRequestedEventArgs e)
    {
        SyncSelection();
        if (e.Item is not null)
            _itemMenu.Show(e.Item.Node, ItemView, e.Position, e.AtPointer);
        else
            _folderMenu.Show(ItemView, e.Position, e.AtPointer);
    }

    /// <summary>The single action set both context menus invoke — every entry routes through
    /// the controller, exactly like the toolbar/menu/keyboard paths.</summary>
    ContextMenuActions BuildContextActions() => new()
    {
        Open = () => { if (ItemView.SelectedItem is { } i) OnItemActivated(this, new ItemActivatedEventArgs(i)); },
        ShowPackageContents = () => { if (ItemView.SelectedItem is { } i) NavigateTo(ToNavigablePath(i.Path)); },
        GetOpenWithHandlers = GetOpenWithHandlersAsync,
        OpenWithApp = handler =>
        {
            if (LocalPathOfSelected() is { } local && _fileOpener is not null)
                _ = OpenWithAsync(local, handler.AppPath);
        },
        FileBrowserName = _fileOpener?.FileBrowserName ?? "File Browser",
        RevealInFileBrowser = () =>
        {
            if (LocalPathOfSelected() is { } local && _fileOpener is not null)
                _ = RevealAsync(local);
        },
        OpenLocationInFileBrowser = () =>
        {
            if (LocalPathOf(CurrentPath) is { } local && _fileOpener is not null)
                _ = _fileOpener.OpenPathAsync(local);
        },
        Cut = CutSelection,
        Copy = CopySelection,
        Paste = () => _ = PasteAsync(),
        PasteShortcut = () => _ = PasteShortcutAsync(),
        CreateShortcut = () => _ = CreateShortcutsAsync(ItemView.SelectedItems.Select(i => i.Path).ToArray()),
        Delete = () => _ = DeleteSelectionAsync(toTrash: true),
        Rename = () => ItemView.BeginRenameSelected(),
        EmptyTrash = () => _ = EmptyTrashAsync(),          // bevel-j905
        Restore = () => _ = RestoreSelectionAsync(),       // bevel-j905
        InTrash = () => CurrentPath.Scheme == "trash",     // bevel-j905
        Properties = ShowProperties,
        Undo = () => _ = UndoFromUiAsync(),
        Refresh = () => _controller?.Refresh(),
        CanPaste = () => _controller?.HasClipboard ?? false,
        CanUndo = () => _controller?.CanUndo ?? false,
        ViewChanged = key => SetView(ViewFromKey(key)),
        CurrentView = () => ViewToKey(ItemView.ViewMode),
        ArrangeIcons = key =>
        {
            if (key != SortKey(ItemView.SortState.Column)) ItemView.SortBy(key);
        },
        SortDirection = ascending => ItemView.SetSort(ItemView.SortState.Column, ascending),
        CurrentSort = () => (SortKey(ItemView.SortState.Column), ItemView.SortState.Ascending),
        NewItem = kind =>
        {
            if (kind == "folder") _ = NewFolderAsync();
            else if (kind == "text-document") _ = NewFileAsync();
        },
    };

    static ViewMode ViewFromKey(string key) => key switch
    {
        "small-icons" => ViewMode.SmallIcons,
        "list" => ViewMode.List,
        "details" => ViewMode.Details,
        "thumbnails" => ViewMode.Thumbnails,
        _ => ViewMode.LargeIcons,
    };

    static string ViewToKey(ViewMode mode) => mode switch
    {
        ViewMode.SmallIcons => "small-icons",
        ViewMode.List => "list",
        ViewMode.Details => "details",
        ViewMode.Thumbnails => "thumbnails",
        _ => "large-icons",
    };

    static string SortKey(string column) => column == "Modified" ? "date" : column.ToLowerInvariant();

    // ── Progress dialog routing (FM-132) ───────────────────────────────

    /// <summary>
    /// How long an operation may run before the ProgressDialog appears. Internal so tests can
    /// push it out of the way and exercise the cancel wiring without a modal (bevel-c8g).
    /// </summary>
    internal int ProgressDialogDelayMs { get; set; } = 400;

    /// <summary>
    /// Controller operation runner: presents an already-running operation, showing a
    /// ProgressDialog for Copy/Move/Delete when they take longer than a beat so single-file ops
    /// don't flash a modal. The dialog's Cancel button goes through <paramref name="op"/>'s
    /// handle and stops only this operation (bevel-c8g); closing the op's tab or the window
    /// disposes that tab's controller instead, which cancels every operation of its service
    /// (bevel-70g).
    /// </summary>
    async System.Threading.Tasks.Task<FileOpResult> RunWithProgressAsync(
        FileManagerController controller, FileOpRequest request, IFileOpHandle op)
    {
        ProgressDialog? dialog = null;
        // Hold the originating tab's controller even if focus moves during the delay.
        try
        {
            OperationStarted?.Invoke(request, op, controller.Progress, () =>
            {
                if (dialog is { IsVisible: true }) dialog.Activate();
                else if (IsVisible) Activate();
            });
        }
        catch (Exception) { /* publishing an indicator cannot interrupt a file operation */ }

        if (request is not (CopyRequest or MoveRequest or DeleteRequest))
            return await op.Completion;

        if (await System.Threading.Tasks.Task.WhenAny(
                op.Completion, System.Threading.Tasks.Task.Delay(ProgressDialogDelayMs)) == op.Completion)
            return await op.Completion; // finished fast — no dialog
        while (!_replacePrompt.IsCompleted) await _replacePrompt;
        if (op.Completion.IsCompleted) return await op.Completion;

        var (from, to) = DescribeOp(request);
        if (!IsVisible) return await op.Completion;
        dialog = new ProgressDialog(request, from, to);
        return await dialog.AdoptAsync(controller.Progress, op, this);
    }

    public event Action<FileOpRequest, IFileOpHandle, IObservable<FileOpProgress>, Action>? OperationStarted;

    static (string From, string To) DescribeOp(FileOpRequest request) => request switch
    {
        CopyRequest c => (DescribeSources(c.Sources), c.Destination.FileName),
        MoveRequest m => (DescribeSources(m.Sources), m.Destination.FileName),
        DeleteRequest d => (DescribeSources(d.Paths), d.ToTrash ? TrashProvider.DisplayName : "(permanently removed)"),
        _ => ("", ""),
    };

    static string DescribeSources(IReadOnlyList<VfsPath> paths)
        => paths.Count == 1 ? paths[0].FileName : $"{paths.Count} items";

    /// <summary>Run a mutation, surface any partial-failure message, and reload the view.</summary>
    async System.Threading.Tasks.Task RunOpAsync(Func<System.Threading.Tasks.Task<FileOpResult?>> op)
    {
        try
        {
            if (await op() is { ErrorMessage: { Length: > 0 } message })
                await ShowProblemAsync("Operation Incomplete", message);
        }
        catch (OperationCanceledException) { /* the user cancelled; nothing to report */ }
        catch (Exception ex) { await ShowProblemAsync("Operation Failed", ex.Message); }
        finally { _controller?.Refresh(); }
    }

    /// <summary>Tells the user about a problem. A window that is gone has nobody to tell, and can't own a dialog.</summary>
    System.Threading.Tasks.Task ShowProblemAsync(string title, string message)
        => IsVisible
            ? new Components.MessageDialog(title, message).ShowDialog(this)
            : System.Threading.Tasks.Task.CompletedTask;

    // ── Keyboard shortcuts (FM-070) ────────────────────────────────────

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var mods = e.KeyModifiers;
        bool ctrl = CommandKey.IsDown(mods);
        bool alt = mods.HasFlag(KeyModifiers.Alt);
        bool shift = mods.HasFlag(KeyModifiers.Shift);

        switch (e.Key)
        {
            case Key.F5:
                _controller?.Refresh();
                e.Handled = true;
                break;

            case Key.F3:
                ToggleSearchPane();
                e.Handled = true;
                break;

            case Key.F when ctrl && !shift && !alt:
                ToggleSearchPane();
                e.Handled = true;
                break;

            case Key.D when ctrl && !shift && !alt:   // bevel-4pgk: Add to Favorites
                AddCurrentToFavorites();
                e.Handled = true;
                break;

            case Key.F4:
                if (alt)
                    Close();
                else
                    AddressBar.BeginEdit();
                e.Handled = true;
                break;

            case Key.L when ctrl && !shift && !alt:
                AddressBar.BeginEdit();
                e.Handled = true;
                break;

            case Key.F6:
                CycleFocus(reverse: shift);
                e.Handled = true;
                break;

            case Key.Tab when !ctrl:
                // Only hijack Tab for the pane cycle when focus is ALREADY inside the trio; otherwise
                // let it traverse normally so the Toolbar/MenuBar/TabStrip/Search pane stay reachable
                // by keyboard, and honor Shift for reverse (ce-review: accessibility — the old
                // unconditional intercept locked the rest of the window out and made Shift+Tab jump
                // forward too).
                if (FocusInPaneCycle())
                {
                    CycleFocus(reverse: shift);
                    e.Handled = true;
                }
                break;

            case Key.Back when OperatingSystem.IsMacOS() && mods == KeyModifiers.Meta:   // Finder's Move to Trash
                _ = DeleteSelectionAsync(toTrash: true);
                e.Handled = true;
                break;

            case >= Key.D1 and <= Key.D5 when ctrl && shift && !alt:
                SetView((e.Key - Key.D1) switch
                {
                    0 => ViewMode.LargeIcons,
                    1 => ViewMode.SmallIcons,
                    2 => ViewMode.List,
                    3 => ViewMode.Details,
                    _ => ViewMode.Thumbnails,
                });
                e.Handled = true;
                break;

            case Key.Up or Key.Left or Key.Right when alt && !ctrl:
                GoByKey(e);
                break;

            case Key.Back when !ctrl:
                _controller?.GoUp();
                e.Handled = true;
                break;

            case Key.Enter when alt && !ctrl:
                ShowProperties();
                e.Handled = true;
                break;

            case Key.W when mods.HasFlag(KeyModifiers.Meta) && (shift || _tabs.Count <= 1):
                Close();
                e.Handled = true;
                break;

            case Key.C when ctrl && !shift && !alt:
                CopySelection();
                e.Handled = true;
                break;

            case Key.X when ctrl && !shift && !alt:
                CutSelection();
                e.Handled = true;
                break;

            case Key.V when ctrl && !shift && !alt:
                _ = PasteAsync();
                e.Handled = true;
                break;

            case Key.Delete when shift:
                _ = DeleteSelectionAsync(toTrash: false); // permanent delete
                e.Handled = true;
                break;

            case Key.Delete when !shift:
                _ = DeleteSelectionAsync(toTrash: true); // delete to trash
                e.Handled = true;
                break;

            case Key.N when ctrl && shift && !alt:
                _ = NewFolderAsync();
                e.Handled = true;
                break;

            case Key.N when ctrl && !shift && !alt:
                NewWindow();
                e.Handled = true;
                break;

            case Key.T when ctrl && !shift && !alt:
                NewTab();
                e.Handled = true;
                break;

            case Key.W when ctrl && !shift && !alt:
                CloseActiveTab();
                e.Handled = true;
                break;

            // AltGr arrives as Ctrl+Alt, so without the !alt a Polish "ż" would undo something.
            case Key.Z when ctrl && !shift && !alt:
                _ = UndoFromUiAsync();
                e.Handled = true;
                break;
        }
    }

    /// <summary>True when keyboard focus is within one of the three cycle panes — the gate for
    /// hijacking Tab (F6 always cycles regardless).</summary>
    private bool FocusInPaneCycle() =>
        FolderTree.TreeView.IsKeyboardFocusWithin || ItemView.IsKeyboardFocusWithin || AddressBar.IsKeyboardFocusWithin;

    private void CycleFocus(bool reverse = false)
    {
        // F6/Tab: cycle left pane → ItemView → AddressBar (reverse for Shift), passing over a hidden pane.
        var left = FilerPane.IsVisible ? (Control)FilerPane : InfoPane;
        var at = ItemView.IsKeyboardFocusWithin ? 1 : AddressBar.IsKeyboardFocusWithin ? 2
            : left.IsKeyboardFocusWithin ? 0 : reverse ? 1 : -1;
        for (var tries = 0; tries < 3; tries++)
        {
            at = (at + (reverse ? 2 : 1)) % 3;
            var focused = at switch
            {
                0 => left.IsVisible && FocusLeftPane(left),
                1 => ItemView.Focus(),
                _ => AddressBar.FocusAddress(),
            };
            if (focused) return;
        }
    }

    private bool FocusLeftPane(Control pane) => _bar == FilerBarKind.Folders
        ? FolderTree.TreeView.Focus(NavigationMethod.Tab)
        : pane.GetVisualDescendants().OfType<InputElement>()
            .FirstOrDefault(c => c is { Focusable: true, IsEffectivelyVisible: true, IsEffectivelyEnabled: true }
                and not ScrollViewer && c.Name != "CloseButton")
            ?.Focus(NavigationMethod.Tab) == true;

    // Watcher state, touched on the UI thread only.
    private bool _folderChanged;
    private bool _reloading;
    private long _lastChange;

    private void OnDirectoryChanged(FsChangeBatch batch) => _uiDispatcher.Post(() =>
    {
        if (_closed) return;
        _folderChanged = true;
        _lastChange = Environment.TickCount64;
        if (!_reloading) _ = DebouncedReloadAsync(CancellationToken.None);
    });

    /// <summary>Reloads once changes pause for a moment, so a git checkout or bulk copy is one reload and not one
    /// per file (review #7). A folder that stays busy is reloaded every <see cref="MaxReloadWaitMs"/>. Changes
    /// that arrive during a reload get another one after it.</summary>
    private async System.Threading.Tasks.Task DebouncedReloadAsync(CancellationToken ct)
    {
        _reloading = _folderChanged = true;
        try
        {
            do
            {
                var due = Environment.TickCount64 + MaxReloadWaitMs;
                long wait = ReloadQuietMs;
                while (wait > 0)
                {
                    await System.Threading.Tasks.Task.Delay((int)wait, ct);
                    var now = Environment.TickCount64;
                    wait = Math.Min(_lastChange + ReloadQuietMs, due) - now;
                }
                if (!_folderChanged) return;   // the user went to another folder, which was read just now
                _folderChanged = false;
                // While search results own the list a folder reconcile would paint the full listing over them.
                // Leaving the results loads the folder anyway.
                if (_closed || _searchActive) return;
                // Watcher-driven reloads are always of the current directory, so reconcile in place — a
                // spurious event or an unrelated mtime touch leaves the path set unchanged and the list
                // does not flicker.
                await ReloadDifferential(CurrentPath);
            }
            while (_folderChanged && !_closed);
        }
        catch (OperationCanceledException) { }
        finally { _reloading = false; }
    }

    private const int ReloadQuietMs = 250;
    internal const int MaxReloadWaitMs = 1500;

    /// <summary>
    /// Re-enumerate <paramref name="path"/> and reconcile the result into the existing list (keyed
    /// by path) instead of clearing and rebuilding. Reuses the active watcher. Buffers the full
    /// listing first because a diff needs the complete new set; the directory is already loaded, so
    /// this is bounded work. Falls back to a fresh streaming load if nothing is displayed yet.
    /// </summary>
    private async System.Threading.Tasks.Task ReloadDifferential(VfsPath path)
    {
        if (_vfsRoot is null) return;
        if (!ItemView.HasItems) { await LoadDirectory(path); return; }

        var ct = NewEnumerationToken();

        // A diff needs the complete new set, so buffer every batch; the read itself runs on the pool
        // (bevel-so27) and only the cheap append resumes here.
        var nodes = new List<IVfsNode>();
        long totalSize = 0;
        try
        {
            await foreach (var batch in VfsBatchReader.ReadBatchesAsync(_vfsRoot, path, CurrentEnumerateOptions(), ListBatchSize, ct))
            {
                foreach (var node in batch)
                {
                    nodes.Add(node);
                    if (node.Size.HasValue) totalSize += node.Size.Value;
                }
            }
        }
        catch (OperationCanceledException) { return; }
        catch (KeyNotFoundException)
        {
            // Unknown scheme — surface it instead of a silent empty list (bevel-lkib).
            StatusBar.ShowMessage("This location isn't available.");
            return;
        }
        catch (System.Exception ex) when (IsListingFault(ex))
        {
            // Same guard as LoadDirectory (bevel-y67f): a watcher reload / F5 after the folder's volume is
            // ejected would otherwise escape this async void and crash the process (ce-review: reliability).
            if (ct.IsCancellationRequested) return;
            if (ex is not System.UnauthorizedAccessException)
            {
                // The folder is gone, so its files are too. An empty list also makes the next refresh a full
                // load, which starts a new watcher.
                ItemView.ReconcileItems([]);
                UpdateInfoPane(path, 0);
            }
            ReportListingFault(ex, ct);
            return;
        }

        // A newer load/reload superseded this one while its listing was in flight.
        if (ct.IsCancellationRequested) return;

        _loadedPath = path;
        ItemView.ReconcileItems(nodes);
        SetFolderSummary(path, nodes.Count, totalSize);
        OnItemSelectionChanged();   // a selected item keeps its details
        // An F5 or watcher refresh can supersede a LoadDirectory still streaming this folder, which
        // then exits before its tail applies the reveal (bevel-nwo) — so the reload applies it. Not
        // discardIfStale: a refresh of the folder on screen says nothing about whether a pending
        // navigation to the reveal target is still coming; only a fresh listing does.
        ApplyPendingSelection(path);
    }

    /// <summary>
    /// Reverses the most recent operation through the controller (the ONLY correct way to
    /// undo — the previous code popped the stack without reverting anything, review #1),
    /// then refreshes the view so the change is visible.
    /// </summary>
    private async System.Threading.Tasks.Task UndoFromUiAsync()
    {
        if (_controller is null || !_controller.CanUndo)
            return;

        await RunOpAsync(() => _controller.UndoAsync());
    }
}
