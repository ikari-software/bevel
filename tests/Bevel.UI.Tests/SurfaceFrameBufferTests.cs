using System.IO.MemoryMappedFiles;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.UI.Tests;

/// <summary>
/// Locks the surface pixel transport: a per-surface, double-buffered, seqlock-versioned
/// memory-mapped region. No Avalonia here — the transport is pixels and memory, so it is tested
/// without a UI, exactly like its sibling <c>MmfBgraPoolTests</c>.
///
/// <para>The load-bearing test is <see cref="A_second_frame_replaces_the_first"/>. Task 3 of this
/// plan was written against <see cref="MmfBgraPool"/>, which is APPEND-ONLY: <c>TryAdd</c> with an
/// existing key is an idempotent no-op, and a surface's key is per-surface rather than per-frame, so
/// a surface could display exactly ONE frame for the life of the pool while every layer above it
/// (the bus, the ordering gate, the component) behaved as though streaming worked. No test in that
/// suite ever wrote a SECOND frame, which is precisely why the defect survived review.</para>
/// </summary>
public sealed class SurfaceFrameBufferTests
{
    private const int W = 64;
    private const int H = 64;
    private const int MaxBytes = W * H * 4;

    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), $"bvsurf_{Guid.NewGuid():N}.mmf");

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    /// <summary>A frame that is one solid colour in every channel, so a torn read is DETECTABLE:
    /// a buffer holding two different byte values cannot have come from a single frame.</summary>
    private static PalImage Solid(int w, int h, byte value)
    {
        var bgra = new byte[w * h * 4];
        Array.Fill(bgra, value);
        return new PalImage(w, h, bgra);
    }

    /// <summary>Stamps a header field in a region that a reader may already have MAPPED. Goes
    /// through a SECOND mapping of the same file rather than a <see cref="FileStream"/> write:
    /// two mapped views of one file are coherent by construction, whereas mixing buffered file I/O
    /// with an existing view is not guaranteed to be. Tests that corrupt a region BEFORE anyone
    /// attaches can use a plain FileStream; tests that corrupt it after attach must use this.</summary>
    private static void StampMapped(string path, long offset, uint value)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var mmf = MemoryMappedFile.CreateFromFile(
            fs, mapName: null, capacity: 0, MemoryMappedFileAccess.ReadWrite,
            HandleInheritability.None, leaveOpen: false);
        using var accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
        accessor.Write(offset, value);
    }

    // ---- The defect that produced this task ------------------------------------------------------

    [Fact]
    public void A_second_frame_replaces_the_first()
    {
        var path = TempPath();
        try
        {
            using var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true);
            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);

            Assert.True(writer.TryPublish(Solid(8, 8, 11), frame: 1));
            Assert.True(reader.TryRead(out var first, out var firstFrame));
            Assert.Equal(1UL, firstFrame);
            Assert.All(first.Bgra, b => Assert.Equal(11, b));

            // The whole point: a DIFFERENT second frame, read back as the second frame's pixels.
            // Against an append-only transport this read returns frame 1's pixels and passes every
            // other assertion in the suite.
            Assert.True(writer.TryPublish(Solid(8, 8, 22), frame: 2));
            Assert.True(reader.TryRead(out var second, out var secondFrame));
            Assert.Equal(2UL, secondFrame);
            Assert.All(second.Bgra, b => Assert.Equal(22, b));
        }
        finally { TryDelete(path); }
    }

    [Fact]
    public void The_reader_reports_which_frame_it_got_as_frames_advance()
    {
        var path = TempPath();
        try
        {
            using var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true);
            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);

            for (ulong n = 1; n <= 6; n++)
            {
                Assert.True(writer.TryPublish(Solid(4, 4, (byte)(100 + n)), n));
                Assert.True(reader.TryRead(out var image, out var frame));
                Assert.Equal(n, frame);
                Assert.All(image.Bgra, b => Assert.Equal(100 + (int)n, b));
            }
        }
        finally { TryDelete(path); }
    }

    // ---- Nothing published yet -------------------------------------------------------------------

    [Fact]
    public void A_region_nothing_has_written_yet_reads_false()
    {
        var path = TempPath();
        try
        {
            using var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true);
            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);

            Assert.False(reader.TryRead(out var image, out var frame));
            Assert.Null(image);
            Assert.Equal(0UL, frame);
        }
        finally { TryDelete(path); }
    }

    [Fact]
    public void A_reader_on_a_path_no_writer_created_is_detached_and_reads_false()
    {
        var reader = SurfaceFrameBuffer.CreateOrOpen(TempPath(), MaxBytes, isWriter: false);
        using (reader)
        {
            Assert.False(reader.IsAttached);
            Assert.False(reader.TryRead(out _, out _));
        }
    }

    // ---- Refusals that must not destroy a good frame ---------------------------------------------

    [Fact]
    public void An_oversized_frame_is_refused_and_leaves_the_previous_frame_readable()
    {
        var path = TempPath();
        try
        {
            // Deliberately tiny ceiling so a 64x64 frame cannot fit.
            using var writer = SurfaceFrameBuffer.CreateOrOpen(path, 8 * 8 * 4, isWriter: true);
            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, 8 * 8 * 4, isWriter: false);

            Assert.True(writer.TryPublish(Solid(8, 8, 33), frame: 1));
            Assert.False(writer.TryPublish(Solid(64, 64, 44), frame: 2));

            // A rejected oversized frame must not have scribbled over the good one.
            Assert.True(reader.TryRead(out var image, out var frame));
            Assert.Equal(1UL, frame);
            Assert.Equal(8, image.Width);
            Assert.All(image.Bgra, b => Assert.Equal(33, b));
        }
        finally { TryDelete(path); }
    }

    [Fact]
    public void A_frame_whose_dimensions_do_not_match_the_expectation_is_refused()
    {
        var path = TempPath();
        try
        {
            using var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true);
            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);

            Assert.True(writer.TryPublish(Solid(8, 8, 55), frame: 1));

            // The size-agnostic read sees it; the size-checked read refuses rather than copying a
            // frame that would tear the caller's target.
            Assert.True(reader.TryRead(out _, out _));
            Assert.False(reader.TryRead(16, 16, out var mismatched, out _));
            Assert.Null(mismatched);
            Assert.False(reader.TryRead(8, 16, out _, out _));
            Assert.True(reader.TryRead(8, 8, out var matched, out _));
            Assert.All(matched.Bgra, b => Assert.Equal(55, b));
        }
        finally { TryDelete(path); }
    }

    [Fact]
    public void A_frame_smaller_than_its_declared_dimensions_is_refused_by_the_writer()
    {
        var path = TempPath();
        try
        {
            using var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true);
            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);

            // 8x8 declared, 4x4 worth of bytes supplied: a reader honouring the declared size would
            // read past the blob. Refused at the writer, so it never reaches shared memory.
            Assert.False(writer.TryPublish(new PalImage(8, 8, new byte[4 * 4 * 4]), frame: 1));
            Assert.False(reader.TryRead(out _, out _));
        }
        finally { TryDelete(path); }
    }

    /// <summary>
    /// Fix round 2, Finding N1. The same int-boundary overflow Finding 1 fixed in the READER
    /// survived in <c>TryPublish</c>, 110 lines above it in the same file: with both dimensions
    /// <see cref="int.MaxValue"/> the byte-count guard's <c>x4</c> wrapped negative, so a 256-byte
    /// payload declaring 2147483647x2147483647 was ACCEPTED and that impossible geometry was stamped
    /// into the shared region.
    ///
    /// <para>No memory-safety consequence, because the hardened reader refuses it — which is exactly
    /// why it had to be fixed rather than noted. The writer's refusal is what makes the reader's
    /// validation defence in DEPTH instead of the only layer, and the method's own doc asserted a
    /// guarantee ("a malformed frame never becomes a reader's problem") that the code did not keep.
    /// A writer that stamps impossible geometry into a region other processes map is a bad neighbour
    /// even while the current reader copes.</para>
    ///
    /// <para>The test above covers the ordinary short-blob case; it cannot reach this one, because
    /// the overflow needs dimensions whose product only wraps after the <c>x4</c>.</para>
    /// </summary>
    [Fact]
    public void A_frame_whose_dimensions_overflow_the_byte_count_arithmetic_is_refused_by_the_writer()
    {
        var path = TempPath();
        try
        {
            using var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true);
            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);

            // A good frame first, so the refusal below is demonstrably a refusal and not a region
            // that never worked — and so a bad publish that slipped through would be visible as a
            // CHANGE rather than as silence.
            Assert.True(writer.TryPublish(Solid(8, 8, 9), frame: 1));

            Assert.False(writer.TryPublish(
                new PalImage(int.MaxValue, int.MaxValue, new byte[256]), frame: 2));
            Assert.False(writer.TryPublish(
                new PalImage(int.MaxValue, 2, new byte[256]), frame: 2));

            // Nothing reached shared memory: frame 1 is still what a reader sees, intact.
            Assert.True(reader.TryRead(out var image, out var frame));
            Assert.Equal(1UL, frame);
            Assert.Equal(8, image.Width);
            Assert.Equal(8, image.Height);
            Assert.All(image.Bgra, b => Assert.Equal(9, b));
        }
        finally { TryDelete(path); }
    }

    [Fact]
    public void A_reader_role_region_refuses_to_publish()
    {
        var path = TempPath();
        try
        {
            using var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true);
            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);
            Assert.Throws<InvalidOperationException>(() => { reader.TryPublish(Solid(8, 8, 1), 1); });
        }
        finally { TryDelete(path); }
    }

    /// <summary>
    /// Fix round 1, Finding 8: this used to assert only <c>Assert.NotSame(a.Bgra, b.Bgra)</c>, which
    /// no implementation can fail — <see cref="PalImage"/> holds a <c>byte[]</c>, and aliasing the
    /// mapped pages would need a span or pointer the record cannot express. It documented an intent
    /// it could not enforce. The property that IS testable, and the one that matters: a frame already
    /// handed to a reader must not change when the writer publishes the next one, and two reads must
    /// not share a backing array.
    /// </summary>
    [Fact]
    public void A_frame_already_read_is_unaffected_by_the_next_publish()
    {
        var path = TempPath();
        try
        {
            using var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true);
            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);
            Assert.True(writer.TryPublish(Solid(8, 8, 66), frame: 1));

            Assert.True(reader.TryRead(out var a, out _));
            Assert.True(reader.TryRead(out var b, out _));

            // The writer moves on. Neither array already in a reader's hands may follow it.
            Assert.True(writer.TryPublish(Solid(8, 8, 77), frame: 2));
            Assert.All(a.Bgra, x => Assert.Equal(66, x));
            Assert.All(b.Bgra, x => Assert.Equal(66, x));

            // And the two reads do not share one array: scribbling on the first leaves the second
            // alone (and the next read still sees the writer's real pixels, not the scribble).
            a.Bgra[0] = 1;
            Assert.Equal(66, b.Bgra[0]);
            Assert.True(reader.TryRead(out var c, out _));
            Assert.All(c.Bgra, x => Assert.Equal(77, x));
        }
        finally { TryDelete(path); }
    }

    // ---- The header is a parsing boundary for untrusted input -------------------------------------

    [Theory]
    [InlineData(0)]   // magic
    [InlineData(4)]   // layoutVersion
    public void A_region_whose_header_does_not_match_the_layout_is_refused(int offset)
    {
        var path = TempPath();
        try
        {
            using (var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true))
                Assert.True(writer.TryPublish(Solid(8, 8, 77), frame: 1));

            // A foreign or version-skewed writer owns this file now. Its bytes must never be
            // interpreted as pixels.
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                fs.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });
            }

            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);
            Assert.False(reader.IsAttached);
            Assert.False(reader.TryRead(out _, out _));
        }
        finally { TryDelete(path); }
    }

    /// <summary>A reader expecting a different pixel ceiling expects a different FILE LENGTH, so the
    /// length check in the reader-role open refuses it before the header is even read.</summary>
    [Fact]
    public void A_region_of_the_wrong_length_for_the_expected_ceiling_is_refused()
    {
        var path = TempPath();
        try
        {
            using (var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true))
                Assert.True(writer.TryPublish(Solid(8, 8, 88), frame: 1));

            using var mismatched = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes * 2, isWriter: false);
            Assert.False(mismatched.IsAttached);
            Assert.False(mismatched.TryRead(out _, out _));

            using var ok = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);
            Assert.True(ok.IsAttached);
            Assert.True(ok.TryRead(out _, out _));
        }
        finally { TryDelete(path); }
    }

    /// <summary>
    /// Fix round 1, Finding 4: what the header's <c>maxBgraBytes</c> field is actually FOR. The test
    /// above does not discriminate it — passing a different ceiling changes the expected file length,
    /// so the length check decides and deleting the header comparison leaves it green. The field
    /// earns its place against a case the length check structurally cannot see: a correctly-sized
    /// file whose geometry field has been rewritten in place. That is the shape a hostile writer
    /// would use, since resizing the file announces itself. Stamped directly, because no cooperative
    /// writer can produce it.
    /// </summary>
    [Fact]
    public void A_correctly_sized_region_whose_geometry_field_was_rewritten_is_refused()
    {
        var path = TempPath();
        try
        {
            using (var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true))
                Assert.True(writer.TryPublish(Solid(8, 8, 88), frame: 1));

            using (var sane = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false))
                Assert.True(sane.TryRead(out _, out _));          // the fixture is sound

            // Same length, lying header.
            StampMapped(path, 20, (uint)(MaxBytes * 2));
            Assert.Equal(64 + 2L * MaxBytes, new FileInfo(path).Length);

            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);
            Assert.False(reader.IsAttached);
            Assert.False(reader.TryRead(out _, out _));
        }
        finally { TryDelete(path); }
    }

    /// <summary>
    /// A corrupt or hostile writer can put anything in the header. A <c>front</c> index outside
    /// {0,1} — or a <c>bgraLen</c> larger than the region, negative, or smaller than the declared
    /// dimensions require — must be refused rather than used to index into the mapped pages. Driven
    /// by stamping the bytes directly, because no cooperative writer can produce them.
    /// </summary>
    [Theory]
    [InlineData(16, 7)]            // front: not 0 or 1
    [InlineData(40, -1)]           // buffer 0 bgraLen: negative
    [InlineData(40, int.MaxValue)] // buffer 0 bgraLen: past the end of the region
    [InlineData(40, 16)]           // buffer 0 bgraLen: far too small for its declared 8x8
    [InlineData(32, -8)]           // buffer 0 width: negative
    [InlineData(36, 0)]            // buffer 0 height: zero
    public void A_corrupt_header_field_is_refused_rather_than_used_to_index_memory(int offset, int value)
    {
        var path = TempPath();
        try
        {
            using (var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true))
            {
                // Two publishes so the front buffer is buffer 0 (the one the corruption targets):
                // the first flips front to 1, the second flips it back to 0.
                Assert.True(writer.TryPublish(Solid(8, 8, 1), frame: 1));
                Assert.True(writer.TryPublish(Solid(8, 8, 2), frame: 2));
            }

            using (var sane = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false))
                Assert.True(sane.TryRead(out _, out _));   // the fixture itself is sound

            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                fs.Write(BitConverter.GetBytes(value));
            }

            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);
            Assert.False(reader.TryRead(out var image, out _));
            Assert.Null(image);
        }
        finally { TryDelete(path); }
    }

    /// <summary>
    /// Fix round 1, Finding 1 (BLOCKING). The `bgraLen` vs. dimensions guard used to compute
    /// <c>(long)width * height * 4</c>, which OVERFLOWS at the int boundary: with both dimensions
    /// <see cref="int.MaxValue"/> the inner product is ~4.6e18 and fits, but the x4 wraps a signed
    /// 64-bit value to -17179869180 — and `bgraLen &lt; negative` is false, so a 256-byte payload
    /// declaring 2147483647x2147483647 passed the guard and <c>TryRead</c> returned TRUE. The
    /// comment above the guard asserted this could not happen; it handled 1e5x1e5 and nothing near
    /// the boundary. Not reachable through the bar (the size-checked overload pins dimensions first)
    /// but it broke the documented invariant of a public API on a <c>Bevel.UI</c> type: any caller
    /// computing <c>stride = width * 4</c> on the returned image reads out of bounds.
    ///
    /// <para>The theory above stamps ONE field per case, which cannot reach this — the overflow
    /// needs both dimensions at once.</para>
    /// </summary>
    [Fact]
    public void Dimensions_that_overflow_the_byte_count_arithmetic_are_refused()
    {
        var path = TempPath();
        try
        {
            using (var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true))
            {
                Assert.True(writer.TryPublish(Solid(8, 8, 1), frame: 1));
                Assert.True(writer.TryPublish(Solid(8, 8, 2), frame: 2));   // front back on buffer 0
            }

            using (var sane = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false))
                Assert.True(sane.TryRead(out _, out _));

            // Buffer 0: width and height both int.MaxValue, bgraLen left at the honest 256.
            StampMapped(path, 32, unchecked((uint)int.MaxValue));
            StampMapped(path, 36, unchecked((uint)int.MaxValue));

            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);
            Assert.False(reader.TryRead(out var image, out _));
            Assert.Null(image);
            Assert.False(reader.TryRead(int.MaxValue, int.MaxValue, out _, out _));
        }
        finally { TryDelete(path); }
    }

    /// <summary>
    /// Fix round 1, Finding 6: the per-attempt header re-check had no coverage, because every other
    /// corruption test stamps the file and then opens a NEW reader — exercising only the at-open
    /// checks. A hostile writer rewrites the header of a region readers are ALREADY attached to,
    /// which is what this drives: one good read, then the corruption, then the refusal.
    /// </summary>
    [Theory]
    [InlineData(0, 0xDEADBEEFu)]   // magic
    [InlineData(4, 99u)]           // layoutVersion
    [InlineData(20, 12345u)]       // maxBgraBytes — re-checked per read as of Finding 5
    public void A_header_rewritten_after_attach_is_refused_on_the_next_read(int offset, uint value)
    {
        var path = TempPath();
        try
        {
            using var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true);
            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);

            Assert.True(writer.TryPublish(Solid(8, 8, 123), frame: 1));
            Assert.True(reader.IsAttached);
            Assert.True(reader.TryRead(out var before, out _));
            Assert.All(before.Bgra, b => Assert.Equal(123, b));

            // The region goes foreign UNDER the attached reader.
            StampMapped(path, offset, value);

            Assert.False(reader.TryRead(out var after, out _));
            Assert.Null(after);
        }
        finally { TryDelete(path); }
    }

    /// <summary>
    /// Fix round 1, Finding 3: <c>TryRead</c> documents itself as no-throw, but <c>Detached</c> was
    /// only "no accessor", which stays false after <see cref="SurfaceFrameBuffer.Dispose"/> — so a
    /// read after disposal threw <c>ObjectDisposedException</c> out of the closed accessor. The bar
    /// survived on <c>ComponentBarHost</c>'s try/catch, which is what stands between a hostile
    /// component and the dispatcher loop (spec §6) and should not be load-bearing for a path
    /// documented as no-throw.
    /// </summary>
    [Fact]
    public void A_read_after_dispose_returns_false_rather_than_throwing()
    {
        var path = TempPath();
        try
        {
            using var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true);
            var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);
            Assert.True(writer.TryPublish(Solid(8, 8, 5), frame: 1));
            Assert.True(reader.TryRead(out _, out _));

            reader.Dispose();
            Assert.False(reader.IsAttached);
            Assert.False(reader.TryRead(out var image, out var frame));
            Assert.Null(image);
            Assert.Equal(0UL, frame);
            Assert.False(reader.TryRead(8, 8, out _, out _));
            reader.Dispose();   // double dispose stays safe
        }
        finally { TryDelete(path); }
    }

    // ---- A race that actually races ---------------------------------------------------------------

    /// <summary>
    /// A real writer thread against a real reader thread. Each frame is a single solid colour, so
    /// self-consistency is checkable: a buffer holding two different byte values could only have
    /// come from two different frames, i.e. a torn read the seqlock failed to catch.
    ///
    /// <para>This is the test Task 3's suite lacked entirely — its two "marshalling" tests called
    /// <c>Dispatcher.UIThread.RunJobs()</c> from the posting thread, so nothing in eighteen tests
    /// exercised a race it named. Asserting "no torn read" alone would pass trivially if every read
    /// failed, so this also asserts a floor on SUCCESSFUL reads.</para>
    /// </summary>
    [Fact]
    public void A_writer_thread_racing_a_reader_thread_never_yields_a_torn_frame()
    {
        var path = TempPath();
        try
        {
            using var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true);
            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);

            const int frames = 4000;
            var done = new ManualResetEventSlim(false);
            Exception? writerFailure = null;
            Exception? readerFailure = null;
            var torn = 0;
            var ok = 0;
            var missed = 0;

            var writerThread = new Thread(() =>
            {
                try
                {
                    for (var n = 1; n <= frames; n++)
                        if (!writer.TryPublish(Solid(W, H, (byte)(n & 0xFF)), (ulong)n))
                            throw new InvalidOperationException($"publish of frame {n} was refused");
                }
                catch (Exception ex) { writerFailure = ex; }
                finally { done.Set(); }
            }) { IsBackground = true, Name = "surface-writer" };

            var readerThread = new Thread(() =>
            {
                try
                {
                    while (!done.IsSet)
                    {
                        if (!reader.TryRead(out var image, out var frame)) { missed++; continue; }
                        var first = image.Bgra[0];
                        var consistent = (byte)(frame & 0xFF) == first;   // header vs pixels agree
                        foreach (var b in image.Bgra)
                        {
                            if (b == first) continue;
                            consistent = false;                          // pixels disagree with each other
                            break;
                        }
                        if (!consistent) torn++;
                        ok++;
                    }
                }
                catch (Exception ex) { readerFailure = ex; }
            }) { IsBackground = true, Name = "surface-reader" };

            readerThread.Start();
            writerThread.Start();
            Assert.True(writerThread.Join(TimeSpan.FromSeconds(30)), "writer thread never finished");
            Assert.True(readerThread.Join(TimeSpan.FromSeconds(30)), "reader thread never finished");

            Assert.Null(writerFailure);
            Assert.Null(readerFailure);
            // The property that matters: never a frame assembled from two writes, and never a
            // frame whose pixels disagree with the frame number in its header.
            Assert.Equal(0, torn);
            // And the test must have actually read something — a suite where every read fails
            // proves nothing and passes anyway.
            Assert.True(ok > 0, $"no read succeeded (missed {missed}); the test proved nothing");
            // Measured on this machine at 4000 frames: ok=412, missed=5339, torn=0,
            // SeqRetries=2493. So the race is real — the reader lost 2493 times, DETECTED every
            // loss, and refused rather than tearing. `missed` is high only because this writer is
            // pathologically fast (~57k frames/s, no work between publishes); a real surface
            // publishes at display rate. `torn` is the assertion that matters, and it is 0.
        }
        finally { TryDelete(path); }
    }

    /// <summary>
    /// The seqlock's detect-and-reject branch, driven DETERMINISTICALLY rather than hoped for: a
    /// writer that died between "flip in progress" and "stable" leaves <c>seq</c> odd, and a reader
    /// must refuse that region instead of reading a half-flipped header. The racing test above
    /// exercises the same branch but cannot guarantee it is ever hit on a given machine, so the
    /// branch gets its own test with the odd sequence stamped in directly.
    /// </summary>
    [Fact]
    public void A_region_left_mid_flip_by_a_dead_writer_is_refused_and_counted_as_a_retry()
    {
        var path = TempPath();
        try
        {
            using (var writer = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true))
                Assert.True(writer.TryPublish(Solid(8, 8, 99), frame: 1));

            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write))
            {
                fs.Seek(8, SeekOrigin.Begin);               // seq
                fs.Write(BitConverter.GetBytes(7UL));       // odd: a flip that never completed
            }

            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);
            Assert.False(reader.TryRead(out var image, out _));
            Assert.Null(image);
            // Refused because the odd parity was DETECTED, not because the region looked empty.
            Assert.True(reader.SeqRetries > 0, "the odd-sequence branch was never taken");
        }
        finally { TryDelete(path); }
    }

    /// <summary>
    /// Fix round 1, Finding 2 (BLOCKING). The OTHER half of the dead-writer story, and the half that
    /// shipped with zero coverage while the Task 3b report claimed it had a test: a region wedged at
    /// an odd sequence must become readable again when a fresh writer publishes into it. That
    /// recovery is <c>TryPublish</c>'s <c>if ((seq &amp; 1) != 0) seq++</c> — one line, and the single
    /// most safety-critical one in the file.
    ///
    /// <para>Its removal is not a benign regression. From <c>seq == 3</c> the writer would store
    /// <c>seq + 1 == 4</c>, which is EVEN, at the flip — so readers believe the header is stable
    /// while <c>front</c> and <c>frame</c> are being changed under them and can return a genuinely
    /// torn frame — and then store <c>seq + 2 == 5</c>, ODD, at rest, leaving the region unreadable
    /// between every subsequent publish, forever. The parity inverts permanently. Twenty transport
    /// tests and twenty-seven taskbar tests all stayed green with the line deleted; this one does
    /// not.</para>
    /// </summary>
    [Fact]
    public void A_fresh_writer_revives_a_region_a_dead_writer_left_mid_flip()
    {
        var path = TempPath();
        try
        {
            using (var dead = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true))
                Assert.True(dead.TryPublish(Solid(8, 8, 11), frame: 1));

            // The writer died between "flip in progress" and "stable".
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write))
            {
                fs.Seek(8, SeekOrigin.Begin);               // seq
                fs.Write(BitConverter.GetBytes(3UL));       // odd
            }

            using var reader = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: false);
            Assert.False(reader.TryRead(out _, out _));     // wedged, as it must be

            // A fresh writer attaches. Geometry matches, so it must NOT re-initialize (that would
            // blank a frame readers could still be showing) — it has to recover from the odd
            // sequence instead.
            using var revived = SurfaceFrameBuffer.CreateOrOpen(path, MaxBytes, isWriter: true);
            Assert.True(revived.TryPublish(Solid(8, 8, 44), frame: 2));

            Assert.True(reader.TryRead(out var image, out var frame));
            Assert.Equal(2UL, frame);
            Assert.Equal(8, image.Width);
            Assert.All(image.Bgra, b => Assert.Equal(44, b));

            // And it keeps working: the region is genuinely back on an even/odd rhythm, not merely
            // readable once.
            Assert.True(revived.TryPublish(Solid(8, 8, 55), frame: 3));
            Assert.True(reader.TryRead(out var next, out var nextFrame));
            Assert.Equal(3UL, nextFrame);
            Assert.All(next.Bgra, b => Assert.Equal(55, b));
        }
        finally { TryDelete(path); }
    }
}
