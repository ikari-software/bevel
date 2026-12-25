using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.FileManager.Navigation;
using Bevel.UI;

namespace Bevel.FileManager.Components;

/// <summary>"Organize Favorites" dialog (bevel-4pgk): reorder and remove entries of the persisted
/// <see cref="BevelSettings.FilerFavorites"/> list. Code-built like <see cref="MessageDialog"/>; every
/// edit writes through <see cref="ISettingsService.UpdateAsync"/> so all open Filer windows see it on the
/// settings fan-out.</summary>
public sealed class OrganizeFavoritesDialog : BevelWindow
{
    private readonly ISettingsService _settings;

    internal ListBox List => _list;
    internal Button UpButton => _up;
    internal Button RemoveButton => _remove;

    private readonly ListBox _list;
    private readonly Button _up;
    private readonly Button _down;
    private readonly Button _remove;
    private readonly TextBlock _problem = new()
    {
        Text = "Your change could not be saved. Try again in a moment.",
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(12, 4),
        IsVisible = false,
    };

    // In a Filer process the settings live in the core, and Current changes only when the core answers. The
    // list shows each edit at once, so the next click acts on what the user sees.
    private string[] _shown;
    private string[] _stored;

    public OrganizeFavoritesDialog(ISettingsService settings)
    {
        _settings = settings;
        _shown = _stored = settings.Current.FilerFavorites.ToArray();
        Title = "Organize Favorites";
        Width = 440;
        Height = 340;
        MinWidth = 320;
        MinHeight = 220;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _list = new ListBox { ItemTemplate = new FuncDataTemplate<string>((stored, _) => BuildRow(stored)) };
        _list.SelectionChanged += (_, _) => UpdateButtons();

        _up = new Button { Content = "Move _Up", MinWidth = 90 };
        _down = new Button { Content = "Move _Down", MinWidth = 90 };
        _remove = new Button { Content = "_Remove", MinWidth = 90 };
        var close = new Button { Content = "_Close", MinWidth = 90, IsCancel = true };

        _up.Click += (_, _) => _ = ApplyAsync(FilerFavorites.Move(_shown, Selected, Selected - 1), Selected - 1);
        _down.Click += (_, _) => _ = ApplyAsync(FilerFavorites.Move(_shown, Selected, Selected + 1), Selected + 1);
        _remove.Click += (_, _) => _ = ApplyAsync(FilerFavorites.Remove(_shown, _shown[Selected]), Selected);
        close.Click += (_, _) => Close();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(12, 4, 12, 12),
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _up, _down, _remove, close },
        };

        var root = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(_problem, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(_problem);
        root.Children.Add(_list);
        Content = root;

        Show(_shown, -1);
        settings.Changed += OnSettingsChanged;
        Closed += (_, _) => settings.Changed -= OnSettingsChanged;
    }

    private int Selected => _list.SelectedIndex;

    private async Task ApplyAsync(string[] next, int select)
    {
        _problem.IsVisible = false;
        Show(next, select);
        try { await _settings.UpdateAsync(s => s.FilerFavorites = next); }
        catch (Exception)
        {
            Show(_settings.Current.FilerFavorites, Selected);
            _problem.IsVisible = true;
        }
    }

    private void OnSettingsChanged() => Dispatcher.UIThread.Post(() =>
    {
        // Any setting raises this. Only a list that differs from the last stored one is news.
        var current = _settings.Current.FilerFavorites;
        if (current.AsSpan().SequenceEqual(_stored)) return;
        _stored = current.ToArray();
        if (!current.AsSpan().SequenceEqual(_shown)) Show(current, Selected);
    });

    private void Show(string[] favorites, int select)
    {
        _shown = favorites.ToArray();
        _list.ItemsSource = _shown;
        _list.SelectedIndex = select < 0 ? -1 : Math.Min(select, _shown.Length - 1);
        UpdateButtons();
    }

    private static Control BuildRow(string? stored)
    {
        if (!VfsPath.TryParse(stored, out var path)) return new TextBlock { Text = stored };
        var full = new TextBlock
        {
            Text = FilerPaths.Full(path),
            Opacity = 0.65,
            Margin = new Thickness(12, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var row = new DockPanel { Children = { new TextBlock { Text = HistoryEntry.LabelFor(path) }, full } };
        ToolTip.SetTip(row, full.Text);
        Avalonia.Automation.AutomationProperties.SetName(row, $"{HistoryEntry.LabelFor(path)}, {full.Text}");
        return row;
    }

    private void UpdateButtons()
    {
        var i = Selected;
        _up.IsEnabled = i > 0;
        _down.IsEnabled = i >= 0 && i < _shown.Length - 1;
        _remove.IsEnabled = i >= 0;
    }
}
