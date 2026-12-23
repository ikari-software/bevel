using Avalonia.Threading;
using Bevel.Core;
using Bevel.FileManager;
using Bevel.FileManager.FileOperations;
using Bevel.UI.Native;

namespace Bevel.App.ShellCore;

/// <summary>One coalescer per Filer process. The service can report every buffer from several
/// volume workers. Never queue that stream onto the dispatcher or await IPC in the copy path.</summary>
public sealed class FilerActivityPublisher : IDisposable
{
    private readonly ShellCoreClient _client;
    private readonly object _gate = new();
    private readonly Guid _session = Guid.NewGuid();
    private readonly Dictionary<FileActivityId, Entry> _live = new();
    private readonly Queue<FileActivity> _finished = new();
    private readonly CancellationTokenSource _lifetime = new();
    private long _number, _sequence;
    private bool _dirty, _pumping, _disposed;
    private const int Limit = ActivityLedger.BatchLimit / 2;

    private sealed class Entry(FileActivity value, Action show)
    {
        internal FileActivity Value = value;
        internal readonly Action Show = show;
        internal bool Published;
    }

    public FilerActivityPublisher(ShellCoreClient client)
    {
        _client = client;
        client.ConnectionChanged += OnConnection;
        client.EventReceived += OnCoreEvent;
    }

    internal void Attach(FileManagerWindow window)
    {
        window.OperationStarted += (request, handle, progress, show) =>
        {
            var native = window.TryGetPlatformHandle()?.Handle ?? 0;
            if (OperatingSystem.IsMacOS())
            {
                var ns = MacObjC.ResolveWindow(native);
                native = ns == 0 ? 0 : MacObjC.SendIntPtr(ns, MacObjC.Sel("windowNumber"));
            }
            if (native > 0) _ = ObserveAsync(native.ToInt64(), request, handle, progress, show);
        };
    }

    internal async Task ObserveAsync(long window, FileOpRequest request, IFileOpHandle handle,
        IObservable<FileOpProgress> source, Action show)
    {
        var kind = request switch
        {
            CopyRequest => FileActivityKind.Copy, MoveRequest => FileActivityKind.Move,
            DeleteRequest => FileActivityKind.Delete, RenameRequest => FileActivityKind.Rename,
            _ => FileActivityKind.Undo
        };
        var id = new FileActivityId(_session, Interlocked.Increment(ref _number));
        var entry = new Entry(new(id, Environment.ProcessId, window, kind, FileActivityState.Preparing), show);
        lock (_gate)
        {
            if (_disposed || _live.Count >= Limit) return;
            _live[id] = entry;
            Changed();
        }

        FileActivityState outcome;
        try
        {
            using var subscription = source.Subscribe(progress =>
            {
                if (progress.OperationId != handle.OperationId) return;
                lock (_gate)
                {
                    if (_disposed || !_live.ContainsKey(id)) return;
                    long total = progress.TotalBytes > 0 ? progress.TotalBytes : Math.Max(0, progress.TotalFiles);
                    long done = progress.TotalBytes > 0 ? progress.BytesTransferred : progress.CurrentFileIndex;
                    var state = progress.Status == FileOpStatus.Scanning
                        ? FileActivityState.Preparing : FileActivityState.Running;
                    done = Math.Clamp(done, 0, total);
                    var old = entry.Value;
                    if (old.Total == total) done = Math.Max(old.Done, done);
                    if (old.State == state && done == old.Done && total == old.Total) return;
                    entry.Value = old with { State = state, Total = total, Done = done };
                    Changed();
                }
            });
            var result = await handle.Completion.ConfigureAwait(false);
            outcome = result.Status switch
            {
                FileOpStatus.Completed => FileActivityState.Completed,
                FileOpStatus.PartiallyCompleted => FileActivityState.Partial,
                FileOpStatus.Cancelled => FileActivityState.Cancelled,
                _ => FileActivityState.Failed
            };
        }
        catch (OperationCanceledException) { outcome = FileActivityState.Cancelled; }
        catch (Exception) { outcome = FileActivityState.Failed; }
        lock (_gate)
        {
            if (!_live.Remove(id) || _disposed) return;
            var final = entry.Value with { State = outcome };
            // Skip a success that finished before it ever needed an indicator.
            if (entry.Published || final.Problem)
            {
                if (_finished.Count == Limit) _finished.Dequeue();
                _finished.Enqueue(final);
                Changed();
            }
        }
    }

    private void OnConnection(object? sender, bool connected)
    {
        lock (_gate)
            if (connected && !_disposed && (_live.Count > 0 || _finished.Count > 0)) Changed();
    }

    private void Changed()
    {
        _dirty = true;
        if (_pumping) return;
        _pumping = true;
        var token = _lifetime.Token;
        _ = Task.Run(() => PumpAsync(token));
    }

    private async Task PumpAsync(CancellationToken token)
    {
        int failures = 0;
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(failures > 0 ? 1000 : 250, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            ActivityReport report;
            lock (_gate)
            {
                if (_disposed || !_dirty || _live.Count + _finished.Count == 0)
                {
                    _pumping = false;
                    return;
                }
                _dirty = false;
                foreach (var active in _live.Values) active.Published = true;
                report = new(_session, ++_sequence, [.. _live.Values.Select(e => e.Value), .. _finished]);
            }
            bool ok = false;
            try
            {
                var reply = await _client.SendAsync(new(CoreCommandKind.ReportOperations, Activity: report), token)
                    .ConfigureAwait(false);
                ok = reply.Ok;
            }
            catch (Exception) { /* a reconnect republishes the current state */ }
            lock (_gate)
            {
                if (ok)
                {
                    failures = 0;
                    var delivered = report.Items.Where(item => !item.Active).Select(item => item.Id).ToHashSet();
                    while (_finished.TryPeek(out var first) && delivered.Contains(first.Id)) _finished.Dequeue();
                }
                else if (++failures <= 3 || _live.Count > 0) _dirty = true;
            }
        }
    }

    private void OnCoreEvent(CoreEvent evt)
    {
        if (evt.Kind != CoreEventKind.ShowOperation || evt.ShowOperation is not { } target ||
            target.Session != _session) return;
        Dispatcher.UIThread.Post(() =>
        {
            Action? show;
            lock (_gate) show = _live.GetValueOrDefault(target)?.Show;
            show?.Invoke();
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _live.Clear();
            _finished.Clear();
        }
        _client.ConnectionChanged -= OnConnection;
        _client.EventReceived -= OnCoreEvent;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
