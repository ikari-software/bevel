using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Bevel.FileManager.FileOperations;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>Leaving a theme that ships a Styles set makes Avalonia walk every logical child. The Filer bar once
/// hosted its own root grid inside itself, so that walk never ended and the Filer died of a stack overflow.</summary>
[Collection("TaskbarTheme")]
public sealed class FilerThemeSwitchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bevel-themeswitch").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private async Task<FileManagerWindow> Open()
    {
        var settings = new SettingsService(_dir);
        await settings.LoadAsync();
        var vfs = new VfsRoot();
        vfs.Register(new LocalFsProvider());
        var win = new FileManagerWindow();
        win.SetVfsRoot(vfs);
        win.SetSettingsService(settings);
        win.SetController(new FileManagerController(vfs, new FileOperationService(vfs, new DefaultConflictHandler())),
            new VfsPath("file", _dir));
        win.SetSearchService(new SearchService(vfs));
        win.Show();
        Dispatcher.UIThread.RunJobs();
        return win;
    }

    /// <summary>Fails on a loop instead of overflowing, which would take the whole test host down.</summary>
    private static void AssertNoLoop(ILogical node, HashSet<ILogical> ancestors)
    {
        Assert.True(ancestors.Add(node), $"{node.GetType().Name} is its own logical descendant");
        foreach (var child in node.LogicalChildren) AssertNoLoop(child, ancestors);
        ancestors.Remove(node);
    }

    [AvaloniaTheory]
    [InlineData(ThemeIds.Flat, ThemeIds.Blue2001)]
    [InlineData(ThemeIds.Pastel, ThemeIds.Blue2001)]
    [InlineData(ThemeIds.Blue2001, ThemeIds.Industrial1999)]
    public async Task An_open_filer_survives_leaving_a_theme(string from, string to)
    {
        FileManagerWindow? win = null;
        try
        {
            Assert.True(Bevel.UI.ThemeService.Apply(from));
            win = await Open();
            foreach (var kind in Enum.GetValues<FilerBarKind>())
            {
                win.ShowBar(kind);
                Dispatcher.UIThread.RunJobs();
                AssertNoLoop(win, new HashSet<ILogical>(ReferenceEqualityComparer.Instance));
            }

            Assert.True(Bevel.UI.ThemeService.Apply(to));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(to, Bevel.UI.ThemeService.Current);
        }
        finally
        {
            win?.Close();
            Bevel.UI.ThemeService.Apply(ThemeIds.Industrial1999);
        }
    }

    [AvaloniaFact]
    public async Task An_open_bar_shows_its_title_and_close_button()
    {
        var win = await Open();
        try
        {
            win.ShowBar(FilerBarKind.Favorites);
            Dispatcher.UIThread.RunJobs();

            var bar = win.GetVisualDescendants().OfType<FilerBar>().Single();
            var shown = bar.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible).ToList();
            Assert.Contains(shown, c => c is TextBlock { Name: "TitleLabel", Text: "Favorites" });
            Assert.Contains(shown, c => c is FavoritesBar);

            var close = Assert.IsType<Button>(Assert.Single(shown, c => c.Name == "CloseButton"));
            close.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.False(bar.IsVisible);
        }
        finally { win.Close(); }
    }

    /// <summary>
    /// A control type left out of the live contract in App.axaml keeps the previous theme's template, whose brushes
    /// left with that theme: the title bar buttons were still there and still worked, but nothing painted them.
    /// So after every switch, each control must use the template that a newly opened window gets.
    /// </summary>
    [AvaloniaFact]
    public async Task After_every_theme_switch_an_open_filer_uses_the_same_templates_as_a_new_one()
    {
        var s = new BevelSettings();
        void Switch(string id)
        {
            s.ThemeId = id;
            Assert.True(Bevel.UI.ThemeService.Apply(id));
            Bevel.UI.ThemeVariants.Apply(s);
            Dispatcher.UIThread.RunJobs();
        }
        // Thumbs get their template from the window that declares them, so no two windows share one.
        static ILookup<string, TemplatedControl> Parts(Window w) => w.GetVisualDescendants().OfType<TemplatedControl>()
            .Where(c => c is not Thumb).ToLookup(c => $"{c.GetType().Name}#{c.Name}");

        var stale = new List<string>();
        var menu = new ContextMenu { Items = { new MenuItem { Header = "Item" }, new Separator() } };
        var open = await Open();
        try
        {
            void ShowMenu(ContextMenu m)
            {
                m.Open(open);
                Dispatcher.UIThread.RunJobs();
                m.Close();
            }
            ShowMenu(menu);
            // Every switch from one theme to another, once each.
            foreach (var id in new[]
            {
                ThemeIds.Blue2001, ThemeIds.Industrial1999, ThemeIds.Flat, ThemeIds.Industrial1999, ThemeIds.Pastel, ThemeIds.Blue2001,
                ThemeIds.Flat, ThemeIds.Blue2001, ThemeIds.Pastel, ThemeIds.Flat, ThemeIds.Pastel, ThemeIds.Industrial1999,
            })
            {
                Switch(id);
                var fresh = await Open();
                try
                {
                    var expected = Parts(fresh);
                    stale.AddRange(Parts(open)
                        .Where(g => expected.Contains(g.Key) && g.Any(c => expected[g.Key].All(e => e.Template != c.Template)))
                        .Select(g => $"{g.Key} in {id}"));

                    foreach (var name in new[] { "PART_MinimizeButton", "PART_RestoreButton", "PART_CloseButton" })
                    {
                        var button = Assert.IsType<Button>(Assert.Single(Parts(open)[$"Button#{name}"]));
                        Assert.True(button.IsEffectivelyVisible && button.Bounds.Width > 0, $"{name} is not shown in {id}");
                        Assert.True(button.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
                            .Any(x => x.Stroke != null || x.Fill is { } fill && fill != Avalonia.Media.Brushes.Transparent), $"{name} has no glyph in {id}");
                    }

                    foreach (var window in new[] { open, fresh })
                        Assert.All(window.GetVisualDescendants().OfType<Separator>().Where(x => x.IsEffectivelyVisible),
                            x => Assert.True(x.Bounds.Height > x.Bounds.Width, $"toolbar separator is {x.Bounds.Size} in {id}"));

                    var newMenu = new ContextMenu { Items = { new MenuItem { Header = "Item" }, new Separator() } };
                    ShowMenu(newMenu);
                    ShowMenu(menu);
                    if (menu.Template != newMenu.Template) stale.Add($"ContextMenu in {id}");
                    if (((Separator)menu.Items[1]!).Template != ((Separator)newMenu.Items[1]!).Template) stale.Add($"Separator in {id}");
                }
                finally { fresh.Close(); }
            }
            Assert.Empty(stale);

            var minimize = (Button)Parts(open)["Button#PART_MinimizeButton"].Single();
            minimize.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(WindowState.Minimized, open.WindowState);
        }
        finally
        {
            open.Close();
            Switch(ThemeIds.Industrial1999);
        }
    }
}
