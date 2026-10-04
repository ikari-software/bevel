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

    public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;

    // Fix round 1, Finding 6 corrects the reasoning this comment used to give. DynamicResource
    // does NOT cover a surface: spec §3.3's mandatory rule is that theme tokens are PUSHED to the
    // component, with a repaint signal on switch, precisely because a surface paints its own BGRA
    // into shared memory — it gets no automatic recolouring the way an ordinary Bevel control
    // bound to a DynamicResource does. That rule is the reason PushThemeAsync exists at all.
    // This is a no-op today for a narrower, correct reason: no built-in SURFACE exists yet (every
    // built-in so far renders ordinary primitives — label/glyph/badge — which DO recolour for
    // free via DynamicResource, same as any other Bevel control). The day a built-in surface is
    // written, it will need an ACTUAL push path — this method doing something, or a direct
    // accessor it reads from — not a free ride off this comment's old claim.
    public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, CancellationToken ct)
        => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
