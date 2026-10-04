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

    // Deliberately a no-op, not a stub awaiting future wiring: a built-in runs in THIS process, so
    // there is no bus hop for a frame notification to travel over in the first place. A built-in
    // that ever wants a surface raises FrameReady itself (it can — the event is public), the same
    // way StateChanged above is raised directly rather than through any transport. No built-in does
    // today, so nothing here ever invokes it; CS0067 is suppressed for exactly that reason rather
    // than silenced by accident.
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

    // Also a deliberate no-op: a built-in shares the taskbar's own theme resources directly
    // (DynamicResource, same as every other Bevel control) and has no process boundary to push
    // tokens across. A built-in surface would read the live theme the same way the bar's own
    // controls do, not through this seam.
    public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, CancellationToken ct)
        => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
