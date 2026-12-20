using Bevel.Core;

namespace Bevel.App.ShellCore;

/// <summary>Accessed under the core projection lock. The transport owns its entries. Each update
/// replaces that transport's live rows, so a dropped intermediate frame needs no replay.</summary>
internal sealed class ActivityLedger
{
    internal const int BatchLimit = 64;
    internal const int ActiveLimit = 256;
    private readonly Dictionary<Guid, ActivityReport> _byConnection = new();
    private readonly Queue<FileActivity> _outcomes = new();
    private readonly HashSet<FileActivityId> _terminal = new();

    internal bool Apply(Guid connection, ActivityReport? report)
    {
        if (report is not { Sequence: > 0, Items.Length: <= BatchLimit } || report.Session == Guid.Empty)
            return false;
        if (_byConnection.TryGetValue(connection, out var previous) &&
            (previous.Session != report.Session || previous.Sequence >= report.Sequence)) return false;
        if (_byConnection.Any(kv => kv.Key != connection && kv.Value.Session == report.Session)) return false;
        var ids = new HashSet<FileActivityId>();
        foreach (var item in report.Items)
        {
            if (item == null || item.Pid <= 0 || item.Window <= 0 || item.Id.Number <= 0 ||
                item.Id.Session != report.Session || !ids.Add(item.Id) || !Enum.IsDefined(item.Kind) ||
                !Enum.IsDefined(item.State) || item.Done < 0 || item.Total < item.Done ||
                item.Active && _terminal.Contains(item.Id)) return false;
        }
        var active = report.Items.Where(item => item.Active).ToArray();
        if (active.Length + _byConnection.Where(pair => pair.Key != connection)
            .Sum(pair => pair.Value.Items.Length) > ActiveLimit) return false;
        _byConnection[connection] = report with { Items = active };
        foreach (var item in report.Items)
        {
            if (item.Active || !_terminal.Add(item.Id)) continue;
            _outcomes.Enqueue(item);
            if (_outcomes.Count > BatchLimit) _terminal.Remove(_outcomes.Dequeue().Id);
        }
        return true;
    }

    internal bool Remove(Guid connection) =>
        _byConnection.Remove(connection, out var previous) && previous.Items.Length > 0;

    internal Guid? Owner(FileActivityId id)
    {
        foreach (var (client, state) in _byConnection)
            if (state.Items.Any(i => i.Id == id)) return client;
        return null;
    }

    internal CoreEvent Snapshot() => new(CoreEventKind.ActivitySnapshot,
        Operations: [.. _byConnection.Values.SelectMany(x => x.Items), .. _outcomes]);
}
