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
}
