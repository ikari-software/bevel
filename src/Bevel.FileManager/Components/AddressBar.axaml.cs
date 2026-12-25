using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Bevel.Core.Vfs;
using Bevel.FileManager.Navigation;

namespace Bevel.FileManager.Components;

public partial class AddressBar : UserControl
{
    public event EventHandler<string>? AddressNavigated;

    private VfsRoot? _vfsRoot;
    private string _path = "";
    private bool _editing;
    private CancellationTokenSource? _debounceCts;
    private CancellationTokenSource? _completionCts;
    private bool _suppressCompletion;

    public AddressBar()
    {
        InitializeComponent();
        SuggestionsPopup.PlacementTarget = AddressField;
        AddressBox.TextChanged += OnAddressTextChanged;
        Suggestions.PointerReleased += (_, _) =>
        {
            if (Suggestions.SelectedItem is string path) AcceptSuggestion(path);
        };
        CrumbsHost.PointerPressed += OnCrumbsPressed;
        SuggestionsPopup.Closed += (_, _) =>
        {
            if (_editing && !IsKeyboardFocusWithin) ShowCrumbs();
        };
        this.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsKeyboardFocusWithinProperty && !IsKeyboardFocusWithin && _editing)
                ShowCrumbs();
        };
    }

    /// <summary>The active tab's recent locations (bevel-c11a MRU), newest first. The window
    /// supplies them; the bar de-duplicates and caps the dropdown as a second line of defence.</summary>
    public Func<IReadOnlyList<string>>? RecentProvider { get; set; }

    /// <summary>The VFS completion reads from (bevel-c11a). Null disables the popup.</summary>
    public void SetVfsRoot(VfsRoot? root) => _vfsRoot = root;

    /// <summary>The location currently shown. Set by the window on every navigation; drives breadcrumbs.</summary>
    public void SetAddress(VfsPath path) => SetAddress(FilerPaths.Address(path));

    /// <summary>As above, for a disk path or a <c>vfs://</c> location.</summary>
    public void SetAddress(string path)
    {
        _path = path;
        _suppressCompletion = true;
        try { AddressBox.Text = FilerPaths.AddressText(path); }
        finally { _suppressCompletion = false; }
        BuildCrumbs(path);
        if (!_editing) ShowCrumbs();
    }

    /// <summary>Switch to edit mode and select the path (F4, Ctrl+L, clicking the crumb strip).
    /// Public so the window's key handling can target the textbox, which is not the focusable root.</summary>
    public void BeginEdit()
    {
        _editing = true;
        CrumbsHost.IsVisible = false;
        EditHost.IsVisible = true;
        AddressBox.Text = FilerPaths.AddressText(_path);
        AddressBox.Focus();
        AddressBox.SelectAll();
    }

    /// <summary>Moves keyboard focus into the bar: to the current folder's crumb, or the text box when there is none.</summary>
    public bool FocusAddress()
    {
        if (!_editing && Crumbs.Children.OfType<Button>().LastOrDefault() is { } crumb && crumb.Focus(NavigationMethod.Tab)) return true;
        BeginEdit();
        return AddressBox.IsFocused;
    }

    private void ShowCrumbs()
    {
        _editing = false;
        SuggestionsPopup.IsOpen = false;
        CancelWork();
        EditHost.IsVisible = false;
        CrumbsHost.IsVisible = true;
    }

    /// <summary>A disposed CTS must never stay in the field: the next keystroke would call Cancel()
    /// on it and throw ObjectDisposedException (suppressed text changes take the early return).</summary>
    private void CancelWork()
    {
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = null;
        _completionCts?.Cancel();
        _completionCts?.Dispose();
        _completionCts = null;
    }

    private void OnCrumbsPressed(object? sender, PointerPressedEventArgs e)
    {
        // A click on a segment is that button's job: only the empty part of the strip edits.
        if (e.Source is Visual v && (v is Button || v.GetVisualAncestors().OfType<Button>().Any())) return;
        BeginEdit();
    }

    /// <summary>The breadcrumb segments for <paramref name="path"/>: (label, path it navigates to).
    /// Pure, internal for tests. Handles POSIX roots, Windows drives and network shares, relative paths, and the
    /// places that are not on a disk ("vfs://computer/"), which start with the place's name.</summary>
    internal static IReadOnlyList<(string Label, string Path)> SegmentsFor(string? path)
    {
        var result = new List<(string Label, string Path)>();
        if (string.IsNullOrEmpty(path)) return result;

        if (VfsPath.TryParse(path, out var place))
        {
            if (place.Scheme == "file") return SegmentsFor(place.Value);
            var at = VfsPath.Root(place.Scheme);
            result.Add((HistoryEntry.LabelFor(at), at.ToString()));
            foreach (var part in place.Value.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                at = VfsPath.Combine(at, part);
                result.Add((part, at.ToString()));
            }
            return result;
        }

        var p = path.Replace('\\', '/');
        var parts = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            if (p == "/") result.Add(("/", "/"));
            return result;
        }

        var start = 0;
        string current;
        if (p.StartsWith("//", StringComparison.Ordinal))
        {
            // A share has no folder above it, so it is one segment.
            current = "//" + string.Join('/', parts.Take(2));
            result.Add((current.Replace('/', '\\'), current));
            start = 2;
        }
        else if (p.StartsWith('/'))
        {
            result.Add(("/", "/"));
            current = "/";
        }
        else
        {
            var first = parts[0];
            var isDrive = first.Length == 2 && first[1] == ':';
            current = isDrive ? first + "/" : first;
            result.Add((isDrive ? first + "\\" : first, current));
            start = 1;
        }

        for (var i = start; i < parts.Length; i++)
        {
            current = current == "/" ? "/" + parts[i]
                : current.EndsWith('/') ? current + parts[i]
                : current + "/" + parts[i];
            result.Add((parts[i], current));
        }
        return result;
    }

    private void BuildCrumbs(string path)
    {
        Crumbs.Children.Clear();
        foreach (var (label, target) in SegmentsFor(path))
        {
            if (Crumbs.Children.Count > 0)
            {
                Crumbs.Children.Add(new TextBlock
                {
                    Text = "›",
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Margin = new Thickness(1, 0),
                    Opacity = 0.6,
                });
            }
            var captured = target;
            var button = new Button
            {
                Content = label,
                MinHeight = 20,
                Padding = new Thickness(4, 0),
                Margin = new Thickness(0),
                Background = Avalonia.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                FontSize = 11,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
            button.Click += (_, _) => AddressNavigated?.Invoke(this, captured);
            Crumbs.Children.Add(button);
        }
    }

    private void OnAddressTextChanged(object? sender, TextChangedEventArgs e)
    {
        CancelWork();
        if (_suppressCompletion || !AddressBox.IsKeyboardFocusWithin)
        {
            SuggestionsPopup.IsOpen = false;
            return;
        }

        // Capture the text now: a later keystroke cancels this generation before starting its own.
        var typed = AddressBox.Text ?? "";
        var cts = _debounceCts = new CancellationTokenSource();
        _ = DebouncedSuggestAsync(cts.Token, typed);   // 150 ms per keystroke, cancelled by the next one
    }

    private async Task DebouncedSuggestAsync(CancellationToken ct, string typed)
    {
        try
        {
            await Task.Delay(150, ct);
            if (!ct.IsCancellationRequested) await RefreshSuggestionsAsync(typed);
        }
        catch (OperationCanceledException) { }
    }

    private async Task RefreshSuggestionsAsync(string typed)
    {
        var root = _vfsRoot;
        if (root is null || string.IsNullOrWhiteSpace(typed))
        {
            SuggestionsPopup.IsOpen = false;
            return;
        }

        _completionCts?.Cancel();
        _completionCts?.Dispose();
        var cts = _completionCts = new CancellationTokenSource();
        var matches = await AddressCompletion.SuggestAsync(root, typed, AddressCompletion.DefaultLimit, cts.Token);
        if (cts.IsCancellationRequested || !AddressBox.IsKeyboardFocusWithin) return;
        // Never let a slow result for older text replace what the user has since typed or accepted.
        if (!string.Equals(AddressBox.Text, typed, StringComparison.Ordinal)) return;

        Suggestions.ItemsSource = matches;
        // After a separator the folder is complete: Enter must open it, not its first subfolder.
        Suggestions.SelectedIndex = matches.Count > 0 && !IsSeparator(typed[^1]) ? 0 : -1;
        Suggestions.Width = Math.Max(200, AddressField.Bounds.Width);
        SuggestionsPopup.IsOpen = matches.Count > 0;
    }

    private static bool IsSeparator(char c) => c is '/' or '\\';

    private void MoveSuggestion(int delta)
    {
        var count = Suggestions.ItemCount;
        if (count == 0) return;
        var next = Suggestions.SelectedIndex + delta;
        Suggestions.SelectedIndex = Math.Clamp(next, 0, count - 1);
        Suggestions.ScrollIntoView(Suggestions.SelectedItem!);
    }

    private void AcceptSuggestion(string path)
    {
        CancelWork();   // accepting must not let an in-flight query reopen the popup later
        SuggestionsPopup.IsOpen = false;
        _suppressCompletion = true;
        try
        {
            AddressBox.Text = path;
            AddressBox.CaretIndex = path.Length;
        }
        finally { _suppressCompletion = false; }
        AddressBox.Focus();
    }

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
            var shown = VfsPath.TryParse(path, out var parsed) ? FilerPaths.Full(parsed) : path;
            var item = new MenuItem { Header = shown.Replace("_", "__") };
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
        if (SuggestionsPopup.IsOpen)
        {
            switch (e.Key)
            {
                case Key.Down:
                    MoveSuggestion(1);
                    e.Handled = true;
                    return;
                case Key.Up:
                    MoveSuggestion(-1);
                    e.Handled = true;
                    return;
                case Key.Escape:
                    CancelWork();
                    SuggestionsPopup.IsOpen = false;
                    e.Handled = true;
                    return;
                case Key.Tab when Suggestions.ItemCount > 0:
                    AcceptSuggestion((string)(Suggestions.SelectedItem ?? Suggestions.Items[0])!);
                    e.Handled = true;
                    return;
                case Key.Enter when Suggestions.SelectedItem is string path
                    && !string.Equals(path, AddressBox.Text?.Trim(), StringComparison.OrdinalIgnoreCase):
                    AcceptSuggestion(path);
                    e.Handled = true;
                    return;
            }
        }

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
        CancelWork();
        SuggestionsPopup.IsOpen = false;
        var text = AddressBox.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        text = FilerPaths.FromAddressText(text);
        _path = text;
        BuildCrumbs(text);
        ShowCrumbs();
        AddressNavigated?.Invoke(this, text);
    }
}
