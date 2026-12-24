using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// Type-to-search in the Start menu (bevel-cezo): typing with the menu open filters the program index in
/// BOTH layouts, Enter launches the top hit, Backspace widens, Escape clears before it closes, and the
/// up and down keys pick a result. Theme-mutating (the Luna case), so it shares the taskbar theme collection.
/// </summary>
[Collection("TaskbarTheme")]
public class StartMenuSearchTests
{
    // ── Pure ranking / query logic ─────────────────────────────────────

    [Fact]
    public void Filter_accumulates_typed_text_and_ignores_control_characters()
    {
        var f = new StartMenuFilter();
        Assert.False(f.IsActive);

        Assert.True(f.Append("c"));
        Assert.True(f.Append("a"));
        Assert.Equal("ca", f.Query);
        Assert.True(f.IsActive);

        Assert.False(f.Append(""));   // Escape arrives as a key, never as search text
        Assert.False(f.Append("\r"));
        Assert.Equal("ca", f.Query);

        Assert.True(f.Backspace());
        Assert.Equal("c", f.Query);
        Assert.True(f.Backspace());
        Assert.False(f.IsActive);
        Assert.False(f.Backspace());        // nothing left to delete
    }

    [Fact]
    public void Filter_ignores_a_leading_space_but_keeps_inner_ones()
    {
        var f = new StartMenuFilter();
        Assert.False(f.Append(" "));        // a stray Space bar must not open a search for " "
        Assert.False(f.IsActive);

        f.Append("a");
        Assert.True(f.Append(" "));
        Assert.True(f.Append("b"));
        Assert.Equal("a b", f.Query);
    }

    [Fact]
    public void Ranking_puts_name_prefixes_first_then_word_starts_then_substrings()
    {
        string[] names = ["Notepad", "Calculator", "Visual Studio Code", "Xcode", "Calendar"];

        // "cal" → both prefix matches, in input order; nothing else contains it.
        Assert.Equal(["Calculator", "Calendar"], StartMenuFilter.Rank(names, static s => s, "cal"));

        // "code" → the word-start hit beats the mid-word one ("X*code*").
        Assert.Equal(["Visual Studio Code", "Xcode"], StartMenuFilter.Rank(names, static s => s, "code"));

        // Case-insensitive, and a non-match yields nothing.
        Assert.Equal(["Notepad"], StartMenuFilter.Rank(names, static s => s, "NOTE"));
        Assert.Empty(StartMenuFilter.Rank(names, static s => s, "zzz"));
        Assert.Empty(StartMenuFilter.Rank(names, static s => s, ""));
    }

    // ── Classic (Win2000) layout ───────────────────────────────────────

    [AvaloniaFact]
    public async Task Typing_shows_the_sectioned_results_view_in_place_of_the_classic_menu()
    {
        using var h = await Harness.OpenAsync();

        Type(h.Menu, "c");
        Type(h.Menu, "a");
        Type(h.Menu, "l");

        Assert.True(h.Menu.IsSearchActive);
        Assert.Equal("cal", h.Menu.SearchQuery);
        Assert.Equal(["Calculator", "Calendar"], h.Menu.SearchResults.Select(p => p.DisplayName));

        // bevel-6sk6: the results view replaces the item column; the cascade is NEVER re-pointed at results.
        var results = h.Menu.FindControl<StartSearchResultsView>("ClassicResultsView")!;
        var menu = h.Menu.FindControl<Menu>("ItemsMenu")!;
        Assert.True(results.IsVisible);
        Assert.False(menu.IsVisible);
        Assert.Same(h.Model.Programs, h.Menu.FindControl<MenuItem>("ProgramsItem")!.ItemsSource);

        // Rows: a "Programs" section header + the two ranked hits.
        Assert.Equal("Programs", Assert.IsType<Bevel.Core.Search.SearchSectionHeader>(results.Rows[0]).Title);
        Assert.Equal(["Calculator", "Calendar"], results.Rows.OfType<Bevel.Core.Search.SearchHit>().Select(x => x.Title));

        // The search strip shows the live query + match count for the classic layout only.
        Assert.True(h.Menu.FindControl<Control>("ClassicSearchStrip")!.IsVisible);
        Assert.False(h.Menu.FindControl<Control>("Blue2001SearchStrip")!.IsVisible);
        // bevel-pr4l: the strip markup lives in StartSearchStrip, so its text blocks are reached through it.
        Assert.Equal("cal", Strip(h.Menu, "ClassicSearchStrip").FindControl<TextBox>("ClassicSearchText")!.Text);
        Assert.Equal("2 matches", Strip(h.Menu, "ClassicSearchStrip").FindControl<TextBlock>("ClassicSearchCount")!.Text);
    }

    [AvaloniaFact]
    public async Task A_query_with_no_hits_shows_a_no_matches_placeholder_row()
    {
        using var h = await Harness.OpenAsync();

        Type(h.Menu, "zzz");

        Assert.Empty(h.Menu.SearchResults);
        var results = h.Menu.FindControl<StartSearchResultsView>("ClassicResultsView")!;
        var row = Assert.Single(results.Rows);
        Assert.Equal("(No matches)", Assert.IsType<Bevel.Core.Search.SearchSectionHeader>(row).Title);
        Assert.Equal("no matches", Strip(h.Menu, "ClassicSearchStrip").FindControl<TextBlock>("ClassicSearchCount")!.Text);
    }

    [AvaloniaFact]
    public async Task Backspace_widens_the_query_and_emptying_it_restores_the_full_cascade()
    {
        using var h = await Harness.OpenAsync();
        var programs = h.Menu.FindControl<MenuItem>("ProgramsItem")!;

        Type(h.Menu, "calc");
        Assert.Single(h.Menu.SearchResults);

        Press(h.Menu, Key.Back);
        Assert.Equal("cal", h.Menu.SearchQuery);
        Assert.Equal(2, h.Menu.SearchResults.Count);

        Press(h.Menu, Key.Back);
        Press(h.Menu, Key.Back);
        Press(h.Menu, Key.Back);
        Assert.False(h.Menu.IsSearchActive);
        Assert.Same(h.Model.Programs, programs.ItemsSource);            // never re-pointed, still the whole index
        Assert.True(h.Menu.FindControl<Menu>("ItemsMenu")!.IsVisible);
        Assert.False(h.Menu.FindControl<StartSearchResultsView>("ClassicResultsView")!.IsVisible);
        Assert.False(h.Menu.FindControl<Control>("ClassicSearchStrip")!.IsVisible);
        Assert.True(h.Menu.IsOpen);                                     // clearing never closes the menu
    }

    [AvaloniaFact]
    public async Task Enter_launches_the_top_match_and_closes_the_menu()
    {
        using var h = await Harness.OpenAsync();
        var launched = new List<string>();
        foreach (var p in h.Model.Programs)
            p.Launched += () => launched.Add(p.DisplayName);

        Type(h.Menu, "cale");
        var top = Assert.Single(h.Menu.SearchResults).DisplayName;
        Assert.Equal("Calendar", top);

        Press(h.Menu, Key.Enter);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal([top], launched);
        Assert.False(h.Menu.IsOpen);
        Assert.False(h.Menu.IsSearchActive);
    }

    [AvaloniaFact]
    public async Task Arrows_move_the_selection_over_the_headers_and_Enter_launches_it()
    {
        using var h = await Harness.OpenAsync();
        h.Model.Windows.Add(new TaskItemViewModel(new ForeignWindow(new("31"), "Team calendar",
            "Notes", false, false, default), new TestWindowManager()));
        var launched = new List<string>();
        foreach (var p in h.Model.Programs)
            p.Launched += () => launched.Add(p.DisplayName);
        Type(h.Menu, "cal");

        var list = h.Menu.FindControl<StartSearchResultsView>("ClassicResultsView")!.FindControl<ListBox>("ResultsList")!;
        string? Selected() => (list.SelectedItem as Bevel.Core.Search.SearchHit)?.Title;

        Assert.Equal("Calculator", Selected());      // the top match shows what Enter would run
        Press(h.Menu, Key.Up);
        Assert.Equal("Calculator", Selected());
        Press(h.Menu, Key.Down);
        Assert.Equal("Calendar", Selected());
        Press(h.Menu, Key.Down);                     // over the "Windows" header
        Assert.Equal("Team calendar", Selected());
        Press(h.Menu, Key.Down);
        Assert.Equal("Team calendar", Selected());
        Press(h.Menu, Key.Up);
        Press(h.Menu, Key.Enter);

        Assert.Equal(["Calendar"], launched);
        Assert.False(h.Menu.IsOpen);
    }

    [AvaloniaFact]
    public async Task Typing_on_moves_the_selection_back_to_the_top_match()
    {
        using var h = await Harness.OpenAsync();
        Type(h.Menu, "ca");
        Press(h.Menu, Key.Down);
        Assert.Equal("Calendar", h.Menu.SelectedHit!.Title);

        Type(h.Menu, "l");
        Assert.Equal("Calculator", h.Menu.SelectedHit!.Title);
    }

    [AvaloniaFact]
    public async Task Enter_on_a_focused_button_presses_that_button()
    {
        using var h = await Harness.OpenAsync();
        Type(h.Menu, "cal");
        var launched = 0;
        foreach (var p in h.Model.Programs) p.Launched += () => launched++;
        var turnOff = 0;
        h.Menu.ShutDownDialogRequested = () => turnOff++;
        h.Menu.FindControl<Button>("Blue2001TurnOffButton")!
            .RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Assert.Equal(1, turnOff);
        Assert.Equal(0, launched);
    }

    [AvaloniaFact]
    public async Task Escape_clears_the_filter_first_and_only_then_closes()
    {
        using var h = await Harness.OpenAsync();
        Type(h.Menu, "cal");

        // First Escape: the filter goes, the menu stays. (ClearSearchIfActive is the seam the taskbar's
        // own Escape handler uses, so both entry points agree on the two-step.)
        Press(h.Menu, Key.Escape);
        Assert.False(h.Menu.IsSearchActive);
        Assert.True(h.Menu.IsOpen);

        // Second Escape: nothing left to clear, so the host closes the menu.
        Assert.False(h.Menu.ClearSearchIfActive());
    }

    [AvaloniaFact]
    public async Task Caret_keys_are_never_swallowed_by_the_search()
    {
        using var h = await Harness.OpenAsync();
        Type(h.Menu, "cal");

        foreach (var key in new[] { Key.Left, Key.Right, Key.Home, Key.End })
        {
            var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = PopupRoot(h.Menu) };
            PopupRoot(h.Menu).RaiseEvent(args);
            Assert.False(args.Handled);   // the field owns them
        }
        Assert.True(h.Menu.IsSearchActive);
    }

    [AvaloniaFact]
    public async Task Reopening_the_menu_starts_unfiltered()
    {
        using var h = await Harness.OpenAsync();
        Type(h.Menu, "cal");
        Assert.True(h.Menu.IsSearchActive);

        h.Menu.Close();
        Dispatcher.UIThread.RunJobs();
        await h.Menu.OpenAsync(h.Button);
        Dispatcher.UIThread.RunJobs();

        Assert.False(h.Menu.IsSearchActive);
        Assert.Empty(h.Menu.SearchResults);
    }

    [AvaloniaFact]
    public async Task Search_listens_on_the_popups_own_root_not_on_the_usercontrol()
    {
        using var h = await Harness.OpenAsync();

        // Keystrokes land on whichever menu row holds focus, and that row lives in the popup's separate
        // visual tree / TopLevel — a handler on the UserControl that owns the Popup would never see them.
        // This is the whole reason typing did nothing before (bevel-cezo), so pin the attachment point.
        Assert.Same(h.Menu.MenuPopupControl.Child, PopupRoot(h.Menu));

        // Typing there — where every in-menu keystroke routes — drives the filter.
        Type(h.Menu, "note");
        Assert.Equal(["Notepad"], h.Menu.SearchResults.Select(p => p.DisplayName));
    }

    [AvaloniaFact]
    public async Task Search_input_is_attached_to_both_the_popup_root_and_the_inner_menu()
    {
        using var h = await Harness.OpenAsync();
        var root = PopupRoot(h.Menu);
        var menu = h.Menu.FindControl<Menu>("ItemsMenu")!;

        // One keystroke routes through BOTH hosts (the Menu sits inside the popup root, so a bubbled text
        // event reaches the Menu's handler first, then the root's) — the per-event de-dup must apply it
        // exactly once, or every character would land twice (bevel-pr4l moved the wiring, not the rule).
        var typed = new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "c", Source = menu };
        menu.RaiseEvent(typed);
        root.RaiseEvent(typed);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("c", h.Menu.SearchQuery);

        // Each host on its own also drives the filter: the popup root (where the other tests type)…
        Type(h.Menu, "a");
        // …and the inner Menu.
        menu.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "l", Source = menu });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("cal", h.Menu.SearchQuery);

        // KeyDown is taken on the tunnel phase on both hosts too — one Back seen through both applies once.
        var back = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Back, Source = menu };
        menu.RaiseEvent(back);
        root.RaiseEvent(back);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("ca", h.Menu.SearchQuery);
        Assert.True(back.Handled);
        Assert.Equal(2, h.Menu.SearchResults.Count);
    }

    // ── Luna two-column layout ─────────────────────────────────────────

    [AvaloniaFact]
    public async Task Typing_filters_the_luna_pinned_column()
    {
        try
        {
            Bevel.UI.ThemeService.Apply(ThemeIds.Blue2001);
            using var h = await Harness.OpenAsync();

            var pinned = h.Menu.FindControl<ItemsControl>("Blue2001Pinned")!;
            Assert.Same(h.Model.FrequentPrograms, pinned.ItemsSource);   // curated list before any typing

            Type(h.Menu, "cal");

            // bevel-6sk6: the results view replaces the pinned column; the pinned list is never re-pointed.
            var results = h.Menu.FindControl<StartSearchResultsView>("Blue2001ResultsView")!;
            Assert.True(results.IsVisible);
            Assert.False(h.Menu.FindControl<ScrollViewer>("Blue2001PinnedScroll")!.IsVisible);
            Assert.Same(h.Model.FrequentPrograms, pinned.ItemsSource);
            Assert.Equal(["Calculator", "Calendar"], results.Rows.OfType<Bevel.Core.Search.SearchHit>().Select(x => x.Title));
            Assert.Equal(["Calculator", "Calendar"], h.Menu.SearchResults.Select(p => p.DisplayName));
            Assert.True(h.Menu.FindControl<Control>("Blue2001SearchStrip")!.IsVisible);
            Assert.False(h.Menu.FindControl<Control>("ClassicSearchStrip")!.IsVisible);
            Assert.Equal("cal", Strip(h.Menu, "Blue2001SearchStrip").FindControl<TextBox>("Blue2001SearchText")!.Text);
            Assert.Equal("2 matches", Strip(h.Menu, "Blue2001SearchStrip").FindControl<TextBlock>("Blue2001SearchCount")!.Text);

            Press(h.Menu, Key.Escape);
            Assert.Same(h.Model.FrequentPrograms, pinned.ItemsSource);   // …and back to curated on clear
            Assert.False(results.IsVisible);
            Assert.True(h.Menu.FindControl<ScrollViewer>("Blue2001PinnedScroll")!.IsVisible);
            Assert.False(h.Menu.FindControl<Control>("Blue2001SearchStrip")!.IsVisible);
        }
        finally { Bevel.UI.ThemeService.Apply(ThemeIds.Industrial1999); }
    }

    [AvaloniaFact]
    public async Task Enter_launches_the_top_match_in_the_luna_layout_too()
    {
        try
        {
            Bevel.UI.ThemeService.Apply(ThemeIds.Blue2001);
            using var h = await Harness.OpenAsync();
            var launched = new List<string>();
            foreach (var p in h.Model.Programs)
                p.Launched += () => launched.Add(p.DisplayName);

            Type(h.Menu, "note");
            Press(h.Menu, Key.Enter);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(["Notepad"], launched);
            Assert.False(h.Menu.IsOpen);
        }
        finally { Bevel.UI.ThemeService.Apply(ThemeIds.Industrial1999); }
    }

    // ── Plumbing ───────────────────────────────────────────────────────

    // ── Real keyboard routing (bevel-vzku) ─────────────────────────────

    /// <summary>Delivers typed text the way the platform does: to whatever element holds keyboard focus
    /// right now (inside the popup's own TopLevel), bubbling from there — NOT pre-aimed at the popup root,
    /// which is what <see cref="Type"/> does and why it can never see a focus loss.</summary>
    private static void TypeAtFocus(StartMenu menu, string text)
    {
        // Headless popups render in the host window's overlay layer, so focus is resolved from the menu's
        // own TopLevel; a real popup has its own — either way it is "whatever holds focus now".
        var top = TopLevel.GetTopLevel(PopupRoot(menu)) ?? TopLevel.GetTopLevel(menu)
            ?? throw new Xunit.Sdk.XunitException("Start menu is not in a TopLevel");
        var target = top.FocusManager?.GetFocusedElement() as Interactive
            ?? throw new Xunit.Sdk.XunitException(
                $"keyboard focus left the Start menu popup — typing '{text}' is lost (query so far: '{menu.SearchQuery}')");
        target.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = text,
            Source = target,
        });
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>bevel-vzku: the other tests raise text input straight on the popup root, which never
    /// exercises FOCUS. On device, keystrokes go to the focused element — the first menu row — and the first
    /// letter hid that row's whole column, so focus fell out of the popup and every later letter was lost.</summary>
    [AvaloniaFact]
    public async Task Every_typed_letter_reaches_the_search_not_just_the_first()
    {
        using var h = await Harness.OpenAsync(inTree: true);
        Dispatcher.UIThread.RunJobs();   // OpenAsync posts the first-row focus at Loaded

        foreach (var c in "cal")
            TypeAtFocus(h.Menu, c.ToString());

        Assert.Equal("cal", h.Menu.SearchQuery);
        Assert.Equal(["Calculator", "Calendar"], h.Menu.SearchResults.Select(p => p.DisplayName));
    }

    /// <summary>bevel-vzku: once a search is running, keyboard focus lives in the search field itself, so
    /// it can be edited (and clicked back into) like any text box.</summary>
    [AvaloniaFact]
    public async Task The_search_field_takes_focus_and_its_edits_drive_the_query()
    {
        using var h = await Harness.OpenAsync(inTree: true);
        Dispatcher.UIThread.RunJobs();

        TypeAtFocus(h.Menu, "n");

        var box = Strip(h.Menu, "ClassicSearchStrip").FindControl<TextBox>("ClassicSearchText")!;
        Assert.True(box.IsFocused);
        Assert.Equal("n", box.Text);
        Assert.Equal(1, box.CaretIndex);   // caret after the typed letter, ready for the next

        box.Text = "note";                 // an edit inside the field (paste, IME, mid-text typing)
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("note", h.Menu.SearchQuery);
        Assert.Equal(["Notepad"], h.Menu.SearchResults.Select(p => p.DisplayName));
    }

    /// <summary>bevel-vzku: emptying the field ends the search and hands focus back to the menu, rather than
    /// leaving it on a now-hidden strip.</summary>
    [AvaloniaFact]
    public async Task Emptying_the_field_restores_the_menu_and_its_focus()
    {
        using var h = await Harness.OpenAsync(inTree: true);
        Dispatcher.UIThread.RunJobs();

        TypeAtFocus(h.Menu, "c");
        var box = Strip(h.Menu, "ClassicSearchStrip").FindControl<TextBox>("ClassicSearchText")!;
        box.Text = "";
        Dispatcher.UIThread.RunJobs();

        Assert.False(h.Menu.IsSearchActive);
        var menu = h.Menu.FindControl<Menu>("ItemsMenu")!;
        Assert.True(menu.IsVisible);
        Assert.True(menu.IsKeyboardFocusWithin);
    }

    private static Control PopupRoot(StartMenu menu) => menu.FindControl<Panel>("PopupRoot")!;

    /// <summary>bevel-pr4l: the strip is its own component now, so its inner controls are found through it.</summary>
    private static StartSearchStrip Strip(StartMenu menu, string name) => menu.FindControl<StartSearchStrip>(name)!;

    /// <summary>Feeds real text input at the popup root, exactly as the platform would once a menu row holds
    /// focus.</summary>
    private static void Type(StartMenu menu, string text)
    {
        var root = PopupRoot(menu);
        root.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = text,
            Source = root,
        });
        Dispatcher.UIThread.RunJobs();   // search publishes are posted to the UI thread (bevel-6sk6)
    }

    private static void Press(StartMenu menu, Key key)
    {
        var root = PopupRoot(menu);
        root.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = root });
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>An opened Start menu over a populated program index, hosted in a window so the popup has a
    /// real placement target (the popup tree only exists once open).</summary>
    private sealed class Harness : IDisposable
    {
        public required ShellModel Model { get; init; }
        public required StartMenu Menu { get; init; }
        public required Button Button { get; init; }
        public Window? Host { get; init; }

        /// <param name="inTree">bevel-vzku: host the StartMenu INSIDE the window, so its popup really opens
        /// and real focus exists to be lost. The older tests raise events straight on the popup root and
        /// don't need it.</param>
        public static async Task<Harness> OpenAsync(bool inTree = false)
        {
            var appEnv = new StubAppEnvironment(
                new InstalledApp("com.calc", "Calculator", null),
                new InstalledApp("com.cale", "Calendar", null),
                new InstalledApp("com.note", "Notepad", null),
                new InstalledApp("com.code", "Visual Studio Code", null));
            var model = new ShellModel(null, appEnv, null, usage: TestUsage.Scratch());
            model.Start();
            model.StartProgramsAsync();
            Bevel.TestSupport.Settle.Until(() => model.Programs.Count >= 4, "4 programs to load");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(4, model.Programs.Count);

            var menu = new StartMenu(programs: new StartMenuViewModel(model));
            var button = new Button { Content = "Start" };
            var host = new Window
            {
                SystemDecorations = SystemDecorations.None,
                Width = 500, Height = 400,
                Content = inTree ? new StackPanel { Children = { button, menu } } : button,
            };
            host.Show();
            Dispatcher.UIThread.RunJobs();
            await menu.OpenAsync(button);
            Dispatcher.UIThread.RunJobs();

            return new Harness { Model = model, Menu = menu, Button = button, Host = host };
        }

        public void Dispose()
        {
            Menu.Close();
            Host?.Close();
            Model.Dispose();
        }
    }
}
