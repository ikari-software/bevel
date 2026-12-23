using System.Collections.Specialized;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar;

/// <summary>One chooser for an app group, the overflow affordance and the window overview.
/// The title, switch and close commands work before the first capture and when access is denied.</summary>
public sealed partial class WindowPicker : StackPanel
{
    private readonly TextBox _search = new() { Watermark = "Find a window…" };
    private readonly TextBlock _count = new() { FontWeight = FontWeight.Bold };
    private readonly StackPanel _rows = new() { Spacing = 2 };
    private readonly ScrollViewer _scroll = new() { MaxHeight = 382 };
    private readonly List<Row> _items = [];
    private readonly StackPanel _layout = new() { Spacing = 3 };
    private readonly ComboBox _pattern = new()
    {
        ItemsSource = new[] { "Side by side", "Stacked", "Grid", "Cascade", "Left half", "Right half" },
        SelectedIndex = 0, MinWidth = 122
    };
    private readonly Button _arrange = new() { Content = "Arrange" };
    private readonly TextBlock _result = new() { FontSize = 11 };
    private readonly Dictionary<TaskItemViewModel, long> _chosen = new();
    private readonly SemaphoreSlim _captureSlots = new(2);   // its own: a capture stuck in another picker must not block this one
    private CancellationTokenSource? _lifetime;
    private TaskbarViewModel? _view;
    private TaskGroupViewModel? _group;
    private Action? _hide;
    private Action? _activate;
    private Action<Control>? _menu;
    private int _selected;
    private bool _refreshQueued;

    // A row owns only its capture. IconSource belongs to the shell model and outlives this picker.
    private sealed class Row(TaskItemViewModel item, Button select, Image icon)
    {
        public TaskItemViewModel Item => item;
        public Button Select => select;
        public Image Icon => icon;
        public int Pid { get; } = item.Pid;
        public string? Bundle { get; } = item.BundleId;
        public CancellationTokenSource? Request { get; set; }
        public Bitmap? Preview { get; set; }

        public void Release()
        {
            Request?.Cancel();
            Request?.Dispose();
            Request = null;
            if (Preview == null) return;
            Icon.Source = Item.IconSource;
            Icon.IsVisible = Item.IconSource != null;
            Preview.Dispose();
            Preview = null;
        }
    }

    internal int Count => _items.Count;
    internal TextBox SearchBox => _search;

    public WindowPicker()
    {
        Width = 352;
        Spacing = 6;
        Margin = new Thickness(4);
        AutomationProperties.SetName(_search, "Find an open window");
        Children.Add(_count);
        Children.Add(_search);
        _scroll.Content = _rows;
        Children.Add(_scroll);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        actions.Children.Add(_pattern);
        actions.Children.Add(_arrange);
        _layout.Children.Add(actions);
        _layout.Children.Add(_result);
        Children.Add(_layout);
        AutomationProperties.SetName(_pattern, "Window arrangement");
        _arrange.Click += ArrangeSelected;
        _scroll.ScrollChanged += (_, _) => RequestVisiblePreviews();
        _search.TextChanged += (_, _) => Rebuild();
        AddHandler(KeyDownEvent, Navigate, RoutingStrategies.Tunnel);
        DetachedFromVisualTree += (_, _) => Stop();
    }

    internal void Start(TaskbarViewModel vm, TaskGroupViewModel? group, Action hide,
        Action activating, Action<Control> menu)
    {
        Stop();
        _view = vm;
        _group = group;
        _layout.IsVisible = group == null && vm.Layouts.Supported;
        _result.Text = vm.Layouts.Status;
        _hide = hide;
        _activate = activating;
        _menu = menu;
        _search.Text = "";
        vm.Items.CollectionChanged += QueueRefresh;
        vm.Windows.CollectionChanged += QueueRefresh;
        if (group != null) group.Windows.CollectionChanged += QueueRefresh;
        vm.PropertyChanged += OnState;
        Rebuild();
    }

    private void OnState(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskbarViewModel.IsDisconnected) && _view?.IsDisconnected == true)
            _hide?.Invoke();
    }

    private void QueueRefresh(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            if (_view == null) return;
            bool focused = _rows.IsKeyboardFocusWithin;
            Rebuild();
            if (focused && _items.Count != 0) FocusAt(_selected);
        });
    }

    internal void Stop()
    {
        if (_view != null)
        {
            _view.Items.CollectionChanged -= QueueRefresh;
            _view.Windows.CollectionChanged -= QueueRefresh;
            _view.PropertyChanged -= OnState;
        }
        if (_group != null) _group.Windows.CollectionChanged -= QueueRefresh;
        _chosen.Clear();
        _view = null;
        _group = null;
        _hide = null;
        _activate = null;
        _menu = null;
        ClearRows();
    }

    private void ClearRows()
    {
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        foreach (var row in _items) row.Release();
        _rows.Children.Clear();
        _items.Clear();
    }

    private bool Live(Row row) => _view is { IsDisconnected: false } vm && !row.Item.IsClosing &&
        row.Pid == row.Item.Pid && row.Bundle == row.Item.BundleId && vm.Windows.Contains(row.Item) &&
        (_group?.Windows.Contains(row.Item) ?? vm.VisibleWindows().Contains(row.Item));

    private void Rebuild()
    {
        if (_view is not { } vm) return;
        var previous = _items.ElementAtOrDefault(_selected)?.Item;
        foreach (var pair in _chosen.ToArray())
            if (pair.Key.ObservationRevision != pair.Value || !vm.VisibleWindows().Contains(pair.Key))
                _chosen.Remove(pair.Key);
        UpdateSelection();
        ClearRows();
        _lifetime = new CancellationTokenSource();
        var query = _search.Text?.Trim() ?? "";
        var scope = _group != null ? _group.Windows.AsEnumerable() : vm.VisibleWindows();
        foreach (var item in scope.Where(w => !w.IsClosing && !w.IsAppPresence))
        {
            if (query.Length > 0 && !item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                && item.AppId?.Contains(query, StringComparison.CurrentCultureIgnoreCase) != true) continue;
            AddWindow(item);
        }
        _count.Text = (_group?.DisplayName ?? "Open windows") + " (" + _items.Count + ")";
        if (_items.Count == 0) _rows.Children.Add(new TextBlock { Text = "No matching windows", Margin = new Thickness(6) });
        var kept = _items.FindIndex(r => r.Item == previous);
        _selected = kept >= 0 ? kept : Math.Clamp(_selected, 0, Math.Max(0, _items.Count - 1));
        Dispatcher.UIThread.Post(RequestVisiblePreviews, DispatcherPriority.Background);
    }

    private void AddWindow(TaskItemViewModel item)
    {
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var icon = new Image { Width = 70, Height = 44, Stretch = Stretch.Uniform,
            IsVisible = item.IconSource != null, Source = item.IconSource };
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        content.Children.Add(icon);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0) };
        Grid.SetColumn(labels, 1);
        labels.Children.Add(new TextBlock { Text = item.Title, TextTrimming = TextTrimming.CharacterEllipsis });
        string state = item.IsMinimized ? "Minimized" : item.IsOnOtherSpace ? "Other workspace" : item.IsFocused ? "Active" : "";
        var detail = string.Join(" · ", new[] { item.AppId, _view?.DisplayLabel(item), state }.Where(s => !string.IsNullOrEmpty(s)));
        labels.Children.Add(new TextBlock { Text = detail, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis });
        content.Children.Add(labels);
        var pick = new Button { Content = content, DataContext = item, MinHeight = 50, Padding = new Thickness(4, 2),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var row = new Row(item, pick, icon);
        _items.Add(row);
        AutomationProperties.SetName(pick, $"{item.Title}, {detail}, window {_items.Count}");
        ToolTip.SetTip(pick, item.Title);
        FileDragReveal.Wire(pick, _ => Live(row), () => _activate?.Invoke(), () => _view?.LinkVersion ?? -1);
        pick.Click += (_, _) => Select(row);
        pick.GotFocus += (_, _) => _selected = Math.Max(0, _items.IndexOf(row));
        pick.ContextRequested += (_, e) => { if (Live(row)) _menu?.Invoke(pick); e.Handled = true; };
        if (_layout.IsVisible)
        {
            var checkbox = new CheckBox { IsChecked = _chosen.ContainsKey(item), MinWidth = 20,
                IsEnabled = WindowLayouts.Eligible(item), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(checkbox, "Include " + item.Title + " in arrangement");
            ToolTip.SetTip(checkbox, "Include this window in the arrangement");
            checkbox.IsCheckedChanged += (_, _) =>
            {
                if (checkbox.IsChecked == true && Live(row) && WindowLayouts.Eligible(item))
                    _chosen[item] = item.ObservationRevision;
                else _chosen.Remove(item);
                UpdateSelection();
            };
            line.Children.Add(checkbox);
        }
        Grid.SetColumn(pick, 1);
        line.Children.Add(pick);
        var close = new Button { Content = "×", Padding = new Thickness(5, 2), MinWidth = 28,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        AutomationProperties.SetName(close, "Close " + item.Title);
        ToolTip.SetTip(close, "Close window");
        close.Click += async (_, _) =>
        {
            if (!Live(row)) return;
            _selected = Math.Max(0, _items.IndexOf(row));
            try
            {
                if (item.Pid > 0 || !string.IsNullOrEmpty(item.BundleId))
                    await item.ApplyLiveAsync(LiveWindowAction.Close, _lifetime!.Token);
                else item.CloseCommand.Execute(null);
            }
            catch (Exception ex) { TaskbarLog.Swallowed("Close from picker", ex); }
        };
        Grid.SetColumn(close, 2);
        line.Children.Add(close);
        _rows.Children.Add(line);
    }

    private void UpdateSelection()
    {
        _arrange.IsEnabled = _chosen.Count > 0;
        _arrange.Content = _chosen.Count == 0 ? "Arrange" : $"Arrange ({_chosen.Count})";
    }

    private async void ArrangeSelected(object? sender, RoutedEventArgs e)
    {
        if (_view is not { IsDisconnected: false } vm || _chosen.Count == 0) return;
        _arrange.IsEnabled = false;
        var chosen = _chosen.Where(pair => pair.Value == pair.Key.ObservationRevision).Select(pair => pair.Key).ToArray();
        try
        {
            await vm.Layouts.ApplyAsync(chosen, _pattern.SelectedIndex switch
            {
                1 => WindowArranger.TileHorizontally,
                2 => WindowArranger.Grid,
                3 => WindowArranger.Cascade,
                4 => (area, count) => WindowArranger.Half(area, count, false),
                5 => (area, count) => WindowArranger.Half(area, count, true),
                _ => WindowArranger.TileVertically
            });
            if (_view == vm) _result.Text = vm.Layouts.Status;
        }
        catch (Exception ex) { TaskbarLog.Swallowed("Arrange selected", ex); }
        finally { UpdateSelection(); }
    }

    private void Select(Row row)
    {
        if (!Live(row)) return;
        _activate?.Invoke();
        _ = row.Item.SelectWindowAsync();
        _hide?.Invoke();
    }

    internal void DismissAfterReveal() => _hide?.Invoke();
    internal void FocusSearch() => _search.Focus(NavigationMethod.Tab);
    private void FocusAt(int index)
    {
        _selected = Math.Clamp(index, 0, _items.Count - 1);
        var control = _items[_selected].Select;
        control.Focus(NavigationMethod.Tab);
        control.BringIntoView();
    }

    private void Navigate(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (!string.IsNullOrEmpty(_search.Text)) { _search.Clear(); FocusSearch(); }
            else _hide?.Invoke();
        }
        else if (_items.Count == 0 || _layout.IsKeyboardFocusWithin) return;
        else if (e.Key == Key.Enter && _search.IsFocused) Select(_items[_selected]);
        else if (e.Key == Key.Down) FocusAt(_search.IsFocused ? 0 : _selected + 1);
        else if (e.Key == Key.Up && _selected == 0 && !_search.IsFocused) FocusSearch();
        else if (e.Key == Key.Up) FocusAt(_search.IsFocused ? _items.Count - 1 : _selected - 1);
        else if (e.Key == Key.Home && !_search.IsFocused) FocusAt(0);
        else if (e.Key == Key.End && !_search.IsFocused) FocusAt(_items.Count - 1);
        else return;
        e.Handled = true;
    }

    private void RequestVisiblePreviews()
    {
        if (_lifetime == null || _view == null || _scroll.Viewport.Height <= 0) return;
        foreach (var row in _items)
        {
            if (row.Select.TranslatePoint(default, _scroll) is not { } position ||
                position.Y >= _scroll.Viewport.Height || position.Y + row.Select.Bounds.Height <= 0)
            {
                row.Release();
                continue;
            }
            if (row.Request != null) continue;
            row.Request = new CancellationTokenSource();
            _ = CaptureAsync(_view.Model, row, row.Request.Token);
        }
    }

    private async Task CaptureAsync(ShellModel model, Row row, CancellationToken token)
    {
        Bitmap? frame = null;
        try
        {
            await _captureSlots.WaitAsync(token);
            try
            {
                // A just-released slot can win its race with cancellation of a queued waiter.
                if (token.IsCancellationRequested || !Live(row)) return;
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
                bounded.CancelAfter(TimeSpan.FromSeconds(2));
                var bytes = await model.CaptureWindowAsync(row.Item.Id, 210, 132, bounded.Token).WaitAsync(bounded.Token);
                if (bounded.IsCancellationRequested || bytes is not { Length: > 0 }) return;
                frame = await Task.Run(() => new Bitmap(new MemoryStream(bytes, writable: false)), bounded.Token);
                if (bounded.IsCancellationRequested || !Live(row)) return;
                row.Icon.Source = frame;
                row.Icon.IsVisible = true;
                row.Preview = frame;
                frame = null;
            }
            finally { _captureSlots.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { TaskbarLog.Swallowed("Picker preview", e); }
        finally { frame?.Dispose(); }
    }
}
