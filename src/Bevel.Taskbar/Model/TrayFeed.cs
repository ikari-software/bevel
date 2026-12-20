using Avalonia.Threading;
using Bevel.Core;
using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar;

/// <summary>One subscription and one native consolidation claim per taskbar process. Each display
/// receives the same item snapshots and chooses its own tint, icon scale and overflow capacity.</summary>
internal sealed class TrayFeed(ISystemTrayHost host)
{
    private readonly ISystemTrayHost _tray = host;
    private readonly Dictionary<TrayItemId, TrayItem> _items = new();
    private readonly List<TrayViewModel> _bars = new();
    private readonly Dictionary<TrayItemId, TrayVisibility> _temporary = new();
    internal TrayVisibility Temporary(TrayItemId id) => _temporary.GetValueOrDefault(id);

    internal void SetTemporary(TrayItemId id, TrayVisibility mode)
    {
        if (!_items.ContainsKey(id)) return;
        if (mode == TrayVisibility.Automatic) _temporary.Remove(id);
        else _temporary[id] = mode;
        foreach (var bar in _bars) bar.Reslice();
    }

    private bool _started, _consolidated;
    internal bool IsDisposed => _disposed;
    private volatile bool _disposed;
    internal bool RevealBusy { get; set; }

    internal void Attach(TrayViewModel bar)
    {
        _bars.Add(bar);
        foreach (var item in _items.Values) bar.Upsert(item);
        Start();
    }

    internal void Detach(TrayViewModel bar)
    {
        if (!_bars.Remove(bar) || _bars.Count > 0) return;
        _disposed = true;
        _tray.ItemAdded -= OnItemAdded;
        _tray.ItemUpdated -= OnItemUpdated;
        _tray.ItemRemoved -= OnItemRemoved;
        _items.Clear();
    }

    internal void Consolidate(bool enabled)
    {
        if (_disposed || _consolidated == enabled) return;
        _consolidated = enabled;
        _ = _tray.SetNativeTrayHiddenAsync(enabled);
    }

    private void Upsert(TrayItem item)
    {
        if (_disposed) return;
        bool added = !_items.ContainsKey(item.Id);
        if (!added && _items[item.Id].OwnerBundleId != item.OwnerBundleId)
            _temporary.Remove(item.Id);
        _items[item.Id] = item;
        foreach (var bar in _bars) bar.Upsert(item);
        if (added && _consolidated) _ = _tray.SetNativeTrayHiddenAsync(true);
    }

    private void Remove(TrayItemId id)
    {
        if (_disposed || !_items.Remove(id)) return;
        _temporary.Remove(id);
        foreach (var bar in _bars) bar.Remove(id);
        if (_consolidated) _ = _tray.SetNativeTrayHiddenAsync(true);
    }

    /// <summary>Subscribes to the host and pulls the initial snapshot. Idempotent. While the pull is in
    /// flight (bevel-ujx8), stream events queue instead of posting: the snapshot may be stale by then,
    /// so the queue is replayed in order AFTER the snapshot is applied — otherwise an item removed in
    /// between would be resurrected by the upsert.</summary>
    private async void Start()
    {
        if (_started || _disposed) return;
        _started = true;

        _seeding = true;
        _tray.ItemAdded += OnItemAdded;
        _tray.ItemUpdated += OnItemUpdated;
        _tray.ItemRemoved += OnItemRemoved;

        try
        {
            var items = await _tray.GetItemsAsync();
            Dispatcher.UIThread.Post(() =>
            {
                foreach (var i in items) Upsert(i);
                ReplaySeedQueue();
            });
        }
        catch
        {
            // Best-effort initial pull; the Changes stream still delivers items as events.
            Dispatcher.UIThread.Post(ReplaySeedQueue);
        }
    }

    private bool _seeding;
    private readonly object _seedGate = new();
    private List<Action>? _seedReplay;

    /// <summary>Ends the seeding phase and runs the queued stream events in arrival order (UI thread).</summary>
    private void ReplaySeedQueue()
    {
        List<Action> replay;
        lock (_seedGate)
        {
            _seeding = false;
            replay = _seedReplay ?? new List<Action>();
            _seedReplay = null;
        }
        foreach (var a in replay) a();
    }

    private void SeedOrPost(Action a)
    {
        lock (_seedGate)
        {
            if (_seeding) { (_seedReplay ??= new List<Action>()).Add(a); return; }
        }
        Post(a);
    }

    private void OnItemAdded(object? sender, TrayItem item) => SeedOrPost(() => Upsert(item));
    private void OnItemUpdated(object? sender, TrayItem item) => SeedOrPost(() => Upsert(item));
    private void OnItemRemoved(object? sender, TrayItem item) => SeedOrPost(() => Remove(item.Id));

    private static void Post(Action a) => Dispatcher.UIThread.Post(a);
}
