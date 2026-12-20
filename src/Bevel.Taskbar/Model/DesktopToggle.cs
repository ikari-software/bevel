using System.Collections.ObjectModel;
using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar;

/// <summary>One reversible desktop operation per shell session, shared by every display. UI thread.</summary>
public sealed class DesktopToggle : ObservableObject
{
    private readonly ObservableCollection<TaskItemViewModel> _windows;
    private readonly List<Target> _restore = [];
    private readonly HashSet<Target> _restoreRetries = [];
    private CancellationTokenSource? _operation;
    private bool _invalidated;
    private bool _canRestore;
    private int _skipped;
    internal TimeSpan BatchLimit { get; set; } = TimeSpan.FromSeconds(12);
    internal TimeSpan ObservationLimit { get; set; } = TimeSpan.FromMilliseconds(2400);

    private sealed record Target(TaskItemViewModel Item, long Revision, bool Focused)
    {
        public bool Eligible(ObservableCollection<TaskItemViewModel> live, bool minimized) =>
            live.Contains(Item) && Item.IsLocalWindow && Item.ObservedMinimized == minimized &&
            Item.IsMinimized == minimized && Item.ObservationRevision == Revision + (minimized ? 1 : 0);
    }

    internal DesktopToggle(ObservableCollection<TaskItemViewModel> windows)
    {
        _windows = windows;
        windows.CollectionChanged += (_, _) => Refresh();
        Command = new AsyncRelayCommand(ToggleAsync);
    }

    public AsyncRelayCommand Command { get; }
    public string Label => _canRestore ? "Restore windows" : "Show desktop";
    public string ShortLabel => _canRestore ? "Restore" : "Desktop";
    public string MenuLabel => _canRestore ? "_Restore windows" : "Show the _Desktop";
    public string Description => _skipped == 0 ? Label : $"{Label} · {_skipped} window(s) unavailable";

    private void Publish()
    {
        if (SetProperty(ref _canRestore, _restore.Count > 0, nameof(Label)))
        {
            OnPropertyChanged(nameof(MenuLabel));
            OnPropertyChanged(nameof(ShortLabel));
        }
        OnPropertyChanged(nameof(Description));
    }

    internal void Refresh()
    {
        if (PruneRestoreTargets())
            Publish();
    }

    private bool PruneRestoreTargets()
    {
        _restoreRetries.RemoveWhere(t => !t.Eligible(_windows, true));
        return _restore.RemoveAll(t => !t.Eligible(_windows, true)) > 0;
    }

    internal void Invalidate()
    {
        _invalidated = true;
        _operation?.Cancel();
        _restore.Clear();
        _restoreRetries.Clear();
        _skipped = 0;
        Publish();
    }

    public async Task ToggleAsync()
    {
        if (_operation != null) return;
        using var batch = new CancellationTokenSource(BatchLimit);
        _operation = batch;
        _invalidated = false;
        _skipped = 0;
        var sent = new List<Target>();
        try
        {
            // An obsolete restore request must never turn into a fresh minimize operation.
            if (_restore.Count > 0)
            {
                // Give windows that have never been tried a chance before a slow target's retry.
                var targets = _restore.OrderBy(_restoreRetries.Contains).ThenBy(x => x.Focused).ToArray();
                foreach (var target in targets)
                {
                    batch.Token.ThrowIfCancellationRequested();
                    if (!target.Eligible(_windows, true)) continue;
                    bool moved = _windows.Any(w => w.IsFocused && !w.IsMinimized &&
                        !targets.Any(t => t.Item == w));
                    var action = target.Focused && !moved
                        ? LiveWindowAction.RestoreAndActivate : LiveWindowAction.Restore;
                    try
                    {
                        await target.Item.ApplyLiveAsync(action, batch.Token, preserveFocus: moved);
                        _restore.Remove(target);
                        _restoreRetries.Remove(target);
                    }
                    catch (OperationCanceledException)
                    {
                        if (!_invalidated && _restore.Contains(target) && !_restoreRetries.Add(target))
                        {
                            _restore.Remove(target);
                            _restoreRetries.Remove(target);
                            _skipped++;
                        }
                        batch.Token.ThrowIfCancellationRequested();
                    }
                    catch (Exception e) when (!batch.IsCancellationRequested)
                    {
                        TaskbarLog.Swallowed("Restore desktop", e);
                        _restore.Remove(target);
                        _restoreRetries.Remove(target);
                        _skipped++;
                    }
                }
                return;
            }

            var candidates = _windows.Where(w => w.IsLocalWindow && !w.IsMinimized &&
                    !w.ObservedMinimized && (w.Pid > 0 || !string.IsNullOrEmpty(w.BundleId)))
                .Select(w => new Target(w, w.ObservationRevision, w.IsFocused)).ToArray();
            foreach (var target in candidates)
            {
                batch.Token.ThrowIfCancellationRequested();
                if (!target.Eligible(_windows, false)) continue;
                try
                {
                    await target.Item.ApplyLiveAsync(LiveWindowAction.Minimize, batch.Token);
                    sent.Add(target);
                }
                catch (OperationCanceledException)
                {
                    // The request may have reached the host before its reply timed out.
                    sent.Add(target);
                    batch.Token.ThrowIfCancellationRequested();
                }
                catch (Exception e) when (!batch.IsCancellationRequested)
                {
                    TaskbarLog.Swallowed("Show desktop", e);
                    _skipped++;
                }
            }

            // A successful host call may be a no-op. Wait just once for the stream / reconcile,
            // bounded for the entire batch even if a dozen windows ignore minimization.
            long start = Environment.TickCount64;
            while (sent.Any(t => t.Eligible(_windows, false)) &&
                   Environment.TickCount64 - start < ObservationLimit.TotalMilliseconds)
                await Task.Delay(35, batch.Token);
        }
        catch (Exception) when (batch.IsCancellationRequested) { }
        finally
        {
            // A deadline can expire after earlier actions took effect. Preserve their observed
            // transitions, but never carry recovery state across explicit invalidation.
            if (!_invalidated)
            {
                PruneRestoreTargets();
                var confirmed = sent.Where(t => t.Eligible(_windows, true)).ToArray();
                _restore.AddRange(confirmed);
                _skipped += sent.Count - confirmed.Length;
            }
            _operation = null;
            Publish();
        }
    }
}
