using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.FileManager.Navigation;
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
    private readonly StackPanel _items = BarRow.CreateList("Favorites");
    private ISettingsService? _settings;
    private string[]? _shown;
    private bool _renaming;

    public FavoritesBar()
    {
        Content = new ScrollViewer { Content = _items };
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

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Refresh();
    }

    /// <summary>Shows the current favorites. Does nothing while the bar is hidden (showing it refreshes it),
    /// while a name is being edited, or when the list has not changed: every settings change in any window
    /// calls this.</summary>
    public void Refresh()
    {
        if (_renaming || !this.IsAttachedToVisualTree()) return;
        var favorites = _settings?.Current.FilerFavorites ?? Array.Empty<string>();
        if (_shown is not null && _shown.AsSpan().SequenceEqual(favorites)) return;
        _shown = favorites.ToArray();

        BarRow.Rebuild(_items, () => Fill(favorites));
    }

    private void Fill(string[] favorites)
    {
        var valid = favorites.Where(f => VfsPath.TryParse(f, out _)).ToArray();   // hand-edited settings: skip, don't throw
        var paths = valid.Select(VfsPath.Parse).ToArray();
        var labels = FilerPaths.LabelsFor(paths);
        for (var i = 0; i < valid.Length; i++)
            _items.Children.Add(BuildRow(valid[i], paths[i], labels[i]));
        if (valid.Length == 0)
        {
            _items.Children.Add(new TextBlock
            {
                Text = Bevel.UI.CommandKey.Text("Drag a folder here, or press Ctrl+D."),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Margin = new Thickness(6, 4),
                Opacity = 0.7,
            });
        }
    }

    private Control BuildRow(string stored, VfsPath path, string label)
    {
        var text = new TextBlock { Text = label, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var glyph = new GlyphIcon { Glyph = "folder", Size = 16, Margin = new Thickness(0, 0, 6, 0) };
        var row = new BarRow(label, FilerPaths.Full(path),
            () => NavigateRequested?.Invoke(path), () => _ = RemoveAsync(stored));
        row.Children.Add(glyph);
        row.Children.Add(text);

        var rename = new MenuItem { Header = "Rename" };
        rename.Click += (_, _) => BeginRename(path, row, text);
        var remove = new MenuItem { Header = "Remove" };
        remove.Click += (_, _) => _ = RemoveAsync(stored);
        row.ContextMenu = new ContextMenu { Items = { rename, remove } };
        return row;
    }

    private void BeginRename(VfsPath path, DockPanel row, Control label)
    {
        _renaming = true;
        var currentLabel = path.FileName;
        var box = new TextBox { Text = currentLabel, MinWidth = 80 };
        row.Children.Remove(label);
        row.Children.Add(box);
        box.Focus();
        box.SelectAll();

        void End()
        {
            if (!_renaming) return;   // removing the box takes its focus, which ends here again
            _renaming = false;
            _shown = null;
            Refresh();
        }
        void Commit()
        {
            var name = box.Text?.Trim();
            End();
            if (!string.IsNullOrEmpty(name) && name != currentLabel) RenameRequested?.Invoke(path, name);
        }

        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
            else if (e.Key == Key.Escape) { End(); e.Handled = true; }
        };
        box.LostFocus += (_, _) => End();
    }

    private async Task RemoveAsync(string stored)
    {
        if (_settings is null) return;
        await _settings.UpdateAsync(s => s.FilerFavorites = FilerFavorites.Remove(s.FilerFavorites, stored));
        Refresh();
    }

    private static void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects &= DroppedFolders(e).Count > 0 ? DragDropEffects.Copy | DragDropEffects.Link : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var paths = DroppedFolders(e);
        if (paths.Count == 0 || _settings is null) return;
        _ = AddPathsAsync(paths);
        e.Handled = true;
    }

    /// <summary>The local folders in a drop. A favorite is a place to go to, so files are left out.</summary>
    private static List<VfsPath> DroppedFolders(DragEventArgs e)
        => (e.DataTransfer.TryGetFiles() ?? []).OfType<IStorageFolder>()
            .Where(f => f.Path is { IsAbsoluteUri: true, IsFile: true })
            .Select(f => new VfsPath("file", f.Path.LocalPath)).ToList();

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
