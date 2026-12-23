using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core.Vfs;
using Bevel.Pal.Abstractions;
using Bevel.UI;

namespace Bevel.Taskbar;

/// <summary>
/// Win2000-style Start menu (bevel-m2.11): a navy sidebar banner beside a single-column
/// cascading menu, popped up above the Start button. The item column is a vertical
/// <see cref="Menu"/> rendered with the default MenuItem theme, so selection highlight,
/// icon column, cascade arrows, and etched separators all come from the classic theme
/// (see StartMenu.axaml).
///
/// The Programs cascade binds <see cref="StartMenuViewModel.Programs"/> — the off-thread,
/// reconciled collection owned by <see cref="ShellModel"/>; each item shapes itself and lazily
/// loads its icon on container realization (i.e. when the cascade opens), so opening the menu
/// never blocks the UI thread.
/// </summary>
public partial class StartMenu : UserControl
{
    private readonly StartMenuViewModel? _programsVm;
    private readonly Action _quit;
    private readonly Action _restart;
    private readonly Func<Task<(bool Available, string? Version, bool Ready)>>? _queryUpdate;
    private readonly Action? _applyUpdate;
    private readonly Action<string?>? _updateBadgeChanged;
    private bool _refreshingUpdate;
    private string? _updateVersion;
    private readonly double _normalPlacesWidth;
    private readonly Action _openSettings;
    private readonly Action<VfsPath> _openFolder;
    private readonly Action _openSearch;
    private readonly Action _toggleDesktop;
    private readonly Func<bool?>? _desktopRunning;
    /// <summary>bevel-4vce: OS session actions (LogOut/Restart/Shutdown/Lock) from IShellSession.
    /// Null in tests/all-in-one without a PAL → the OS-level entries are disabled, never dead.</summary>
    private readonly Func<LogoutKind, Task>? _session;
    /// <summary>bevel-pr4l: the whole type-to-search feature (query state, popup key/text wiring, search
    /// session, strip/results swap) lives in <see cref="StartMenuSearchInput"/> + <see cref="StartSearchStrip"/>;
    /// this host wires them and forwards the public surface below.</summary>
    private readonly StartMenuSearchInput _searchInput;

    public StartMenu() : this(quit: null) { }

    // The Programs cascade is fed by the bound StartMenuViewModel (ShellModel owns the off-thread
    // enumeration + icon loading), not enumerated in-place by the menu.
    public StartMenu(
        Action? quit = null,
        Action? restart = null,
        StartMenuViewModel? programs = null,
        Action? openSettings = null,
        Action<VfsPath>? openFolder = null,
        Action? openSearch = null,
        Action? toggleDesktop = null,
        Func<bool?>? desktopRunning = null,
        Func<LogoutKind, Task>? session = null,
        // bevel-vtc6: the Tabs search section's plumbing — running apps' bundle ids, the one TabPrefetch
        // warm delegate, and the tab provider itself. Null (tests/all-in-one) = no Tabs section.
        Func<IReadOnlyList<string>>? runningTabBundleIds = null,
        Func<string, Task<IReadOnlyList<TaskButtonMenu.TabMenuRow>>?>? warmTabs = null,
        ITabProvider? tabProvider = null,
        // bevel-ij3n: pull the core's update-availability answer when the menu opens.
        Func<Task<(bool Available, string? Version, bool Ready)>>? queryUpdate = null,
        // bevel-ym0: apply the downloaded package and restart the shell.
        Action? applyUpdate = null,
        Action<string?>? updateBadgeChanged = null)
    {
        InitializeComponent();
        _programsVm = programs;
        // bevel-pr4l: the search feature is extracted; the host hands over the controls it swaps between
        // (both layouts' strips + results views, the item column / pinned column, the Programs item) plus
        // its back-channel as delegates, so the extracted class holds no reference to this host.
        _searchInput = new StartMenuSearchInput(
            programs,
            new StartMenuSearchBody
            {
                LunaLayout = Blue2001Layout,
                Items = ItemsMenu,
                PinnedScroll = Blue2001PinnedScroll,
                Pinned = Blue2001Pinned,
                ProgramsItem = ProgramsItem,
                ClassicResults = ClassicResultsView,
                LunaResults = Blue2001ResultsView,
                ClassicStrip = ClassicSearchStrip,
                LunaStrip = Blue2001SearchStrip,
            },
            isOpen: () => MenuPopup.IsOpen,
            close: Close,
            lunaWired: () => _lunaWired,
            restoreProgramsPlaceholder: UpdateProgramsPlaceholder,
            runningTabBundleIds: runningTabBundleIds,
            warmTabs: warmTabs,
            tabProvider: tabProvider,
            refocusMenu: () => FocusFirstItem(NavigationMethod.Tab));
        _quit = quit ?? RequestQuit;
        _restart = restart ?? (() => { });
        _queryUpdate = queryUpdate;
        _applyUpdate = applyUpdate;
        _updateBadgeChanged = updateBadgeChanged;
        _normalPlacesWidth = Blue2001Columns.ColumnDefinitions[1].Width.Value;
        Blue2001Layout.Loaded += (_, _) => SizeUpdateColumn();
        _openSettings = openSettings ?? (() => { });
        _openFolder = openFolder ?? (_ => { });
        _openSearch = openSearch ?? (() => { });
        _toggleDesktop = toggleDesktop ?? (() => { });
        _desktopRunning = desktopRunning;
        _session = session;
        // bevel-4vce: Log Off needs an OS session behind it; without one the entry is disabled
        // (visible, not hidden) so it can never look live-but-dead. Shut Down… always opens the
        // dialog — its Bevel entries work without a session and its OS entries disable inside.
        LogOffItem.IsEnabled = session is not null;
        Blue2001LogOffButton.IsEnabled = session is not null;
        Blue2001SettingsButton.IsEnabled = SystemOpen.For(SystemOpen.Place.Settings) is not null;
        // No host wiring for the desktop toggle (parameterless test construction / all-in-one) → disable
        // the item so it never looks live-but-dead: it degrades to a visibly-disabled entry, not a no-op.
        if (toggleDesktop is null)
        {
            DesktopItem.IsEnabled = false;
            Blue2001DesktopButton.IsEnabled = false;
        }
        BuildStaticSubmenus();
        WireFixedItemIcons();
        WireHoverToOpen();
        // bevel-pr4l: BOTH attachment points, preserved — the popup's own root panel AND the inner Menu.
        // The menu lives in a Popup with its own TopLevel, and the Programs cascade nests a popup further,
        // so typing must be seen on both (StartMenuSearchInput de-dups the double sighting per event).
        _searchInput.Attach(PopupRoot, ItemsMenu);
    }

    public bool IsOpen => MenuPopup.IsOpen;

    /// <summary>The menu's popup, exposed for host wiring and headless render tests.</summary>
    public Avalonia.Controls.Primitives.Popup MenuPopupControl => MenuPopup;

    /// <summary>
    /// Opens the menu above the Start button. Programs is already live via its binding, so there
    /// is nothing to await — the Task return is kept for existing callers/tests that await it.
    /// </summary>
    /// <param name="fromKeyboard">
    /// How the menu was summoned. A keyboard open (Ctrl+Esc) must land a VISIBLE selection — that is the
    /// whole point of opening it from the keyboard. A mouse open must not: XP highlights nothing until
    /// you move over a row, and painting a selection on an arbitrary row is both noise and a lie about
    /// where a Return would go. Focus is still moved either way, so arrow keys work immediately
    /// (bevel-vk4n); only the focus-visible ring differs.
    /// </param>
    public Task OpenAsync(Control placementTarget, bool fromKeyboard = false)
    {
        ApplyThemeLayout();
        _searchInput.ClearSearch();   // every open starts on the unfiltered menu (bevel-cezo)
        _searchInput.WarmTabs();      // bevel-vtc6: hot tab cache before the first keystroke
        RefreshDesktopLabel();
        MenuPopup.PlacementTarget = placementTarget;
        MenuPopup.Placement = placementTarget.FindAncestorOfType<TaskbarView>()?.PopupDirection ?? PlacementMode.Top;
        _ = RefreshUpdateBadgeAsync();
        MenuPopup.IsOpen = true;
        // Move keyboard focus INTO the menu so arrow keys work immediately (bevel-vk4n). The popup is a
        // separate visual tree with its own TopLevel that only exists once open, so focusing is posted
        // (Loaded priority) to run after the popup root is realized — the avalonia-popup-needs-visual-tree
        // gotcha. The taskbar host flips itself key while the menu is open (SetKeyFocusAllowed), so this
        // focus can actually receive keystrokes.
        Dispatcher.UIThread.Post(
            () => FocusFirstItem(fromKeyboard ? NavigationMethod.Tab : NavigationMethod.Pointer),
            DispatcherPriority.Loaded);
        return Task.CompletedTask;
    }

    /// <summary>Focuses the first actionable row of the active layout so the menu is arrow-navigable the
    /// instant it opens. Classic → the first top-level MenuItem; Luna → the first PINNED row.</summary>
    /// <param name="how">Tab paints the focus-visible selection; Pointer moves focus silently.</param>
    private void FocusFirstItem(NavigationMethod how)
    {
        if (!MenuPopup.IsOpen) return;
        if (Blue2001Layout.IsVisible)
        {
            // Visual-descendant order is NOT reading order here: All Programs is docked to the BOTTOM
            // but declared before the pinned list, so a plain First() landed the opening selection on
            // it — the user-visible "All Programs is highlighted by default". Skip it and take a real
            // pinned/place row, falling back to it only when the menu has nothing else to offer.
            var rows = Blue2001Layout.GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Classes.Contains("lunarow") && b.IsEffectivelyVisible)
                .ToList();
            var firstRow = rows.FirstOrDefault(b => !ReferenceEquals(b, Blue2001AllProgramsButton))
                           ?? rows.FirstOrDefault();
            firstRow?.Focus(how);
        }
        else
        {
            ItemsMenu.Items.OfType<MenuItem>().FirstOrDefault()?.Focus(how);
        }
    }

    private bool _lunaWired;

    /// <summary>Picks the layout for the active theme (bevel-dob). The menu is never on screen during a
    /// theme swap, so toggling the whole visual tree here is safe. The Luna two-column panel is wired
    /// once, on first show: its pinned column binds the same reconciled Programs collection the classic
    /// cascade uses, so it stays off-thread and current.</summary>
    private void ApplyThemeLayout()
    {
        var flat = Bevel.UI.ThemeService.Current == Bevel.Core.ThemeIds.Flat;
        var twoColumn = Bevel.UI.ThemeService.Current is Bevel.Core.ThemeIds.Blue2001 or Bevel.Core.ThemeIds.Flat or Bevel.Core.ThemeIds.Pastel;
        Blue2001Layout.IsVisible = twoColumn;
        Blue2001Layout.Classes.Set("flat-start", flat);
        ClassicLayout.IsVisible = !twoColumn;
        if (twoColumn && !_lunaWired)
        {
            Blue2001UserName.Text = CurrentUserDisplayName();
            if (_programsVm is not null)
            {
                Blue2001Pinned.ItemsSource = _programsVm.FrequentPrograms;   // curated: newest + most-used, capped
                // The pinned rows bind IconSource, but nothing triggered the (off-thread) icon load the way
                // the classic cascade does — so pinned icons stayed blank. The frequent list is tiny and
                // always visible, so load eagerly (EnsureIcon is async/non-blocking) rather than relying on
                // container realization, and re-load whenever the curated list is recomputed.
                EnsureFrequentIcons();
                _programsVm.FrequentPrograms.CollectionChanged += OnFrequentChanged;
                WireAllProgramsFlyout();                                 // full list lives in the flyout
            }
            _lunaWired = true;
        }
    }

    private Flyout? _allProgramsFlyout;
    private StackPanel? _allProgramsList;

    /// <summary>Test hooks (bevel-ujx8): wire the All-Programs flyout and read its list without opening
    /// the menu (opening needs a hosted popup).</summary>
    internal void WireAllProgramsFlyoutForTest() => WireAllProgramsFlyout();
    internal StackPanel? AllProgramsList => _allProgramsList;

    /// <summary>Attaches a plain Flyout to the Luna "All Programs" row, with content built entirely in
    /// code. A MenuFlyout's items and an inline-XAML flyout both came up 0×0 in this popup (its items
    /// don't pick up Blue2001Layout's row styles or the app MenuItem theme, and popups don't inherit the
    /// menu's DataContext) — so every row here carries its own explicit size, brushes and hover, with
    /// no reliance on outside styles.</summary>
    private void WireAllProgramsFlyout()
    {
        if (_programsVm is null) return;
        _allProgramsList = new StackPanel();
        var scroll = new ScrollViewer
        {
            Content = _allProgramsList,
            MaxHeight = 460,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var frame = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            MinWidth = 200,
            Child = scroll,
        };
        // Chrome from the Luna theme tokens (resolved live), not literals — see Blue2001Theme.axaml.
        frame[!Border.BackgroundProperty] = new DynamicResourceExtension("Bevel.Brush.StartMenuPinnedColumn");
        frame[!Border.BorderBrushProperty] = new DynamicResourceExtension("Bevel.Brush.StartMenuPlaceIconBorder");
        _allProgramsFlyout = new Flyout { Content = frame, Placement = PlacementMode.RightEdgeAlignedBottom };
        Blue2001AllProgramsButton.Flyout = _allProgramsFlyout;

        RebuildAllProgramsList();
        _programsVm.Programs.CollectionChanged += OnAllProgramsChanged;
    }

    // bevel-ujx8(3): rows cached by AppId so a Programs change diffs in place — surviving rows keep
    // their Control (scroll position, hover, loaded icon) instead of a Clear() rebuilding every row.
    private readonly Dictionary<string, Control> _allProgramsRows = new();

    private void RebuildAllProgramsList()
    {
        if (_programsVm is null || _allProgramsList is null) return;
        var desired = _programsVm.Programs;
        var children = _allProgramsList.Children;

        // Drop rows whose AppId vanished.
        for (int i = children.Count - 1; i >= 0; i--)
        {
            if (children[i].Tag is string key && desired.All(p => p.AppId != key))
            {
                children.RemoveAt(i);
                _allProgramsRows.Remove(key);
            }
        }

        // Insert new rows and move existing ones into place.
        for (int i = 0; i < desired.Count; i++)
        {
            var p = desired[i];
            if (!_allProgramsRows.TryGetValue(p.AppId, out var row))
            {
                row = BuildAllProgramsRow(p);
                row.Tag = p.AppId;
                _allProgramsRows[p.AppId] = row;
            }
            int current = children.IndexOf(row);
            if (current == i) continue;
            if (current >= 0) children.Move(current, i);
            else children.Insert(i, row);
        }
    }

    private Control BuildAllProgramsRow(ProgramItemViewModel p)
    {
        var icon = new Image { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapInterpolationMode(icon, BitmapInterpolationMode.HighQuality);
        Bevel.UI.InpcBind.Attach(icon, p, nameof(ProgramItemViewModel.IconSource), () => icon.Source = p.IconSource);   // AOT-safe (bevel-gww.9)
        p.EnsureIcon();   // every row must kick its own load — without this only pre-loaded icons showed
        var label = new TextBlock
        {
            Text = p.DisplayName,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13,
        };
        label[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Bevel.Brush.StartMenuPlaceText");
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(icon);
        content.Children.Add(label);
        var row = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(8, 5),
            CornerRadius = new CornerRadius(3),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = content,
        };
        // Full-row Luna selection on hover; colours come from the theme tokens (resolved live), matching
        // the XAML Button.lunarow hover. Re-apply the themed foreground binding on exit.
        row.PointerEntered += (_, _) => { row.Background = ThemedBrush(Bevel.UI.ThemeTokens.BrushHighlight, Brushes.RoyalBlue); label[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(Bevel.UI.ThemeTokens.BrushHighlightText); };
        row.PointerExited += (_, _) => { row.Background = Brushes.Transparent; label[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Bevel.Brush.StartMenuPlaceText"); };
        row.DataContext = p;
        row.ContextRequested += OnProgramPinMenu;
        row.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
            if (p.LaunchCommand?.CanExecute(null) == true) p.LaunchCommand.Execute(null);
            Close();
        };
        return row;
    }

    /// <summary>Resolves a themed brush from the active theme's resources — the flyout is Luna-only and is
    /// attached by the time a row can be hovered — falling back only if the key is somehow absent.</summary>
    private IBrush ThemedBrush(string key, IBrush fallback)
        => this.TryFindResource(key, out var v) && v is IBrush b ? b : fallback;

    private static string CurrentUserDisplayName()
    {
        var u = Environment.UserName;
        return string.IsNullOrWhiteSpace(u) ? "User" : char.ToUpperInvariant(u[0]) + u.Substring(1);
    }

    /// <summary>Closes the menu; the Menu's own cascade popups close with it. Any type-to-search query is
    /// dropped, so the next open shows the full menu.</summary>
    public void Close()
    {
        _searchInput.ClearSearch();
        MenuPopup.IsOpen = false;
    }

    // ── Type-to-search (bevel-cezo / bevel-pr4l) ──────────────────────
    // The feature itself lives in StartMenuSearchInput (query state + popup wiring + SearchSession +
    // the strip/results swap) and StartSearchStrip (the markup); this host only forwards the surface
    // that tests/automation and the taskbar key handler rely on.

    /// <summary>True while a typed query is narrowing the menu.</summary>
    public bool IsSearchActive => _searchInput.IsSearchActive;

    /// <summary>The query typed so far (empty when no search is running) — surfaced for tests/automation.</summary>
    public string SearchQuery => _searchInput.SearchQuery;

    /// <summary>The program results, best first. The visible count also includes windows and tabs.</summary>
    public IReadOnlyList<ProgramItemViewModel> SearchResults => _searchInput.SearchResults;

    /// <summary>
    /// Escape's first meaning while searching: drop the query and restore the full menu. Returns false when
    /// no search is running, which is the host's cue to close the menu instead (see
    /// <c>TaskbarView.OnTaskbarKeyDown</c>) — so one Escape clears, the next closes.
    /// </summary>
    public bool ClearSearchIfActive() => _searchInput.ClearSearchIfActive();

    /// <summary>
    /// Enter's rule while a search is running: launch the top match — UNLESS the keystroke came from a row
    /// that is itself one of the matches, i.e. the user arrowed focus onto it, in which case that row's own
    /// activation is the right thing and the search stays out of the way.
    ///
    /// Public because it is the only honestly testable form of the rule: headless Avalonia never realizes a
    /// submenu's containers, so no test can produce a focused cascade row to raise the key from.
    /// </summary>
    public bool EnterShouldLaunchTopMatch(object? keySource) => _searchInput.EnterShouldLaunchTopMatch(keySource);

    // ── Hover-to-open ──────────────────────────────────────────────────

    /// <summary>
    /// Makes the top-level rows cascade on hover, the way the real Start menu does. Avalonia's
    /// <see cref="Menu"/> is modelled as a menu BAR: its top-level items stay collapsed until a
    /// CLICK puts the bar into "open mode", after which hover switches between them. That's wrong
    /// for a Start menu — the whole thing is already an open popup, so each row should behave like
    /// a submenu item and open the instant the pointer arrives, with no click first. We drive that
    /// ourselves on <see cref="InputElement.PointerEntered"/> of every top-level item.
    /// </summary>
    private void WireHoverToOpen()
    {
        foreach (var top in ItemsMenu.Items.OfType<MenuItem>())
            top.PointerEntered += OnTopLevelItemEntered;
    }

    /// <summary>Opens the hovered row's cascade (if it has one) and collapses every sibling, so only
    /// one submenu shows at a time — including collapsing an open cascade when the pointer moves onto
    /// a leaf row (Help, Run, Shut Down…). Setting <see cref="MenuItem.IsSubMenuOpen"/> directly is
    /// what the built-in handler only does once the bar is already open; doing it on first hover is
    /// the whole fix.</summary>
    private void OnTopLevelItemEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not MenuItem entered) return;
        foreach (var top in ItemsMenu.Items.OfType<MenuItem>())
            top.IsSubMenuOpen = ReferenceEquals(top, entered) && top.HasSubMenu;
    }

    // ── Fixed-item icons (bevel-m2.14) ─────────────────────────────────

    private void WireFixedItemIcons()
    {
        SetItemIcon(ProgramsItem, "start.programs");
        SetItemIcon(DocumentsItem, "start.documents");
        SetItemIcon(SettingsItem, "start.settings");
        SetItemIcon(SearchItem, "start.search");
        SetItemIcon(HelpItem, "start.help");
        SetItemIcon(RunItem, "start.run");
        SetItemIcon(LogOffItem, "start.logoff");
        SetItemIcon(ShutDownItem, "start.shutdown");
    }

    // Fixed-item glyphs are the shared code-drawn vectors (Glyphs, Bevel.UI) — crisp at any DPI and
    // theme-token colored. Previously loaded non-embedded PNGs by URI, which silently failed and left the
    // whole icon column empty; vectors also satisfy the vector-only asset rule. Hosted in a GlyphIcon so a
    // live theme/scheme/colourway switch recolours them (a bare Glyphs.Icon is a snapshot — bevel-yfkw).
    private static void SetItemIcon(MenuItem item, string key)
        => item.Icon = new GlyphIcon { Glyph = key, Size = 16 };

    // ── Cascading groups ───────────────────────────────────────────────

    private void BuildStaticSubmenus()
    {
        if (_programsVm is not null)
            WireBoundPrograms();
        else
            // No view-model (parameterless test construction) → nothing to show under Programs.
            ProgramsItem.Items.Add(Disabled("(No programs)"));

        // Documents: recent-documents list (empty for now — no MRU tracking yet).
        DocumentsItem.Items.Add(Disabled("(No recent documents)"));

        // Every leaf routes to a REAL action (bevel-x6pv) — nothing here is a dead no-op or hidden:
        // Control Panel, Network and Printers open the host's own settings, and are greyed out where it
        // has no single place for them; Search opens Filer's Find or the browser. (Log Off / Shut Down
        // are owned by bevel-4vce — the shell-action semantics decision.)
        AddPlace(SettingsItem, "Control Panel", SystemOpen.Place.Settings);                  // the OS's own settings
        AddLeaf(SettingsItem, "Bevel Settings", () => { Close(); _openSettings(); });        // Bevel's own settings
        AddPlace(SettingsItem, "Network and Dial-up Connections", SystemOpen.Place.Network);
        AddPlace(SettingsItem, "Printers", SystemOpen.Place.Printers);
        AddLeaf(SettingsItem, "Taskbar and Start Menu…", () => { Close(); _openSettings(); });

        AddLeaf(SearchItem, "For Files or Folders…", () => { Close(); _openSearch(); });
        AddLeaf(SearchItem, "On the Internet…", () => { Close(); Open(SystemOpen.Url("https://duckduckgo.com"), "duckduckgo.com"); });
    }

    // ── Bound Programs ─────────────────────────────────────────────────

    /// <summary>
    /// Binds the Programs cascade to the reconciled <see cref="StartMenuViewModel.Programs"/>
    /// collection. The list is kept current off the UI thread by <see cref="ShellModel"/> and
    /// diffed in place (keyed by bundle id), so a re-enumeration never rebuilds the cascade — each
    /// surviving row keeps its container, its loaded icon and the submenu's scroll position.
    ///
    /// While the collection is empty the cascade shows a disabled placeholder — "(Loading…)" until
    /// the startup enumeration latches, then "(No programs found)". The placeholder lives in
    /// <c>Items</c>, never in the reconciled collection, so the diff stays pure; it's swapped for
    /// the bound <c>ItemsSource</c> the instant the first app arrives.
    /// </summary>
    private void OnFrequentChanged(object? sender, EventArgs e) => EnsureFrequentIcons();
    private void OnAllProgramsChanged(object? sender, EventArgs e) => RebuildAllProgramsList();
    private void OnProgramsChanged(object? sender, EventArgs e) => UpdateProgramsPlaceholder();
    private void OnProgramsStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StartMenuViewModel.ProgramsLoaded)) UpdateProgramsPlaceholder();
    }

    internal void Release()
    {
        Close();
        if (_programsVm == null) return;
        _programsVm.FrequentPrograms.CollectionChanged -= OnFrequentChanged;
        _programsVm.Programs.CollectionChanged -= OnAllProgramsChanged;
        _programsVm.Programs.CollectionChanged -= OnProgramsChanged;
        _programsVm.PropertyChanged -= OnProgramsStateChanged;
        foreach (var app in _programsVm.Programs) app.Launched -= Close;
    }

    private void WireBoundPrograms()
    {
        // A menu cascade realizes its children only when the submenu opens, so shaping + lazy icon
        // kick happen exactly when Programs is hovered — opening the Start menu itself stays free.
        ProgramsItem.ContainerPrepared += OnProgramContainerPrepared;

        _programsVm!.Programs.CollectionChanged += OnProgramsChanged;
        _programsVm.PropertyChanged += OnProgramsStateChanged;
        UpdateProgramsPlaceholder();
    }

    /// <summary>
    /// Reconciles the Programs cascade's contents with the collection's populated/empty state:
    /// bind the live collection when it has items, else show a single disabled placeholder. Avalonia
    /// forbids holding both <c>Items</c> and <c>ItemsSource</c>, so each branch clears the other's
    /// mode before switching. Idempotent — safe to call on every collection/loaded change.
    /// </summary>
    private void UpdateProgramsPlaceholder()
    {
        // While a type-to-search query is live the cascade belongs to the result list (bevel-cezo); a
        // background re-enumeration must not yank it back to the full collection mid-search.
        if (_searchInput.IsSearchActive) return;
        var programs = _programsVm!.Programs;
        if (programs.Count > 0)
        {
            if (!ReferenceEquals(ProgramsItem.ItemsSource, programs))
            {
                ProgramsItem.Items.Clear();            // drop the placeholder before binding
                ProgramsItem.ItemsSource = programs;
            }
        }
        else
        {
            ProgramsItem.ItemsSource = null;           // detach binding before mutating Items
            ProgramsItem.Items.Clear();
            ProgramsItem.Items.Add(Disabled(
                _programsVm.ProgramsLoaded ? "(No programs found)" : "(Loading…)"));
        }
    }

    private void OnProgramPinMenu(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: ProgramItemViewModel program } target ||
            _programsVm?.Taskbar is not { } vm) return;
        e.Handled = true;
        var key = vm.KeyForProgram(program);
        bool pinned = vm.IsAppPinned(key);
        var pin = new MenuItem { Header = pinned ? "Un_pin from taskbar" : "_Pin to taskbar",
            Command = new AsyncRelayCommand(async () =>
            {
                if (vm.Model.Programs.Contains(program) && vm.IsAppPinned(key) == pinned)
                    await vm.TogglePinAsync(key);
            }) };
        new MenuFlyout { ItemsSource = new[] { pin } }.ShowAt(target);
    }

    private void OnProgramContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is not MenuItem item || item.DataContext is not ProgramItemViewModel vm)
            return;

        item.Header = vm.DisplayName;
        item.Command = vm.LaunchCommand;
        item.ContextRequested -= OnProgramPinMenu;
        item.ContextRequested += OnProgramPinMenu;

        var icon = new Image { Width = 16, Height = 16 };
        RenderOptions.SetBitmapInterpolationMode(icon, BitmapInterpolationMode.HighQuality);
        Bevel.UI.InpcBind.Attach(icon, vm, nameof(ProgramItemViewModel.IconSource), () => icon.Source = vm.IconSource);   // AOT-safe (bevel-gww.9)
        item.Icon = icon;

        vm.Launched -= Close; // idempotent: a re-realized container must not stack close handlers
        vm.Launched += Close;
        vm.EnsureIcon();      // lazy, off-thread, idempotent
    }

    // ── Leaf handlers (XAML-wired) ─────────────────────────────────────

    private void OnHelpClick(object? sender, RoutedEventArgs e) { Close(); ShowHelp(); }
    private void OnRunClick(object? sender, RoutedEventArgs e) { Close(); ShowRun(); }
    // bevel-4vce: every shell-management item now does what its label says. "Log Off" is the OS
    // logout; "Shut Down…"/"Turn Off" open the ShutDownDialog.
    private void OnLogOffClick(object? sender, RoutedEventArgs e)
    {
        Close();
        _ = LogOffAsync();
    }

    /// <summary>Asks before logging off. Null where the OS asks by itself (macOS). Tests replace it.</summary>
    internal Func<Task<bool>>? ConfirmLogOff { get; set; } = OperatingSystem.IsMacOS() ? null : () =>
        new ConfirmDialog("Log Off", "Are you sure you want to log off? Programs that are still open will close.",
            "Log Off").ConfirmAsync(null);

    private async Task LogOffAsync()
    {
        if (_session is null) return;
        if (ConfirmLogOff is { } confirm && !await confirm()) return;
        RunSession(LogoutKind.LogOut);
    }

    /// <summary>Fires an OS session action (bevel-4vce); a no-op without a session seam (tests, no PAL).</summary>
    private void RunSession(LogoutKind kind)
    {
        if (_session is not null) _ = RunSessionAsync(_session, kind);
    }

    /// <summary>Tells the user that an action failed. Tests replace it.</summary>
    internal Action<string, string> ReportFailure { get; set; } = (title, message) =>
        _ = new ConfirmDialog(title, message, "OK", notice: true).ConfirmAsync(null);

    private async Task RunSessionAsync(Func<LogoutKind, Task> session, LogoutKind kind)
    {
        try { await session(kind); }
        catch (Exception ex)
        {
            var (title, what) = kind switch
            {
                LogoutKind.Lock => ("Lock", "The computer is not locked."),
                LogoutKind.LogOut => ("Log Off", "You could not be logged off."),
                LogoutKind.Restart => ("Restart", "The computer could not be restarted."),
                _ => ("Shut Down", "The computer could not be shut down."),
            };
            ReportFailure(title, $"{what}\n\n{ex.Message}");
        }
    }

    private void OnShutDownClick(object? sender, RoutedEventArgs e) { Close(); OpenShutDownDialog(); }

    // ── Real actions for the former dead items (bevel-x6pv) ────────────

    /// <summary>Opens something through the host. A failure goes to the taskbar log.</summary>
    private static async void Open(System.Diagnostics.ProcessStartInfo what, string name)
    {
        if (await SystemOpen.StartAsync(what, name) is { } problem) TaskbarLog.Debug($"OPEN {name}: {problem}");
    }

    /// <summary>A leaf for one of the OS's own settings pages. (Bevel's own settings are a separate
    /// "Bevel Settings" entry via <see cref="_openSettings"/>.)</summary>
    private void AddPlace(MenuItem parent, string header, SystemOpen.Place place)
    {
        if (SystemOpen.For(place) is { } what) AddLeaf(parent, header, () => { Close(); Open(what, header); });
        else parent.Items.Add(Disabled(header));
    }

    /// <summary>The two-column layout's "Control Panel" row.</summary>
    private static void OpenSystemSettings()
    {
        if (SystemOpen.For(SystemOpen.Place.Settings) is { } what) Open(what, "Control Panel");
    }

    private void ShowHelp() => new AboutDialog().Show();
    private void ShowRun() => new RunDialog().Show();

    // ── Luna two-column handlers ───────────────────────────────────────
    // All Programs opens a flyout bound to the full Programs collection (see StartMenu.axaml). Launching
    // a program closes the whole menu. Places/Search/Help/Run are visual stubs, matching the classic leaves.
    private void EnsureFrequentIcons()
    {
        if (_programsVm is null) return;
        foreach (var p in _programsVm.FrequentPrograms)
            p.EnsureIcon();   // off-thread, idempotent
    }

    // Launch is driven by the row's Command="{Binding LaunchCommand}"; this handler only dismisses the
    // menu. (Don't also Execute the command here — that would launch the app twice.)
    private void OnBlue2001ProgramClick(object? sender, RoutedEventArgs e) => Close();

    private void OnBlue2001PlaceClick(object? sender, RoutedEventArgs e)
    {
        // Places open a Bevel Filer window at the mapped folder (the row's Tag names it). Without this
        // the "My Documents / Pictures / Music / Computer" rows did nothing but close the menu.
        if (sender is Control { Tag: string tag })
            _openFolder(ResolvePlace(tag));
        Close();
    }

    /// <summary>Maps a place row's Tag to the folder Bevel Filer should open. "computer" opens the
    /// filesystem root; the rest resolve to the user's known folders.</summary>
    private static VfsPath ResolvePlace(string tag) => tag switch
    {
        "computer" => new VfsPath("file", "/"),
        "pictures" => new VfsPath("file", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
        "music"    => new VfsPath("file", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)),
        "documents" => new VfsPath("file", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
        _ => VfsPath.Home,
    };
    private void OnBlue2001SettingsClick(object? sender, RoutedEventArgs e) { Close(); OpenSystemSettings(); }   // Control Panel → OS settings
    private void OnBlue2001BevelSettingsClick(object? sender, RoutedEventArgs e) { Close(); _openSettings(); }   // Bevel Settings
    private void OnBlue2001HelpClick(object? sender, RoutedEventArgs e) { Close(); ShowHelp(); }
    private void OnBlue2001SearchClick(object? sender, RoutedEventArgs e) { Close(); _openSearch(); }
    private void OnBlue2001RunClick(object? sender, RoutedEventArgs e) { Close(); ShowRun(); }
    private void OnBlue2001LogOffClick(object? sender, RoutedEventArgs e)
    {
        Close();
        _ = LogOffAsync();   // bevel-4vce: was _restart() — a lie
    }

    private void OnBlue2001TurnOffClick(object? sender, RoutedEventArgs e) { Close(); OpenShutDownDialog(); }
    private void OnRestartClick(object? sender, RoutedEventArgs e)
    {
        Close();
        RestartOrUpdate();
    }

    /// <summary>One local IPC query feeds both menu layouts and the Start button. Only an already
    /// downloaded package earns a restart offer. A disconnected core clears any stale offer.</summary>
    internal async Task RefreshUpdateBadgeAsync()
    {
        if (_queryUpdate is null || _refreshingUpdate) return;
        _refreshingUpdate = true;
        string? version = null;
        try
        {
            var state = await _queryUpdate();
            if (state.Available && state.Ready && !string.IsNullOrWhiteSpace(state.Version))
                version = state.Version;
        }
        catch { /* the core may be restarting */ }
        finally { _refreshingUpdate = false; }

        if (_updateVersion == version) return;
        _updateVersion = version;
        RestartItem.Header = version is null ? "_Restart Bevel" : $"Restart to _update (v{version})";
        Blue2001RestartText.Text = version is null ? "Restart Bevel" : $"Restart to update (v{version})";
        Blue2001UpdateBadge.IsVisible = version is not null;
        UpdateTip.Set(RestartItem, version);
        UpdateTip.Set(Blue2001RestartButton, version);
        _updateBadgeChanged?.Invoke(version);
        SizeUpdateColumn();
    }

    private void SizeUpdateColumn()
    {
        if (!Blue2001Layout.IsVisible || !Blue2001Layout.IsLoaded) return;
        // Width remains the theme's unmodified dynamic resource. Increase the right column and
        // the panel minimum by the same amount, preserving the width of pinned apps on the left.
        var normalWidth = Blue2001Layout.Width;
        var available = MenuPopup.MaxWidth;
        if (MenuPopup.PlacementTarget is { } anchor
            && TopLevel.GetTopLevel(anchor)?.Screens?.ScreenFromVisual(anchor) is { } screen)
            available = Math.Min(available, Math.Floor(screen.WorkingArea.Width / screen.Scaling));
        Blue2001Layout.MaxWidth = available;
        var extra = 0d;
        if (_updateVersion is not null && double.IsFinite(normalWidth))
        {
            Blue2001RestartButton.Measure(Size.Infinity);
            var needed = Math.Ceiling(Blue2001RestartButton.DesiredSize.Width) - _normalPlacesWidth;
            extra = Math.Clamp(needed, 0, Math.Max(0, available - normalWidth));
        }
        Blue2001Columns.ColumnDefinitions[1].Width = new GridLength(_normalPlacesWidth + extra);
        Blue2001Layout.MinWidth = extra > 0 ? normalWidth + extra : 0;
    }

    /// <summary>Test seam (bevel-ij3n): the labels both skins show for the restart/update entry.</summary>
    internal string ClassicRestartLabel => RestartItem?.Header?.ToString() ?? "";
    internal string Blue2001RestartLabel => Blue2001RestartText?.Text ?? "";
    internal bool Blue2001UpdateBadgeVisible => Blue2001UpdateBadge?.IsVisible ?? false;

    /// <summary>bevel-ym0: a restart entry applies the pending update when one is offered, otherwise it
    /// is the normal shell restart.</summary>
    private void RestartOrUpdate()
    {
        if (_updateVersion is not null) _applyUpdate?.Invoke();
        else _restart();
    }

    /// <summary>Start ▸ Show/Hide Desktop (bevel-gdie). Shared by the Win2000 leaf and the Luna row: close
    /// the menu, then flip the desktop child via the host callback (which does the launcher round-trip off
    /// the UI thread). The label refreshes on the NEXT open — a single toggle can't know the new state
    /// synchronously (the process spawn/kill is async under the launcher).</summary>
    private void OnToggleDesktopClick(object? sender, RoutedEventArgs e)
    {
        Close();
        _toggleDesktop();
    }

    /// <summary>Sets the "Show Desktop" / "Hide Desktop" label on both layouts to match the launcher's
    /// current state, computed at open-time (not cached) so a RestartAll or a desktop crash can't leave a
    /// stale label. The query is a bounded UDS round-trip, so it runs OFF the UI thread and the result is
    /// posted back; until it lands the label defaults to "Show Desktop" (the desktop is OFF by default).
    /// Unsupervised (query is null / returns null) keeps the default — the item is already disabled.</summary>
    private void RefreshDesktopLabel()
    {
        SetDesktopLabel(false); // safe default while the async probe is in flight (desktop is off by default)
        var query = _desktopRunning;
        if (query is null) return;
        Task.Run(() =>
        {
            var running = query();   // bounded off-UI-thread launcher probe; null when unreachable
            if (running is not bool r) return;
            Dispatcher.UIThread.Post(() => SetDesktopLabel(r));
        });
    }

    private void SetDesktopLabel(bool running)
    {
        var text = running ? "Hide Desktop" : "Show Desktop";
        DesktopItem.Header = running ? "Hide _Desktop" : "Show _Desktop";
        Blue2001DesktopText.Text = text;
    }

    /// <summary>bevel-4vce test seam: when set, called INSTEAD of really opening the ShutDownDialog
    /// (headless tests can't run a modal).</summary>
    internal Action? ShutDownDialogRequested { get; set; }

    private async void OpenShutDownDialog()
    {
        if (ShutDownDialogRequested is { } hook) { hook(); return; }
        var dialog = new ShutDownDialog(_session);
        var choice = await dialog.PickAsync(TopLevel.GetTopLevel(this) as Window);
        HandleShutDownChoice(choice);
    }

    /// <summary>Maps a ShutDownDialog choice to its action — Bevel entries run the existing
    /// quit/restart callbacks, OS entries go through the session seam.</summary>
    internal void HandleShutDownChoice(ShutDownAction? choice)
    {
        switch (choice)
        {
            case ShutDownAction.QuitBevel: _quit(); break;
            case ShutDownAction.RestartBevel: _restart(); break;
            case ShutDownAction.Lock: RunSession(LogoutKind.Lock); break;
            case ShutDownAction.LogOff: RunSession(LogoutKind.LogOut); break;
            case ShutDownAction.RestartComputer: RunSession(LogoutKind.Restart); break;
            case ShutDownAction.ShutDown: RunSession(LogoutKind.Shutdown); break;
        }
    }

    private void OnQuitClick(object? sender, RoutedEventArgs e)
    {
        Close();
        _quit();
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private void AddLeaf(MenuItem parent, string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => { action(); Close(); };
        parent.Items.Add(item);
    }

    private static MenuItem Disabled(string text) => new() { Header = text, IsEnabled = false };

    private static void RequestQuit()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }
}
