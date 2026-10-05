using System.IO.MemoryMappedFiles;
using System.Threading;
using Bevel.Pal.Abstractions;

namespace Bevel.UI;

/// <summary>
/// The pixel transport for ONE component surface: a memory-mapped region holding two BGRA buffers
/// and a seqlock-versioned header. The component (a separate, possibly third-party process) writes
/// frames; the bar reads them. The component bus carries only the FrameReady notification naming the
/// slot that now holds pixels, so transport throughput never bounds surface rate.
///
/// <para><b>Why this is not <see cref="MmfBgraPool"/>.</b> The icon pool is APPEND-ONLY by design:
/// entry <c>i</c> is written exactly once and then frozen, which is the whole of its correctness
/// argument — a reader that observes publish-cursor <c>N</c> observes <c>N</c> WHOLE blobs, with no
/// lock anywhere. <c>TryAdd</c> on an existing key is therefore an idempotent no-op, and a surface's
/// key is per-surface rather than per-frame, so a surface routed through the pool would display
/// exactly ONE frame for the life of the pool while the bus, the ordering gate and the component all
/// behaved as though streaming worked. The fix is NOT to teach the pool in-place overwrite: that
/// would break the immutability the pool's lock-freedom rests on, for a file shared across every
/// process in the shell and load-bearing for every icon in it. Streaming pixels need a transport
/// whose correctness argument is built for mutation from the start — this one. Per-frame pool keys
/// are a dead end for the same reason: each frame burns a slot, nothing evicts, and <c>TryAdd</c>
/// fails permanently once capacity is reached.</para>
///
/// <para><b>Pixel format: BGRA, PREMULTIPLIED</b>, byte order B,G,R,A, rows top-down with a stride
/// of exactly <c>width * 4</c> — identical to <see cref="PalImage"/>, which this transport carries
/// verbatim with no conversion. Stated here explicitly because two earlier readers in this codebase
/// got it wrong by inference: the matching Avalonia target is <c>PixelFormat.Bgra8888</c> +
/// <c>AlphaFormat.Premul</c> (which <c>SurfaceHost.CreateView</c> pins rather than inheriting from
/// the backend default), and a non-premultiplied frame composites too bright wherever alpha &lt; 255.
/// A component publishing straight alpha must premultiply before calling <see cref="TryPublish"/>.
/// </para>
///
/// <para><b>Concurrency contract — SINGLE WRITER, MANY READERS</b>, the same discipline
/// <see cref="MmfBgraPool"/> states: exactly one process (the component owning the surface) ever
/// calls <see cref="TryPublish"/>; any number of processes call <see cref="TryRead"/>. Concurrent
/// writers are NOT supported and no cross-process lock exists to make them safe — two writers
/// flipping the same region will produce frames neither published.</para>
///
/// <para><b>Double buffer + seqlock.</b> The writer always writes the buffer the readers are NOT
/// reading, then flips an index. An even <c>seq</c> means the header is stable; odd means a flip is
/// in progress. Writer: (1) pixels and dimensions into the back buffer, (2) <c>seq++</c> to odd with
/// a release fence, (3) store the new <c>front</c> and <c>frame</c>, (4) <c>seq++</c> to even with a
/// release fence. Reader: (1) load <c>seq</c> with an acquire fence and retry while odd, (2) read
/// <c>front</c>/<c>frame</c>/dimensions and COPY the pixels out (readers never alias the shared
/// pages), (3) fence and re-load <c>seq</c> — if it changed, the frame was flipped mid-read, so
/// discard and retry, (4) give up after <see cref="MaxReadAttempts"/> and return false. Two buffers
/// plus a sequence counter means a slow reader racing a fast writer DETECTS the loss rather than
/// rendering garbage; dropping a frame is fine, and keeping the last good image on screen for one
/// beat is correct behaviour. Rendering half of two frames never is.</para>
///
/// <para><b>The header is a parsing boundary for untrusted input.</b> The writer is nominally
/// cooperative but is a separate process that may be third-party, buggy, or malicious, and the bar
/// must not be the thing that crashes. Every value read out of shared memory is validated before it
/// is used to index into memory: <c>magic</c>/<c>layoutVersion</c>/<c>maxBgraBytes</c> must describe
/// exactly this layout, <c>front</c> must be 0 or 1, and <c>bgraLen</c> must be positive, within the
/// region, and large enough for the declared dimensions. A failure refuses the read; it never
/// throws, and it never resizes or re-initializes a region a reader does not own.</para>
///
/// <para><b>Region naming: SETTLED, and not the way this doc used to intend</b> (stacks-switchover
/// Task 6b). The question was how a REMOTE component learns which region to write, and the recorded
/// intention was for both sides to DERIVE the file name from the component-bus session secret plus
/// <c>instanceId</c>/<c>primitiveKey</c>. The answer shipped instead is simpler and strictly safer:
/// <b>the BAR names the region and tells the component</b>, in the same message that tells it its
/// shared-memory slot and device size (<c>SurfaceAssignment</c> in
/// <c>proto/components/bevel.components.v1.proto</c>; the path is built by
/// <c>Bevel.Taskbar.Components.SurfaceRegions.PathFor</c>). Both halves of "how does a component
/// find its own region/slot" are then one message rather than two mechanisms.
///
/// <para>Why it is safer, which is the part the derivation scheme would have missed: the alternative
/// direction — a component telling the bar where its region is — means the bar memory-maps a path a
/// possibly-hostile component chose for it. Bar-side naming removes that entirely, and there is
/// nothing left to guess: the directory is owner-only and the bar is the only thing that picks
/// names. The component remains the single WRITER (it creates the file at the path it was given);
/// the bar maps it read-only.</para></para>
/// </summary>
public sealed class SurfaceFrameBuffer : IDisposable
{
    // ---- Region format --------------------------------------------------------------------------
    // Header (fixed 64 bytes; every multi-byte field is naturally aligned, and a view accessor over
    // offset 0 is page-aligned, so each field's load/store is a single atomic CPU access on
    // x64/arm64 — the same argument MmfBgraPool's header rests on).
    //
    // 64-BIT ONLY, and ENFORCED in CreateOrOpen rather than merely assumed (fix round 1, Finding 9):
    // the whole seqlock rests on `seq` being read and written WHOLE. On a 32-bit runtime an 8-byte
    // accessor store is two 4-byte stores, so a reader could observe half of one sequence value and
    // half of another — the lock would break SILENTLY, returning torn frames with every test still
    // green. A 32-bit port would need an interlocked 64-bit store or a 32-bit sequence counter; until
    // one exists, failing loudly at open is the only honest option.
    //   [ 0] uint32 magic
    //   [ 4] uint32 layoutVersion
    //   [ 8] uint64 seq            <- the seqlock: EVEN = stable, ODD = flip in progress
    //   [16] uint32 front          <- 0 or 1: the buffer readers should read
    //   [20] int32  maxBgraBytes   <- geometry, so a reader can reject a differently-sized region
    //   [24] uint64 frame          <- frame number of the FRONT buffer
    //   [32] int32  width[0], height[0], bgraLen[0]
    //   [44] int32  width[1], height[1], bgraLen[1]
    //   [56..64]    reserved
    // Pixels: 2 x maxBgraBytes at PixelsBase; buffer i at PixelsBase + i*maxBgraBytes.

    private const uint Magic = 0x31465342;   // 'B','S','F','1' — bump on any layout change
    private const uint LayoutVersion = 1;

    private const int OffMagic = 0;
    private const int OffLayoutVersion = 4;
    private const int OffSeq = 8;            // uint64, 8-byte aligned
    private const int OffFront = 16;
    private const int OffMaxBgra = 20;
    private const int OffFrame = 24;         // uint64, 8-byte aligned
    private const int OffBuf0 = 32;
    private const int BufFieldsSize = 12;    // width, height, bgraLen
    private const int BWidth = 0;
    private const int BHeight = 4;
    private const int BBgraLen = 8;
    private const int HeaderSize = 64;
    private const long PixelsBase = HeaderSize;

    /// <summary>How many times a read retries a detected flip before giving up and reporting no
    /// frame. Bounded on purpose: an unbounded retry would let a pathologically fast (or hostile)
    /// writer spin the UI thread's blit forever, and a one-beat-stale surface is the correct
    /// outcome. Two buffers mean a reader only ever loses to a writer that laps it mid-copy.</summary>
    private const int MaxReadAttempts = 8;

    private readonly MemoryMappedFile? _mmf;
    private readonly MemoryMappedViewAccessor? _accessor;
    private readonly int _maxBgraBytes;
    private readonly bool _isWriter;
    private long _seqRetries;
    private volatile bool _disposed;

    // A reader that couldn't attach (no writer has created the region yet, wrong geometry, foreign
    // magic) is DETACHED: null accessor, every read misses. A reader must NEVER create, resize or
    // initialize the shared region — doing so could zero a frame the writer just published. Same
    // rule, and the same reason, as MmfBgraPool's reader role.
    //
    // A DISPOSED instance counts as detached too (fix round 1, Finding 3). TryRead documents itself
    // as no-throw, but the accessor stays non-null after Dispose, so a read after disposal used to
    // throw ObjectDisposedException out of the mapped accessor. The bar survived that only because
    // ComponentBarHost's posted blit is wrapped in try/catch — and that catch is what stands between
    // a hostile component and the dispatcher loop (spec §6), not a general-purpose contract filler.
    private bool Detached => _disposed || _accessor is null;

    private SurfaceFrameBuffer(
        MemoryMappedFile? mmf, MemoryMappedViewAccessor? accessor, int maxBgraBytes, bool isWriter)
    {
        _mmf = mmf;
        _accessor = accessor;
        _maxBgraBytes = maxBgraBytes;
        _isWriter = isWriter;
    }

    /// <summary>The per-buffer pixel ceiling this region was created with. A frame exceeding it is
    /// refused by <see cref="TryPublish"/>, leaving the previous frame intact.</summary>
    public int MaxBgraBytes => _maxBgraBytes;

    /// <summary>False for a reader that found no region (or a foreign one) at its path and is
    /// therefore reading nothing. A writer is always attached.</summary>
    public bool IsAttached => !Detached;

    /// <summary>Diagnostic: how many times a read has detected a flip (odd sequence, or a sequence
    /// that moved under it) and retried. Non-zero is healthy — it is the seqlock working. Races with
    /// the writer by construction.</summary>
    public long SeqRetries => Volatile.Read(ref _seqRetries);

    /// <summary>
    /// Creates the region file at <paramref name="path"/> and initializes its header, OR — if a
    /// region with MATCHING geometry already exists there — attaches to it without touching its
    /// contents, so a restarting writer does not blank a frame readers are still showing. A
    /// <paramref name="isWriter"/>: false caller never creates or initializes anything: it attaches
    /// to an existing, correctly-sized, matching-geometry region read-only, or comes back detached.
    /// </summary>
    /// <param name="maxBgraBytes">Per-buffer BGRA ceiling. The region file is
    /// <c>64 + 2 * maxBgraBytes</c> bytes. Readers must pass the same value the writer used.</param>
    public static SurfaceFrameBuffer CreateOrOpen(string path, int maxBgraBytes, bool isWriter = true)
    {
        RequireSixtyFourBit();
        if (maxBgraBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBgraBytes));

        long fileSize = HeaderSize + 2L * maxBgraBytes;

        if (!isWriter)
            return OpenReadOnly(path, maxBgraBytes, fileSize);

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // FileShare.ReadWrite so reader processes can map the same file while the writer holds it.
        var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);

        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? accessor = null;
        try
        {
            bool needInit = fs.Length != fileSize;
            if (needInit)
                fs.SetLength(fileSize);

            // CreateFromFile takes ownership of the stream (leaveOpen: false) and closes it on
            // Dispose — but ONLY once it has succeeded. If it throws, `fs` is still ours, which is
            // why the catch below disposes it when `mmf` is null (fix round 1, Finding 10: a
            // failed open used to leak one file handle, cold-start only but still a leak).
            mmf = MemoryMappedFile.CreateFromFile(
                fs, mapName: null, fileSize, MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None, leaveOpen: false);
            accessor = mmf.CreateViewAccessor(0, fileSize, MemoryMappedFileAccess.ReadWrite);

            if (!needInit)
            {
                needInit = accessor.ReadUInt32(OffMagic) != Magic
                    || accessor.ReadUInt32(OffLayoutVersion) != LayoutVersion
                    || accessor.ReadInt32(OffMaxBgra) != maxBgraBytes;
            }

            if (needInit)
            {
                // Stamp the magic LAST, the mirror of MmfBgraPool's "publish last": until the magic
                // matches, a racing reader detaches rather than interpreting a half-written header.
                accessor.Write(OffMagic, 0u);
                Interlocked.MemoryBarrier();
                accessor.Write(OffSeq, 0UL);
                accessor.Write(OffFront, 0u);
                accessor.Write(OffFrame, 0UL);
                accessor.Write(OffMaxBgra, maxBgraBytes);
                for (var i = 0; i < 2; i++)
                {
                    long b = OffBuf0 + i * BufFieldsSize;
                    accessor.Write(b + BWidth, 0);
                    accessor.Write(b + BHeight, 0);
                    accessor.Write(b + BBgraLen, 0);   // 0 == "nothing published in this buffer"
                }
                accessor.Write(OffLayoutVersion, LayoutVersion);
                Interlocked.MemoryBarrier();
                accessor.Write(OffMagic, Magic);
            }
        }
        catch
        {
            accessor?.Dispose();
            if (mmf is not null) mmf.Dispose();   // owns fs now; disposing it closes the stream
            else fs.Dispose();                    // ownership never transferred — still ours
            throw;
        }

        return new SurfaceFrameBuffer(mmf, accessor, maxBgraBytes, isWriter: true);
    }

    /// <summary>Fix round 1, Finding 9. The seqlock is 64-bit-only and breaks SILENTLY on a 32-bit
    /// runtime — an 8-byte accessor store becomes two 4-byte stores, so a reader can observe half of
    /// one sequence value and half of another and return a torn frame with every test still green.
    /// A silent break is the worst outcome available, so refuse to open at all. Unreachable on every
    /// runtime Bevel ships (x64/arm64); here so a future 32-bit port fails loudly and is told what
    /// it needs (an interlocked 64-bit store, or a 32-bit sequence counter).</summary>
    private static void RequireSixtyFourBit()
    {
        if (!Environment.Is64BitProcess)
            throw new PlatformNotSupportedException(
                "SurfaceFrameBuffer's seqlock requires atomic 64-bit loads and stores of its sequence "
                + "field; a 32-bit process would split them and tear silently. Port the sequence to an "
                + "interlocked 64-bit store or a 32-bit counter before running 32-bit.");
    }

    /// <summary>Reader-role open: attach READ-ONLY to an existing, correctly-sized,
    /// matching-geometry region, or return a detached (always-misses) instance. Never creates,
    /// resizes or initializes the file.</summary>
    private static SurfaceFrameBuffer OpenReadOnly(string path, int maxBgraBytes, long fileSize)
    {
        SurfaceFrameBuffer Detached() => new(null, null, maxBgraBytes, isWriter: false);

        FileStream fs;
        try
        {
            if (!File.Exists(path)) return Detached();
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        catch { return Detached(); }

        if (fs.Length != fileSize) { fs.Dispose(); return Detached(); }

        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? accessor = null;
        try
        {
            mmf = MemoryMappedFile.CreateFromFile(
                fs, mapName: null, fileSize, MemoryMappedFileAccess.Read,
                HandleInheritability.None, leaveOpen: false);
            accessor = mmf.CreateViewAccessor(0, fileSize, MemoryMappedFileAccess.Read);
            if (accessor.ReadUInt32(OffMagic) != Magic
                || accessor.ReadUInt32(OffLayoutVersion) != LayoutVersion
                || accessor.ReadInt32(OffMaxBgra) != maxBgraBytes)
            {
                accessor.Dispose();
                mmf.Dispose();
                return Detached();
            }
            return new SurfaceFrameBuffer(mmf, accessor, maxBgraBytes, isWriter: false);
        }
        catch
        {
            accessor?.Dispose();
            // Fix round 1, Finding 10: `fs` only becomes the mmf's to close once CreateFromFile has
            // returned. If it threw, nothing else will close the stream.
            if (mmf is not null) mmf.Dispose();
            else fs.Dispose();
            return Detached();
        }
    }

    /// <summary>
    /// WRITER-ONLY. Publishes <paramref name="image"/> as frame <paramref name="frame"/>: writes the
    /// back buffer, then flips the front index under the seqlock. Returns <c>false</c>, leaving the
    /// PREVIOUS frame intact and readable, when the image is malformed (non-positive dimensions, or
    /// fewer bytes than <c>width * height * 4</c>) or exceeds <see cref="MaxBgraBytes"/> — a
    /// rejected oversized frame must never destroy a good one. So a malformed frame never becomes a
    /// reader's problem, and the reader's own validation is defence in depth rather than the only
    /// layer. That holds for EVERY <c>int</c> pair, including <c>int.MaxValue</c> square: the
    /// byte-count comparison divides rather than multiplying, because the multiply overflows (fix
    /// round 2, Finding N1 — until then this paragraph described a guarantee the code did not keep).
    ///
    /// <para>Frame numbers are the CALLER's: this transport stores whatever it is given and does not
    /// enforce monotonicity. Ordering is enforced one layer up, where ownership also is
    /// (<c>SurfaceHost.TryAcceptFrame</c>), so an out-of-order or replayed frame is refused before a
    /// blit is ever posted.</para>
    ///
    /// <para>Deliberately asymmetric with <see cref="TryRead(out PalImage, out ulong)"/> on failure
    /// modes: malformed DATA returns false, while calling this on a reader-role instance throws, and
    /// calling it after <see cref="Dispose"/> throws out of the closed accessor. Those two are
    /// programmer errors in the writing process, not conditions a correct writer can hit, and the bar
    /// is never the writer — so they should be loud. Only the read path has a no-throw contract,
    /// because only the read path is driven by a component the bar does not control.</para>
    /// </summary>
    public bool TryPublish(PalImage image, ulong frame)
    {
        if (!_isWriter)
            throw new InvalidOperationException(
                "This SurfaceFrameBuffer was opened read-only (reader role); it cannot publish.");
        if (image is null || image.Bgra is null) return false;
        if (image.Width <= 0 || image.Height <= 0) return false;
        if (image.Bgra.Length > _maxBgraBytes) return false;
        // Fix round 2, Finding N1 — the SAME overflow Finding 1 fixed in the reader, 110 lines
        // below, survived here: `(long)Width * Height * 4` wraps a signed 64-bit value negative at
        // Width == Height == int.MaxValue, so `Bgra.Length < negative` was false and
        // TryPublish(new PalImage(int.MaxValue, int.MaxValue, new byte[256]), 1) returned TRUE and
        // stamped that impossible geometry into the shared region. Division cannot wrap, and is
        // exactly equivalent for non-negative integers — see the full argument at the reader's
        // matching guard in TryReadCore.
        //
        // Why fix a writer-side hole the hardened reader already refuses: the doc above this method
        // asserted the opposite of what the code did (the same aggravating factor that made Finding
        // 1 a fix rather than a documented caveat); "a malformed frame never becomes a reader's
        // problem" has to be TRUE for the reader's validation to be defence in DEPTH rather than
        // the only layer; and a writer that will stamp impossible geometry into a region other
        // processes map is a bad neighbour even while the current reader copes.
        if (image.Bgra.Length / 4 < (long)image.Width * image.Height) return false;

        // Single writer, so a plain load of our own sequence is enough. If it is ODD, a previous
        // writer for this region died mid-flip; round up to even and continue from there rather than
        // leaving the region permanently unreadable. The sequence only ever moves forward, so a
        // reader's s1 == s2 comparison stays sound across that recovery.
        ulong seq = _accessor!.ReadUInt64(OffSeq);
        if ((seq & 1) != 0) seq++;

        uint front = _accessor.ReadUInt32(OffFront);
        if (front > 1) front = 0;            // a corrupt index resolves to a definite one
        uint back = 1u - front;

        // (1) Pixels and dimensions into the buffer readers are NOT reading.
        long bo = PixelsBase + (long)back * _maxBgraBytes;
        _accessor.WriteArray(bo, image.Bgra, 0, image.Bgra.Length);
        long bf = OffBuf0 + (long)back * BufFieldsSize;
        _accessor.Write(bf + BWidth, image.Width);
        _accessor.Write(bf + BHeight, image.Height);
        _accessor.Write(bf + BBgraLen, image.Bgra.Length);

        // (2) seq -> odd: readers now see "a flip is in progress" and retry rather than reading a
        //     front index and a frame number that belong to different frames.
        WriteSeqRelease(seq + 1);

        // (3) The flip itself.
        _accessor.Write(OffFront, back);
        _accessor.Write(OffFrame, frame);

        // (4) seq -> even: the release fence inside publishes the pixels, the dimensions and the
        //     flip above it, so a reader observing this value observes all of them.
        WriteSeqRelease(seq + 2);
        return true;
    }

    /// <summary>
    /// READER (any process). Copies the current front frame into a fresh <see cref="PalImage"/>.
    /// Returns <c>false</c> — without throwing — when the region is detached or disposed, nothing has
    /// been published yet, the header is corrupt, or a racing writer kept flipping for
    /// <see cref="MaxReadAttempts"/> attempts.
    ///
    /// <para>The BAR does not use this overload — it uses the size-checked one below, which pins the
    /// dimensions to its target bitmap. This one exists for callers that do not know the frame's size
    /// in advance (and for the transport's own tests); it is the looser of the two, so prefer the
    /// size-checked overload wherever an expected size exists.</para>
    /// </summary>
    public bool TryRead(out PalImage image, out ulong frame)
        => TryReadCore(expectWidth: -1, expectHeight: -1, out image, out frame);

    /// <summary>
    /// READER (any process). As <see cref="TryRead(out PalImage, out ulong)"/>, but refuses — BEFORE
    /// allocating or copying anything — a frame whose dimensions are not exactly
    /// <paramref name="expectWidth"/> x <paramref name="expectHeight"/>. This is the overload the bar
    /// uses: a frame blitted into a differently-sized target tears rather than fails, so a mismatch
    /// must be refused rather than scaled, cropped, or trusted.
    /// </summary>
    public bool TryRead(int expectWidth, int expectHeight, out PalImage image, out ulong frame)
        => TryReadCore(expectWidth, expectHeight, out image, out frame);

    private bool TryReadCore(int expectWidth, int expectHeight, out PalImage image, out ulong frame)
    {
        image = null!;
        frame = 0;
        if (Detached) return false;

        for (var attempt = 0; attempt < MaxReadAttempts; attempt++)
        {
            // Re-checked per attempt, not just at open: the writer owns these bytes and a corrupt or
            // hostile one can rewrite them after we attached — which, for a file that is already the
            // right LENGTH, is the only way the geometry field can go wrong, so the length check in
            // OpenReadOnly cannot stand in for it. Three aligned loads, negligible next to the pixel
            // copy below. (maxBgraBytes joined this check in fix round 1, Finding 5: the report
            // claimed it was re-checked here when only magic and layoutVersion were.)
            if (_accessor!.ReadUInt32(OffMagic) != Magic
                || _accessor.ReadUInt32(OffLayoutVersion) != LayoutVersion
                || _accessor.ReadInt32(OffMaxBgra) != _maxBgraBytes)
                return false;

            ulong s1 = ReadSeqAcquire();
            if ((s1 & 1) != 0)
            {
                // A flip is in progress. Retry — this is the seqlock detecting, not guessing.
                Interlocked.Increment(ref _seqRetries);
                continue;
            }

            uint front = _accessor.ReadUInt32(OffFront);
            if (front > 1) return false;                      // corrupt: never index on it

            ulong candidateFrame = _accessor.ReadUInt64(OffFrame);

            long bf = OffBuf0 + (long)front * BufFieldsSize;
            int width = _accessor.ReadInt32(bf + BWidth);
            int height = _accessor.ReadInt32(bf + BHeight);
            int bgraLen = _accessor.ReadInt32(bf + BBgraLen);

            // Fail closed on anything a legitimate writer could not have stored. bgraLen == 0 is the
            // ordinary "nothing published in this buffer yet" state, which lands here too — a
            // not-yet-written region reads false rather than returning garbage.
            //
            // The pixel-count comparison DIVIDES bgraLen rather than multiplying width*height*4,
            // because the multiply form overflowed (fix round 1, Finding 1, BLOCKING): with
            // width == height == int.MaxValue, (long)width * height is ~4.6e18 and fits, but the
            // x4 wraps a signed 64-bit value to -17179869180 — and `bgraLen < negative` is false,
            // so a 256-byte payload declaring 2147483647x2147483647 PASSED the guard. The comment
            // that used to sit here asserted the opposite of what the code did. Division cannot
            // wrap: (long)width * height alone is always in range for int operands, and for
            // non-negative integers `bgraLen >= width*height*4` is exactly equivalent to
            // `bgraLen / 4 >= width*height` (bgraLen = 4k+r with 0<=r<4 gives 4k+r >= 4n iff k >= n).
            if (width <= 0 || height <= 0 || bgraLen <= 0
                || bgraLen > _maxBgraBytes || bgraLen / 4 < (long)width * height)
                return false;

            // The caller's expectation is checked BEFORE the copy, so a mismatched frame costs
            // nothing and can never be partially blitted.
            if (expectWidth >= 0 && (width != expectWidth || height != expectHeight))
                return false;

            // Readers never alias the shared pages — copy out, exactly as MmfBgraPool.TryGet does.
            // The copy MUST land in a private buffer rather than straight into the caller's bitmap:
            // a tear is only detectable AFTER the copy, and a tear blitted into a live bitmap is
            // already on screen by the time we learn of it.
            var bgra = new byte[bgraLen];
            _accessor.ReadArray(PixelsBase + (long)front * _maxBgraBytes, bgra, 0, bgraLen);

            if (ReadSeqAfterPayload() != s1)
            {
                // The writer flipped (possibly twice, lapping us) while we copied: these bytes may
                // be half of one frame and half of another. Discard — a stale frame is correct, a
                // torn one never is.
                Interlocked.Increment(ref _seqRetries);
                continue;
            }

            image = new PalImage(width, height, bgra);
            frame = candidateFrame;
            return true;
        }

        return false;
    }

    // ---- Memory-ordering primitives on the mapped sequence ---------------------------------------
    // Interlocked.MemoryBarrier() rather than Volatile.Read/Write because the sequence lives in a
    // MemoryMappedViewAccessor, not a managed field: Volatile.Read needs a `ref` to a variable and
    // there is none to take without unsafe pointer games. This is the identical idiom MmfBgraPool
    // uses for its publish cursor, and the fences pair the same way across processes — hardware
    // cache coherence supplies inter-process visibility of the mapped pages; these fences supply the
    // ordering. A plain accessor read is NOT a barrier on its own.

    /// <summary>Acquire load: the sequence, then a fence, so none of the header/pixel reads that
    /// follow can be hoisted above it.</summary>
    private ulong ReadSeqAcquire()
    {
        ulong v = _accessor!.ReadUInt64(OffSeq);
        Interlocked.MemoryBarrier();
        return v;
    }

    /// <summary>The validating second load: a fence FIRST, so the pixel copy above it cannot be sunk
    /// below this load, then the sequence. Comparing the result against the acquire load is what
    /// turns a torn read into a detected one.</summary>
    private ulong ReadSeqAfterPayload()
    {
        Interlocked.MemoryBarrier();
        return _accessor!.ReadUInt64(OffSeq);
    }

    /// <summary>Release store: a fence FIRST, so every pixel/dimension/flip write above it is
    /// globally visible before the new sequence value, then the store.</summary>
    private void WriteSeqRelease(ulong value)
    {
        Interlocked.MemoryBarrier();
        _accessor!.Write(OffSeq, value);
    }

    public void Dispose()
    {
        // Set FIRST, so a concurrent reader sees "detached" and returns false rather than racing
        // into a closing accessor. Volatile by field declaration; double-dispose is safe.
        _disposed = true;
        _accessor?.Dispose();   // null on a detached reader
        _mmf?.Dispose();
    }
}
