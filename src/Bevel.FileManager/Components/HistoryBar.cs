using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.FileManager.Navigation;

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
    private readonly StackPanel _items = BarRow.CreateList("History");
    private ISettingsService? _settings;
    private string[]? _shown;
    private DateOnly _shownOn;

    public HistoryBar()
    {
        Content = new ScrollViewer { Content = _items };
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

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Refresh();
    }

    /// <summary>Shows the current log. Does nothing while the bar is hidden (showing it refreshes it) or when
    /// the log has not changed: every settings change in any window calls this.</summary>
    public void Refresh()
    {
        if (!this.IsAttachedToVisualTree()) return;
        var log = _settings?.Current.FilerHistory ?? Array.Empty<string>();
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (_shown is not null && today == _shownOn && _shown.AsSpan().SequenceEqual(log)) return;
        _shown = log.ToArray();
        _shownOn = today;

        BarRow.Rebuild(_items, () => Fill(log, today));
    }

    private void Fill(string[] log, DateOnly today)
    {
        var visits = FilerHistory.Parse(log);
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

        var labels = FilerPaths.LabelsFor(visits.Select(v => v.Path).ToArray());
        var next = 0;
        foreach (var (day, dayVisits) in FilerHistory.GroupByDay(visits))
        {
            _items.Children.Add(new TextBlock
            {
                Text = DayLabel(day, today),
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
                Margin = new Thickness(4, 6, 4, 2),
            });
            foreach (var visit in dayVisits)
                _items.Children.Add(BuildRow(visit, labels[next++]));
        }
    }

    private static string DayLabel(DateOnly day, DateOnly today)
        => day == today ? "Today"
         : day == today.AddDays(-1) ? "Yesterday"
         : day.ToString("dddd, MMMM d");

    private Control BuildRow(FilerVisit visit, string label)
    {
        var text = new TextBlock { Text = label, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var when = new TextBlock
        {
            Text = visit.When.LocalDateTime.ToString("t"),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Opacity = 0.65,
            Margin = new Thickness(8, 0, 4, 0),
        };
        void Remove() => _ = EditAsync(log => log.Where(e => e != FilerHistory.Entry(visit.Path, visit.When)).ToArray());

        var row = new BarRow(label, FilerPaths.Full(visit.Path), () => NavigateRequested?.Invoke(visit.Path), Remove);
        DockPanel.SetDock(when, Dock.Right);
        row.Children.Add(when);
        row.Children.Add(text);

        var remove = new MenuItem { Header = "Remove" };
        remove.Click += (_, _) => Remove();
        var clear = new MenuItem { Header = "Clear History" };
        clear.Click += (_, _) => _ = EditAsync(_ => Array.Empty<string>());
        row.ContextMenu = new ContextMenu { Items = { remove, clear } };
        return row;
    }

    private async Task EditAsync(Func<string[], string[]> edit)
    {
        if (_settings is null) return;
        try { await _settings.UpdateAsync(s => s.FilerHistory = edit(s.FilerHistory)); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"history write failed: {ex.Message}"); }
        Refresh();
    }
}
