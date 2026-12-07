using Avalonia.Controls;
using Avalonia.Input;


namespace Bevel.FileManager.Components;

public partial class AddressBar : UserControl
{
    public event EventHandler<string>? AddressNavigated;

    public AddressBar() => InitializeComponent();

    /// <summary>The active tab's recent locations (bevel-c11a MRU), newest first. The window
    /// supplies them; the bar de-duplicates and caps the dropdown as a second line of defence.</summary>
    public Func<IReadOnlyList<string>>? RecentProvider { get; set; }

    public void SetAddress(string path) => AddressBox.Text = path;

    /// <summary>Build the MRU menu. Exposed internally so the ordering/de-dupe rules are testable
    /// without opening a native flyout.</summary>
    internal MenuFlyout BuildRecentMenu()
    {
        var flyout = new MenuFlyout();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var paths = RecentProvider?.Invoke() ?? Array.Empty<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path) || !seen.Add(path)) continue;
            var captured = path;
            var item = new MenuItem { Header = path };
            item.Click += (_, _) => AddressNavigated?.Invoke(this, captured);
            flyout.Items.Add(item);
            if (seen.Count == 25) break;
        }
        if (flyout.Items.Count == 0)
            flyout.Items.Add(new MenuItem { Header = "(no recent folders)", IsEnabled = false });
        return flyout;
    }

    private void OnHistoryClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => BuildRecentMenu().ShowAt(HistoryButton);

    private void OnAddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            NavigateToAddress();
            e.Handled = true;
        }
    }

    private void OnGoClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => NavigateToAddress();

    private void NavigateToAddress()
    {
        var text = AddressBox.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        AddressNavigated?.Invoke(this, text);
    }
}
