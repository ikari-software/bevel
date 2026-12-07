using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Bevel.FileManager.Components;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>bevel-c11a: the address bar's MRU dropdown, path completion and breadcrumb segments.</summary>
public sealed class AddressBarTests
{
    [AvaloniaFact]
    public void Recent_dropdown_lists_history_newest_first_without_duplicates()
    {
        var bar = new AddressBar();
        bar.RecentProvider = () => new[] { "/beta", "/alpha", "/beta", "/gamma" };
        var window = new Window { Content = bar, Width = 600, Height = 60 };
        window.Show();

        var items = bar.BuildRecentMenu().Items.Cast<MenuItem>().ToList();

        Assert.Equal(new[] { "/beta", "/alpha", "/gamma" }, items.Select(i => (string)i.Header!));
        Assert.All(items, i => Assert.True(i.IsEnabled));
        window.Close();
    }

    [AvaloniaFact]
    public void Empty_recent_dropdown_is_disabled_rather_than_dead()
    {
        var bar = new AddressBar();
        var window = new Window { Content = bar, Width = 600, Height = 60 };
        window.Show();

        var item = Assert.Single(bar.BuildRecentMenu().Items.Cast<MenuItem>());
        Assert.False(item.IsEnabled);
        window.Close();
    }
}
