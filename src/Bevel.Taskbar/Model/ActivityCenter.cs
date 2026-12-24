using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using Bevel.Core;

namespace Bevel.Taskbar;

/// <summary>One session feed for all bars. Associate an operation with a concrete, live window
/// once. A reused native number must not inherit the previous window's indicator or action.</summary>
public sealed partial class ActivityCenter : IDisposable
{
    private readonly ObservableCollection<TaskItemViewModel> _windows;
    private readonly Dictionary<FileActivityId, TaskItemViewModel> _targets = new();
    private readonly HashSet<TaskItemViewModel> _marked = new();
    private bool _disposed;
    public Func<FileActivityId, Task<bool>>? ShowOperation { get; set; }
    /// <summary>Lets the Filer that owns the operation come forward; Windows only accepts this from us.</summary>
    internal Action<int> AllowForeground { get; set; } = WindowsTaskbarNative.AllowForeground;
    internal FileActivity[] Running { get; private set; } = [];
    internal event Action? Changed;

    internal ActivityCenter(ObservableCollection<TaskItemViewModel> windows)
    {
        _windows = windows;
        _windows.CollectionChanged += OnWindowSet;
    }

    private void OnWindowSet(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshTargets();
        OnWindowsChanged();
    }

    private bool _synced;

    public void Apply(FileActivity[] snapshot)
    {
        if (_disposed) return;
        // The core replays recent results to a taskbar that just started. The user already had those.
        if (!_synced) MarkSeen(snapshot);
        _synced = true;
        Show(snapshot);
    }

    private void Show(FileActivity[] snapshot)
    {
        Running = snapshot.Where(x => x.Active).ToArray();
        RefreshTargets();
        RecordOutcomes(snapshot);
        Changed?.Invoke();
    }

    public void Disconnected()
    {
        if (!_disposed) Show([]);
    }

    internal void RefreshTargets()
    {
        if (_disposed || (_marked.Count == 0 && _targets.Count == 0 && Running.Length == 0)) return;
        var active = Running.Select(o => o.Id).ToHashSet();
        foreach (var old in _targets.Keys.Where(key => !active.Contains(key)).ToArray()) _targets.Remove(old);
        var live = _windows.ToHashSet();
        var rows = new Dictionary<TaskItemViewModel, List<FileActivity>>();
        foreach (var op in Running)
        {
            if (!_targets.TryGetValue(op.Id, out var item))
            {
                item = _windows.FirstOrDefault(w => Matches(w, op));
                if (item == null) continue;
                _targets.Add(op.Id, item);
            }
            if (!live.Contains(item) || !Matches(item, op)) continue;
            if (!rows.TryGetValue(item, out var list)) rows.Add(item, list = []);
            list.Add(op);
        }
        foreach (var gone in _marked.Where(w => !rows.ContainsKey(w))) gone.SetOperations([], null);
        _marked.Clear();
        foreach (var (item, operations) in rows)
        {
            _marked.Add(item);
            item.SetOperations(operations.ToArray(), ShowAsync);
        }
    }

    private static bool Matches(TaskItemViewModel item, FileActivity op) =>
        !item.IsAppPresence && !item.IsClosing && item.Pid == op.Pid && op.Pid > 0 &&
        item.Id.Value == op.Window.ToString(CultureInfo.InvariantCulture);

    internal async Task<bool> ShowAsync(FileActivityId id)
    {
        if (_disposed || Running.FirstOrDefault(op => op.Id == id) is not { } running
            || ShowOperation is not { } show) return false;
        AllowForeground(running.Pid);
        try { return await show(id); }
        catch (Exception ex) { TaskbarLog.Swallowed("Show file operation", ex); return false; }
    }

    partial void MarkSeen(FileActivity[] snapshot);
    partial void RecordOutcomes(FileActivity[] snapshot);
    partial void OnWindowsChanged();
    partial void StopNotifications();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _windows.CollectionChanged -= OnWindowSet;
        foreach (var item in _marked) item.SetOperations([], null);
        _marked.Clear();
        _targets.Clear();
        ShowOperation = null;
        StopNotifications();
    }
}

public readonly record struct OperationIndicator(int Count, int? Percent)
{
    public bool Visible => Count > 0;
    public bool Indeterminate => Visible && Percent == null;
    public double Fraction => Math.Max(.025, (Percent ?? 0) / 100d);
    public string Description => !Visible ? "" :
        (Count == 1 ? "One file operation" : $"{Count} file operations") +
        (Percent is { } p ? $", {p}%" : " in progress");

    internal static OperationIndicator For(FileActivity[] items) =>
        new(items.Length, FileActivity.MeanPercent(items));
}
