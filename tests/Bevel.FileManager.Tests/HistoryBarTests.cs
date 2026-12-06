using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>bevel-o6cc child 5: the History bar renders the persisted log grouped by day and
/// navigates on activation.</summary>
public sealed class HistoryBarTests : IDisposable
{
    private readonly string _cfg = Path.Combine(Path.GetTempPath(), $"bevel-histbar-{Guid.NewGuid():N}");

    public HistoryBarTests() => Directory.CreateDirectory(_cfg);

    public void Dispose() { try { Directory.Delete(_cfg, true); } catch { } }

    [AvaloniaFact]
    public async Task Shows_visits_grouped_by_day_and_navigates()
    {
        var settings = new SettingsService(_cfg);
        await settings.LoadAsync();
        var alpha = new VfsPath("file", "/tmp/alpha");
        var beta = new VfsPath("file", "/tmp/beta");
        var now = DateTimeOffset.Now;
        var log = FilerHistory.Add(Array.Empty<string>(), alpha, now.AddDays(-1));
        log = FilerHistory.Add(log, beta, now);
        await settings.UpdateAsync(s => s.FilerHistory = log);

        var bar = new HistoryBar();
        bar.SetSettingsService(settings);
        var window = new Window { Content = bar, Width = 260, Height = 400 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var texts = bar.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("Today", texts);
        Assert.Contains("Yesterday", texts);
        Assert.Contains(Navigation.HistoryEntry.LabelFor(alpha), texts);
        Assert.Contains(Navigation.HistoryEntry.LabelFor(beta), texts);

        VfsPath? requested = null;
        bar.NavigateRequested += p => requested = p;
        bar.Activate(beta);
        Assert.Equal(beta, requested);
        window.Close();
    }

    [AvaloniaFact]
    public void Empty_history_shows_a_hint()
    {
        var bar = new HistoryBar();
        var window = new Window { Content = bar, Width = 260, Height = 400 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Contains(bar.GetLogicalDescendants().OfType<TextBlock>(),
            t => t.Text!.Contains("Folders you visit"));
        window.Close();
    }
}
