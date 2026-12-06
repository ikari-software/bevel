using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.UI;

namespace Bevel.FileManager.Components;

/// <summary>
/// The Filer's Favorites bar (bevel-o6cc child 3): the persisted <see cref="BevelSettings.FilerFavorites"/>
/// as a click-to-navigate list. Dragging a folder onto the bar adds it; each row's context menu
/// removes it or renames the underlying folder (the bar has no labels of its own — a favorite IS
/// its path, so a rename edits the folder the shortcut points at).
///
/// Every edit goes through <see cref="ISettingsService.UpdateAsync"/>, so the menu, info pane and
/// other Filer windows converge on the same list.
/// </summary>
public sealed class FavoritesBar : UserControl
{
    private readonly StackPanel _items = new() { Spacing = 1, Margin = new Thickness(2) };
    private ISettingsService? _settings;

    public FavoritesBar()
    {
        Content = new ScrollViewer { Content = _items };
        Refresh();   // the "no entries yet" hint is the empty state, even before a settings service arrives
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    /// <summary>Raised when a favorite is clicked; the window navigates.</summary>
    public event Action<VfsPath>? NavigateRequested;

    /// <summary>Raised for the context menu's Rename. The window owns the filesystem rename.</summary>
    public event Action<VfsPath, string>? RenameRequested;

    public void SetSettingsService(ISettingsService settings)
    {
        _settings = settings;
        Refresh();
    }

    /// <summary>Activation seam for tests/automation: raises the same navigation as a click.</summary>
    internal void Activate(VfsPath path) => NavigateRequested?.Invoke(path);

    public void Refresh()
    {
        _items.Children.Clear();
        var favorites = _settings?.Current.FilerFavorites ?? Array.Empty<string>();
        var shown = 0;
        foreach (var stored in favorites)
        {
            if (!VfsPath.TryParse(stored, out var path)) continue;   // hand-edited settings: skip, don't throw
            _items.Children.Add(BuildRow(stored, path));
            shown++;
        }
        if (shown == 0)
        {
            _items.Children.Add(new TextBlock
            {
                Text = "Drag a folder here, or press Ctrl+D.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Margin = new Thickness(6, 4),
                Opacity = 0.7,
            });
        }
    }

    private Control BuildRow(string stored, VfsPath path)
    {
        var label = Navigation.HistoryEntry.LabelFor(path);
        var text = new TextBlock { Text = label, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var glyph = new GlyphIcon { Glyph = "folder", Size = 16, Margin = new Thickness(0, 0, 6, 0) };
        var row = new DockPanel { Margin = new Thickness(2, 1), Background = Avalonia.Media.Brushes.Transparent };
        row.Children.Add(glyph);
        row.Children.Add(text);

        row.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
            NavigateRequested?.Invoke(path);
        };

        var rename = new MenuItem { Header = "Rename" };
        rename.Click += (_, _) => BeginRename(path, label, row, text);
        var remove = new MenuItem { Header = "Remove" };
        remove.Click += (_, _) => _ = RemoveAsync(stored);
        row.ContextMenu = new ContextMenu { Items = { rename, remove } };
        return row;
    }

    private void BeginRename(VfsPath path, string currentLabel, DockPanel row, Control label)
    {
        var box = new TextBox { Text = currentLabel, MinWidth = 80 };
        row.Children.Remove(label);
        row.Children.Add(box);
        box.Focus();
        box.SelectAll();

        void Cancel() => Refresh();
        void Commit()
        {
            var name = box.Text?.Trim();
            if (string.IsNullOrEmpty(name) || name == currentLabel) { Refresh(); return; }
            RenameRequested?.Invoke(path, name);
        }

        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
            else if (e.Key == Key.Escape) { Cancel(); e.Handled = true; }
        };
        box.LostFocus += (_, _) => Cancel();
    }

    private async Task RemoveAsync(string stored)
    {
        if (_settings is null) return;
        await _settings.UpdateAsync(s => s.FilerFavorites = FilerFavorites.Remove(s.FilerFavorites, stored));
        Refresh();
    }

    private static void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects &= DragDropEffects.Copy | DragDropEffects.Link;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var paths = ItemView.ResolveDropPaths(e.DataTransfer);
        if (paths is null || paths.Count == 0 || _settings is null) return;
        _ = AddPathsAsync(paths);
        e.Handled = true;
    }

    private async Task AddPathsAsync(IReadOnlyList<VfsPath> paths)
    {
        await _settings!.UpdateAsync(s =>
        {
            var list = s.FilerFavorites;
            foreach (var p in paths) list = FilerFavorites.Add(list, p.ToString());
            s.FilerFavorites = list;
        });
        Refresh();
    }
}
