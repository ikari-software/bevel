
namespace Bevel.Core.Updates;

/// <summary>What a check found. <see cref="None"/> is both "no update" and "nothing to check against",
/// which the UI treats identically — a shell with no feed configured must look exactly like a shell that
/// is up to date, never like one that is failing. <see cref="Ready"/> means the package is already
/// downloaded and a restart can apply it (bevel-ym0 / UPD-03).</summary>
public sealed record UpdateAvailability(bool Available, string? Version = null, string? Notes = null, bool Ready = false)
{
    public static readonly UpdateAvailability None = new(false);
}

/// <summary>
/// Where update information comes from. The shipping implementation is
/// <c>VelopackUpdateSource</c> in Bevel.App (UPD-01: Velopack on all platforms); tests and the
/// no-feed case use <see cref="NoUpdateSource"/>.
///
/// What this project owns, and what is implemented, is the POLICY around the check: how often, whether
/// it survives a restart, and the rule that a check never applies anything mid-session.
/// </summary>
public interface IUpdateSource
{
    /// <summary>Asks the feed whether something newer than <paramref name="currentVersion"/> exists.
    /// Never throws: a network failure is not an error the user should see, it is simply "not now".</summary>
    ValueTask<UpdateAvailability> CheckAsync(string feedUrl, string currentVersion, CancellationToken ct);
}

/// <summary>
/// The "download it in the background" half of UPD-03 (bevel-ym0): after a check reports a newer
/// version, the core asks this to fetch and verify the package so a restart can apply it immediately.
/// The launcher still owns the actual apply/relaunch; this type only prepares the local package.
/// </summary>
public interface IUpdatePreparer
{
    /// <summary>True when this binary is installed in a way the updater can apply (a Velopack-installed
    /// app). A dev/portable/DMG run returns false so the UI never offers an update it cannot deliver.</summary>
    bool CanApply { get; }

    /// <summary>The package already downloaded and waiting for a restart, or null when there is none.
    /// This is a local, no-network read: it lets a restarted core report a pending update without
    /// waiting for the next scheduled check.</summary>
    UpdateAvailability? Pending { get; }

    /// <summary>Downloads the newest package when needed. False means "not ready — retry later"; it never
    /// surfaces an error. Cancellation must propagate.</summary>
    ValueTask<bool> PrepareAsync(string feedUrl, CancellationToken ct);
}

/// <summary>The test/no-feed source. Always reports nothing available.
///
/// It exists so "no update source" is a stated registration rather than an unbound dependency that
/// fails at resolve time.</summary>
public sealed class NoUpdateSource : IUpdateSource
{
    public static readonly NoUpdateSource Instance = new();

    public ValueTask<UpdateAvailability> CheckAsync(string feedUrl, string currentVersion, CancellationToken ct)
        => ValueTask.FromResult(UpdateAvailability.None);
}
