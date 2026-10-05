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

    public LocalComponentChannel(Func<ComponentInstance, ComponentState> project) => _project = project;

    public event Action<ComponentState>? StateChanged;

    // Fix round 1, Finding 6 corrects what this comment used to claim. A built-in runs in THIS
    // process, so there is no bus hop for a frame notification to travel over — that much still
    // holds. But outside the declaring type, a `public event` supports only `+=`/`-=` in C#; it
    // cannot be invoked. So a built-in CANNOT "raise FrameReady itself" the way the old comment
    // said, and the comparison to StateChanged above is wrong too — StateChanged is raised from
    // INSIDE this class (ConnectAsync, above), not by the built-in's own code. Today this seam is
    // genuinely unreachable: no built-in surface exists, and if one is ever written, this class
    // needs an internal `RaiseFrame(SurfaceFrame)` method (or the event moved behind one) for it
    // to call — NOT "raise FrameReady itself". CS0067 is suppressed because nothing invokes it yet,
    // not because a caller outside this file could.
#pragma warning disable CS0067
    public event Action<SurfaceFrame>? FrameReady;
#pragma warning restore CS0067

    public Task<ComponentState> ConnectAsync(ComponentInstance instance, CancellationToken ct)
    {
        var state = _project(instance);
        StateChanged?.Invoke(state);
        return Task.FromResult(state);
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

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
