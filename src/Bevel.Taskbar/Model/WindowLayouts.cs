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
    private List<Target> _reversed = [];
    private readonly HashSet<Target> _reverseRetries = [];
    private CancellationTokenSource? _active;
    private PalRect? _area;
    private bool _undone;
    private string _status = "";
    internal TimeSpan BatchLimit { get; set; } = TimeSpan.FromSeconds(8);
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
        item.IsLocalWindow && !item.IsFullscreen && !item.ObservedMinimized && !item.IsMinimized &&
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
        return MoveAsync(area, plan, reversing: false);
    }

    internal Task ReverseAsync() => CanReverse && Supported && _area is { } area
        ? MoveAsync(area, _saved, reversing: true) : Task.CompletedTask;

    private async Task MoveAsync(PalRect area, List<Target> plan, bool reversing)
    {
        if (plan.Count == 0 || _active != null) return;
        using var operation = new CancellationTokenSource(BatchLimit);
        _active = operation;
        _saved = [];
        _area = area;
        if (!reversing)
        {
            _undone = false;
            _reversed.Clear();
            _reverseRetries.Clear();
        }
        Publish("Arranging windows…");
        var sent = new List<Target>();
        var attempted = new HashSet<Target>();
        bool replyTimedOut = false;
        try
        {
            foreach (var move in plan)
            {
                if (_view.WorkArea?.Invoke() != area || _view.IsDisconnected) { Invalidate(); return; }
                operation.Token.ThrowIfCancellationRequested();
                if (!move.Unchanged(_view)) continue;
                attempted.Add(move);
                try
                {
                    await move.Item.ApplyLiveAsync(LiveWindowAction.Reposition, operation.Token,
                        move.Desired, move.Original);
                    sent.Add(move);
                }
                catch (OperationCanceledException)
                {
                    // The window stream can confirm a move before the IPC reply arrives.
                    sent.Add(move);
                    replyTimedOut = true;
                    operation.Token.ThrowIfCancellationRequested();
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
        }
        catch (Exception) when (operation.IsCancellationRequested) { }
        finally
        {
            _active = null;
            // Keep the confirmed subset after a deadline. Invalidate clears _area, so a change
            // of session or display cannot publish stale undo data even if the bounds match again.
            if (!_view.IsDisconnected && _area == area && _view.WorkArea?.Invoke() == area)
            {
                var confirmed = sent.Where(t => t.SameWindow(_view) && t.Item.Bounds != t.Original &&
                        FrameGuard.Matches(t.Item.Bounds, t.Desired))
                    .Select(t => t with { Frame = t.Item.BoundsRevision, Original = t.Item.Bounds, Desired = t.Original })
                    .ToList();
                if (reversing)
                    FinishReverse(plan, confirmed, attempted, operation.IsCancellationRequested || replyTimedOut);
                else
                    _saved = confirmed;
                Publish($"{confirmed.Count} moved, {plan.Count - confirmed.Count} skipped");
            }
            else Invalidate();
        }
    }

    private void FinishReverse(List<Target> plan, List<Target> confirmed,
        HashSet<Target> attempted, bool timedOut)
    {
        _reversed.AddRange(confirmed);
        // Give untouched windows the next turn before retrying an unchanged attempt once.
        // A window that repeatedly stalls must not prevent Redo for windows already reversed.
        var remaining = new List<Target>();
        if (timedOut)
        {
            var unchanged = plan.Where(t => t.Unchanged(_view)).ToArray();
            remaining.AddRange(unchanged.Where(t => !attempted.Contains(t)));
            remaining.AddRange(unchanged.Where(t => attempted.Contains(t) && _reverseRetries.Add(t)));
        }
        if (remaining.Count > 0)
        {
            _saved = remaining;
            return;
        }

        _saved = _reversed.Where(t => t.Unchanged(_view)).ToList();
        _reversed.Clear();
        _reverseRetries.Clear();
        _undone = !_undone;
    }

    private async Task RecallAsync()
    {
        if (!CanReverse || !Supported) return;
        using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        _active = operation;
        try
        {
            foreach (var t in _saved.Concat(_reversed).ToArray())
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
        _reversed.Clear();
        _reverseRetries.Clear();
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
