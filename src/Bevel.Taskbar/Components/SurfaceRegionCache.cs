using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
    /// a new geometry gets a new name. The old file is NOT deleted by its writer (fix round 3, finding
    /// G — a mapping does not follow an unlink, and the bar keeps one); the bar reclaims the directory
    /// at startup instead, and the name being derived from instance plus geometry is what makes a
    /// later run RE-ATTACH rather than accumulate.</para>
    ///
    /// <para>THE BAR is in the name too. Every display's bar composes the same instance list, so without
    /// it two components would write one region, and the transport allows a single writer.</para>
    ///
    /// <para>Both ids are sanitized: an instance id is 12 hex characters by construction
    /// (<c>ComponentInstance.NewId</c>) and a primitive key comes from a manifest, but a hand-edited
    /// settings.db or a third-party manifest can carry anything, and these become a FILE NAME. See
    /// <see cref="Sanitize"/> on why that escaping has to be INJECTIVE rather than merely safe.</para>
    /// </summary>
    public static string PathFor(
        string directory, string instanceId, string primitiveKey, int deviceWidth, int deviceHeight,
        int bar = 0)
        => Path.Combine(
            directory,
            $"surface-b{bar}-{Sanitize(instanceId)}-{Sanitize(primitiveKey)}-{deviceWidth}x{deviceHeight}.sfb");

    /// <summary>
    /// One id as a file-name segment, escaped <b>INJECTIVELY</b> — distinct inputs always give
    /// distinct output (fix round 1, finding 7).
    ///
    /// <para>The previous version replaced every disallowed character with <c>_</c>, which COLLAPSED
    /// distinct ids onto one path: <c>"a.b"</c> and <c>"a_b"</c> both became <c>"a_b"</c>, so two
    /// different primitives of one instance would have shared a region — two writers on a transport
    /// whose entire correctness argument is SINGLE writer, producing frames neither published. Same
    /// class as the key-collision gap already filed for an unescaped separator. It also bounded
    /// nothing, so a long third-party key could push the name past the filesystem's limit and the
    /// surface would fail at <c>CreateOrOpen</c> with no explanation.</para>
    ///
    /// <para><b>Why the escape marker is <c>_</c> and not <c>-</c>:</b> <c>-</c> is
    /// <see cref="PathFor"/>'s own delimiter between segments, and a segment that can CONTAIN the
    /// delimiter makes the concatenation ambiguous even when each segment is individually injective
    /// (<c>S(i)+"-"+S(k)</c> could be re-split elsewhere). Keeping <c>-</c> out of the segment
    /// alphabet entirely makes the whole file name injective in the pair, not just in each half.
    /// So: ASCII letters and digits pass through, and EVERY other character — <c>_</c> and <c>-</c>
    /// included — becomes <c>_</c> plus its four-hex-digit UTF-16 code unit.</para>
    ///
    /// <para>Over-length names are truncated with a hash of the WHOLE original appended, because
    /// truncation on its own would reintroduce exactly the collisions the escaping just removed.
    /// SHA-256 here is a name discriminator, not a security boundary — unguessability comes from the
    /// owner-only directory (<see cref="EnsureDirectory"/>), which is why a truncated prefix of it
    /// is fine.</para>
    ///
    /// <para><b>The truncated shape is DISJOINT from the untruncated one</b> (fix round 2,
    /// finding F), which is what keeps injectivity structural across that boundary instead of
    /// resting on the hash. An untruncated output can never contain <c>__</c>: letters and digits
    /// pass through, every other character becomes <c>_</c> followed by four HEX digits, and hex
    /// digits are not <c>_</c> — so no two underscores can ever become adjacent, and the output
    /// never ends in one either. The truncation marker is therefore <c>__</c>: its presence alone
    /// proves a name was truncated, so a truncated name cannot collide with ANY untruncated one at
    /// all. Within the truncated class the discriminator is still the hash, which is the one place
    /// 48 bits is doing the work and is stated here rather than implied.</para>
    /// </summary>
    internal static string Sanitize(string value)
    {
        var raw = value ?? "";
        var escaped = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            if (char.IsAsciiLetterOrDigit(c)) escaped.Append(c);
            else escaped.Append('_').Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
        }

        if (escaped.Length == 0) return "anon";
        if (escaped.Length <= MaxSegmentLength) return escaped.ToString();

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..HashLength];
        return string.Concat(escaped.ToString(0, MaxSegmentLength - HashLength - 2), "__", hash);
    }

    /// <summary>Segment ceiling. Two of these plus the <c>surface-</c> prefix, the dimensions and the
    /// extension stay well inside the 255-byte component limit every filesystem Bevel targets
    /// allows.</summary>
    private const int MaxSegmentLength = 48;

    private const int HashLength = 12;

    /// <summary>
    /// Creates <paramref name="directory"/> owner-only (0700 off Windows), the same mode and the
    /// same reasoning as <c>FilerControlEndpoint.EnsureDir</c> — and, unlike that precedent,
    /// <b>RE-HARDENS one that already exists</b>.
    ///
    /// <para>Fix round 2, finding C. The deliberate "do not re-mode an existing directory" choice
    /// was defensible while the mode was nobody's business but the shell's. It stopped being
    /// defensible when <c>SurfaceAssignment</c> began PROMISING a third-party writer that the parent
    /// of its region path is already owner-only: the default location sits under
    /// <see cref="Path.GetTempPath"/> off Windows, where a pre-existing directory may be anything at
    /// all — so the contract was asserting something the bar did not always deliver. A contract that
    /// overstates is worse than a modest one, and of the two ways to close that gap (weaken the
    /// promise, or keep it) keeping it is the one that protects the user's rendered file previews.
    /// Both were done: this is now unconditional, and the proto says "owner-only where the platform
    /// expresses it", because on Windows the guarantee really is the inherited user-profile ACL
    /// rather than a mode this code sets.</para>
    ///
    /// <para>Re-moding is safe to repeat: it is this process's own runtime directory, the mode it
    /// sets is the most restrictive useful one, and a user who widened it did not do so for a
    /// directory of thumbnail caches.</para>
    ///
    /// <para><b>Reports a VERDICT rather than swallowing failure</b> (fix round 3, finding I). The
    /// previous version logged a failed re-mode and returned as if it had succeeded, so the bar went
    /// on to send a region path inside a directory that was not restricted at all — the proto's
    /// promise to a writer could be false exactly when it mattered (a pre-existing
    /// <c>$TMPDIR/bevel-surfaces</c> owned by another user). The caller withholds the assignment on
    /// false. Also NO LONGER PROBES <c>Exists</c> FIRST: the mode is set unconditionally after the
    /// idempotent create, which removes a narrow <c>Exists</c>→<c>CreateDirectory</c> TOCTOU as well
    /// as the "created-with-mode only applies to a directory this call created" trap, and then read
    /// back — a verdict based on what the filesystem reports, not on which branch was taken.</para>
    /// </summary>
    /// <returns>True when the directory exists and is restricted to the user as far as the platform
    /// expresses it: mode 0700 off Windows; on Windows, existence plus the ACL inherited from the
    /// user profile, which this code does not set and therefore does not verify.</returns>
    public static bool EnsureDirectory(string directory)
    {
        const UnixFileMode OwnerOnly =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(directory);
                return Directory.Exists(directory);
            }

            Directory.CreateDirectory(directory, OwnerOnly);
            File.SetUnixFileMode(directory, OwnerOnly);
            return File.GetUnixFileMode(directory) == OwnerOnly;
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"surface region directory harden {directory}", ex);
            return false;
        }
    }

    /// <summary>
    /// The glob matching every file <see cref="PathFor"/> produces, and nothing else. Used by the
    /// bar's startup sweep (fix round 3, findings G and H) so that reclaiming orphaned regions can
    /// never delete a file the bar did not name — the directory is configurable, and a sweep of
    /// "everything in it" would be a deletion primitive pointed at whatever a caller passed.
    /// </summary>
    public const string RegionFilePattern = "surface-*.sfb";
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
    /// <summary>Highest <see cref="SurfaceAssignment.Revision"/> ever registered per key — see
    /// <see cref="Set"/>'s own <c>revision</c> doc. Never cleared on a forget: a later stale push
    /// must not be able to resurrect a path after a retire either.</summary>
    private readonly Dictionary<string, uint> _revisions = new(StringComparer.Ordinal);
    private readonly List<SurfaceFrameBuffer> _retired = new();
    private bool _disposed;

    /// <summary>
    /// Records (or, with a null <paramref name="path"/>, forgets) where one surface's frames live.
    /// <paramref name="maxBgraBytes"/> must be the value the WRITER created the region with: the
    /// transport refuses a geometry mismatch rather than reinterpreting it.
    /// </summary>
    /// <param name="revision">
    /// The <see cref="SurfaceAssignment.Revision"/> this registration comes from. <b>A LOWER
    /// revision than the one already recorded is IGNORED</b>, and that is the only thing that makes
    /// this safe (fix round 1, finding 1, third attempt — the first two were wrong and measured
    /// wrong). The bar registers from two unordered places, and the obvious guard — ask the
    /// <c>SurfaceHost</c> whether an assignment is still current, then register — is CHECK-THEN-ACT:
    /// a pool thread can pass the check, be preempted while the UI thread resizes and registers the
    /// NEW region, and then complete its own stale <c>Set</c>, overwriting it. MEASURED exactly
    /// there: the component wrote frames into the 316x102 region while the bar was left reading a
    /// 316x396 path that never existed, so every blit read nothing — a surface at the right size,
    /// with the right file on disk, showing zero pixels and logging nothing. Comparing revisions
    /// INSIDE the same lock that stores them is atomic by construction, which no amount of
    /// pre-checking is. It is the same monotonic rule the component applies on its own side with a
    /// CAS; both ends of the message now need agree on nothing but "newer wins".
    /// </param>
    public void Set(string key, string? path, int maxBgraBytes, uint revision)
    {
        if (string.IsNullOrEmpty(key)) return;

        // Reported AFTER the lock, never inside it (fix round 3 — finding K's lesson applied to
        // finding J's fix). TaskbarLog.Info writes stderr and appends to the process log, taking
        // TaskbarLog's own file monitor to do it: calling it under _gate would put file I/O beneath a
        // lock the posted BLIT takes on the UI thread, and would add a second simultaneously-held
        // monitor pair to a feature whose lock inventory says there is exactly one.
        var report = Apply(key, path, maxBgraBytes, revision);
        if (report is not null) TaskbarLog.InfoOffThread(report);   // UI thread via the blit/apply paths
    }

    /// <summary>The locked half of <see cref="Set"/>. Returns a line to report, or null when there is
    /// nothing to say — so the reporting happens outside the monitor.</summary>
    private string? Apply(string key, string? path, int maxBgraBytes, uint revision)
    {
        lock (_gate)
        {
            if (_disposed) return null;

            // Strictly older: a push that lost a race.
            if (_revisions.TryGetValue(key, out var seen) && revision < seen) return null;

            // EQUAL: no new information, so do nothing — the same thing the COMPONENT does with an
            // equal revision, which is the point of finding D. A revision identifies one immutable
            // assignment (stated normatively on SurfaceAssignment.revision in the .proto), and the
            // bar legitimately sends one twice because the apply's fan-out and a resize can both be
            // holding it. Returning here rather than falling through to the path/bytes comparison
            // below means the two ends now agree by CONSTRUCTION rather than by both happening to
            // reach a no-op down different code paths.
            //
            // Unless the contents DIFFER, which the invariant says cannot happen — so if it does,
            // something upstream is reusing or rewriting a revision, and quietly preferring one of
            // two readings is exactly how a surface ends up reading a path nothing is writing. Say
            // so and keep what is already registered.
            if (_revisions.ContainsKey(key) && revision == seen)
            {
                var sameLocation = _locations.TryGetValue(key, out var held)
                    ? string.Equals(held.Path, path, StringComparison.Ordinal)
                      && held.MaxBgraBytes == maxBgraBytes
                    : string.IsNullOrEmpty(path) || maxBgraBytes <= 0;
                return sameLocation
                    ? null
                    : $"surface region {key}: refused revision {revision} re-sent with DIFFERENT "
                      + "contents; a revision identifies one immutable assignment (see "
                      + "SurfaceAssignment.revision). Keeping what is registered.";
            }

            _revisions[key] = revision;

            // Fix round 1, finding 3: a Set that CHANGES NOTHING must not retire a live mapping.
            // Retired mappings are held until this cache is disposed (see the class doc on why
            // disposing one mid-session can race a blit), which was a fair trade when the only
            // trigger was a DPI switch — "a handful of events per session". Stacks-switchover
            // Task 6b made the bar re-assign on every accepted intrinsic-size change too, and the
            // bar re-pushes the CURRENT assignment on every apply, so an unconditional retire now
            // leaks one mapping per re-push: the surface keeps working while the retired list grows
            // with mappings of the identical file. An idempotent Set is idempotent.
            if (_locations.TryGetValue(key, out var existing)
                && string.Equals(existing.Path, path, StringComparison.Ordinal)
                && existing.MaxBgraBytes == maxBgraBytes)
                return null;

            if (_open.Remove(key, out var previous)) _retired.Add(previous);   // see the class doc
            if (string.IsNullOrEmpty(path) || maxBgraBytes <= 0) _locations.Remove(key);
            else _locations[key] = (path, maxBgraBytes);
            return null;
        }
    }

    /// <summary>
    /// Where <paramref name="key"/>'s frames are REGISTERED to live, or null when nothing has been
    /// announced for it. Diagnostic only, and <c>internal</c> for a reason worth recording: when a
    /// surface shows zero painted pixels, <see cref="Find"/> returning null cannot distinguish "no
    /// location registered" from "registered but the region would not attach" — and those have
    /// completely different causes (a lost or stale registration versus a path/geometry
    /// disagreement). Fix round 1 spent three rounds inferring between them.
    /// </summary>
    internal (string Path, int MaxBgraBytes)? LocationOf(string key)
    {
        lock (_gate)
            return _locations.TryGetValue(key, out var location) ? location : null;
    }

    /// <summary>The region holding <paramref name="key"/>'s frames, or null when none has been
    /// announced or the mapping could not be opened. Never throws — this runs inside the bar's blit.</summary>
    public SurfaceFrameBuffer? Find(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;

        // Reported AFTER the lock, like Set's (fix round 4, finding O). This method runs on the UI
        // thread inside the posted blit, and TaskbarLog's always-on sink appends to the process log;
        // calling a logger under _gate also contradicted the lock inventory this feature now records
        // in CODEMAP.md. The mapping OPEN stays under the gate deliberately — see the <remarks/>.
        var region = Attach(key, out var failure);
        if (failure is not null) TaskbarLog.InfoOffThread(failure);
        return region;
    }

    /// <summary>
    /// The locked half of <see cref="Find"/>: resolves the key to a cached or freshly-attached
    /// region, and hands back a line to report instead of reporting it under the monitor.
    /// </summary>
    /// <remarks>
    /// <para>The mmap OPEN happens under <c>_gate</c> on purpose, and that is the one piece of I/O
    /// the inventory's "no I/O under this lock" rule excepts: it is bounded (a single
    /// <c>MemoryMappedFile</c> open), it is cached, and the alternative — releasing the lock to open
    /// and re-taking it to store — lets two blits open the same region concurrently and leak one of
    /// the two mappings. A failed open is deliberately NOT cached, so it is retried on the next
    /// frame rather than remembered as a permanent miss; that is also why the report below must not
    /// be a per-frame log line on a hot path, and why it is emitted outside the lock.</para>
    /// </remarks>
    private SurfaceFrameBuffer? Attach(string key, out string? failure)
    {
        failure = null;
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
                failure = $"surface region '{key}' could not be opened at '{location.Path}': "
                          + $"{ex.GetType().Name}: {ex.Message}";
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
