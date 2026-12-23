using System.Diagnostics;
using System.IO.Enumeration;
using System.Reactive.Subjects;

namespace Bevel.Core.Vfs;

/// <summary>
/// Watches a place by comparing a cheap fingerprint of it now and then. Unlike a
/// <see cref="FileSystemWatcher"/> it keeps no handle open between looks, and it survives the place going
/// away and coming back.
/// </summary>
internal sealed class PollingWatcher : IDirectoryWatcher
{
    /// <summary>The fingerprint of a place that can't be read.</summary>
    internal const long Gone = long.MinValue;

    private static readonly TimeSpan Slowest = TimeSpan.FromSeconds(30);

    private readonly Subject<FsChangeBatch> _changes = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>Takes the first fingerprint before returning, so call it off the UI thread.</summary>
    public PollingWatcher(Func<long> fingerprint, TimeSpan interval)
    {
        var clock = Stopwatch.StartNew();
        var first = fingerprint();
        _ = RunAsync(fingerprint, first, interval, Pause(interval, clock.Elapsed), _stop.Token);
    }

    public IObservable<FsChangeBatch> Changes => _changes;

    /// <summary>Looking may take 2% of the time at most, so a huge or slow folder is checked less often.</summary>
    internal static TimeSpan Pause(TimeSpan interval, TimeSpan cost)
        => cost * 50 <= interval ? interval : cost * 50 < Slowest ? cost * 50 : Slowest;

    private async Task RunAsync(Func<long> fingerprint, long last, TimeSpan interval, TimeSpan pause, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(pause, ct).ConfigureAwait(false);
                var clock = Stopwatch.StartNew();
                var now = fingerprint();
                pause = Pause(interval, clock.Elapsed);
                if (now == last) continue;
                last = now;
                Notify();
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Notify()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try { _changes.OnNext(new FsChangeBatch([], [], [], [])); }   // empty lists mean "read it again"
            catch { /* a failing subscriber must not end the watching */ }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _stop.Cancel();
        _stop.Dispose();
        _changes.Dispose();
    }

    /// <summary>Changes when an entry of the folder appears, goes, is renamed or gets new contents.</summary>
    internal static long OfFolder(string path)
    {
        try
        {
            long sum = 0;
            var entries = new FileSystemEnumerable<int>(path,
                static (ref FileSystemEntry e) => HashCode.Combine(
                    string.GetHashCode(e.FileName), e.Length, e.LastWriteTimeUtc, e.Attributes),
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
            foreach (var entry in entries) sum += entry + 1L;   // a sum, so the order doesn't matter
            return sum;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Gone; }
    }
}
