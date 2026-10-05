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
public sealed record ComponentInput(string InstanceId, string PrimitiveKey, string Kind);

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
    /// Pushes the active theme's tokens (and the <paramref name="revision"/> they belong to — see
    /// <see cref="SurfaceHost.Revision"/>) down to the component, so a surface can paint in-skin and
    /// repaint on a theme or colourway switch rather than going stale (bevel-voqo). Bar→component
    /// only: nothing a component sends upward is ever accepted as a theme push (see
    /// <c>ComponentBusServer</c>'s own doc on <c>ThemePush</c>).
    /// </summary>
    Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, CancellationToken ct);
}
