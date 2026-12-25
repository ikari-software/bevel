using Bevel.Core.Components;

namespace Bevel.Taskbar.Components;

/// <summary>
/// A built-in component's channel: the same <see cref="IComponentChannel"/> contract with the IPC hop
/// removed. Built-ins are first-party and share the taskbar's trust, so a clock does not cost a
/// process — but it goes through the identical manifest, primitive vocabulary and settings schema, and
/// the conformance suite asserts the two paths behave the same.
/// </summary>
public sealed class LocalComponentChannel : IComponentChannel
{
    private readonly Func<ComponentInstance, ComponentState> _project;
    private readonly Action<ComponentInput>? _onInput;

    /// <param name="project">The built-in's current state for an instance, asked for on connect.</param>
    /// <param name="onInput">Where <see cref="SendAsync"/> forwards a semantic input event — the local
    /// leg's counterpart of the remote leg's <c>InputEvent</c> arriving over the bus. Optional, so
    /// every existing built-in (clock, label, badge: all display-only) keeps compiling unchanged; a
    /// built-in that declares an interactive primitive and passes nothing here simply never hears
    /// about the gesture, same as a remote component that ignores the message.</param>
    public LocalComponentChannel(
        Func<ComponentInstance, ComponentState> project, Action<ComponentInput>? onInput = null)
    {
        _project = project;
        _onInput = onInput;
    }

    public event Action<ComponentState>? StateChanged;

    // Fix round 1, Finding 6 corrects what this comment used to claim. A built-in runs in THIS
    // process, so there is no bus hop for a frame notification to travel over — that much still
    // holds. But outside the declaring type, a `public event` supports only `+=`/`-=` in C#; it
    // cannot be invoked. So a built-in CANNOT "raise FrameReady itself" the way the old comment
    // said, and the comparison to StateChanged above is wrong too — StateChanged is raised from
    // INSIDE this class (ConnectAsync, above), not by the built-in's own code. The comment that
    // used to sit here predicted that "if one is ever written, this class needs an internal
    // RaiseFrame(SurfaceFrame) method for it to call"; stacks-switchover Task 6 wrote that
    // built-in (StackComponent), so RaiseFrame and Publish below are that seam, and the CS0067
    // suppression is gone because FrameReady is genuinely invoked now.
    public event Action<SurfaceFrame>? FrameReady;

    public event Action<ComponentRequest>? RequestReceived;

    /// <summary>The instance this channel was connected for, or null before <see cref="ConnectAsync"/>.
    /// Stacks-switchover Task 6b: recorded so <see cref="Request"/> can apply the SAME per-instance
    /// binding check <c>RemoteComponentChannel</c> applies to an inbound <c>ComponentRequest</c> — a
    /// built-in runs in the bar's process, so without this it could ask the bar to dismiss ANOTHER
    /// instance's flyout or resize another instance's surface, which a third-party peer cannot (the
    /// bus refuses it). Volatile: <see cref="Request"/> may be called from any thread, while
    /// <see cref="ConnectAsync"/> runs on <c>ApplyCoreAsync</c>'s thread.</summary>
    private string? _instanceId;

    public Task<ComponentState> ConnectAsync(ComponentInstance instance, CancellationToken ct)
    {
        Volatile.Write(ref _instanceId, instance.InstanceId);
        var state = _project(instance);
        StateChanged?.Invoke(state);
        return Task.FromResult(state);
    }

    /// <summary>
    /// Raises <see cref="StateChanged"/> for a built-in that has new state to publish — the local
    /// leg's counterpart of <c>RemoteComponentChannel</c> raising it from a <c>StatePublish</c>
    /// message off the bus. A built-in cannot raise the event itself (a <c>public event</c> only
    /// supports <c>+=</c>/<c>-=</c> outside its declaring type), and this is deliberately the ONLY
    /// way in: the state still travels as a <see cref="ComponentState"/> through the same single
    /// subscriber (<c>ComponentBarHost.OnStateChanged</c>, which coalesces it), so a built-in gets no
    /// shortcut past the live-update path a third party uses.
    ///
    /// <para>May be called from any thread, with the same caveat <see cref="StateChanged"/> itself
    /// carries: the handler marshals, so the caller must not assume the UI thread — and must not
    /// hold a lock across this call, because the subscriber runs inline.</para>
    /// </summary>
    internal void Publish(ComponentState state) => StateChanged?.Invoke(state);

    /// <summary>
    /// Raises <see cref="FrameReady"/> for a built-in that has written a frame into its surface's
    /// shared-memory region. Carries only the NOTIFICATION; the pixels are already in the region
    /// (<see cref="SurfaceFrame"/>'s own doc). Same thread caveat as <see cref="Publish"/>: the
    /// subscriber (<c>ComponentBarHost.OnFrameReady</c>) runs inline on the calling thread, takes
    /// <c>SurfaceHost</c>'s lock, and posts the blit — so never call this holding a monitor.
    /// </summary>
    internal void RaiseFrame(SurfaceFrame frame) => FrameReady?.Invoke(frame);

    /// <summary>
    /// Raises <see cref="RequestReceived"/> for a built-in asking the bar for something about its own
    /// instance (stacks-switchover Task 6b) — the local leg's counterpart of
    /// <c>RemoteComponentChannel</c> raising it from a <c>ComponentRequest</c> envelope off the bus,
    /// and the same "a built-in cannot raise a public event itself" seam as <see cref="Publish"/> and
    /// <see cref="RaiseFrame"/>.
    ///
    /// <para>REFUSES a request naming any instance but the one <see cref="ConnectAsync"/> bound, and
    /// refuses every request before connect. That is not belt-and-braces: it is the local leg's half
    /// of the identical guard the bus enforces for a remote peer, and without it a built-in could
    /// dismiss another component's flyout or resize another component's surface — a capability no
    /// third-party process has, i.e. the privileged shortcut spec §2.1 forbids. Returns false when
    /// refused so a caller (and a test) can tell a drop from a delivery.</para>
    ///
    /// <para>Same thread caveat as its siblings: the subscriber runs inline on the calling thread, so
    /// never call this holding a monitor.</para>
    /// </summary>
    internal bool Request(ComponentRequest request)
    {
        if (request is null) return false;
        var bound = Volatile.Read(ref _instanceId);
        if (bound is null || !string.Equals(request.InstanceId, bound, StringComparison.Ordinal))
            return false;
        RequestReceived?.Invoke(request);
        return true;
    }

    /// <summary>The most recent <see cref="ComponentInput"/> this channel was asked to forward, or
    /// null before the first <see cref="SendAsync"/>. Stacks-switchover Task 5, Fix round 2: the
    /// SAME pattern <see cref="LastPushed"/> already established in Task 4 for the identical
    /// problem — before this, <see cref="SendAsync"/> was <c>=&gt; Task.CompletedTask</c>, which
    /// made "did the local leg receive the position" untestable on this leg specifically (any
    /// implementation, correct or not, passes a check that only asks "did it throw"). Capturing the
    /// whole <see cref="ComponentInput"/>, not just its <c>Position</c>, mirrors <see
    /// cref="LastPushed"/>'s own reasoning: a test reads one coherent snapshot of what was actually
    /// sent, not a field that could, in principle, belong to a different call.</summary>
    public ComponentInput? LastInput { get; private set; }

    public Task SendAsync(ComponentInput input, CancellationToken ct)
    {
        LastInput = input;
        // Forwarded, not handled: this channel stays a transport. A throwing built-in handler
        // propagates to ComponentBarHost.SendInputAsync, whose catch already costs that component
        // its own input event and nothing more (spec §6) — swallowing it here as well would only
        // hide the fault from the one place that logs it.
        _onInput?.Invoke(input);
        return Task.CompletedTask;
    }

    /// <summary>The ARGB/revision/scale this channel was most recently handed by
    /// <see cref="PushThemeAsync"/>, or null before the first push. Stacks-switchover Task 4: a
    /// conformance assertion that this leg "received" a pushed scale needs something OBSERVABLE to
    /// read back — before this, <see cref="PushThemeAsync"/> was <c>=&gt; Task.CompletedTask</c>,
    /// which made "did the local leg receive the scale" untestable on this leg specifically (any
    /// implementation, correct or not, passes a check that only asks "did it throw"). Exposed as a
    /// plain property rather than three separate ones so a test reads one coherent snapshot instead
    /// of three fields that could, in principle, belong to two different pushes.</summary>
    public (IReadOnlyDictionary<string, string> Argb, int Revision, double Scale)? LastPushed
        { get; private set; }

    // Fix round 1, Finding 6 corrects the reasoning this comment used to give. DynamicResource
    // does NOT cover a surface: spec §3.3's mandatory rule is that theme tokens are PUSHED to the
    // component, with a repaint signal on switch, precisely because a surface paints its own BGRA
    // into shared memory — it gets no automatic recolouring the way an ordinary Bevel control
    // bound to a DynamicResource does. That rule is the reason PushThemeAsync exists at all.
    // Recording the push (rather than discarding it, as this method used to) is the narrowly
    // correct behaviour even with no built-in SURFACE yet (every built-in so far renders ordinary
    // primitives — label/glyph/badge — which DO recolour for free via DynamicResource, same as any
    // other Bevel control): the day a built-in surface is written, it reads <see cref="LastPushed"/>
    // for exactly the accessor this comment used to say would be needed, and the conformance suite
    // already depends on this leg exposing it today.
    public Task PushThemeAsync(
        IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
    {
        LastPushed = (argb, revision, scale);
        return Task.CompletedTask;
    }

    /// <summary>The most recent <see cref="SurfaceAssignment"/> this channel was handed, or null
    /// before the first <see cref="AssignSurfaceAsync"/>. The SAME pattern <see cref="LastPushed"/>
    /// and <see cref="LastInput"/> established, for the same reason: without something observable
    /// here, "the local leg received the slot it must name in every frame" is not a checkable claim
    /// on this leg, and §7 requires the conformance suite to assert it identically on both.</summary>
    public SurfaceAssignment? LastAssigned { get; private set; }

    /// <summary>
    /// Records the assignment. A built-in that WRAPS this channel (<c>StackComponent</c>) implements
    /// the interface method itself and forwards here first, so the capture still happens even though
    /// the acting on it is the component's — the same shape <see cref="PushThemeAsync"/> already has.
    /// </summary>
    public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct)
    {
        LastAssigned = assignment;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
