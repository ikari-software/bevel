using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Bevel.Core.Search;
using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar;

/// <summary>
/// The Start-menu controls the search swaps between, handed over once from the host's constructor
/// (bevel-pr4l) so the extracted search class needs no access to the host's private XAML fields.
/// </summary>
internal sealed class StartMenuSearchBody
{
    public required Border LunaLayout { get; init; }
    public required Menu Items { get; init; }
    public required ScrollViewer PinnedScroll { get; init; }
    public required ItemsControl Pinned { get; init; }
    public required MenuItem ProgramsItem { get; init; }
    public required StartSearchResultsView ClassicResults { get; init; }
    public required StartSearchResultsView LunaResults { get; init; }
    public required StartSearchStrip ClassicStrip { get; init; }
    public required StartSearchStrip LunaStrip { get; init; }
}

/// <summary>
/// The Start menu's type-to-search, extracted from <see cref="StartMenu"/> (bevel-pr4l): the query state
/// (<see cref="StartMenuFilter"/>), the key/text-input wiring, the <see cref="SearchSession"/> over the
/// apps provider (bevel-6sk6), and the strip/results visibility swap. <see cref="StartMenu"/> hosts it and
/// forwards its public surface.
///
/// Attachment constraint (unchanged from the inline version): the menu lives in a Popup with its own
/// TopLevel, so the handlers must attach to the popup's OWN root panel AND to the inner <see cref="Menu"/>
/// — the Programs cascade opens a popup of its own, and the Menu is the ancestor Avalonia's menu
/// interaction handler relies on to receive keys from nested submenu rows. <see cref="Attach"/> therefore
/// takes both hosts, and <see cref="AlreadySeen"/> drops the second sighting of one event, or a keystroke
/// passing through both would be applied twice.
///
/// KeyDown rides the TUNNEL phase so Enter/Backspace/Escape are seen BEFORE the Menu's own interaction
/// handler consumes them; printable characters arrive as real text input (bubble), which is what makes
/// digits and accented characters work — a Key-enum decode can't.
/// </summary>
internal sealed class StartMenuSearchInput
{
    // bevel-pr4l review: the host back-channel arrives as delegates, so this class needs no
    // reference to the concrete StartMenu (and no private→internal widenings on it).
    private readonly Func<bool> _isOpen;
    private readonly Action _close;
    private readonly Func<bool> _lunaWired;
    private readonly Action _restoreProgramsPlaceholder;
    private readonly Action _refocusMenu;
    private readonly StartMenuViewModel? _vm;
    private readonly StartMenuSearchBody _body;
    private readonly StartMenuFilter _filter = new();
    private readonly ObservableCollection<ProgramItemViewModel> _searchResults = new();
    // bevel-6sk6: the sectioned search session.
    private SearchSession? _searchSession;
    // bevel-vtc6 review: the current hits of EVERY section — Enter must not launch the top hit when the
    // focused row is a hit of ANY section (a focused TAB row, not just a Programs row).
    private readonly Dictionary<string, IReadOnlyList<SearchHit>> _sectionHits = new(StringComparer.Ordinal);
    private SearchHit? _picked;   // the row the user moved to; null = the top match
    private RoutedEventArgs? _lastSearchEvent;
    // bevel-vtc6: the Tabs section's inputs, handed over like the host's other delegates — distinct
    // bundle ids of the running apps, the one TabPrefetch warm delegate, and the provider itself.
    private readonly Func<IReadOnlyList<string>>? _runningTabBundleIds;
    private readonly Func<string, Task<IReadOnlyList<TaskButtonMenu.TabMenuRow>>?>? _warmTabs;
    private readonly ITabProvider? _tabProvider;

    public StartMenuSearchInput(
        StartMenuViewModel? vm,
        StartMenuSearchBody body,
        Func<bool> isOpen,
        Action close,
        Func<bool> lunaWired,
        Action restoreProgramsPlaceholder,
        Func<IReadOnlyList<string>>? runningTabBundleIds = null,
        Func<string, Task<IReadOnlyList<TaskButtonMenu.TabMenuRow>>?>? warmTabs = null,
        ITabProvider? tabProvider = null,
        Action? refocusMenu = null)
    {
        _vm = vm;
        _body = body;
        _isOpen = isOpen;
        _close = close;
        _lunaWired = lunaWired;
        _restoreProgramsPlaceholder = restoreProgramsPlaceholder;
        _refocusMenu = refocusMenu ?? (() => { });
        _runningTabBundleIds = runningTabBundleIds;
        _warmTabs = warmTabs;
        _tabProvider = tabProvider;
        QueryChanged += ApplySearch;
        Cleared += ClearSearch;
        EnterPressed += TryLaunchSelected;
        // bevel-vzku: edits made INSIDE the field (once it holds focus) are the query too.
        body.ClassicStrip.QueryEdited += OnFieldEdited;
        body.LunaStrip.QueryEdited += OnFieldEdited;
        WireSearchSession();
    }

    /// <summary>bevel-vzku: the field was edited directly — typing after it took focus, paste, IME, or a
    /// click-in-and-delete. Adopt its text as the query; emptying it ends the search like Escape does.</summary>
    private void OnFieldEdited(string text)
    {
        if (!Enabled || text == _filter.Query) return;
        if (!_filter.Set(text)) return;
        if (_filter.IsActive) QueryChanged?.Invoke();
        else Cleared?.Invoke();
    }

    /// <summary>True while a typed query is narrowing the menu.</summary>
    public bool IsSearchActive => _filter.IsActive;

    /// <summary>The query typed so far (empty when no search is running).</summary>
    public string SearchQuery => _filter.Query;

    /// <summary>The program results, best first. The visible count also includes windows and tabs.</summary>
    public IReadOnlyList<ProgramItemViewModel> SearchResults => _searchResults;

    /// <summary>Raised after the query changed (a typed character or Backspace).</summary>
    public event Action? QueryChanged;

    /// <summary>Raised when Escape drops the query (the menu itself stays open).</summary>
    public event Action? Cleared;

    /// <summary>Raised on Enter/Return while a search is running; the return value says whether a
    /// match was launched, so the caller can mark the key event handled.</summary>
    public event Func<object?, bool>? EnterPressed;

    /// <summary>
    /// Attaches the key + text handlers to every given host — call with BOTH the popup's root panel and
    /// the inner Menu (see the class doc). KeyDown tunnel + TextInput bubble, handledEventsToo: true,
    /// exactly as the inline wiring did.
    /// </summary>
    public void Attach(params Interactive[] hosts)
    {
        foreach (var host in hosts)
        {
            host.AddHandler(InputElement.KeyDownEvent, OnMenuKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
            host.AddHandler(InputElement.TextInputEvent, OnMenuTextInput, RoutingStrategies.Bubble, handledEventsToo: true);
        }
    }

    private bool Enabled => _isOpen() && _vm is not null;

    /// <summary>
    /// The handlers sit on BOTH the popup root and the inner <see cref="Menu"/>: the Programs cascade opens
    /// a popup of its own, and the Menu is the ancestor Avalonia's own menu interaction handler relies on to
    /// receive keys from nested submenu rows — so covering both means a keystroke is seen wherever focus
    /// sits. When an event passes through both, only the first sighting is acted on.
    /// </summary>
    private bool AlreadySeen(RoutedEventArgs e)
    {
        if (ReferenceEquals(_lastSearchEvent, e)) return true;
        _lastSearchEvent = e;
        return false;
    }

    private void OnMenuTextInput(object? sender, TextInputEventArgs e)
    {
        if (!Enabled) return;
        if (AlreadySeen(e)) return;
        // bevel-vzku: once the field holds focus it owns its own typing (caret, selection, IME) and reports
        // the result through QueryEdited — appending here too would apply every letter twice.
        if (e.Source is TextBox) return;
        if (!_filter.Append(e.Text)) return;
        QueryChanged?.Invoke();
        e.Handled = true;
    }

    private void OnMenuKeyDown(object? sender, KeyEventArgs e)
    {
        if (!Enabled) return;
        if (AlreadySeen(e)) return;
        var inField = e.Source is TextBox;
        switch (e.Key)
        {
            case Key.Back when _filter.IsActive && !inField:   // in the field, Backspace edits at the caret
                _filter.Backspace();
                QueryChanged?.Invoke();
                e.Handled = true;
                break;
            case Key.Escape when _filter.IsActive:
                _filter.Clear();
                Cleared?.Invoke();
                e.Handled = true;
                break;
            case Key.Enter or Key.Return when _filter.IsActive:
                if (EnterPressed?.Invoke(e.Source) == true) e.Handled = true;
                break;
            case Key.Up or Key.Down when _filter.IsActive && e.Source is not Button:   // a focused button keeps its own arrows
                MoveSelection(e.Key == Key.Down ? 1 : -1);
                e.Handled = true;
                break;
            default:
                break;   // everything else stays with the field and the menu's own navigation
        }
    }

    // bevel-6sk6: one SearchSession over the providers feeds BOTH layouts' results views; publishes
    // are marshaled to the UI thread via Dispatcher.Post (background providers answer off-thread).
    private void WireSearchSession()
    {
        if (_vm is null) return;
        var providers = new List<ISearchProvider> { new AppsSearchProvider(_vm.Model), new WindowsSearchProvider(_vm) };
        // bevel-vtc6: the Tabs section rides the same session when the host handed over the tab plumbing.
        if (_runningTabBundleIds is not null && _warmTabs is not null && _tabProvider is not null)
            providers.Add(new TabsSearchProvider(_runningTabBundleIds, _warmTabs, _tabProvider));
        _searchSession = new SearchSession(providers, a => Dispatcher.UIThread.Post(a));
        _searchSession.SectionChanged += OnSearchSectionChanged;
        foreach (var view in new[] { _body.ClassicResults, _body.LunaResults })
        {
            foreach (var p in _searchSession.Providers)
                view.RegisterProvider(p);
            view.HitActivated += Launch;
            view.HitPointed += hit => { _picked = hit; ShowSelection(); };
        }
    }

    /// <summary>bevel-vtc6: warms every running tab-capable app when the menu opens, so the Tabs section's
    /// first paint on the first keystroke is served from cache. Fire-and-forget: the warm delegate reuses
    /// a running/fresh slot and never blocks the UI thread.</summary>
    public void WarmTabs()
    {
        if (_runningTabBundleIds is null || _warmTabs is null || _tabProvider is null) return;
        foreach (var id in _runningTabBundleIds())
            if (_tabProvider.SupportsApp(id))
                _ = _warmTabs(id);
    }

    /// <summary>
    /// Escape's first meaning while searching: drop the query and restore the full menu. Returns false when
    /// no search is running, which is the host's cue to close the menu instead (see
    /// <c>TaskbarView.OnTaskbarKeyDown</c>) — so one Escape clears, the next closes.
    /// </summary>
    public bool ClearSearchIfActive()
    {
        if (!_filter.IsActive) return false;
        ClearSearch();
        return true;
    }

    /// <summary>What Enter launches, and the row drawn as selected: the row the user moved to while it is
    /// still listed, else the top match.</summary>
    public SearchHit? SelectedHit =>
        _picked is { } hit && _sectionHits.Values.Any(hits => hits.Contains(hit)) ? hit : _searchSession?.TopHit;

    /// <summary>Focus stays in the field, so that typing goes on; only the selection moves.</summary>
    private void MoveSelection(int by)
    {
        var rows = _body.ClassicResults.Hits;   // both views hold the same rows
        if (rows.Count == 0) return;
        int at = SelectedHit is { } hit ? rows.IndexOf(hit) : -1;
        _picked = rows[Math.Clamp(at + by, 0, rows.Count - 1)];
        ShowSelection();
    }

    private void ShowSelection()
    {
        _body.ClassicResults.Select(SelectedHit);
        _body.LunaResults.Select(SelectedHit);
    }

    /// <summary>Enter on a focused button (All Programs, a place, Turn Off) presses that button.</summary>
    private bool TryLaunchSelected(object? source)
    {
        if (source is Button || SelectedHit is not { } hit) return false;
        Launch(hit);
        return true;
    }

    private void Launch(SearchHit hit)
    {
        _ = hit.ActivateAsync();
        _close();
    }

    /// <summary>
    /// Runs the current query through the <see cref="SearchSession"/> (bevel-6sk6) and swaps the live
    /// layout's body to the sectioned results view. The Programs cascade / pinned column are NEVER
    /// re-pointed at results — the results view replaces them for the duration of the search.
    /// </summary>
    private void ApplySearch()
    {
        if (!_filter.IsActive) { ClearSearch(); return; }
        _picked = null;
        _searchSession?.SetQuery(_filter.Query);
        ShowSelection();

        var luna = _body.LunaLayout.IsVisible;
        // bevel-vzku: the first letter is about to hide the column that holds keyboard focus (the first menu
        // row / pinned row). Capture that BEFORE hiding it, and hand focus to the field after — otherwise
        // focus falls out of the popup with the hidden row and every later keystroke is lost.
        var strip = luna ? _body.LunaStrip : _body.ClassicStrip;
        var takeFocus = !strip.IsKeyboardFocusWithin;
        _body.Items.IsVisible = !(_filter.IsActive && !luna);
        _body.ClassicResults.IsVisible = _filter.IsActive && !luna;
        _body.PinnedScroll.IsVisible = !(_filter.IsActive && luna);
        _body.LunaResults.IsVisible = _filter.IsActive && luna;
        UpdateSearchStrip();
        if (takeFocus) strip.FocusField();
    }

    /// <summary>A section's hits arrived (marshaled to the UI thread): feed both results views and keep
    /// the Programs hits for Enter/arrow semantics.</summary>
    private void OnSearchSectionChanged(string sectionId, IReadOnlyList<SearchHit> hits)
    {
        _sectionHits[sectionId] = hits;
        _body.ClassicResults.SetSection(sectionId, hits);
        _body.LunaResults.SetSection(sectionId, hits);
        if (sectionId == "programs")
        {
            _searchResults.Clear();
            foreach (var h in hits)
                if (h.Tag is ProgramItemViewModel p) _searchResults.Add(p);
        }
        ShowSelection();
        UpdateSearchStrip();
    }

    private void UpdateSearchStrip()
    {
        var n = _sectionHits.Sum(s => _searchSession?.IsAnswered(s.Key) == true ? s.Value.Count : 0);
        var count = n switch { 0 => "no matches", 1 => "1 match", _ => $"{n} matches" };
        _body.ClassicStrip.Query = _filter.Query;
        _body.ClassicStrip.CountText = count;
        _body.LunaStrip.Query = _filter.Query;
        _body.LunaStrip.CountText = count;
        _body.ClassicStrip.IsVisible = _filter.IsActive && !_body.LunaLayout.IsVisible;
        _body.LunaStrip.IsVisible = _filter.IsActive && _body.LunaLayout.IsVisible;
    }

    /// <summary>Drops the query and puts both layouts back the way they were: the results views hide, the
    /// item column / pinned column show again (Luna's pinned column returns to the curated frequent list).</summary>
    public void ClearSearch()
    {
        // bevel-vzku: if the field held focus, it is about to be hidden — give focus back to the menu.
        var hadFocus = _body.ClassicStrip.IsKeyboardFocusWithin || _body.LunaStrip.IsKeyboardFocusWithin;
        _filter.Clear();
        _picked = null;
        _searchSession?.Clear();
        _searchResults.Clear();
        _sectionHits.Clear();
        _body.ClassicStrip.IsVisible = false;
        _body.LunaStrip.IsVisible = false;
        _body.ClassicResults.IsVisible = false;
        _body.LunaResults.IsVisible = false;
        _body.ClassicResults.ClearSections();
        _body.LunaResults.ClearSections();
        _body.Items.IsVisible = true;
        _body.PinnedScroll.IsVisible = true;
        if (hadFocus && _isOpen()) _refocusMenu();
        if (_vm is null) return;
        if (_lunaWired()) _body.Pinned.ItemsSource = _vm.FrequentPrograms;
        _body.ProgramsItem.IsSubMenuOpen = false;
        _restoreProgramsPlaceholder();
    }
}
