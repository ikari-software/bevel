using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>bevel-o6cc child 3: the Favorites bar reads the persisted list, navigates on click,
/// adds a folder dropped on it, and removes through the row context menu.</summary>
public sealed class FavoritesBarTests : IDisposable
{
    private readonly string _cfg = Path.Combine(Path.GetTempPath(), $"bevel-favbar-{Guid.NewGuid():N}");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bevel-favbar-dir-{Guid.NewGuid():N}");

    public FavoritesBarTests()
    {
        Directory.CreateDirectory(_cfg);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_cfg, true); } catch { }
        try { Directory.Delete(_dir, true); } catch { }
    }

    private async Task<(FavoritesBar bar, SettingsService settings)> Build()
    {
        var settings = new SettingsService(_cfg);
        await settings.LoadAsync();
        await settings.UpdateAsync(s => s.FilerFavorites = new[] { new VfsPath("file", _dir).ToString() });
        var bar = new FavoritesBar();
        bar.SetSettingsService(settings);
        var window = new Window { Content = bar, Width = 260, Height = 400 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (bar, settings);
    }

    [AvaloniaFact]
    public async Task Shows_the_favorite_and_raises_navigation_on_activate()
    {
        var (bar, _) = await Build();
        var path = new VfsPath("file", _dir);
        VfsPath? requested = null;
        bar.NavigateRequested += p => requested = p;

        Assert.Contains(bar.GetLogicalDescendants().OfType<TextBlock>(),
            t => t.Text == Navigation.HistoryEntry.LabelFor(path));
        bar.Activate(path);
        Assert.Equal(path, requested);
    }

    [AvaloniaFact]
    public async Task Drop_adds_a_folder_to_the_favorites()
    {
        var (bar, settings) = await Build();
        var droppedDir = Path.Combine(_dir, "dropped");
        Directory.CreateDirectory(droppedDir);
        var transfer = ItemView.BuildDragTransfer(new[]
        {
            ItemViewDragDropTests.FakeStorageItem.Folder(new Uri("file://" + droppedDir).AbsoluteUri),
        });
        var args = new DragEventArgs(DragDrop.DropEvent, transfer, bar, new Point(2, 2), KeyModifiers.None)
        {
            DragEffects = DragDropEffects.Copy,
        };
        bar.RaiseEvent(args);

        var dropped = new VfsPath("file", droppedDir).ToString();
        DispatcherPump.PumpUntil(() => settings.Current.FilerFavorites.Contains(dropped));
        Assert.Equal(new[] { new VfsPath("file", _dir).ToString(), dropped }, settings.Current.FilerFavorites);
    }

    [AvaloniaFact]
    public async Task Context_menu_remove_updates_the_setting()
    {
        var (bar, settings) = await Build();
        var row = bar.GetLogicalDescendants().OfType<DockPanel>()
            .First(d => d.ContextMenu is not null);
        var remove = row.ContextMenu!.Items.OfType<MenuItem>()
            .Single(i => (string?)i.Header == "Remove");
        remove.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        DispatcherPump.PumpUntil(() => settings.Current.FilerFavorites.Length == 0);
        Assert.Empty(settings.Current.FilerFavorites);
    }
}
