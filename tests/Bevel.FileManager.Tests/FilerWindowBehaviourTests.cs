using System.Reflection;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Bevel.FileManager.FileOperations;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.FileManager.Tests;

public sealed class FilerWindowBehaviourTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bevel-filer-").FullName;
    private readonly string _dir;
    private readonly SettingsService _settings;
    private readonly List<Window> _windows = new();

    public FilerWindowBehaviourTests()
    {
        _dir = Path.Combine(_root, "files");
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "a");
        _settings = new SettingsService(Directory.CreateDirectory(Path.Combine(_root, "cfg")).FullName);
    }

    public void Dispose()
    {
        foreach (var window in _windows) window.Close();
        try { Directory.Delete(_root, true); } catch { }
    }

    private static VfsPath F(string path) => new("file", path);
    private static T Part<T>(FileManagerWindow win, string name) where T : class
        => (T)typeof(FileManagerWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(win)!;
    private static object? Call(FileManagerWindow win, string name, params object?[] args)
        => typeof(FileManagerWindow).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(win, args);
    private static ItemView Items(FileManagerWindow win) => Part<ItemView>(win, "ItemView");
    private static void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    private static string? Text(FileManagerWindow win, string name) => Part<StatusBar>(win, "StatusBar").FindControl<TextBlock>(name)!.Text;

    private FileManagerWindow Build(bool show = true, IFileOpener? opener = null)
    {
        var vfs = new VfsRoot();
        vfs.Register(new LocalFsProvider());
        vfs.Register(new ComputerProvider());
        var win = new FileManagerWindow();
        _windows.Add(win);
        win.SetVfsRoot(vfs);
        win.SetSettingsService(_settings);
        if (opener is not null) win.SetFileOpener(opener);
        win.SetSearchService(new SearchService(vfs));
        win.SetController(new FileManagerController(vfs, new FileOperationService(vfs, new DefaultConflictHandler())), F(_dir));
        if (show) win.Show();
        DispatcherPump.PumpUntil(() => Items(win).HasItems);
        return win;
    }

    private static void Key_(FileManagerWindow win, Key key, KeyModifiers mods)
    {
        win.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = mods, Source = win });
        Dispatcher.UIThread.RunJobs();
    }

    private FilerVisit[] Visits() => FilerHistory.Parse(_settings.Current.FilerHistory).ToArray();

    private sealed class Opener : IFileOpener
    {
        public readonly List<(string Target, string Path)> Shortcuts = new();
        public Task OpenPathAsync(string path, CancellationToken ct = default) => Task.CompletedTask;
        public Task PreviewAsync(string path, CancellationToken ct = default) => Task.CompletedTask;
        public string FileBrowserName => "Finder";
        public string ShortcutExtension => ".lnk";
        public Task CreateShortcutAsync(string target, string shortcutPath, CancellationToken ct = default)
        {
            Shortcuts.Add((target, shortcutPath));
            return Task.CompletedTask;
        }
    }

    [AvaloniaFact]
    public void A_refresh_after_close_does_nothing()
    {
        var win = Build();
        var controller = win.ActiveController!;
        win.Close();
        controller.Refresh();
        win.ReloadWithCurrentOptions();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void View_shortcuts_change_the_view_and_the_menus_mark_it()
    {
        var win = Build();
        var menu = Part<MenuBar>(win, "MenuBar");
        Key_(win, Key.D3, KeyModifiers.Control | KeyModifiers.Shift);
        Assert.Equal(ViewMode.List, Items(win).ViewMode);
        Assert.True(menu.ViewList.IsChecked);
        Assert.True(Part<Toolbar>(win, "Toolbar").ViewList.IsChecked);

        Key_(win, Key.D4, KeyModifiers.Control | KeyModifiers.Shift);
        Assert.Equal(ViewMode.Details, Items(win).ViewMode);
        Assert.True(menu.ViewDetails.IsChecked);
        Assert.False(menu.ViewList.IsChecked);
    }

    [AvaloniaFact]
    public void Alt_Up_goes_to_the_parent_folder()
    {
        var win = Build();
        Part<Toolbar>(win, "Toolbar").UpButton.Focus();
        win.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Alt);
        Assert.Equal(F(_root), win.ActiveController!.CurrentDirectory);
    }

    [AvaloniaFact]
    public void Toolbar_and_status_bar_can_be_hidden_and_stay_hidden()
    {
        var win = Build();
        var menu = Part<MenuBar>(win, "MenuBar");
        Click(menu.ShowToolbar);
        Click(menu.ShowStatusBar);
        Assert.False(Part<Toolbar>(win, "Toolbar").IsVisible);
        Assert.False(menu.ShowStatusBar.IsChecked);
        DispatcherPump.PumpUntil(() => !_settings.Current.FilerShowToolbar && !_settings.Current.FilerShowStatusBar);

        var next = Build();
        Assert.False(Part<Toolbar>(next, "Toolbar").IsVisible);
        Assert.False(Part<StatusBar>(next, "StatusBar").IsVisible);
    }

    [AvaloniaFact]
    public void Picking_the_current_sort_column_again_does_not_reverse_it()
    {
        var win = Build();
        var arrange = Part<MenuBar>(win, "MenuBar").ArrangeIcons;
        MenuItem Entry(string header) => arrange.Items.OfType<MenuItem>().Single(i => (string)i.Header! == header);
        void Reopen() => Part<MenuBar>(win, "MenuBar").View.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent));

        Reopen();
        Assert.True(Entry("by _Name").IsChecked);
        Assert.True(Entry("_Ascending").IsChecked);
        Click(Entry("by _Name"));
        Assert.Equal(("Name", true), Items(win).SortState);
        Click(Entry("D_escending"));
        Click(Entry("by _Date"));
        Assert.Equal(("Modified", true), Items(win).SortState);
        Reopen();
        Assert.True(Entry("by _Date").IsChecked);
        Assert.False(Entry("by _Name").IsChecked);
    }

    [AvaloniaFact]
    public void Create_Shortcut_makes_one_in_the_current_folder()
    {
        var opener = new Opener();
        var win = Build(opener: opener);
        win.SelectInList(F(Path.Combine(_dir, "a.txt")));
        Click(Part<MenuBar>(win, "MenuBar").CreateShortcut);
        DispatcherPump.PumpUntil(() => opener.Shortcuts.Count > 0);
        Assert.Equal((Path.Combine(_dir, "a.txt"), Path.Combine(_dir, "a.txt - Shortcut.lnk")),
            (opener.Shortcuts[0].Target, Path.GetFullPath(opener.Shortcuts[0].Path)));
    }

    [AvaloniaFact]
    public void Context_menus_name_the_real_file_browser()
    {
        var win = Build(opener: new Opener());
        Assert.Equal("Finder", Part<ContextMenuActions>(win, "_contextActions").FileBrowserName);
    }

    [AvaloniaFact]
    public void Titles_use_native_paths_and_the_zone_is_a_place()
    {
        var win = Build();
        Assert.Equal($"Filer - {_dir}", win.Title);
        Assert.Equal(_dir, Part<AddressBar>(win, "AddressBar").AddressBox.Text);
        Assert.Equal("My Computer", Text(win, "NamespaceZoneText"));
    }

    [AvaloniaFact]
    public void The_folder_updates_and_keeps_its_view_while_the_search_bar_is_open()
    {
        var win = Build();
        win.ShowBar(FilerBarKind.Search);
        File.WriteAllText(Path.Combine(_dir, "new.txt"), "n");
        DispatcherPump.PumpUntil((Task)Call(win, "DebouncedReloadAsync", CancellationToken.None)!);
        win.SelectInList(F(Path.Combine(_dir, "new.txt")));
        Assert.Single(Items(win).SelectedItems);

        win.SetViewMode(ViewMode.List);
        DispatcherPump.PumpUntil(() => FolderViewStates.Find(_settings.Current.FilerFolderViews, F(_dir).ToString())?.ViewMode == "List");
    }

    [AvaloniaFact]
    public void A_folder_that_never_goes_quiet_is_still_reloaded()
    {
        var win = Build();
        File.WriteAllText(Path.Combine(_dir, "new.txt"), "n");
        var start = Environment.TickCount64;
        // Changes every few milliseconds, never a pause of 250 ms.
        DispatcherPump.PumpUntil(() =>
        {
            Call(win, "OnDirectoryChanged", (object?)null);
            win.SelectInList(F(Path.Combine(_dir, "new.txt")));
            return Items(win).SelectedItems.Count == 1;
        });
        Assert.True(Environment.TickCount64 - start < 8000);
    }

    [AvaloniaFact]
    public void A_background_change_keeps_the_details_of_the_selected_file()
    {
        var win = Build();
        win.SelectInList(F(Path.Combine(_dir, "a.txt")));
        File.WriteAllText(Path.Combine(_dir, "other.txt"), "o");
        DispatcherPump.PumpUntil((Task)Call(win, "DebouncedReloadAsync", CancellationToken.None)!);

        Assert.Equal("a.txt", Part<InfoPane>(win, "InfoPane").Title);
        Assert.Equal("1 object selected", Text(win, "ObjectCountText"));
        Items(win).SelectPaths([]);
        Assert.Equal("3 object(s)", Text(win, "ObjectCountText"));
    }

    [AvaloniaFact]
    public void Only_folders_that_opened_are_history()
    {
        var win = Build();
        DispatcherPump.PumpUntil(() => Visits().Length == 1);
        win.ActiveController!.NavigateTo(F(Path.Combine(_dir, "missing")));
        DispatcherPump.PumpUntil(() => Text(win, "ObjectCountText") == "This folder no longer exists.");
        win.ActiveController!.NavigateTo(F(Path.Combine(_dir, "sub")));
        DispatcherPump.PumpUntil(() => Visits().Length == 2);
        Assert.Equal(new[] { F(Path.Combine(_dir, "sub")), F(_dir) }, Visits().Select(v => v.Path));
    }

    [AvaloniaFact]
    public void A_prepared_window_starts_its_history_when_it_is_shown()
    {
        var win = Build(show: false);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(Visits());

        win.ActiveController!.StartAt(F(Path.Combine(_dir, "sub")));
        win.Show();
        DispatcherPump.PumpUntil(() => Visits().Length > 0);
        Assert.Equal(F(Path.Combine(_dir, "sub")), Assert.Single(Visits()).Path);
        Assert.False(win.ActiveController.CanGoBack);
    }

    [AvaloniaFact]
    public async Task Renaming_an_open_favorite_takes_tabs_and_favorites_along()
    {
        var win = Build();
        var old = F(Path.Combine(_dir, "sub"));
        var inner = VfsPath.Combine(old, "inner");
        Directory.CreateDirectory(inner.Value);
        await _settings.UpdateAsync(s => s.FilerFavorites = [old.ToString(), inner.ToString()]);
        win.ActiveController!.NavigateTo(old);
        win.NewTab();
        win.ActiveController!.NavigateTo(inner);
        Dispatcher.UIThread.RunJobs();

        DispatcherPump.PumpUntil((Task)Call(win, "RenameFavoriteAsync", old, "Work")!);

        var moved = F(Path.Combine(_dir, "Work"));
        Assert.Equal(VfsPath.Combine(moved, "inner"), win.ActiveController!.CurrentDirectory);
        Assert.Equal(new[] { moved.ToString(), VfsPath.Combine(moved, "inner").ToString() }, _settings.Current.FilerFavorites);
        win.SwitchToTab(0);
        Assert.Equal(moved, win.ActiveController!.CurrentDirectory);
        DispatcherPump.PumpUntil(() => Items(win).HasItems);
    }

    [AvaloniaFact]
    public void Ctrl_Tab_goes_round_the_tabs()
    {
        var win = Build();
        win.NewTab();
        win.NewTab();
        Items(win).Focus();
        win.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Control);
        Assert.Equal(0, win.ActiveTabIndex);
        win.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.Equal(2, win.ActiveTabIndex);
        win.KeyPressQwerty(PhysicalKey.PageUp, RawInputModifiers.Control);
        Assert.Equal(1, win.ActiveTabIndex);
    }

    [AvaloniaFact]
    public async Task F6_reaches_the_bar_that_is_open()
    {
        await _settings.UpdateAsync(s => s.FilerFavorites = [F(Path.Combine(_dir, "sub")).ToString()]);
        var win = Build();
        win.ShowBar(FilerBarKind.Favorites);
        Dispatcher.UIThread.RunJobs();
        Items(win).Focus();

        win.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None);
        Assert.True(Part<AddressBar>(win, "AddressBar").IsKeyboardFocusWithin);
        win.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None);
        var row = Assert.IsType<BarRow>(win.FocusManager!.GetFocusedElement());
        Assert.Equal(AutomationControlType.ListItem, ControlAutomationPeer.CreatePeerForElement(row).GetAutomationControlType());

        win.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Equal(F(Path.Combine(_dir, "sub")), win.ActiveController!.CurrentDirectory);
    }

    [AvaloniaFact]
    public async Task A_row_focused_from_the_keyboard_shows_a_focus_rectangle()
    {
        await _settings.UpdateAsync(s => s.FilerFavorites = [F(Path.Combine(_dir, "sub")).ToString()]);
        var win = Build();
        win.ShowBar(FilerBarKind.Favorites);
        Dispatcher.UIThread.RunJobs();
        var row = win.GetVisualDescendants().OfType<BarRow>().First();
        row.Focus(NavigationMethod.Tab);
        Dispatcher.UIThread.RunJobs();
        Assert.True(row.IsFocused);
        var layer = Avalonia.Controls.Primitives.AdornerLayer.GetAdornerLayer(row);
        Assert.NotNull(layer);
        var ring = layer.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Rectangle>().FirstOrDefault(r => r.StrokeDashArray is not null);
        Assert.NotNull(ring);
        Assert.NotNull(ring.Stroke);
        Assert.True(ring.Bounds.Width > 20, ring.Bounds.ToString());
    }

    [AvaloniaFact]
    public void The_Undo_button_works_when_there_is_something_to_undo()
    {
        var win = Build();
        var undo = Part<Toolbar>(win, "Toolbar").Undo;
        Assert.False(undo.IsEnabled);
        DispatcherPump.PumpUntil(win.ActiveController!.RenameAsync(F(Path.Combine(_dir, "a.txt")), "b.txt"));
        DispatcherPump.PumpUntil(() => undo.IsEnabled);
        undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        DispatcherPump.PumpUntil(() => File.Exists(Path.Combine(_dir, "a.txt")));
        DispatcherPump.PumpUntil(() => !undo.IsEnabled);
    }

    [AvaloniaFact]
    public void Every_menu_command_has_something_behind_it()
    {
        var win = Build();
        var click = typeof(Interactive).GetField("_eventHandlers", BindingFlags.NonPublic | BindingFlags.Instance)!;
        bool Wired(MenuItem item) => click.GetValue(item) is System.Collections.IDictionary handlers && handlers.Contains(MenuItem.ClickEvent);
        var dead = Part<MenuBar>(win, "MenuBar").GetLogicalDescendants().OfType<MenuItem>()
            .Where(i => i.Items.Count == 0 && i.IsEnabled && !Wired(i)).Select(i => i.Header?.ToString());
        Assert.Empty(dead);
    }

    [AvaloniaFact]
    public void Unchanged_bars_are_not_rebuilt()
    {
        var win = Build();
        win.ShowBar(FilerBarKind.History);
        DispatcherPump.PumpUntil(() => Part<HistoryBar>(win, "_historyBar").GetLogicalDescendants().OfType<BarRow>().Any());
        var row = Part<HistoryBar>(win, "_historyBar").GetLogicalDescendants().OfType<BarRow>().First();
        win.ApplyFolderOptions();
        Assert.Same(row, Part<HistoryBar>(win, "_historyBar").GetLogicalDescendants().OfType<BarRow>().First());

        row.ContextMenu!.Items.OfType<MenuItem>().Single(i => (string)i.Header! == "Clear History")
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        DispatcherPump.PumpUntil(() => _settings.Current.FilerHistory.Length == 0);
    }

    [AvaloniaFact]
    public void A_settings_change_does_not_end_an_inline_rename()
    {
        var bar = new FavoritesBar();
        var settings = new LateSettings();
        settings.Current.FilerFavorites = [F(_dir).ToString()];
        bar.SetSettingsService(settings);
        Host(bar);
        Click(bar.GetLogicalDescendants().OfType<BarRow>().Single().ContextMenu!.Items.OfType<MenuItem>().First());
        var box = bar.GetVisualDescendants().OfType<TextBox>().Single();
        box.Text = "typed";

        settings.Current.FilerFavorites = [F(_dir).ToString(), F(_root).ToString()];
        bar.Refresh();
        Assert.Same(box, bar.GetVisualDescendants().OfType<TextBox>().Single());
    }

    [AvaloniaFact]
    public void Files_cannot_be_dropped_on_the_favorites()
    {
        var bar = new FavoritesBar();
        bar.SetSettingsService(_settings);
        Host(bar);
        var transfer = ItemView.BuildDragTransfer(new[]
            { ItemViewDragDropTests.FakeStorageItem.File(new Uri(Path.Combine(_dir, "a.txt")).AbsoluteUri) });
        var over = new DragEventArgs(DragDrop.DragOverEvent, transfer, bar, new Point(2, 2), KeyModifiers.None)
            { DragEffects = DragDropEffects.Copy };
        bar.RaiseEvent(over);
        Assert.Equal(DragDropEffects.None, over.DragEffects);
        bar.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, transfer, bar, new Point(2, 2), KeyModifiers.None));
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(_settings.Current.FilerFavorites);
    }

    [AvaloniaFact]
    public void Organize_Favorites_acts_on_what_it_shows()
    {
        var settings = new LateSettings();
        settings.Current.FilerFavorites = ["vfs://file//a", "vfs://file//b", "vfs://file//c"];
        var dialog = new OrganizeFavoritesDialog(settings);
        _windows.Add(dialog);
        dialog.Show();
        dialog.List.SelectedIndex = 1;
        dialog.RemoveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        // The core has not answered yet: the entry is gone and the next one is selected.
        Assert.Equal(new[] { "vfs://file//a", "vfs://file//c" }, dialog.List.ItemsSource!.Cast<string>());
        Assert.Equal(1, dialog.List.SelectedIndex);
        dialog.UpButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        settings.Publish();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { "vfs://file//c", "vfs://file//a" }, settings.Current.FilerFavorites);
        Assert.Equal(settings.Current.FilerFavorites, dialog.List.ItemsSource!.Cast<string>());

        settings.Fail = true;
        dialog.RemoveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, dialog.List.ItemCount);
    }

    [AvaloniaFact]
    public void Folder_Options_stays_open_when_saving_fails()
    {
        var dialog = new FolderOptionsWindow(new LateSettings { Fail = true });
        _windows.Add(dialog);
        dialog.Show();
        dialog.FindControl<Button>("OkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.True(dialog.IsVisible);
        Assert.IsType<MessageDialog>(Assert.Single(dialog.OwnedWindows)).Close();
    }

    [AvaloniaFact]
    public void Info_pane_tasks_run_on_a_left_click_only()
    {
        var runs = 0;
        var pane = new InfoPane { Style = InfoPaneStyle.Navigation2006 };
        pane.AddTask("Delete this item", () => runs++);
        var win = Host(pane);
        var row = pane.GetVisualDescendants().OfType<Border>().Single(b => b.Tag is Action);
        var at = row.TranslatePoint(new Point(8, 8), win)!.Value;

        win.MouseDown(at, MouseButton.Right);
        win.MouseUp(at, MouseButton.Right);
        win.MouseDown(at, MouseButton.Middle);
        win.MouseUp(at, MouseButton.Middle);
        win.MouseDown(at, MouseButton.Left);
        win.MouseMove(at + new Point(0, 200));
        win.MouseUp(at + new Point(0, 200), MouseButton.Left);
        Assert.Equal(0, runs);
        win.MouseDown(at, MouseButton.Left);
        win.MouseUp(at, MouseButton.Left);
        Assert.Equal(1, runs);
    }

    [AvaloniaFact]
    public void Enter_after_a_trailing_separator_opens_the_typed_folder()
    {
        var vfs = new VfsRoot();
        vfs.Register(new LocalFsProvider());
        var bar = new AddressBar();
        bar.SetVfsRoot(vfs);
        Host(bar);
        var opened = new List<string>();
        bar.AddressNavigated += (_, path) => opened.Add(path);
        void Type(string text)
        {
            bar.BeginEdit();
            bar.AddressBox.Text = text;
            DispatcherPump.PumpUntil(() => bar.SuggestionsPopup.IsOpen);
            bar.AddressBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        }

        var typed = _dir + Path.DirectorySeparatorChar;
        Type(typed);
        Type(_dir);   // a complete name matches its own suggestion
        Assert.Equal(new[] { typed, _dir }, opened);
    }

    [AvaloniaFact]
    public void Tabs_that_do_not_fit_scroll_and_the_active_one_is_in_view()
    {
        var strip = new TabStrip();
        var win = Host(strip);
        var selected = new List<Guid>();
        strip.TabSelected += id => { selected.Add(id); strip.SetActive(id); };
        var ids = Enumerable.Range(0, 8).Select(i => strip.AddTab($"A folder with a rather long name {i}")).ToList();
        strip.SetActive(ids[^1]);
        DispatcherPump.PumpUntil(() => strip.ScrollButtons.IsVisible && InView(7));

        var tabs = strip.GetVisualDescendants().OfType<StripTab>().ToList();
        var peer = ControlAutomationPeer.CreatePeerForElement(tabs[7]);
        Assert.Equal(AutomationControlType.TabItem, peer.GetAutomationControlType());
        Assert.True(((ISelectionItemProvider)peer).IsSelected);

        tabs[7].Focus(NavigationMethod.Tab);
        win.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None);
        Assert.Equal(new[] { ids[0] }, selected);
        Assert.True(tabs[0].IsFocused);
        DispatcherPump.PumpUntil(() => InView(0));

        foreach (var id in ids.Skip(1)) strip.RemoveTab(id);
        DispatcherPump.PumpUntil(() => !strip.ScrollButtons.IsVisible);

        bool InView(int i)
        {
            var tab = strip.GetVisualDescendants().OfType<StripTab>().ElementAt(i);
            var x = tab.TranslatePoint(default, strip.TabsScroller)?.X ?? -1;
            return x >= -0.5 && x + tab.Bounds.Width <= strip.TabsScroller.Bounds.Width + 0.5;
        }
    }

    private Window Host(Control content)
    {
        var window = new Window { Content = content, Width = 400, Height = 400 };
        _windows.Add(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }
}
