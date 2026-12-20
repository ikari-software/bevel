using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar;

/// <summary>A single reversible arrangement on this display. Save the original frame and confirm
/// the actual new frame from the window stream. Neither dispatch nor an optimistic VM is evidence.</summary>
public sealed class WindowLayouts : ObservableObject
{
    internal sealed record Target(TaskItemViewModel Item, long Identity, long Frame,
        PalRect Original, PalRect Desired)
    {
        public bool SameWindow(TaskbarViewModel view) => Eligible(Item) && view.Windows.Contains(Item) &&
            Identity == Item.ObservationRevision;
        public bool Unchanged(TaskbarViewModel view) => SameWindow(view) &&
            Frame == Item.BoundsRevision && Item.Bounds == Original;
    }

    private readonly TaskbarViewModel _view;
    private List<Target> _saved = [];
    private CancellationTokenSource? _active;
    private PalRect? _area;
    private bool _undone;
    private string _status = "";
    internal TimeSpan ObservationLimit { get; set; } = TimeSpan.FromMilliseconds(2400);

    internal WindowLayouts(TaskbarViewModel view)
    {
        _view = view;
        ReverseCommand = new AsyncRelayCommand(ReverseAsync);
        RecallCommand = new AsyncRelayCommand(RecallAsync);
    }

    public bool Supported => !_view.IsDisconnected && _view.Model.CanArrange && _view.WorkArea?.Invoke() != null;
    public bool CanReverse => _active == null && _saved.Count > 0 && _view.WorkArea?.Invoke() == _area;
    public string ReverseLabel => _undone ? "Redo arrangement" : "Undo arrangement";
    public string Status => _status;
    public AsyncRelayCommand ReverseCommand { get; }
    public AsyncRelayCommand RecallCommand { get; }

    internal static bool Eligible(TaskItemViewModel item) =>
        item.IsLocalWindow && !item.ObservedMinimized && !item.IsMinimized &&
        item.Bounds is { Width: > 0, Height: > 0 } && (item.Pid > 0 || !string.IsNullOrEmpty(item.BundleId));

    internal Task ApplyAsync(IEnumerable<TaskItemViewModel> selected, Func<PalRect, int, IReadOnlyList<PalRect>> layout)
    {
        if (!Supported || _active != null || _view.WorkArea?.Invoke() is not { } area) return Task.CompletedTask;
        var live = _view.VisibleWindows().ToHashSet();
        var items = selected.Distinct().Where(item => live.Contains(item) && Eligible(item)).ToArray();
        if (items.Length == 0) return Task.CompletedTask;
        var desired = layout(area, items.Length);
        var plan = items.Zip(desired, (item, target) =>
            new Target(item, item.ObservationRevision, item.BoundsRevision, item.Bounds, target))
            .Where(m => m.Original != m.Desired && m.Desired is { Width: > 0, Height: > 0 }).ToList();
        return MoveAsync(area, plan, undone: false);
    }

    internal Task ReverseAsync() => CanReverse && Supported && _area is { } area
        ? MoveAsync(area, _saved, !_undone) : Task.CompletedTask;

    private async Task MoveAsync(PalRect area, List<Target> plan, bool undone)
    {
        if (plan.Count == 0 || _active != null) return;
        using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        _active = operation;
        _saved = [];
        _area = area;
        _undone = undone;
        Publish("Arranging windows…");
        var sent = new List<Target>();
        try
        {
            foreach (var move in plan)
            {
                if (_view.WorkArea?.Invoke() != area || _view.IsDisconnected) { Invalidate(); return; }
                operation.Token.ThrowIfCancellationRequested();
                if (!move.Unchanged(_view)) continue;
                try
                {
                    await move.Item.ApplyLiveAsync(LiveWindowAction.Reposition, operation.Token,
                        move.Desired, move.Original);
                    sent.Add(move);
                }
                catch (Exception ex) when (!operation.IsCancellationRequested)
                {
                    TaskbarLog.Swallowed("Arrange window", ex);
                }
            }
            long start = Environment.TickCount64;
            while (sent.Any(t => t.SameWindow(_view) && !FrameGuard.Matches(t.Item.Bounds, t.Desired)) &&
                   Environment.TickCount64 - start < ObservationLimit.TotalMilliseconds)
                await Task.Delay(35, operation.Token);
            if (operation.IsCancellationRequested || _view.WorkArea?.Invoke() != area) return;
            _saved = sent.Where(t => t.SameWindow(_view) && t.Item.Bounds != t.Original &&
                    FrameGuard.Matches(t.Item.Bounds, t.Desired))
                .Select(t => t with { Frame = t.Item.BoundsRevision, Original = t.Item.Bounds, Desired = t.Original })
                .ToList();
        }
        catch (Exception) when (operation.IsCancellationRequested) { }
        finally
        {
            _active = null;
            Publish($"{_saved.Count} moved, {plan.Count - _saved.Count} skipped");
        }
    }

    private async Task RecallAsync()
    {
        if (!CanReverse || !Supported) return;
        using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        _active = operation;
        try
        {
            foreach (var t in _saved.ToArray())
            {
                if (operation.IsCancellationRequested || _view.WorkArea?.Invoke() != _area) break;
                if (t.Unchanged(_view)) await t.Item.SelectWindowAsync(operation.Token);
            }
        }
        finally { _active = null; Publish(_status); }
    }

    internal void Invalidate()
    {
        _active?.Cancel();
        _saved = [];
        _area = null;
        Publish("");
    }

    private void Publish(string status)
    {
        _status = status;
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(ReverseLabel));
        OnPropertyChanged(nameof(CanReverse));
        OnPropertyChanged(nameof(Supported));
    }
}
