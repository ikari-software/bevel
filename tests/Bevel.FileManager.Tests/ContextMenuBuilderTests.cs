using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Bevel.FileManager.Components;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>
/// Locks the context-menu shortcut hints (bevel-972 / review #19): gesture text passed to the
/// builder must surface as a parsed <see cref="KeyGesture"/> on the item — a regression here
/// renders the Win2000 menus without their right-aligned accelerator column.
/// </summary>
public sealed class ContextMenuBuilderTests
{
    private static MenuItem Item(ContextMenu menu, string header)
        => menu.Items.OfType<MenuItem>().First(m => (string?)m.Header == header);

    [AvaloniaFact]
    public void Item_menu_shows_accelerator_hints_for_gestured_entries()
    {
        var menu = ContextMenuBuilder.BuildItemMenu(FakeNode.File("a.txt"), new ContextMenuActions());

        Assert.Equal(Bevel.UI.CommandKey.Gesture(KeyGesture.Parse("Ctrl+X")), Item(menu, "Cu_t").InputGesture);
        Assert.Equal(Bevel.UI.CommandKey.Gesture(KeyGesture.Parse("Ctrl+C")), Item(menu, "_Copy").InputGesture);
        Assert.Equal(Bevel.UI.CommandKey.Gesture(KeyGesture.Parse("Delete")), Item(menu, "_Delete").InputGesture);
        Assert.Equal(KeyGesture.Parse("F2"), Item(menu, "R_name").InputGesture);
        Assert.Equal(KeyGesture.Parse("Alt+Enter"), Item(menu, "Propertie_s").InputGesture);
        Assert.Null(Item(menu, "Create _Shortcut").InputGesture); // no accelerator in Win2000
    }

    [AvaloniaFact]
    public void Folder_background_menu_shows_accelerator_hints_for_gestured_entries()
    {
        var menu = ContextMenuBuilder.BuildFolderBackgroundMenu(new ContextMenuActions());

        Assert.Equal(KeyGesture.Parse("F5"), Item(menu, "_Refresh").InputGesture);
        Assert.Equal(Bevel.UI.CommandKey.Gesture(KeyGesture.Parse("Ctrl+V")), Item(menu, "_Paste").InputGesture);
        Assert.Equal(Bevel.UI.CommandKey.Gesture(KeyGesture.Parse("Ctrl+Z")), Item(menu, "_Undo").InputGesture);
    }

    // ── Open With / Reveal (bevel-wxt) ─────────────────────────────────

    [AvaloniaFact]
    public void OpenWith_submenu_populates_lazily_and_routes_the_click()
    {
        var handlers = new List<OpenWithHandler>
        {
            new("TextEdit", "/System/Applications/TextEdit.app", null, IsDefault: true),
            new("Xcode", "/Applications/Xcode.app"),
        };
        OpenWithHandler? chosen = null;
        var actions = new ContextMenuActions
        {
            GetOpenWithHandlers = () => Task.FromResult<IReadOnlyList<OpenWithHandler>>(handlers),
            OpenWithApp = h => chosen = h,
        };

        var menu = ContextMenuBuilder.BuildItemMenu(FakeNode.File("a.txt"), actions);
        var openWith = Item(menu, "Open _With…");

        // Not populated until the submenu is first opened — only the placeholder holds the arrow.
        Assert.Single(openWith.Items.OfType<MenuItem>());

        openWith.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent));
        Dispatcher.UIThread.RunJobs();

        var apps = openWith.Items.OfType<MenuItem>().ToList();
        Assert.Equal(2, apps.Count);
        Assert.Equal("TextEdit (default)", (string?)apps[0].Header);   // default flagged and sorted first
        Assert.Equal("Xcode", (string?)apps[1].Header);

        apps[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal("Xcode", chosen?.AppName);
    }

    [AvaloniaFact]
    public void OpenWith_is_disabled_without_a_handler_source()
    {
        // No GetOpenWithHandlers wired → the submenu is inert (disabled, no placeholder children).
        var openWith = Item(ContextMenuBuilder.BuildItemMenu(FakeNode.File("a.txt"), new ContextMenuActions()), "Open _With…");
        Assert.False(openWith.IsEnabled);
    }

    [AvaloniaFact]
    public async Task File_menu_open_with_lists_handlers_for_the_selection()
    {
        // The menu-bar File ▸ Open With path shares PopulateOpenWith with the context menu, but the File
        // menu outlives selections, so it repopulates on every open (bevel-onyp item 4).
        var handlers = new List<OpenWithHandler>
        {
            new("TextEdit", "/System/Applications/TextEdit.app", null, IsDefault: true),
            new("Xcode", "/Applications/Xcode.app"),
        };
        OpenWithHandler? chosen = null;
        var actions = new ContextMenuActions
        {
            GetOpenWithHandlers = () => Task.FromResult<IReadOnlyList<OpenWithHandler>>(handlers),
            OpenWithApp = h => chosen = h,
        };

        var openWith = new MenuItem { Header = "Open _With…" };
        ContextMenuBuilder.PopulateOpenWith(openWith, isFolder: false, actions, repopulateEachOpen: true);
        Assert.True(openWith.IsEnabled);

        openWith.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, openWith.Items.OfType<MenuItem>().Count());
        Assert.Equal("TextEdit (default)", (string?)openWith.Items.OfType<MenuItem>().First().Header);

        openWith.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent));   // second open repopulates
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, openWith.Items.OfType<MenuItem>().Count());

        openWith.Items.OfType<MenuItem>().Last().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal("Xcode", chosen?.AppName);
    }

    [AvaloniaFact]
    public async Task File_menu_open_with_ignores_a_stale_completion_from_a_previous_selection()
    {
        var first = new TaskCompletionSource<IReadOnlyList<OpenWithHandler>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var recent = new List<OpenWithHandler> { new("TextEdit", "/System/Applications/TextEdit.app", null, IsDefault: true) };
        var calls = 0;
        var actions = new ContextMenuActions
        {
            GetOpenWithHandlers = () => ++calls == 1
                ? first.Task
                : Task.FromResult<IReadOnlyList<OpenWithHandler>>(recent),
            OpenWithApp = _ => { },
        };
        var openWith = new MenuItem { Header = "Open _With…" };
        ContextMenuBuilder.PopulateOpenWith(openWith, isFolder: false, actions, repopulateEachOpen: true);

        openWith.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent));   // selection A (slow)
        openWith.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent));   // selection B (fast)
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("TextEdit (default)", (string?)openWith.Items.OfType<MenuItem>().Single().Header);

        first.SetResult(new List<OpenWithHandler> { new("Xcode", "/Applications/Xcode.app") });
        await first.Task;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("TextEdit (default)", (string?)openWith.Items.OfType<MenuItem>().Single().Header);
    }

    [AvaloniaFact]
    public void File_menu_open_with_is_disabled_without_a_handler_source()
    {
        var openWith = new MenuItem { Header = "Open _With…" };
        ContextMenuBuilder.PopulateOpenWith(openWith, isFolder: false, new ContextMenuActions(), repopulateEachOpen: true);
        Assert.False(openWith.IsEnabled);
    }

    [AvaloniaTheory]
    [InlineData("Finder")]
    [InlineData("File Explorer")]
    public void Reveal_and_open_name_the_system_browser_and_are_enabled_only_when_wired(string browser)
    {
        var wired = ContextMenuBuilder.BuildItemMenu(FakeNode.File("a.txt"),
            new ContextMenuActions { FileBrowserName = browser, RevealInFileBrowser = () => { } });
        Assert.True(Item(wired, $"Reveal in _{browser}").IsEnabled);

        var bare = ContextMenuBuilder.BuildItemMenu(FakeNode.File("a.txt"),
            new ContextMenuActions { FileBrowserName = browser });
        Assert.False(Item(bare, $"Reveal in _{browser}").IsEnabled);

        var folder = ContextMenuBuilder.BuildFolderBackgroundMenu(
            new ContextMenuActions { FileBrowserName = browser, OpenLocationInFileBrowser = () => { } });
        Assert.True(Item(folder, $"_Open in {browser}").IsEnabled);
    }

    [Fact]
    public void Each_platform_names_the_browser_it_opens()
    {
        IFileOpener windows = new Bevel.Pal.Windows.WindowsFileOpener(), mac = new Bevel.Pal.MacOS.MacOSFileOpener();
        Assert.Equal("File Explorer", windows.FileBrowserName);
        Assert.Equal("Finder", mac.FileBrowserName);
    }
}
