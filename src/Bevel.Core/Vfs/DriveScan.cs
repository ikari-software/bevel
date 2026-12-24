using System.Collections.Concurrent;

namespace Bevel.Core.Vfs;

/// <summary>What is known about a drive after looking at it.</summary>
/// <param name="Problem">Why it can't be opened ("no disc"), or null when it is ready.</param>
internal sealed record DriveState(
    DriveType Type, string? Problem = null, string? Label = null, long Total = 0, long Free = 0, string Format = "");

/// <summary>A drive as listed, before anyone has looked at it.</summary>
/// <param name="Type"><see cref="DriveType.Unknown"/> where even the type takes a look (Unix).</param>
internal sealed record DriveEntry(string Mount, DriveType Type);

/// <summary>
/// Lists drives without letting a slow one hold up the rest. Every drive is looked at on its own thread;
/// one that doesn't answer in time is listed as "not responding", and its answer is used next time.
/// </summary>
internal sealed class DriveScan(
    Func<IReadOnlyList<DriveEntry>> list, Func<DriveEntry, DriveState?> look, TimeSpan patience)
{
    private sealed record Look(Task<DriveState?> Now, DriveState? Before);

    private readonly ConcurrentDictionary<string, Look> _looks = new();

    /// <summary>The drives that <paramref name="wanted"/> accepts and that are worth showing.</summary>
    /// <param name="recheckNetwork">False to use the last answer of network drives: asking one that is offline
    /// keeps the network busy for many seconds.</param>
    public async Task<IReadOnlyList<(DriveEntry Drive, DriveState State)>> ReadAsync(
        Func<DriveEntry, bool>? wanted, bool recheckNetwork, CancellationToken ct)
    {
        var drives = list().Where(d => wanted?.Invoke(d) ?? true).ToList();
        var looks = drives.ConvertAll(d => Start(d, recheckNetwork || d.Type != DriveType.Network));
        var awaited = looks.Where((_, i) => recheckNetwork || drives[i].Type != DriveType.Network).Select(l => l.Now);
        await Task.WhenAny(Task.WhenAll(awaited), Task.Delay(patience, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var found = new List<(DriveEntry, DriveState)>();
        for (var i = 0; i < drives.Count; i++)
        {
            var state = looks[i].Now.IsCompleted ? looks[i].Now.Result
                : looks[i].Before ?? new DriveState(drives[i].Type, "not responding");
            if (state is not null) found.Add((drives[i], state));
        }
        return found;
    }

    private Look Start(DriveEntry drive, bool again)
    {
        // A look that hangs is never doubled: threads would pile up behind a dead share.
        if (_looks.TryGetValue(drive.Mount, out var last) && (!last.Now.IsCompleted || !again)) return last;
        var before = last?.Now.Result;
        return _looks[drive.Mount] = new Look(Task.Factory.StartNew(() =>
        {
            try { return look(drive); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default), before);
    }

    // ── The real drives ───────────────────────────────────────────────────────

    public static IReadOnlyList<DriveEntry> System()
    {
        try
        {
            return DriveInfo.GetDrives().Select(d => new DriveEntry(d.RootDirectory.FullName,
                OperatingSystem.IsWindows() ? d.DriveType : DriveType.Unknown)).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Null when the drive isn't worth showing.</summary>
    public static DriveState? LookAt(DriveEntry drive, Func<string, string?>? label)
    {
        var info = new DriveInfo(drive.Mount);
        var type = info.DriveType;
        if (type == DriveType.Ram && !OperatingSystem.IsWindows()) return null;   // tmpfs and the like
        try
        {
            // .NET on Unix gives the mount path as the label, which is no label at all.
            var name = label?.Invoke(drive.Mount);
            if (string.IsNullOrWhiteSpace(name)) name = info.VolumeLabel;
            if (string.IsNullOrWhiteSpace(name) || name == info.Name) name = null;
            return new DriveState(type, null, name, info.TotalSize, info.TotalFreeSpace, info.DriveFormat);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return OperatingSystem.IsWindows() && ProblemOf(type, e.HResult) is { } problem ? new DriveState(type, problem) : null;
        }
    }

    /// <summary>What to say about a Windows drive that failed with <paramref name="error"/>. Null for an empty
    /// card reader slot, which File Explorer hides too.</summary>
    internal static string? ProblemOf(DriveType type, int error)
    {
        const int bitLockerLocked = unchecked((int)0x80310000);
        if (error == bitLockerLocked) return "locked";
        return type switch
        {
            DriveType.CDRom => "no disc",
            DriveType.Network => "disconnected",
            DriveType.Removable => null,
            _ => "not available",
        };
    }

    /// <summary>Whether a mount is a disk the user would recognise, not part of the system's plumbing.</summary>
    public static bool IsUserMount(string mount)
        => OperatingSystem.IsWindows() || (OperatingSystem.IsMacOS() ? IsMacUserMount(mount) : IsLinuxUserMount(mount));

    internal static bool IsMacUserMount(string mount)
        => mount == "/" || (mount.StartsWith("/Volumes/", StringComparison.Ordinal) && !mount.Contains("/."));

    private static readonly string[] LinuxSystemRoots =
        ["proc", "sys", "dev", "run", "boot", "snap", "var", "etc", "tmp", "usr", "lib", "lib64", "bin", "sbin", "nix", "efi"];

    internal static bool IsLinuxUserMount(string mount)
        => mount.StartsWith("/run/media/", StringComparison.Ordinal)
        || !LinuxSystemRoots.Contains(mount.Split('/', 3) is [_, var top, ..] ? top : "");
}
