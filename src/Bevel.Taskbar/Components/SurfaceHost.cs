using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Bevel.Core.Components;

namespace Bevel.Taskbar.Components;

/// <summary>
/// Hosts the pixel regions components paint for themselves. Frames arrive through a per-surface,
/// double-buffered, seqlock-versioned shared-memory region (<c>SurfaceFrameBuffer</c>) and the bus
/// carries only a FrameReady notification, so transport throughput never bounds surface rate.
///
/// Four guarantees live here, all of them spec requirements rather than polish: a surface keeps its
/// declared accessible name and role so it is not a hole in the UIA/AX tree; only the owning
/// instance may write its slot; a theme or colourway change bumps a revision the component must
/// observe, or the surface paints a stale palette forever (bevel-voqo); and the bitmap a surface
/// paints into is built at the bar's real composite <see cref="Scale"/>, not a hardcoded 96 dpi, or
/// a surface is soft on every HiDPI display while the rest of the bar stays crisp (spec §3.3 rule 3,
/// stacks-switchover Task 4) — AND is REBUILT at the new size if the scale changes after the surface
/// already exists (fix round 1, item 1: <see cref="PushTheme"/>'s own
/// <see cref="RescaleExistingSurfaces"/> call), or every frame the component paints at the new size
/// is refused by the old bitmap's dimensions, silently, forever.
/// </summary>
public sealed class SurfaceHost
{
    // LOCKED, like its sibling SurfaceOwnership and for the identical reason: once FrameReady
    // dispatch lands, TryAcceptFrame and MarkInert are reached from the bus poller thread and the
    // quarantine/watchdog path while CreateView writes _slots from the bar thread. Leaving these
    // plain reproduces the exact bug class ComponentHealth was fixed for, one layer up — and it
    // would surface as a flaky frame or a component refusing its own pixels, far from the cause.
    private readonly object _gate = new();
    private readonly SurfaceOwnership _ownership;
    private readonly Dictionary<(string Instance, string Key), uint> _slots = new();
    private readonly Dictionary<uint, ulong> _lastFrame = new();
    private readonly HashSet<string> _inert = new(StringComparer.Ordinal);
    // Also under _gate, for the identical reason: CreateView writes these from the UI-thread hop
    // ComponentBarHost.ApplyCoreAsync builds controls in, while MarkInert can read/clear them from
    // the bus poller thread (quarantine) and BitmapFor/ImageFor are read from wherever a FrameReady
    // handler marshals to. A bitmap or Image reference torn between those is the same corruption
    // class as an unlocked _slots, just one step further down the pipe.
    private readonly Dictionary<(string Instance, string Key), WriteableBitmap> _bitmaps = new();
    private readonly Dictionary<(string Instance, string Key), Image> _images = new();
    // Fix round 1, item 1 (the bitmap-rebuild half): remembered so a LATER scale change can rebuild
    // an ALREADY-CREATED surface's bitmap without the caller having to re-supply the primitive.
    // Same locking as _bitmaps/_images, for the identical reason (written in CreateView's UI-thread
    // hop, read from RescaleExistingSurfaces, which PushTheme calls — also required to run on the UI
    // thread, same contract CreateView already has).
    private readonly Dictionary<(string Instance, string Key), SurfacePrimitive> _primitives = new();
    // Stacks-switchover Task 6b (bevel-gfsi): the full SurfaceAssignment per surface — slot, region
    // path, byte ceiling and device size — i.e. everything the bar DECIDED and the component must
    // therefore be told. Same locking as the dictionaries above, written in CreateView's UI-thread
    // hop and in the two rebuild paths, read by AssignmentsOf from whichever thread the bar pushes
    // from. The slot alone already lived in _slots; this keeps the whole decision in one record so a
    // re-push after a resize or a scale change cannot send a slot with a stale path beside it.
    private readonly Dictionary<(string Instance, string Key), SurfaceAssignment> _assignments = new();
    private static int _bars;
    private readonly int _bar = Interlocked.Increment(ref _bars);
    private int _revision;
    private double _scale = 1.0;

    /// <param name="regionDirectory">Where this bar names surface region files. Defaults to
    /// <see cref="SurfaceRegions.DefaultDirectory"/>. THE BAR names them, not the component — see
    /// <see cref="SurfaceAssignment"/>'s own doc on why, and on the deferred question that settles.
    /// A caller may point this elsewhere (the shell's runtime dir; a test's temp dir).</param>
    public SurfaceHost(SurfaceOwnership ownership, string? regionDirectory = null)
    {
        _ownership = ownership;
        RegionDirectory = string.IsNullOrWhiteSpace(regionDirectory)
            ? SurfaceRegions.DefaultDirectory
            : regionDirectory!;
    }

    /// <summary>Where this bar names surface region files (see the constructor).</summary>
    public string RegionDirectory { get; }

    /// <summary>Bumped on every theme push. Components repaint when it changes.</summary>
    /// <remarks>Volatile.Read, not a bare field access: _revision is written with
    /// Interlocked.Increment (a full fence) but a reader on another thread needs its own barrier to
    /// be guaranteed to observe it rather than a cached value.</remarks>
    public int Revision => Volatile.Read(ref _revision);

    /// <summary>Starts the OS file drag for a surface gesture. Replaceable so a test can see what would
    /// be dragged; headless Avalonia has no real drag session.</summary>
    internal Func<Avalonia.Input.PointerEventArgs, IReadOnlyList<Avalonia.Platform.Storage.IStorageItem>, Task>
        StartFileDrag { get; set; } = SurfaceGesture.StartOsDragAsync;

    /// <summary>
    /// The bar's current composite scale (Avalonia's RenderScaling convention: 1.0 == 96 dpi, 1.5 ==
    /// 144 dpi, 2.0 == 192 dpi…). <see cref="CreateView"/> builds a surface's <see
    /// cref="WriteableBitmap"/> at <c>intrinsic * Scale</c> DEVICE pixels — spec §3.3 rule 3: a
    /// surface "declares intrinsic size, honours the scale it is handed, never positions itself."
    /// Defaults to 1.0 (96 dpi — today's previously-hardcoded value) so every existing caller that
    /// never sets this builds exactly the 1x bitmap it always did.
    ///
    /// <para>Volatile.Read/Write, not a bare field, for the same cross-thread reason <see
    /// cref="Revision"/> already is: <see cref="CreateView"/> runs on the UI thread (the single hop
    /// <c>ComponentBarHost.ApplyCoreAsync</c> builds controls inside), but the setter is reachable
    /// from any thread a future caller chooses to drive it from (a window's <c>ScalingChanged</c>,
    /// which fires on the UI thread in production, but nothing here should assume that) — a bare
    /// <c>double</c> field has no memory barrier on either side.</para>
    /// </summary>
    public double Scale
    {
        get => Volatile.Read(ref _scale);
        set => Volatile.Write(ref _scale, value);
    }

    /// <summary>The slot assigned to one instance's surface primitive.</summary>
    public uint SlotOf(string instanceId, string primitiveKey)
    {
        lock (_gate) return _slots[(instanceId, primitiveKey)];
    }

    // Stacks-switchover Task 6b DELETED TrySlotOf (the null-instead-of-throw overload of SlotOf).
    // It existed for exactly one caller: the injected `Func<string, uint?> resolveSlot` the built-in
    // stack used to discover its own slot, because no contract message carried it — i.e. the
    // privileged shortcut spec §2.1 forbids, and the thing this task replaced with
    // SurfaceAssignment. Its whole doc was an explanation of the ordering problem ("no slot yet is
    // an ordinary answer on a component's first paint") that the assignment now answers properly, so
    // keeping it would leave a public accessor whose only purpose was the route that is gone and
    // whose documentation describes a solved problem. AssignmentsOf (below) is what the bar uses.

    /// <summary>
    /// Builds the control that displays a surface. The accessible name and role come from the
    /// MANIFEST and are mandatory there, so this never has to invent them. A <see
    /// cref="WriteableBitmap"/> at the primitive's declared intrinsic size becomes the Image's
    /// Source immediately — before any frame ever arrives — so <see cref="BitmapFor"/> and <see
    /// cref="ImageFor"/> have something real to hand a <see cref="SurfaceFrameReader"/> the moment
    /// the first FrameReady lands, and Review Focus 2 (no frame yet) holds because the Image's own
    /// Width/Height are set from the SAME primitive, never from the bitmap.
    /// </summary>
    public Control CreateView(SurfacePrimitive primitive, string instanceId)
    {
        uint slot;
        var bitmap = BuildBitmap(primitive, Scale);

        var image = new Image
        {
            Width = primitive.IntrinsicWidth,
            Height = primitive.IntrinsicHeight,
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Avalonia.Media.Stretch.None,
            Source = bitmap,
        };
        AutomationProperties.SetName(image, primitive.AccessibleName);
        AutomationProperties.SetAutomationId(image, $"{instanceId}:{primitive.Key}");
        AutomationProperties.SetControlTypeOverride(image, RoleOf(primitive.AccessibleRole));

        lock (_gate)
        {
            slot = _ownership.Assign(instanceId, primitive.Key);
            _slots[(instanceId, primitive.Key)] = slot;
            _bitmaps[(instanceId, primitive.Key)] = bitmap;
            _images[(instanceId, primitive.Key)] = image;
            // Fix round 1, item 1: remembered so a later scale change (RescaleExistingSurfaces) can
            // rebuild THIS bitmap without needing the primitive handed back in from outside.
            _primitives[(instanceId, primitive.Key)] = primitive;
            // Task 6b: the assignment the component has to be TOLD, recorded at the one moment the
            // slot comes into existence. ComponentBarHost pushes it right after the UI-thread hop
            // this runs in — which is the ordering half of bevel-gfsi, and why a `slot` field on the
            // connect-time theme push could never have worked.
            _assignments[(instanceId, primitive.Key)] =
                BuildAssignment(instanceId, primitive.Key, slot, bitmap.PixelSize);
        }

        return image;
    }

    /// <summary>
    /// The <see cref="SurfaceAssignment"/> for one surface, as the component must be told it. The
    /// region's FILE NAME is stamped with the device size on purpose — the same reason the built-in
    /// stack stamped its own before the bar took naming over: a replacement region must never have to
    /// truncate a file another process still has mapped, so a resize or a scale change produces a new
    /// name rather than reusing one. <paramref name="deviceSize"/> is read from the bitmap the bar
    /// actually built, never recomputed, so the two can never disagree by a rounding pixel.
    ///
    /// <para>Every call bumps <see cref="_assignmentRevision"/> — see
    /// <see cref="SurfaceAssignment.Revision"/> for why that is load-bearing rather than
    /// bookkeeping (fix round 1, finding 1: the bar pushes assignments from two unordered places,
    /// and a stale one winning stalled the surface permanently). Monotonic across all surfaces, not
    /// per-surface: a component only ever compares revisions for its OWN surface, so one counter is
    /// enough, and one counter cannot drift the way a dictionary of them could.</para>
    /// </summary>
    private SurfaceAssignment BuildAssignment(
        string instanceId, string primitiveKey, uint slot, Avalonia.PixelSize deviceSize)
    {
        // (long)w * h cannot overflow for int operands; the * 4 is safe only because the ceiling
        // above has already bounded it — the exact shape four overflow defects in this codebase got
        // wrong, so it is measured in PIXELS first and converted after (see RefusesSize).
        var bytes = (int)((long)deviceSize.Width * deviceSize.Height * 4);
        return new SurfaceAssignment(
            instanceId, primitiveKey, slot,
            SurfaceRegions.PathFor(
                RegionDirectory, instanceId, primitiveKey, deviceSize.Width, deviceSize.Height, _bar),
            bytes, (uint)deviceSize.Width, (uint)deviceSize.Height,
            (uint)Interlocked.Increment(ref _assignmentRevision));
    }

    // Fix round 1, finding 1. Interlocked rather than a plain field: BuildAssignment is reached from
    // CreateView and RescaleExistingSurfaces (the UI thread) and from TryResize (also the UI thread
    // today), but the value's whole job is to be comparable across threads by the COMPONENT, so the
    // increment has to be a real fence rather than relying on the caller's affinity holding forever.
    // Starts at 0 and is pre-incremented, so the first assignment any component sees is revision 1
    // and a component's "nothing yet" state needs no sentinel.
    private int _assignmentRevision;


    /// <summary>Every live assignment belonging to one instance — what <c>ComponentBarHost</c> pushes
    /// to that instance's channel after the apply's UI-thread hop, and again after any rebuild.
    /// Empty for an instance with no surface primitives, which is most of them.</summary>
    public IReadOnlyList<SurfaceAssignment> AssignmentsOf(string instanceId)
    {
        lock (_gate)
        {
            List<SurfaceAssignment>? found = null;
            foreach (var (surface, assignment) in _assignments)
            {
                if (!string.Equals(surface.Instance, instanceId, StringComparison.Ordinal)) continue;
                (found ??= new()).Add(assignment);
            }
            return found ?? (IReadOnlyList<SurfaceAssignment>)Array.Empty<SurfaceAssignment>();
        }
    }

    /// <summary>
    /// Stacks-switchover Task 6b (bevel-kn5g): accepts a component's own report that its surface's
    /// intrinsic (LOGICAL) size has changed, and rebuilds everything that is sized from it. Returns
    /// the NEW assignment — which the caller must push to the component, because the region's size
    /// and name changed with the bitmap — or null when nothing changed or the request is refused.
    ///
    /// <para><b>BOTH the bitmap AND the Image's logical footprint, or every subsequent frame is
    /// refused silently forever.</b> That is not a theoretical pairing: it is exactly the failure a
    /// scale change already had (see <see cref="RescaleExistingSurfaces"/>) — the component repaints
    /// at the new size, <see cref="SurfaceFrameReader"/>'s size-checked read compares against the old
    /// bitmap's <c>PixelSize</c>, refuses by design, and nothing in the path ever logs a refusal as
    /// unusual. The Image's <c>Width</c>/<c>Height</c> matter for the other half of the regression:
    /// they are the bar's LAYOUT footprint, so leaving them at the manifest's declared size would
    /// shrink the pixels while keeping the empty space that bevel-kn5g is about. The stored primitive
    /// is replaced too, so a LATER scale change rebuilds at the new intrinsic size rather than
    /// resurrecting the manifest's.</para>
    ///
    /// <para>UI THREAD, same contract <see cref="CreateView"/> and <see cref="PushTheme"/> have:
    /// constructing a <see cref="WriteableBitmap"/> and assigning <c>Image.Source</c>/
    /// <c>Image.Width</c> all require it.</para>
    ///
    /// <para>REFUSES a non-positive size, and one whose device pixel count is past
    /// <see cref="MaxSurfacePixels"/> — this is a number a possibly-hostile component chose, and it
    /// sizes an allocation. Refusing is a no-op (the surface keeps the size it has), never a throw:
    /// spec §6 does not let a component's bad input reach the bar as an exception.</para>
    /// </summary>
    public SurfaceAssignment? TryResize(
        string instanceId, string primitiveKey, int logicalWidth, int logicalHeight)
    {
        if (RefusesSize(logicalWidth, logicalHeight)) return null;

        var scale = Scale;
        SurfacePrimitive resized;
        Image image;
        uint slot;

        lock (_gate)
        {
            var surface = (instanceId, primitiveKey);
            if (!_primitives.TryGetValue(surface, out var primitive)) return null;
            if (primitive.IntrinsicWidth == logicalWidth && primitive.IntrinsicHeight == logicalHeight)
                return null;   // nothing changed; no rebuild, and nothing to re-push
            if (!_images.TryGetValue(surface, out var existingImage)) return null;
            if (!_slots.TryGetValue(surface, out slot)) return null;

            resized = primitive with { IntrinsicWidth = logicalWidth, IntrinsicHeight = logicalHeight };
            var (deviceWidth, deviceHeight) = DeviceSize(resized, scale);
            if (RefusesSize(deviceWidth, deviceHeight)) return null;
            image = existingImage;
            _primitives[surface] = resized;
        }

        // Built OUTSIDE the monitor, like RescaleExistingSurfaces' own rebuild: a WriteableBitmap
        // allocation has no business happening under a lock the bus poller thread also takes.
        var bitmap = BuildBitmap(resized, scale);
        SurfaceAssignment assignment;
        lock (_gate)
        {
            _bitmaps[(instanceId, primitiveKey)] = bitmap;
            assignment = BuildAssignment(instanceId, primitiveKey, slot, bitmap.PixelSize);
            _assignments[(instanceId, primitiveKey)] = assignment;
        }

        // Plain property sets, never under _gate — same discipline CreateView's own `Source = bitmap`
        // follows. Width/Height are the LOGICAL footprint; Source is the DEVICE-sized bitmap.
        image.Source = bitmap;
        image.Width = resized.IntrinsicWidth;
        image.Height = resized.IntrinsicHeight;
        return assignment;
    }

    /// <summary>
    /// Per-surface pixel ceiling. A resize request is a number a possibly-third-party component
    /// chose, and it sizes a <see cref="WriteableBitmap"/> plus a shared-memory region — so it is
    /// bounded here rather than trusted. 16 Mpx (64 MiB of BGRA) is far past any real surface; the
    /// stack's whole grid is ~0.5 Mpx at 1x.
    /// </summary>
    internal const long MaxSurfacePixels = 16L * 1024 * 1024;

    /// <summary>True when a width/height pair must not be built: non-positive, or past
    /// <see cref="MaxSurfacePixels"/>. Measured in PIXELS, never as a <c>w * h * 4</c> byte count —
    /// that form wraps NEGATIVE at <c>int.MaxValue</c> square and skips the very branch it is the
    /// guard for (this codebase has shipped that bug four times; see
    /// <c>StackGridPainter.MaxFramePixels</c>).</summary>
    private static bool RefusesSize(int width, int height)
        => width <= 0 || height <= 0 || (long)width * height > MaxSurfacePixels;

    /// <summary>
    /// The device pixel size one surface's bitmap must be built at: <c>intrinsic * scale</c>,
    /// per-axis. Shared by <see cref="CreateView"/> (first build) and <see
    /// cref="RescaleExistingSurfaces"/> (rebuild on a later scale change) so the two can never
    /// compute this differently. Math.Round with no explicit MidpointRounding uses banker's/to-even
    /// rounding — the exact rule a third-party component's own device-size calculation must
    /// replicate, or its published FrameReady will disagree with this bitmap's PixelSize by a device
    /// pixel and every frame will be refused (see the .proto's own doc on ThemePush.scale for the
    /// cross-process contract this is half of). Math.Max(1, ...) refuses a degenerate 0x0 bitmap at
    /// a pathological scale rather than throwing out of WriteableBitmap's own constructor.
    /// </summary>
    private static (int Width, int Height) DeviceSize(SurfacePrimitive primitive, double scale) => (
        Math.Max(1, (int)Math.Round(primitive.IntrinsicWidth * scale)),
        Math.Max(1, (int)Math.Round(primitive.IntrinsicHeight * scale)));

    /// <summary>
    /// Builds a fresh <see cref="WriteableBitmap"/> at <paramref name="primitive"/>'s intrinsic size
    /// times <paramref name="scale"/>, in DEVICE pixels — the surface's declared intrinsic size
    /// (<see cref="SurfacePrimitive.IntrinsicWidth"/>/<see cref="SurfacePrimitive.IntrinsicHeight"/>)
    /// stays LOGICAL, matching the Image's own Width/Height (<see cref="CreateView"/>) — or a
    /// component paints 1x into a region the bar then upscales, soft on a 150%/200% display while
    /// every other bar element stays crisp (vector-only, never-disabled-antialiasing is the stated
    /// north star).
    ///
    /// <para>Fix round 1, Finding 13: PalImage's documented layout is BGRA, PREMULTIPLIED — confirmed
    /// against Bevel.UI.PalImageBitmap's own doc comment ("Converts a PAL PalImage (BGRA,
    /// premultiplied...) into an Avalonia bitmap") and against both PAL producers:
    /// MacOSIconProvider/MacOSThumbnailProvider comment their native buffers as
    /// "AlphaPremultipliedFirst... matches Avalonia's Bgra8888 + AlphaFormat.Premul", and
    /// WindowsIconBits.Premultiply's own doc says it premultiplies into "the layout PalImage
    /// carries". SurfaceFrameReader copies PalImage.Bgra into this bitmap verbatim (no
    /// conversion), so the target MUST be Bgra8888+Premul or a semi-transparent component
    /// pixel composites wrong (too bright). Pinned explicitly rather than left to the platform
    /// default — which happens to also be Bgra8888+Premul on Skia today, but that is a fact
    /// about the current backend, not a guarantee a future one keeps.</para>
    ///
    /// <para>The DPI vector is <c>96 * scale</c>, not a bare 96: that is what makes Bitmap.Size (the
    /// DIP size Avalonia derives from PixelSize and this DPI) come back out to the LOGICAL intrinsic
    /// size — PixelSize / (dpi/96) == (intrinsic*scale) / scale == intrinsic — so the Image, with
    /// Stretch=None, paints this bitmap 1:1 in device pixels while still occupying exactly the
    /// logical footprint the bar's layout (Width/Height, set from the same intrinsic values)
    /// expects. Get this backwards (bare 96 with a scaled PixelSize) and the bitmap renders at
    /// intrinsic*scale LOGICAL units — scale squared on screen — not intrinsic.</para>
    /// </summary>
    private static WriteableBitmap BuildBitmap(SurfacePrimitive primitive, double scale)
    {
        var (deviceWidth, deviceHeight) = DeviceSize(primitive, scale);
        return new WriteableBitmap(
            new Avalonia.PixelSize(deviceWidth, deviceHeight),
            new Avalonia.Vector(96 * scale, 96 * scale), PixelFormat.Bgra8888, AlphaFormat.Premul);
    }

    /// <summary>
    /// Fix round 1, item 1 — the half of "the bar tells a component the scale it paints at" that a
    /// signalling-only fix misses: a surface created BEFORE a scale change has a bitmap built at the
    /// OLD device size. Once the component repaints at the NEW size (it was just told to, via the
    /// same <c>PushThemeAsync</c> that triggered this), the frame it publishes no longer matches
    /// that old bitmap's <c>PixelSize</c> — and <see cref="SurfaceFrameReader"/>'s size-checked read
    /// refuses a mismatched frame BY DESIGN (Task 3b). Without this, that refusal is PERMANENT and
    /// SILENT: every subsequent frame looks identical to ordinary staleness, with nothing in the
    /// path ever throwing or logging a refusal as unusual. Called from <see cref="PushTheme"/>,
    /// which already runs on the UI thread (same contract <see cref="CreateView"/> has) — building a
    /// replacement <see cref="WriteableBitmap"/> and assigning <c>Image.Source</c> both require it.
    ///
    /// <para>Skips a surface whose bitmap is ALREADY the right size — true on every ORDINARY theme
    /// switch, where scale has not changed — so this costs nothing beyond one PixelSize comparison
    /// per surface on the common path, and only allocates a new bitmap on an actual scale change.
    /// <c>Image.Width</c>/<c>Height</c> (logical) are untouched: only the bitmap — and therefore
    /// <see cref="BitmapFor"/>'s answer — changes, matching <see cref="CreateView"/>'s own
    /// logical/device split.</para>
    /// </summary>
    private IReadOnlyList<SurfaceAssignment> RescaleExistingSurfaces()
    {
        var scale = Scale;
        List<(string Instance, string Key, SurfacePrimitive Primitive, Image Image)>? stale = null;

        lock (_gate)
        {
            foreach (var (surface, primitive) in _primitives)
            {
                if (!_bitmaps.TryGetValue(surface, out var existing)) continue;
                var (deviceWidth, deviceHeight) = DeviceSize(primitive, scale);
                if (existing.PixelSize.Width == deviceWidth && existing.PixelSize.Height == deviceHeight)
                    continue;   // already built at the current scale — nothing to do
                if (!_images.TryGetValue(surface, out var image)) continue;
                stale ??= new();
                stale.Add((surface.Instance, surface.Key, primitive, image));
            }
        }

        if (stale is null) return Array.Empty<SurfaceAssignment>();
        var reassigned = new List<SurfaceAssignment>(stale.Count);
        foreach (var (instance, key, primitive, image) in stale)
        {
            var bitmap = BuildBitmap(primitive, scale);
            // Task 6b: the region is sized and NAMED from the device size, so a scale change
            // re-assigns as well as re-allocating — the caller pushes these, or the component keeps
            // painting into a region whose geometry no longer matches the bar's bitmap and every
            // frame is refused silently (the same failure the bitmap rebuild itself exists for).
            SurfaceAssignment? assignment = null;
            lock (_gate)
            {
                _bitmaps[(instance, key)] = bitmap;
                if (_slots.TryGetValue((instance, key), out var slot))
                {
                    assignment = BuildAssignment(instance, key, slot, bitmap.PixelSize);
                    _assignments[(instance, key)] = assignment;
                }
            }
            if (assignment is not null) reassigned.Add(assignment);
            // Outside the lock, same discipline CreateView's own `Source = bitmap` already follows
            // (set before/without holding _gate) — this is a plain property set, not an await or a
            // Dispatcher call, so nothing here is the kind of UI-thread blocking the "never block
            // the UI thread" rule targets, but the lock itself still only ever protects the
            // dictionaries, never a control.
            image.Source = bitmap;
        }
        return reassigned;
    }

    /// <summary>
    /// The <see cref="AutomationControlType"/> a surface's declared <c>AccessibleRole</c> string
    /// means. Spec §3.3 makes "must declare accessible NAME AND ROLE" a mandatory, validation-
    /// enforced rule on every surface — and this used to be
    /// <c>role == "Image" ? Image : Custom</c>, which discarded every other declared role. The one
    /// manifest that ships (<c>StackComponentManifest</c>) declares <c>"List"</c>, so the contract's
    /// own flagship surface lost its role to <c>Custom</c> (fix-wave item 3 (whole-branch review Finding 3)).
    ///
    /// <para>The role vocabulary IS <see cref="AutomationControlType"/>, so the names are parsed
    /// rather than re-listed in a table that could drift from the enum. Case-insensitively, because a
    /// manifest is hand-authored text and "list" must not silently mean something different from
    /// "List". Two deliberate narrowings on top of <c>Enum.TryParse</c>, which is far too permissive
    /// for a third-party-authored string:</para>
    /// <list type="bullet">
    /// <item><b><c>None</c> is refused explicitly — this is the narrowing with real teeth.</b> A
    /// component must not be able to erase its own surface from the automation tree: ControlType=None
    /// makes UIA's control and content views filter the element out entirely, so a surface could
    /// declare itself invisible to assistive technology while still painting pixels. That is exactly
    /// the §3.3-rule-1 hole, and fix-wave item 4 measured what it costs for the inert
    /// placeholder.</item>
    /// <item>ASCII LETTERS ONLY. Every member name is pure letters, while TryParse also accepts
    /// numeric forms (<c>"11"</c> → <c>Menu</c>) and — found by running the theory case, not by
    /// reading it — a COMMA-SEPARATED list, which it combines bitwise even on a NON-flags enum:
    /// <c>"Image,Button"</c> parses as <c>Image | Button == 9 == ListItem</c>, and
    /// <c>Enum.IsDefined</c> says yes. Calibration, because the first write-up of this overstated
    /// it: a manifest may legitimately declare ANY <c>AutomationControlType</c> name by design, so
    /// <c>"ListItem"</c> was always obtainable directly and this is not a privilege-escalation. What
    /// it buys is that a typo cannot silently land on an UNRELATED role, plus the <c>None</c> refusal
    /// above, which the comma form would otherwise have routed around. It also rejects Unicode
    /// homoglyphs (Cyrillic "Imagе" → <c>Custom</c>). Note the hole was never SHIPPED: pre-fix this
    /// method honoured only the literal <c>"Image"</c>, so the comma form was introduced by the naive
    /// parse and narrowed before landing — an implementation-time catch, not a live defect.</item>
    /// </list>
    ///
    /// <para>An UNRECOGNISED role falls back to <see cref="AutomationControlType.Custom"/> rather
    /// than failing the manifest. Deliberate: <c>ManifestValidator</c> already rejects an EMPTY role,
    /// so anything reaching here is a typo or a role from a newer contract version — and
    /// <c>Custom</c> is precisely UIA's own "a control whose type this client does not model", which
    /// is a true statement in both cases. It also keeps <c>IsControlElement</c> true, so the surface
    /// stays discoverable; rejecting the component instead would cost a whole slot over a cosmetic
    /// mismatch, which spec §6's "validation rejects the component, never the bar" is about avoiding
    /// at the level of real faults, not role spellings.</para>
    /// </summary>
    internal static AutomationControlType RoleOf(string? declaredRole)
        => declaredRole is { Length: > 0 } role
           && role.All(char.IsAsciiLetter)
           && Enum.TryParse<AutomationControlType>(role, ignoreCase: true, out var parsed)
           && Enum.IsDefined(parsed)
           && parsed != AutomationControlType.None
            ? parsed
            : AutomationControlType.Custom;

    /// <summary>The bitmap a slot's Image shows, which a <see cref="SurfaceFrameReader"/> blits
    /// into. Null if unknown.</summary>
    public WriteableBitmap? BitmapFor(string instanceId, string primitiveKey)
    {
        lock (_gate)
            return _bitmaps.TryGetValue((instanceId, primitiveKey), out var b) ? b : null;
    }

    /// <summary>The Image control itself, so a caller that just repainted its bitmap can invalidate
    /// the right visual. Null if unknown.</summary>
    public Image? ImageFor(string instanceId, string primitiveKey)
    {
        lock (_gate)
            return _images.TryGetValue((instanceId, primitiveKey), out var i) ? i : null;
    }

    /// <summary>
    /// Fix round 1, Finding 2. The bitmap+image to paint into for <paramref name="instanceId"/>'s
    /// <paramref name="primitiveKey"/> surface, or null when it must NOT be painted right now —
    /// because it is unknown, OR because the instance has since been marked inert.
    ///
    /// This exists because <c>TryAcceptFrame</c> returning true and the actual pixel blit running
    /// are NOT atomic: <c>ComponentBarHost.OnFrameReady</c> accepts the frame, then <c>Dispatcher
    /// .UIThread.Post</c>s the blit, and that Post can be reordered behind another thread's
    /// <c>MarkInert</c> (which also Posts, to clear the bitmap) — frame accepted while live, then
    /// the instance goes inert, then the ALREADY-ACCEPTED frame's blit finally runs. Checking
    /// inertness back when the frame was accepted cannot catch that, because the inert verdict
    /// has not been reached yet at that point. The blit must therefore re-check at PAINT time, not
    /// accept time — and it must do so under the SAME <see cref="_gate"/> <see cref="MarkInert"/>
    /// uses to blank the bitmap and add to <see cref="_inert"/>, so the two can never interleave:
    /// either this read happens before <c>MarkInert</c>'s lock (sees not-yet-inert, paints — and if
    /// a clear was already Posted it still runs after, per dispatcher FIFO, so the clear wins), or
    /// it happens after (sees inert, refuses). There is no window where it can see "not inert" and
    /// then have <c>MarkInert</c> blank the bitmap out from under it, because both operations hold
    /// the same lock for their entire read-or-write of this state.
    /// </summary>
    public (WriteableBitmap Bitmap, Image Image)? PaintTargetFor(string instanceId, string primitiveKey)
    {
        lock (_gate)
        {
            if (_inert.Contains(instanceId)) return null;
            if (!_bitmaps.TryGetValue((instanceId, primitiveKey), out var bitmap)) return null;
            if (!_images.TryGetValue((instanceId, primitiveKey), out var image)) return null;
            return (bitmap, image);
        }
    }

    /// <summary>
    /// Accepts a frame only from the slot's owner, only in increasing frame order, and only while
    /// the instance is live. Authentication proves A component, not WHICH one.
    /// </summary>
    public bool TryAcceptFrame(string instanceId, uint slot, ulong frame)
    {
        lock (_gate)
        {
            if (_inert.Contains(instanceId)) return false;
            if (!_ownership.TryAccept(instanceId, slot)) return false;
            if (_lastFrame.TryGetValue(slot, out var last) && frame <= last) return false;
            _lastFrame[slot] = frame;
            return true;
        }
    }

    /// <summary>
    /// Marks an instance's surfaces dead. Its last frame must NOT keep showing: a stale image is
    /// indistinguishable from a working component (spec §6) — so every bitmap this instance ever
    /// painted is blanked, not merely left alone for future frames to be refused against.
    ///
    /// CROSS-THREAD: this is called from the bus poller thread (a quarantine verdict reached while
    /// processing a message) as well as from the bar/UI thread (an explicit user re-enable or
    /// teardown), and blanking a WriteableBitmap's pixels and invalidating its Image both require
    /// the UI thread. The snapshot of which bitmaps/images belong to this instance is taken under
    /// <see cref="_gate"/> and the actual pixel-clear is POSTED (never <c>InvokeAsync</c>+await) so
    /// this method never blocks whichever thread called it — the identical non-blocking-marshal
    /// requirement <see cref="ComponentBarHost"/>'s own FrameReady handler has to honour.
    /// </summary>
    public void MarkInert(string instanceId)
    {
        List<(WriteableBitmap Bitmap, Image? Image)>? owned = null;
        lock (_gate)
        {
            _inert.Add(instanceId);
            _ownership.Release(instanceId);

            foreach (var kv in _bitmaps)
            {
                if (kv.Key.Instance != instanceId) continue;
                owned ??= new();
                owned.Add((kv.Value, _images.TryGetValue(kv.Key, out var img) ? img : null));
            }
        }

        if (owned is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var (bitmap, image) in owned)
            {
                ClearToTransparent(bitmap);
                image?.InvalidateVisual();
            }
        });
    }

    /// <summary>Zeroes every pixel (BGRA 0,0,0,0 — fully transparent) so a cleared surface shows
    /// whatever is behind it rather than a stale frame. Row-by-row via Marshal.Copy, matching <see
    /// cref="SurfaceFrameReader"/>'s own style, rather than an unsafe pointer span.</summary>
    private static void ClearToTransparent(WriteableBitmap bitmap)
    {
        using var buf = bitmap.Lock();
        var zeroRow = new byte[buf.RowBytes];
        for (var y = 0; y < bitmap.PixelSize.Height; y++)
            System.Runtime.InteropServices.Marshal.Copy(zeroRow, 0, buf.Address + y * buf.RowBytes, zeroRow.Length);
    }

    /// <summary>
    /// Publishes the active theme's tokens to components and bumps <see cref="Revision"/>. Must be
    /// called on every theme, colourway, OR SCALE change (stacks-switchover Task 4 widens this from
    /// "theme AND colourway") — the two runtime recolour engines override static tokens, so a
    /// colourway re-hue is as much a repaint trigger as a theme swap, and a scale change is the
    /// identical class of event from a component's point of view.
    ///
    /// <para>Fix round 1, item 1: also rebuilds any ALREADY-CREATED surface's bitmap that no longer
    /// matches the current <see cref="Scale"/> (see <see cref="RescaleExistingSurfaces"/>) — a
    /// bug that pushed the new scale to components without doing this would leave every existing
    /// surface refusing its own component's next frame, silently, forever.</para>
    /// </summary>
    /// <returns>
    /// The surfaces whose bitmap — and therefore whose REGION, which is sized and named from the
    /// device size — was rebuilt, as the <see cref="SurfaceAssignment"/>s their components must now
    /// be re-sent (stacks-switchover Task 6b). Empty on an ordinary theme or colourway switch, where
    /// the scale has not moved. The caller pushes them: rebuilding the bitmap without re-assigning
    /// would leave the component writing into a region of the OLD geometry, which is the same
    /// silent, permanent frame refusal in a different place.
    /// </returns>
    public IReadOnlyList<SurfaceAssignment> PushTheme(IReadOnlyDictionary<string, string> argb)
    {
        _ = argb;
        var reassigned = RescaleExistingSurfaces();
        Interlocked.Increment(ref _revision);
        return reassigned;
    }
}
