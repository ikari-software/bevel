using System.Collections.ObjectModel;
using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar;

/// <summary>One reversible desktop operation per shell session, shared by every display. UI thread.</summary>
public sealed class DesktopToggle : ObservableObject
{
    private readonly ObservableCollection<TaskItemViewModel> _windows;
    private readonly List<Target> _restore = [];
    private CancellationTokenSource? _operation;
    private bool _canRestore;
    private int _skipped;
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
        if (_restore.Count != 0 && _restore.RemoveAll(x => !x.Eligible(_windows, true)) > 0)
            Publish();
    }

    internal void Invalidate()
    {
        _operation?.Cancel();
        _restore.Clear();
        _skipped = 0;
        Publish();
    }

    public async Task ToggleAsync()
    {
        if (_operation != null) return;
        using var batch = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        _operation = batch;
        _skipped = 0;
        try
        {
            // An obsolete restore request must never turn into a fresh minimize operation.
            if (_restore.Count > 0)
            {
                var targets = _restore.OrderBy(x => x.Focused).ToArray();
                _restore.Clear();
                foreach (var target in targets)
                {
                    batch.Token.ThrowIfCancellationRequested();
                    if (!target.Eligible(_windows, true)) continue;
                    bool moved = _windows.Any(w => w.IsFocused && !w.IsMinimized &&
                        !targets.Any(t => t.Item == w));
                    var action = target.Focused && !moved
                        ? LiveWindowAction.RestoreAndActivate : LiveWindowAction.Restore;
                    try { await target.Item.ApplyLiveAsync(action, batch.Token, preserveFocus: moved); }
                    catch (Exception e) when (!batch.IsCancellationRequested)
                    {
                        TaskbarLog.Swallowed("Restore desktop", e);
                        _skipped++;
                    }
                }
                return;
            }

            var candidates = _windows.Where(w => w.IsLocalWindow && !w.IsMinimized &&
                    !w.ObservedMinimized && (w.Pid > 0 || !string.IsNullOrEmpty(w.BundleId)))
                .Select(w => new Target(w, w.ObservationRevision, w.IsFocused)).ToArray();
            var sent = new List<Target>();
            foreach (var target in candidates)
            {
                batch.Token.ThrowIfCancellationRequested();
                if (!target.Eligible(_windows, false)) continue;
                try
                {
                    await target.Item.ApplyLiveAsync(LiveWindowAction.Minimize, batch.Token);
                    sent.Add(target);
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
            batch.Token.ThrowIfCancellationRequested();
            _restore.AddRange(sent.Where(t => t.Eligible(_windows, true)));
            _skipped += sent.Count - _restore.Count;
        }
        catch (Exception) when (batch.IsCancellationRequested) { _restore.Clear(); }
        finally
        {
            _operation = null;
            Publish();
        }
    }
}
