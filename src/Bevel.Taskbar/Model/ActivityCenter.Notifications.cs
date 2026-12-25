using Avalonia.Threading;
using Bevel.Core;

namespace Bevel.Taskbar;

internal sealed record ActivityNotice(Guid Id, DateTimeOffset When, string Message, bool Problem, bool Update);

public sealed partial class ActivityCenter
{
    internal const int HistoryLimit = 50;
    private readonly List<ActivityNotice> _history = new();
    internal IReadOnlyList<ActivityNotice> History => _history;
    private readonly HashSet<FileActivityId> _seen = new();
    private readonly Queue<FileActivityId> _order = new();
    private string? _seenVersion;
    private readonly HashSet<Guid> _unread = new();
    internal int Unread => _unread.Count;
    internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    private DispatcherTimer? _clock;
    internal DateTimeOffset? FocusUntil { get; private set; }
    internal bool Quiet { get; private set; }
    internal bool Suppress => Quiet || FocusUntil != null;
    private DateTimeOffset _until;
    private readonly List<ActivityNotice> _pending = [];
    internal int Waiting => _pending.Count;
    private const int PendingLimit = 5;

    public void RepairRequested(bool accepted) =>
        Report(accepted ? "Reconnecting to Bevel services…" : "Couldn’t restart Bevel services.", !accepted);

    public void Report(string message, bool problem)
    {
        if (_disposed) return;
        Add(message, problem, false);
        Changed?.Invoke();
    }
    internal ActivityNotice? Preview { get; private set; }

    /// <summary>True the first time a finished operation is met.</summary>
    private bool FirstSight(FileActivity item)
    {
        if (item.Active || !_seen.Add(item.Id)) return false;
        _order.Enqueue(item.Id);
        // More than the core's entire replay window. Dismiss and Clear must survive a resync.
        if (_order.Count > 256) _seen.Remove(_order.Dequeue());
        return true;
    }

    partial void MarkSeen(FileActivity[] snapshot)
    {
        foreach (var item in snapshot) FirstSight(item);
    }

    partial void RecordOutcomes(FileActivity[] snapshot)
    {
        foreach (var item in snapshot)
        {
            if (!FirstSight(item)) continue;
            string status = item.State switch
            {
                FileActivityState.Completed => "completed",
                FileActivityState.Partial => "only partly completed",
                FileActivityState.Cancelled => "cancelled",
                _ => "failed"
            };
            Add($"{item.Kind} {status}", item.Problem, false);
        }
    }

    internal void UpdateReady(string? version)
    {
        if (_disposed || string.IsNullOrWhiteSpace(version) || version == _seenVersion) return;
        _seenVersion = version;
        Add($"Bevel {version} is ready. Restart from Start to update.", false, true);
        Changed?.Invoke();
    }

    private void Add(string message, bool problem, bool update)
    {
        var notice = new ActivityNotice(Guid.NewGuid(), Now(), message, problem, update);
        _history.Insert(0, notice);
        if (_history.Count > HistoryLimit)
        {
            var expired = _history[^1];
            _unread.Remove(expired.Id);
            _pending.Remove(expired);
            if (Preview == expired) NextPreview();
            _history.RemoveAt(_history.Count - 1);
        }
        _unread.Add(notice.Id);
        if (Suppress) return;
        // A single quiet, non-activating preview. Coalesce identical summaries and keep
        // failures ahead of routine completions, without extending the visible timeout.
        if (Preview?.Message == message || _pending.Any(p => p.Message == message)) return;
        if (Preview == null)
        {
            Preview = notice;
            _until = Now().AddSeconds(10);
            StartTimer();
            return;
        }
        if (problem && !Preview.Problem)
        {
            Preview = notice;
            return;
        }
        if (_pending.Count >= PendingLimit)
        {
            int ordinary = _pending.FindIndex(n => !n.Problem);
            if (ordinary < 0 && !problem) return;
            _pending.RemoveAt(Math.Max(0, ordinary));
        }
        if (problem) _pending.Insert(0, notice);
        else _pending.Add(notice);
    }

    private void NextPreview()
    {
        Preview = _pending.FirstOrDefault();
        if (Preview == null) return;
        _pending.RemoveAt(0);
        _until = Now().AddSeconds(10);
    }

    internal void MarkRead()
    {
        if (Preview == null && Unread == 0) return;
        Preview = null;
        _pending.Clear();
        _unread.Clear();
        Changed?.Invoke();
    }

    internal void Dismiss(Guid? id = null)
    {
        _history.RemoveAll(row => id == null || row.Id == id);
        if (id == null) _unread.Clear();
        else _unread.Remove(id.Value);
        _pending.RemoveAll(row => id == null || row.Id == id);
        if (id == null || Preview?.Id == id) NextPreview();
        Changed?.Invoke();
    }

    internal void SetQuiet(bool enabled)
    {
        if (_disposed || enabled == Quiet) return;
        Quiet = enabled;
        ApplySuppression();
    }

    internal void SetFocus(TimeSpan? duration)
    {
        if (_disposed) return;
        FocusUntil = duration is { TotalMinutes: > 0 and <= 1440 } span ? Now() + span : null;
        if (FocusUntil != null) StartTimer();
        ApplySuppression();
    }

    private void ApplySuppression()
    {
        if (Suppress) { Preview = null; _pending.Clear(); }
        foreach (var item in _windows) item.SetQuiet(Suppress);
        Changed?.Invoke();
    }

    partial void OnWindowsChanged()
    {
        if (Suppress) foreach (var item in _windows) item.SetQuiet(true);
    }

    private void StartTimer()
    {
        if (_clock == null)
        {
            _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _clock.Tick += Tick;
        }
        _clock.Start();
    }

    internal void Tick(object? sender, EventArgs args)
    {
        if (FocusUntil <= Now()) SetFocus(null);
        if (Preview != null && _until <= Now())
        {
            NextPreview();
            Changed?.Invoke();
        }
        if (FocusUntil == null && Preview == null) _clock?.Stop();
    }

    partial void StopNotifications()
    {
        if (_clock == null) return;
        _clock.Tick -= Tick;
        _clock.Stop();
    }
}
