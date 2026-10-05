using Bevel.UI;

namespace Bevel.Taskbar.Components;

/// <summary>
/// Where surface regions live, and how tightly. A region holds RENDERED FILE PREVIEWS — thumbnails of
/// whatever is in the user's Downloads folder — so it is exactly the class of file the shell already
/// hardens its control-socket directories for, and <c>%TEMP%</c> is the wrong home on two counts
/// (fix round 1): it is world-traversable on Unix, and on Windows it is subject to Storage Sense
/// cleanup, which can delete a live mapped file mid-session.
///
/// <para>Root chosen to match <c>Bevel.App.BevelRuntimeDir</c> — <c>%LOCALAPPDATA%\bevel</c> on
/// Windows (which inherits the user profile's user-only ACL, the 0700 equivalent, and is exempt from
/// Storage Sense), the historical temp location elsewhere, where the 0700 mode below is what does the
/// work. Duplicated rather than referenced for a reason stronger than any rule: <c>Bevel.App</c>
/// already references <c>Bevel.Taskbar</c>, so a reference back the other way is a circular project
/// dependency and simply cannot be written — and <c>BevelRuntimeDir</c> is <c>internal</c> to
/// <c>Bevel.App</c> besides. (An earlier version of this comment cited ARCH-03 for it; ARCH-03's
/// actual text is scoped to feature modules not referencing a CONCRETE PAL, which is a different
/// rule, and a reference that does not say what it was invoked for is worse than none — fix round 2.)
/// The shell can still pass its own directory explicitly, which is what production should do.</para>
/// </summary>
public static class SurfaceRegions
{
    /// <summary>The default region directory. Not created by this property — see
    /// <see cref="EnsureDirectory"/>.</summary>
    public static string DefaultDirectory => Path.Combine(
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "bevel")
            : Path.GetTempPath(),
        "bevel-surfaces");

    /// <summary>
    /// The region file one surface's frames live in — <b>the BAR's naming, not the component's</b>
    /// (stacks-switchover Task 6b). This is the answer to the question <c>SurfaceFrameBuffer</c>'s own
    /// doc deferred: its recorded intention was for both sides to DERIVE the name from the bus session
    /// secret, and naming it bar-side in <see cref="SurfaceAssignment"/> instead needs no derivation at
    /// all and closes a hole that scheme would not have — a component that NAMES its own region (what
    /// the built-in stack's injected <c>announceRegion</c> callback effectively did) is a component
    /// handing the bar an arbitrary path to memory-map. Unguessability comes for free: the directory is
    /// owner-only (<see cref="EnsureDirectory"/>) and the bar is the only thing that picks names.
    ///
    /// <para>The DEVICE SIZE is in the name deliberately — a replacement region (a scale change, an
    /// accepted intrinsic-size change) must never truncate a file another process still has mapped, so
    /// a new geometry gets a new name and the old file is deleted by its writer once it is closed.</para>
    ///
    /// <para>Both ids are sanitized: an instance id is 12 hex characters by construction
    /// (<c>ComponentInstance.NewId</c>) and a primitive key comes from a manifest, but a hand-edited
    /// settings.db or a third-party manifest can carry anything, and these become a FILE NAME.</para>
    /// </summary>
    public static string PathFor(
        string directory, string instanceId, string primitiveKey, int deviceWidth, int deviceHeight)
        => Path.Combine(
            directory,
            $"surface-{Sanitize(instanceId)}-{Sanitize(primitiveKey)}-{deviceWidth}x{deviceHeight}.sfb");

    private static string Sanitize(string value)
    {
        var chars = (value ?? "").ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (!char.IsAsciiLetterOrDigit(chars[i]) && chars[i] is not ('-' or '_')) chars[i] = '_';
        return chars.Length == 0 ? "anon" : new string(chars);
    }

    /// <summary>Creates <paramref name="directory"/> owner-only (0700 off Windows), the same mode and
    /// the same reasoning as <c>FilerControlEndpoint.EnsureDir</c>. Idempotent; does NOT re-harden a
    /// directory that already exists, matching that precedent.</summary>
    public static void EnsureDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(
                directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}

/// <summary>
/// The bar side of surface-region discovery: surface key → a READER-role <see cref="SurfaceFrameBuffer"/>
/// mapped over the region the owning component created. Hand <see cref="Find"/> to
/// <see cref="SurfaceFrameReader"/>'s constructor; have whatever owns the components call
/// <see cref="Set"/> when one announces (or retires) a region.
///
/// <para><b>Why a path and a byte ceiling rather than the component's own buffer object.</b> A
/// built-in runs in the bar's process, so it COULD hand over the very
/// <see cref="SurfaceFrameBuffer"/> it publishes through — and that would quietly give the bar a
/// writer on a component's surface, which is the privileged shortcut spec §2.1 exists to prevent (and
/// the transport's own contract is SINGLE writer). Taking a path instead means the bar maps the region
/// read-only, exactly as it would a third-party component's, and the only thing a built-in gets for
/// being in-process is that it can pass the path in a delegate instead of over the bus.</para>
///
/// <para><b>Thread-safe, because the two sides are different threads:</b> <see cref="Set"/> is called
/// from whichever thread the component publishes on, while <see cref="Find"/> is called on the UI
/// thread from inside <c>ComponentBarHost</c>'s posted blit. The open is attempted lazily, inside
/// <see cref="Find"/>, so a region announced before its file is fully initialized still attaches on
/// a later frame rather than being written off forever — and a detached open is not cached, so it is
/// retried rather than remembered as a permanent miss.</para>
///
/// <para><b>Replaced regions are RETIRED, not disposed.</b> A component that repaints at a new scale
/// announces a new, differently-sized region; disposing the old mapping at that moment can race a
/// blit that is already past <see cref="SurfaceFrameBuffer"/>'s detached check and make it throw out
/// of the closed accessor (the transport's own doc describes that window). The bar survives it —
/// the posted blit is wrapped — but a known throw is not a design. They are kept until this cache is
/// disposed instead; a scale change is a handful of events per session, not a stream.</para>
/// </summary>
public sealed class SurfaceRegionCache : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (string Path, int MaxBgraBytes)> _locations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SurfaceFrameBuffer> _open = new(StringComparer.Ordinal);
    private readonly List<SurfaceFrameBuffer> _retired = new();
    private bool _disposed;

    /// <summary>
    /// Records (or, with a null <paramref name="path"/>, forgets) where one surface's frames live.
    /// <paramref name="maxBgraBytes"/> must be the value the WRITER created the region with: the
    /// transport refuses a geometry mismatch rather than reinterpreting it.
    /// </summary>
    public void Set(string key, string? path, int maxBgraBytes)
    {
        if (string.IsNullOrEmpty(key)) return;
        lock (_gate)
        {
            if (_disposed) return;
            if (_open.Remove(key, out var previous)) _retired.Add(previous);   // see the class doc
            if (string.IsNullOrEmpty(path) || maxBgraBytes <= 0) _locations.Remove(key);
            else _locations[key] = (path, maxBgraBytes);
        }
    }

    /// <summary>The region holding <paramref name="key"/>'s frames, or null when none has been
    /// announced or the mapping could not be opened. Never throws — this runs inside the bar's blit.</summary>
    public SurfaceFrameBuffer? Find(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        lock (_gate)
        {
            if (_disposed) return null;
            if (_open.TryGetValue(key, out var existing)) return existing;
            if (!_locations.TryGetValue(key, out var location)) return null;

            SurfaceFrameBuffer region;
            try
            {
                region = SurfaceFrameBuffer.CreateOrOpen(
                    location.Path, location.MaxBgraBytes, isWriter: false);
            }
            catch (Exception ex)
            {
                // CreateOrOpen's reader role is documented not to throw for an absent or foreign
                // region, but it is still a filesystem call on a path this process does not own.
                TaskbarLog.Swallowed($"surface region open {key}", ex);
                return null;
            }

            if (!region.IsAttached)
            {
                region.Dispose();
                return null;   // not cached: the next frame tries again
            }

            _open[key] = region;
            return region;
        }
    }

    public void Dispose()
    {
        List<SurfaceFrameBuffer> all;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            all = new List<SurfaceFrameBuffer>(_open.Values);
            all.AddRange(_retired);
            _open.Clear();
            _retired.Clear();
            _locations.Clear();
        }
        foreach (var region in all)
        {
            try { region.Dispose(); }
            catch (Exception ex) { TaskbarLog.Swallowed("surface region dispose", ex); }
        }
    }
}
