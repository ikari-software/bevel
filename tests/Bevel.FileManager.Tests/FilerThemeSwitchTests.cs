using Avalonia.Controls;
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
}
