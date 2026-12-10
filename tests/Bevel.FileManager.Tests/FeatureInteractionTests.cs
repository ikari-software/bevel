using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.FileManager;
using Bevel.FileManager.Components;
using Bevel.FileManager.FileOperations;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>
/// Headless interaction tests for the four features wired into FileManagerWindow (Search,
/// History, New Window, Move/Copy To Folder). The service/dialog logic is unit-tested elsewhere;
/// these exercise the WINDOW-level glue by driving its handlers directly (the window isn't shown
/// — same reflection-driven approach as FileManagerWindowTreeTests).
/// </summary>
public sealed class FeatureInteractionTests : IDisposable
{
    private readonly string _dir;
    private readonly string _sub;

    public FeatureInteractionTests()
    {
        // Canonical '/' form (what VfsPath.Value always is); '/' is a valid separator for .NET file I/O on Windows.
        _dir = Path.Combine(Path.GetTempPath(), $"bevel-feat-{Guid.NewGuid():N}").Replace('\\', '/');
        _sub = Path.Combine(_dir, "sub").Replace('\\', '/');
        Directory.CreateDirectory(_sub);
        File.WriteAllText(Path.Combine(_dir, "apple.txt"), "a");
        File.WriteAllText(Path.Combine(_dir, "banana.txt"), "b");
        File.WriteAllText(Path.Combine(_dir, "cherry.png"), "c");
        File.WriteAllText(Path.Combine(_sub, "deep-apple.txt"), "d"); // recursive-match target
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ── reflection helpers (window internals are private) ────────────────
    private const BindingFlags NI = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public;
    private static object? Field(object o, string name)
        => o.GetType().GetField(name, NI)!.GetValue(o);
    private static object? Call(object o, string name, params object?[] args)
        => o.GetType().GetMethod(name, NI)!.Invoke(o, args);

    private static (FileManagerWindow win, FileManagerController controller, VfsRoot vfs) BuildWindow(string dir)
    {
        var vfs = new VfsRoot();
        vfs.Register(new LocalFsProvider());
        var controller = new FileManagerController(vfs, new FileOperationService(vfs, new DefaultConflictHandler()));
        var win = new FileManagerWindow();
        win.SetVfsRoot(vfs);
        win.SetController(controller);
        win.SetSearchService(new SearchService(vfs));
        controller.NavigateTo(new VfsPath("file", dir));
        // NavigateTo starts the listing through an async void handler; it reads on the pool and
        // lands in batches (bevel-so27), so wait for the rows rather than a fixed pump count.
        DispatcherPump.PumpUntil(() => Rows(win).Length > 0);
        return (win, controller, vfs);
    }

    // Search results and refreshes arrive asynchronously; DispatcherPump fails the test on its deadline
    // instead of letting it assert against a half-populated list.
    private static void WaitUntil(Func<bool> cond) => DispatcherPump.PumpUntil(cond);

    private static string[] Rows(FileManagerWindow win)
    {
        var iv = (ItemView)Field(win, "ItemView")!;
        return (iv.ItemsControl.ItemsSource as IEnumerable)?
            .Cast<ItemViewModel>().Select(v => v.DisplayName).ToArray() ?? Array.Empty<string>();
    }

    // ── Search ───────────────────────────────────────────────────────────
    [AvaloniaFact]
    public void Search_populates_the_list_with_recursive_name_matches()
    {
        var (win, _, _) = BuildWindow(_dir);

        Call(win, "OnSearchRequested", null, "apple");           // the SearchPane.SearchRequested path
        WaitUntil(() => Rows(win).Contains("deep-apple.txt"));

        var rows = Rows(win);
        Assert.Contains("apple.txt", rows);
        Assert.Contains("deep-apple.txt", rows);                  // found one level deep
        Assert.DoesNotContain("banana.txt", rows);
        Assert.DoesNotContain("cherry.png", rows);
    }

    [AvaloniaFact]
    public void Toggling_the_search_pane_shows_hides_and_close_restores_the_listing()
    {
        var (win, _, _) = BuildWindow(_dir);
        var bar = (Control)Field(win, "FilerPane")!;

        // bevel-o6cc child 4: Search is a Filer Bar now — the same SearchPane, hosted by FilerPane;
        // the bar's visibility is what the toggle controls.
        Assert.False(bar.IsVisible);
        Call(win, "ToggleSearchPane");
        Assert.True(bar.IsVisible);
        Assert.Equal("Search", ((FilerBar)bar).Title);

        Call(win, "OnSearchRequested", null, "apple");
        WaitUntil(() => Rows(win).Contains("apple.txt") && !Rows(win).Contains("banana.txt"));

        Call(win, "ToggleSearchPane");                            // close -> controller.Refresh reloads the folder
        Assert.False(bar.IsVisible);
        WaitUntil(() => Rows(win).Contains("banana.txt"));
        Assert.Contains("banana.txt", Rows(win));                 // full directory listing is back
    }

    [AvaloniaFact]
    public void BeginSearch_opens_the_search_bar_with_the_shared_pane()
    {
        var (win, _, _) = BuildWindow(_dir);
        var pane = (SearchPane)Field(win, "SearchPane")!;
        var bar = (FilerBar)Field(win, "FilerPane")!;

        Assert.False(pane.ShowHeader);           // the FilerBar title is the header; no duplicate
        win.BeginSearch();
        Dispatcher.UIThread.RunJobs();

        Assert.True(bar.IsVisible);
        Assert.Same(pane, bar.Content);
        Assert.Equal("Search", bar.Title);
    }

    [AvaloniaFact]
    public async Task Watcher_reload_does_not_replace_search_results()
    {
        var (win, _, _) = BuildWindow(_dir);
        Call(win, "OnSearchRequested", null, "apple");
        WaitUntil(() => Rows(win).Contains("deep-apple.txt"));
        Assert.DoesNotContain("banana.txt", Rows(win));

        // A watcher debounce fires while the search results are on screen (search started via the
        // SearchRequested event, not by toggling the pane — IsVisible alone doesn't cover this).
        var reload = (Task)Call(win, "DebouncedReloadAsync", CancellationToken.None)!;
        await reload;

        Assert.Contains("apple.txt", Rows(win));
        Assert.DoesNotContain("banana.txt", Rows(win));   // folder listing must not paint over results
    }

    [AvaloniaFact]
    public async Task Left_pane_width_persists_and_restores()
    {
        var cfg = Path.Combine(Path.GetTempPath(), $"bevel-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(cfg);
        try
        {
            using var settings = new SettingsService(cfg);
            await settings.LoadAsync();
            var (win, _, _) = BuildWindow(_dir);
            win.SetSettingsService(settings);
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var splitter = (Control)Field(win, "LeftSplitter")!;
            var startWidth = (int)Field(win, "_leftPaneWidth")!;
            var grab = splitter.TranslatePoint(new Point(2, 20), win)!.Value;
            win.MouseDown(grab, MouseButton.Left);
            win.MouseMove(new Point(grab.X + 40, grab.Y));
            win.MouseUp(new Point(grab.X + 40, grab.Y), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var expected = startWidth + 40;
            Assert.Equal(expected, (int)Field(win, "_leftPaneWidth")!);
            DispatcherPump.PumpUntil(() => settings.Current.FilerLeftPaneWidth == expected);   // write completes
            await settings.SaveAsync();

            var restored = new FileManagerWindow();
            restored.SetSettingsService(settings);
            Assert.Equal(expected, (int)Field(restored, "_leftPaneWidth")!);
        }
        finally { Directory.Delete(cfg, recursive: true); }
    }

    // ── History ───────────────────────────────────────────────────────────
    [AvaloniaFact]
    public void History_flyout_lists_visited_folders_current_is_bold_and_clicking_jumps()
    {
        var (win, controller, _) = BuildWindow(_dir);
        controller.NavigateTo(new VfsPath("file", _sub));         // history now includes _dir then _sub
        DispatcherPump.PumpUntil(() => Rows(win).SequenceEqual(new[] { "deep-apple.txt" }));

        var flyout = (MenuFlyout)Call(win, "BuildHistoryFlyout")!;
        var items = flyout.Items.Cast<MenuItem>().ToList();

        Assert.True(items.Count >= 2);
        Assert.Equal(FontWeight.Bold, items[^1].FontWeight);      // current directory (sub) is bold
        Assert.All(items.Take(items.Count - 1), i => Assert.Equal(FontWeight.Normal, i.FontWeight));

        var dirLabel = new VfsPath("file", _dir).FileName;
        var dirItem = items.Single(i => (string)i.Header! == dirLabel);
        dirItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        Assert.Equal(_dir, controller.CurrentDirectory.Value);    // jumped back to _dir
    }

    // ── New Window ─────────────────────────────────────────────────────────
    [AvaloniaFact]
    public void NewWindow_raises_NewWindowRequested_with_the_current_directory()
    {
        var (win, _, _) = BuildWindow(_dir);

        VfsPath? captured = null;
        void Handler(VfsPath p) => captured = p;
        FileManagerWindow.NewWindowRequested += Handler;
        try
        {
            win.NewWindow();
            Assert.Equal(_dir, captured?.Value);
        }
        finally { FileManagerWindow.NewWindowRequested -= Handler; }
    }

    // ── Move/Copy To Folder ─────────────────────────────────────────────────
    [AvaloniaFact]
    public async Task FolderPicker_selection_plus_controller_move_relocates_the_file()
    {
        // The modal dialog can't be driven headlessly, so exercise the two pieces the window
        // glues: pick a destination via the dialog's (internal) selection logic, then run the
        // same controller.MoveAsync the window would run.
        var vfs = new VfsRoot();
        vfs.Register(new LocalFsProvider());
        var controller = new FileManagerController(vfs, new FileOperationService(vfs, new DefaultConflictHandler()));

        var dialog = new FolderPickerDialog(vfs, new VfsPath("file", _dir), "Move Items");
        var root = (TreeViewItem)dialog.Tree.Items.Single()!;
        DispatcherPump.PumpUntil(dialog.ExpandTreeNodeAsync(root));

        var subNode = root.Items.OfType<TreeViewItem>().Single(t => (t.Header as string) == "sub");
        dialog.SelectNode(subNode);
        var dest = dialog.ConfirmSelection();
        Assert.NotNull(dest);

        var apple = new VfsPath("file", Path.Combine(_dir, "apple.txt"));
        await controller.MoveAsync(new[] { apple }, dest!.Value);

        Assert.True(File.Exists(Path.Combine(_sub, "apple.txt")));
        Assert.False(File.Exists(Path.Combine(_dir, "apple.txt")));
    }

    [AvaloniaFact]
    public async Task MoveToFolder_with_no_selection_is_a_safe_noop()
    {
        var (win, controller, _) = BuildWindow(_dir);

        // Nothing selected -> the handler returns before opening any (blocking) modal.
        await (Task)Call(win, "MoveOrCopyToFolderAsync", true)!;

        Assert.Empty(controller.Selection);
        Assert.True(File.Exists(Path.Combine(_dir, "apple.txt")));  // nothing moved
    }
}
