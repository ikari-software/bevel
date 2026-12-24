using Bevel.Core.Components;

namespace Bevel.Taskbar.Components;

/// <summary>
/// One instance's live state: current values for its view's primitive keys. <paramref name="Inert"/>
/// marks a failed or quarantined component, whose slot renders a placeholder rather than stale content.
///
/// <para><paramref name="AccessibleName"/> and <paramref name="Tooltip"/> are explicit optional
/// members, not reserved keys inside <paramref name="Values"/> (stacks-switchover contract decision
/// 2) — they are per-instance (a folder stack's name is its folder's name) and dynamic (a rename
/// republishes them), which rules out a manifest field; but a `$name`-style reserved prefix inside a
/// dictionary whose keys are otherwise author-chosen is implicit magic that would need its own
/// validator rule to stop a component from colliding with it. Both default to null so every existing
/// construction site (tests included) keeps compiling. Null means "nothing published yet/this
/// publish" — <see cref="ComponentSlot.Live"/> and <c>ComponentBarHost.ApplyState</c> fall back to the
/// manifest's <c>DisplayName</c> for the name, and show no tooltip at all, rather than announcing or
/// displaying empty.</para>
/// </summary>
public sealed record ComponentState(
    string InstanceId, IReadOnlyDictionary<string, string> Values, bool Inert,
    string? AccessibleName = null, string? Tooltip = null);

/// <summary>A semantic input event the bar forwards to a component. The bar handled the gesture.</summary>
/// <param name="Position">
/// The gesture's position in the component's own PAINTED pixel space (stacks-switchover contract
/// decision 3) — populated ONLY when <paramref name="PrimitiveKey"/> names a
/// <see cref="SurfacePrimitive"/>, and null for every other primitive, so a label's or a badge's
/// activation never grows a meaningless coordinate. Defaults to null so every existing construction
/// site (tests included) keeps compiling.
///
/// <para>Rejected alternative: a separate message/record type for surface input. The bar owns
/// placement and scale, and a surface "must never learn where it sits on the bar" (spec §3.3), so
/// the bar maps the pointer back into painted space before sending — <see cref="PrimitiveRenderer"/>
/// is the ONE place that mapping happens (see its own doc on the exact formula). Widening this one
/// record keeps every other primitive's input path — Button.Click, <c>Attach</c> — completely
/// unaware that positions exist at all.</para>
/// </param>
public sealed record ComponentInput(
    string InstanceId, string PrimitiveKey, string Kind, SurfacePoint? Position = null);

/// <summary>
/// A pointer (or, for a keyboard activation, absent-by-convention) position in a surface's own
/// PAINTED pixel space — the same device-pixel space <see cref="SurfaceHost"/> builds its
/// <c>WriteableBitmap</c> in, NOT the bar's logical layout space. See <see cref="ComponentInput.Position"/>'s
/// own doc for when this is populated, and <see cref="PrimitiveRenderer"/>'s surface-input mapping
/// for how it is computed from a real pointer gesture.
/// </summary>
public readonly record struct SurfacePoint(int X, int Y);

/// <summary>
/// One published frame for one instance's surface primitive. Carries only the NOTIFICATION — the
/// pixels already sit in that surface's own shared-memory region (<c>SurfaceFrameBuffer</c>) under a
/// key <see cref="SurfaceFrameReader.KeyFor"/> derives from <see cref="InstanceId"/>/<see
/// cref="PrimitiveKey"/>. <see cref="Slot"/> and <see cref="Frame"/> are what <see
/// cref="SurfaceHost.TryAcceptFrame"/> validates ownership and ordering against before anything
/// paints.
/// </summary>
public sealed record SurfaceFrame(
    string InstanceId, string PrimitiveKey, uint Slot, ulong Frame, uint Width, uint Height);

/// <summary>
/// Everything the bar has DECIDED about one instance's surface primitive, which the component must
/// therefore be told (stacks-switchover Task 6b, bevel-gfsi): the shared-memory
/// <paramref name="Slot"/> its <see cref="SurfaceFrame"/>s must name, the region file its pixels go
/// in, and the exact device size the bar's <c>WriteableBitmap</c> really is.
///
/// <para><b>Why this exists at all.</b> <see cref="SurfaceFrame.Slot"/> is assigned by
/// <see cref="SurfaceHost.CreateView"/> from <see cref="SurfaceOwnership"/>'s bar-private monotonic
/// counter, and <see cref="SurfaceHost.TryAcceptFrame"/> refuses any other value — so before this
/// message a component could not publish a frame unless something handed it the bar's own
/// <see cref="SurfaceHost"/>, which no third-party process can have. That made the surface primitive
/// built-in-only, i.e. exactly the privileged shortcut spec §2.1 forbids.</para>
///
/// <para><b>The gap was ORDERING as much as absence.</b> <c>CreateView</c> runs inside
/// <c>ComponentBarHost.ApplyCoreAsync</c>'s UI-thread hop, STRICTLY after the channel's
/// <c>ConnectAsync</c> returns — so a <c>slot</c> field bolted onto the connect-time
/// <c>PushThemeAsync</c> would have carried nothing. This is delivered AFTER that hop instead, and
/// receiving one is itself the "you may publish now, repaint" signal: the component's own first
/// paint happens before any slot exists, and that frame is correctly dropped rather than queued
/// behind a timer (<c>StackComponent</c> used to paper over the ordering with a 500 ms bounded
/// wait; the assignment is what replaced it).</para>
///
/// <para><b><paramref name="RegionPath"/> is the BAR's choice, which also settles the region-naming
/// question <c>SurfaceFrameBuffer</c>'s own doc deferred.</b> Its recorded intention was for
/// both sides to DERIVE the file name from the bus session secret; naming it here is strictly
/// better and needs no derivation at all — and it closes a hole the other direction would have left
/// open, because the alternative (the component announcing a path it chose, which is what the
/// built-in stack's injected <c>announceRegion</c> callback did) means the bar memory-maps a path a
/// possibly-hostile component picked. The component remains the only WRITER: it creates the file at
/// this path, and the bar maps it read-only (<see cref="SurfaceRegionCache"/>).</para>
///
/// <para><paramref name="MaxBgraBytes"/> is the region's geometry parameter exactly as
/// <c>SurfaceFrameBuffer.CreateOrOpen</c> takes it — computed ONCE, bar-side, and used verbatim by
/// both sides rather than each evaluating <c>width * height * 4</c>, the shape behind four separate
/// overflow defects in this codebase. <paramref name="DeviceWidth"/>/<paramref name="DeviceHeight"/>
/// are AUTHORITATIVE: a frame of any other size is refused by design
/// (<see cref="SurfaceFrameReader.TryReadInto"/>), so a component paints what this names instead of
/// re-deriving the bar's banker's rounding of <c>intrinsic * scale</c>.</para>
///
/// <para><b><paramref name="Revision"/> is not bookkeeping — it is the fix for a permanent stall</b>
/// (fix round 1, finding 1). The bar pushes assignments from TWO places with no ordering between
/// them: <c>ComponentBarHost.PushAssignments</c> after the apply's UI-thread hop (on a pool thread)
/// and <c>ApplyRequest</c>'s re-assignment after an accepted resize (on the UI thread). Measured: a
/// stale assignment winning that race leaves the component painting at a size the bar's bitmap no
/// longer has, every frame refused BY DESIGN, and nothing re-triggers the round trip — the component
/// only reports an intrinsic size it has not already reported — so the surface stops forever with
/// nothing logged. A component MUST therefore ignore an assignment whose revision is not greater
/// than the one it is already acting on; that makes the staleness DETECTABLE (it can log the drop)
/// rather than merely survivable. Monotonic per bar, across all surfaces.</para>
/// </summary>
public sealed record SurfaceAssignment(
    string InstanceId, string PrimitiveKey, uint Slot, string RegionPath, int MaxBgraBytes,
    uint DeviceWidth, uint DeviceHeight, uint Revision);

/// <summary>
/// One component→bar request about its OWN instance (stacks-switchover Task 6b). A closed hierarchy,
/// the same shape <see cref="ComponentPrimitive"/> already uses for a discriminated vocabulary, and
/// deliberately ONE wire message (<c>ComponentRequest</c>) with the kind in an inner oneof rather
/// than one message per request: the bus's per-instance binding check names payload TYPES, so one
/// envelope means every present and future request kind is instance-bound by construction instead of
/// by someone remembering to extend <c>ComponentBusServer.InstanceOf</c> — the omission that shipped
/// once for <c>InputEvent</c> and silently disabled binding for it.
///
/// <para>The reverse direction (<see cref="SurfaceAssignment"/>) is a SEPARATE message on purpose:
/// direction is gated by <c>PayloadCase</c> alone, so folding both directions into one envelope
/// would force that gate to inspect an inner discriminant whose unhandled cases default to
/// ALLOWED.</para>
///
/// <para>A request is a request: the bar may decline it (a flyout that is not open, an instance that
/// is gone, a size it will not build) and declining is a NO-OP, never an error.</para>
/// </summary>
public abstract record ComponentRequest(string InstanceId, string PrimitiveKey);

/// <summary>
/// "Close the flyout you opened for me" (bevel-pka3). The legacy stack flyout dismissed itself when
/// a file was opened; a component had no equivalent, because the BAR owns the <c>Flyout</c>
/// (<see cref="PrimitiveRenderer"/> builds it).
///
/// <para>Rejected alternatives, both for reasons this contract has already settled elsewhere: a
/// reserved value inside <see cref="ComponentState.Values"/> (implicit magic in an author-keyed
/// dictionary — the same thing decision 2 rejected for accessible name/tooltip — and it abuses
/// STATE, a description of what is, to carry a COMMAND, so a re-publish or a late subscriber could
/// re-trigger it); and an implicit "a surface tap dismisses the enclosing flyout" rule in the bar,
/// which is a policy the bar would be inventing on the component's behalf. The bar cannot know which
/// taps are terminal — a palette or a scrubber would have its flyout yanked shut on every tap with
/// no way to opt out — and only the component does.</para>
/// </summary>
public sealed record DismissFlyoutRequest(string InstanceId, string PrimitiveKey)
    : ComponentRequest(InstanceId, PrimitiveKey);

/// <summary>
/// "My intrinsic size is now <paramref name="Width"/>x<paramref name="Height"/>" (bevel-kn5g), in
/// the LOGICAL units <see cref="SurfacePrimitive.IntrinsicWidth"/>/<c>IntrinsicHeight</c> declares
/// and the bar lays out in. The manifest's declared size is the INITIAL value; this narrows it to the
/// content — a two-file folder stack was painting two cells into a 316x396 region with ~300 logical
/// units of bare flyout face below it, for every folder under roughly 13 items.
///
/// <para>Not the §3.3 violation it first looks like: "declares intrinsic size and never positions
/// itself" governs layout and PLACEMENT, and reporting content size is neither — the bar still
/// decides where the surface goes and at what scale it is painted.</para>
///
/// <para>The bar must rebuild BOTH the <c>WriteableBitmap</c> and the <c>Image</c>'s logical
/// footprint on accepting one (<see cref="SurfaceHost.TryResize"/>), and then re-send the
/// <see cref="SurfaceAssignment"/>, because the region's size and name changed with it. Rebuilding
/// only one of the two silently refuses every subsequent frame — the identical failure mode a scale
/// change already had (<c>SurfaceHost.RescaleExistingSurfaces</c>).</para>
/// </summary>
public sealed record IntrinsicSizeRequest(string InstanceId, string PrimitiveKey, int Width, int Height)
    : ComponentRequest(InstanceId, PrimitiveKey);

/// <summary>
/// "If the press at <paramref name="Position"/> turns into a drag, drag these files" (bevel-aop4). The
/// answer to a surface's positioned <c>pressed</c> input. Send it at once: the bar needs the files in
/// hand before the pointer moves (see <see cref="SurfaceGesture"/>).
///
/// <para><paramref name="Position"/> repeats the press's own position, which is how the bar tells this
/// answer from a late one to an earlier press. <paramref name="Paths"/> are absolute local paths.
/// Files and folders only: any other format in the payload hangs the native drag on macOS.</para>
/// </summary>
public sealed record DragPayloadRequest(
    string InstanceId, string PrimitiveKey, SurfacePoint Position, IReadOnlyList<string> Paths)
    : ComponentRequest(InstanceId, PrimitiveKey);

/// <summary>
/// "What is under the pointer is called <paramref name="Text"/>" (bevel-7ad3), empty for nothing. Sent
/// when a surface's <c>pointer-moved</c> lands on something new; the bar shows it as a tooltip after the
/// usual delay. The bar owns the tooltip, so it is themed like every other one.
/// </summary>
public sealed record SurfaceTipRequest(string InstanceId, string PrimitiveKey, string Text)
    : ComponentRequest(InstanceId, PrimitiveKey);

/// <summary>
/// The ONE seam both hosts implement: built-ins bind locally, third-party components speak over the
/// component bus. Because the interface is identical, the conformance suite runs the same assertions
/// against both paths — which is what keeps the public contract honest.
/// </summary>
public interface IComponentChannel : IAsyncDisposable
{
    /// <summary>Raised whenever the component publishes new state. May arrive off the UI thread.</summary>
    event Action<ComponentState>? StateChanged;

    /// <summary>
    /// Raised when the component has published a new frame for one of its surfaces. Carries only the
    /// NOTIFICATION — the pixels are already in shared memory. For a remote component this fires on
    /// the bus poller thread (same caveat as <see cref="StateChanged"/>, stated explicitly here
    /// because a handler that forgets it will corrupt or crash on the UI-affine bitmap/Image a
    /// surface paints into, not merely render a stale frame): a handler MUST marshal before touching
    /// any Avalonia control or <c>WriteableBitmap</c>, and must not block this thread while doing so.
    /// </summary>
    event Action<SurfaceFrame>? FrameReady;

    /// <summary>
    /// Raised when the component asks the bar for something about its own instance — see
    /// <see cref="ComponentRequest"/>. Same thread caveat as <see cref="StateChanged"/> and
    /// <see cref="FrameReady"/>: for a remote component this fires on the bus poller thread, so a
    /// handler MUST marshal before touching any Avalonia control (dismissing a flyout and rebuilding
    /// a surface's bitmap both require the UI thread) and must not block this thread while doing so.
    ///
    /// <para>BOTH implementations re-check that the request names the instance the channel was
    /// connected for, and drop it otherwise. On the remote leg that is a second line of defence
    /// behind <c>ComponentBusServer</c>'s own binding check; on the LOCAL leg it is the only one, and
    /// it is what stops a built-in being privileged — a built-in runs in the bar's process and could
    /// otherwise raise a request naming someone else's instance, which is the capability-parity test
    /// spec §2.1 actually sets (§5.1 licenses in-process BINDING, not in-process authority).</para>
    /// </summary>
    event Action<ComponentRequest>? RequestReceived;

    /// <summary>Starts the component and returns its first state.</summary>
    Task<ComponentState> ConnectAsync(ComponentInstance instance, CancellationToken ct);

    /// <summary>Forwards a semantic input event.</summary>
    Task SendAsync(ComponentInput input, CancellationToken ct);

    /// <summary>
    /// Pushes the active theme's tokens, the <paramref name="revision"/> they belong to (see
    /// <see cref="SurfaceHost.Revision"/>), and the bar's current composite <paramref name="scale"/>
    /// (Avalonia's RenderScaling convention — see <see cref="SurfaceHost.Scale"/>) down to the
    /// component, so a surface can paint in-skin, at the right device size, and repaint on a theme,
    /// colourway, OR SCALE switch rather than going stale (bevel-voqo) or soft on a HiDPI display
    /// (spec §3.3 rule 3, stacks-switchover Task 4). Bar→component only: nothing a component sends
    /// upward is ever accepted as a theme push (see <c>ComponentBusServer</c>'s own doc on
    /// <c>ThemePush</c>).
    ///
    /// <para>MUST be delivered twice over a component's life: once when it first connects (a
    /// component that connects AFTER the bar last pushed has otherwise received NOTHING — no
    /// palette, no scale — and for scale that is immediate and visible, not merely stale, since the
    /// component cannot even know how big a buffer to paint into), and again every time
    /// <c>ComponentBarHost.OnThemeChanged</c> runs. <see cref="RemoteComponentChannel"/> and
    /// <see cref="LocalComponentChannel"/> both just forward whatever they are given — the
    /// "on connect too" guarantee is <c>ComponentBarHost.ApplyCoreAsync</c>'s job, not this
    /// method's.</para>
    ///
    /// <para><b>Why a method literally named "theme" carries a scale (fix round 1, item 2):</b> the
    /// wire type is <c>ThemePush</c>, and this method forwards it verbatim — NOT renamed to
    /// something like <c>PushPresentationAsync</c>/<c>PresentationPush</c> even though a name that
    /// says "theme" while also carrying scale is, on its face, a small lie that would otherwise
    /// compound. Kept because both are already documented as the identical class of event from a
    /// component's point of view — "repaint, the world changed under you" — and because the
    /// rename's cost is real: <c>ComponentBusServer</c>'s own bar-only security gate on
    /// <c>ThemePush</c>, both channel implementations, and every conformance/unit test that names
    /// the wire type would all need touching for a purely cosmetic gain, on top of what the scale
    /// feature itself already had to touch. The full reasoning — and the one place it is NOT merely
    /// repeated but normative, since it is the actual contract — lives on the <c>ThemePush</c>
    /// message in <c>proto/components/bevel.components.v1.proto</c>; this paragraph exists so a
    /// reader who only opens this C# method (as the reviewer who filed this finding did, correctly,
    /// since nobody reads generated code to find out why a method is named what it is) finds the
    /// answer without having to go looking for it.</para>
    /// </summary>
    Task PushThemeAsync(
        IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct);

    /// <summary>
    /// Tells the component which shared-memory slot, region file and device size the bar has given
    /// one of its surface primitives — see <see cref="SurfaceAssignment"/> for why the contract
    /// cannot work without this, and why it must arrive AFTER <see cref="SurfaceHost.CreateView"/>
    /// rather than riding the connect-time <see cref="PushThemeAsync"/>.
    ///
    /// <para>Bar→component only: nothing a component sends upward is ever accepted as an assignment
    /// (<c>ComponentBusServer</c> drops an inbound one by PayloadCase, exactly as it does
    /// <c>ThemePush</c>), because a component naming its own slot is the one thing
    /// <see cref="SurfaceOwnership"/> exists to prevent.</para>
    ///
    /// <para>MUST be delivered once per surface after the bar builds it, and again whenever any field
    /// changes — a scale change (the bitmap and therefore the region are rebuilt) or an accepted
    /// <see cref="IntrinsicSizeRequest"/>. Like <see cref="PushThemeAsync"/>, both implementations
    /// just forward what they are given; the "after CreateView, and again on every change" guarantee
    /// is <c>ComponentBarHost</c>'s job, not this method's.</para>
    /// </summary>
    Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct);
}
