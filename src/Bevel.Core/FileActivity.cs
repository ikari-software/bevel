using System.Text.Json.Serialization;

namespace Bevel.Core;

/// <summary>Only counters and opaque identifiers may cross into the taskbar. There is deliberately
/// no place for file names, titles, messages, paths, volume keys or a cancellation token.</summary>
public readonly record struct FileActivityId(Guid Session, long Number);
public enum FileActivityKind { Copy, Move, Delete, Rename, Undo }
public enum FileActivityState { Preparing, Running, Completed, Partial, Cancelled, Failed }

public sealed record FileActivity(FileActivityId Id, int Pid, long Window, FileActivityKind Kind,
    FileActivityState State, long Done = 0, long Total = 0)
{
    [JsonIgnore] public bool Active => State is FileActivityState.Preparing or FileActivityState.Running;
    [JsonIgnore] public bool Problem => State is FileActivityState.Failed or FileActivityState.Partial;
    [JsonIgnore] public int? Percent => Total <= 0 ? null : (int)Math.Clamp(
        Math.Floor(Done * 100d / Total), 0, Active ? 99 : 100);

    public static int? MeanPercent(IEnumerable<FileActivity> operations)
    {
        int count = 0, sum = 0;
        foreach (var op in operations)
        {
            if (op.Percent is not { } percent) return null;
            sum += percent;
            count++;
        }
        return count == 0 ? null : sum / count;
    }
}
