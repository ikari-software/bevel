using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Bevel.Core;
using Bevel.Core.Vfs;

namespace Bevel.FileManager.Components;

/// <summary>
/// The Filer's History bar (bevel-o6cc child 5): the persisted <see cref="BevelSettings.FilerHistory"/>
/// visit log, grouped by local calendar day, newest day and visit first. Clicking a visit navigates;
/// the window records each new directory into the same log. The store is the capped string[]
/// described by <see cref="FilerHistory"/>, so it follows the user across windows and sessions
/// without a second writer.
/// </summary>
public sealed class HistoryBar : UserControl
{
    private readonly StackPanel _items = new() { Spacing = 1, Margin = new Thickness(2) };
    private ISettingsService? _settings;

    public HistoryBar()
    {
        Content = new ScrollViewer { Content = _items };
        Refresh();   // the "no entries yet" hint is the empty state, even before a settings service arrives
    }

    /// <summary>Raised when a visit is clicked; the window navigates.</summary>
    public event Action<VfsPath>? NavigateRequested;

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
        var visits = FilerHistory.Parse(_settings?.Current.FilerHistory ?? Array.Empty<string>());
        if (visits.Count == 0)
        {
            _items.Children.Add(new TextBlock
            {
                Text = "Folders you visit will appear here.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Margin = new Thickness(6, 4),
                Opacity = 0.7,
            });
            return;
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        foreach (var (day, dayVisits) in FilerHistory.GroupByDay(visits))
        {
            _items.Children.Add(new TextBlock
            {
                Text = DayLabel(day, today),
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
                Margin = new Thickness(4, 6, 4, 2),
            });
            foreach (var visit in dayVisits)
                _items.Children.Add(BuildRow(visit));
        }
    }

    private static string DayLabel(DateOnly day, DateOnly today)
        => day == today ? "Today"
         : day == today.AddDays(-1) ? "Yesterday"
         : day.ToString("dddd, MMMM d");

    private Control BuildRow(FilerVisit visit)
    {
        var label = Navigation.HistoryEntry.LabelFor(visit.Path);
        var text = new TextBlock { Text = label, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var when = new TextBlock
        {
            Text = visit.When.LocalDateTime.ToString("t"),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Opacity = 0.65,
            Margin = new Thickness(8, 0, 4, 0),
        };
        var row = new DockPanel { Margin = new Thickness(2, 1), Background = Avalonia.Media.Brushes.Transparent };
        DockPanel.SetDock(when, Dock.Right);
        row.Children.Add(when);
        row.Children.Add(text);
        row.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) NavigateRequested?.Invoke(visit.Path);
        };
        return row;
    }
}
