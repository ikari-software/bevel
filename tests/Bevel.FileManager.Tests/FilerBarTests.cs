using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Bevel.FileManager.FileOperations;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>bevel-o6cc child 1: the Filer Bar host — ShowBar swaps the left column, the choice is
/// persisted, View &gt; Filer Bar is a radio submenu, and toolbar toggles close the active bar.</summary>
public sealed class FilerBarTests : IDisposable
{
    private readonly string _cfg = Path.Combine(Path.GetTempPath(), $"bevel-barcfg-{Guid.NewGuid():N}");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bevel-bar-{Guid.NewGuid():N}");

    public FilerBarTests()
    {
        Directory.CreateDirectory(_cfg);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_cfg, true); } catch { }
        try { Directory.Delete(_dir, true); } catch { }
    }

    private const BindingFlags NI = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public;
    private static T Field<T>(object o, string name)
        => (T)o.GetType().GetField(name, NI)!.GetValue(o)!;

    private async Task<(FileManagerWindow win, FileManagerController controller)> BuildWindow()
    {
        var settings = new SettingsService(_cfg);
        await settings.LoadAsync();
        var vfs = new VfsRoot();
        vfs.Register(new LocalFsProvider());
        var controller = new FileManagerController(vfs, new FileOperationService(vfs, new DefaultConflictHandler()));
        var win = new FileManagerWindow();
        win.SetVfsRoot(vfs);
        win.SetSettingsService(settings);
        win.SetController(controller, new VfsPath("file", _dir));
        win.Show();
        Dispatcher.UIThread.RunJobs();
        return (win, controller);
    }

    /// <summary>A pre-warmed window is built early and shown later; it must open with today's settings.</summary>
    [AvaloniaFact]
    public async Task A_window_built_earlier_catches_up_with_saved_settings()
    {
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "");
        var (win, _) = await BuildWindow();
        try
        {
            var settings = Field<ISettingsService>(win, "_settings");
            var items = Field<ItemView>(win, "ItemView");
            await settings.UpdateAsync(s =>
            {
                s.FilerBar = "Folders";
                s.FilerLeftPaneWidth = 333;
                s.DefaultViewMode = "Details";
                s.ShowHiddenFiles = true;
            });

            win.ReapplySettings();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("Folders", Field<FilerBar>(win, "FilerPane").Title);
            Assert.True(Field<FilerBar>(win, "FilerPane").IsVisible);
            Assert.Equal(333, Field<int>(win, "_leftPaneWidth"));
            Assert.Equal(ViewMode.Details, items.ViewMode);
            Assert.True(Field<(bool Hidden, bool Extensions)>(win, "_lastListingInputs").Hidden);
            Assert.True(settings.Current.FilerFolderViews is null or { Length: 0 }); // reading back saves nothing
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task ShowBar_swaps_the_pane_and_persists_the_choice()
    {
        var (win, _) = await BuildWindow();
        try
        {
            var bar = Field<FilerBar>(win, "FilerPane");
            var info = Field<InfoPane>(win, "InfoPane");

            win.ShowBar(FilerBarKind.Favorites);
            Dispatcher.UIThread.RunJobs();

            Assert.True(bar.IsVisible);
            Assert.False(info.IsVisible);
            Assert.Equal("Favorites", bar.Title);
            Assert.IsType<FavoritesBar>(bar.Content);

            var settings = Field<ISettingsService>(win, "_settings");
            DispatcherPump.PumpUntil(() => settings.Current.FilerBar == "Favorites");

            win.ShowBar(FilerBarKind.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(bar.IsVisible);
            Assert.True(info.IsVisible);              // None = the classic web-view pane
            DispatcherPump.PumpUntil(() => settings.Current.FilerBar == "None");
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Toolbar_toggle_swaps_bars_and_second_press_closes()
    {
        var (win, _) = await BuildWindow();
        try
        {
            var bar = Field<FilerBar>(win, "FilerPane");
            var toggle = typeof(FileManagerWindow)
                .GetMethod("ToggleBar", BindingFlags.NonPublic | BindingFlags.Instance)!;
            void Toggle(FilerBarKind k) => toggle.Invoke(win, new object[] { k });

            Toggle(FilerBarKind.Folders);
            Assert.Equal("Folders", bar.Title);
            Assert.IsType<FolderTreeView>(bar.Content);

            Toggle(FilerBarKind.Search);
            Assert.Equal("Search", bar.Title);
            Assert.IsType<SearchPane>(bar.Content);

            Toggle(FilerBarKind.Search);              // same bar -> back to the info pane
            Assert.False(bar.IsVisible);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task View_Filer_Bar_menu_is_a_radio_group_following_the_bar()
    {
        var (win, _) = await BuildWindow();
        try
        {
            var menu = Field<MenuBar>(win, "MenuBar").FilerBarMenu;
            var items = menu.Items.Cast<MenuItem>().ToList();
            Assert.Equal(5, items.Count);
            Assert.All(items, i => Assert.Equal(MenuItemToggleType.Radio, i.ToggleType));

            win.ShowBar(FilerBarKind.History);
            Dispatcher.UIThread.RunJobs();
            Assert.All(items, i => Assert.Equal((string)i.Header! == "_History", i.IsChecked));
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Renaming_a_favorite_folder_repoints_the_favorite()
    {
        var (win, _) = await BuildWindow();
        try
        {
            var settings = Field<ISettingsService>(win, "_settings");
            var favoriteDir = Path.Combine(_dir, "favorite");
            Directory.CreateDirectory(favoriteDir);
            var path = new VfsPath("file", favoriteDir);
            await settings.UpdateAsync(s => s.FilerFavorites = new[] { path.ToString() });

            var task = (Task)typeof(FileManagerWindow)
                .GetMethod("RenameFavoriteAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(win, new object[] { path, "renamed" })!;
            DispatcherPump.PumpUntil(task);

            var moved = VfsPath.Combine(new VfsPath("file", _dir), "renamed");
            Assert.True(Directory.Exists(moved.Value), moved.Value);
            Assert.False(Directory.Exists(favoriteDir));
            Assert.Equal(new[] { moved.ToString() }, settings.Current.FilerFavorites);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Window_records_navigated_folders_in_the_history_log()
    {
        var (win, controller) = await BuildWindow();
        try
        {
            var settings = Field<ISettingsService>(win, "_settings");
            var sub = Path.Combine(_dir, "sub");
            Directory.CreateDirectory(sub);

            controller.NavigateTo(new VfsPath("file", sub));
            DispatcherPump.PumpUntil(() => FilerHistory.Parse(settings.Current.FilerHistory)
                .Any(v => v.Path == new VfsPath("file", sub)));
            Assert.Contains(FilerHistory.Parse(settings.Current.FilerHistory),
                v => v.Path == new VfsPath("file", sub));
        }
        finally { win.Close(); }
    }
}
