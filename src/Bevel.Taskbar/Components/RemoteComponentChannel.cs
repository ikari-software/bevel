using Bevel.Components.V1;
using Bevel.Core.Components;
using Bevel.ComponentBus;
using Google.Protobuf;

namespace Bevel.Taskbar.Components;

/// <summary>
/// The bar-side handle for one component running in another process. Same <see
/// cref="IComponentChannel"/> contract as a built-in, so the conformance suite asserts identical
/// behaviour across both paths — which is the whole argument for the contract being public.
///
/// A peer that authenticates but never publishes is a HANG, not a crash, so nothing else would
/// notice: connecting past the timeout yields an inert state rather than waiting forever.
/// </summary>
public sealed class RemoteComponentChannel : IComponentChannel
{
    private readonly ComponentBusServer _bus;
    private readonly string _peerIdentity;
    private readonly int _connectTimeoutMs;
    private readonly object _gate = new();
    private string? _instanceId;
    private ComponentState? _last;

    public RemoteComponentChannel(ComponentBusServer bus, string peerIdentity, int connectTimeoutMs = 5000)
    {
        _bus = bus;
        _peerIdentity = peerIdentity;
        _connectTimeoutMs = connectTimeoutMs;
        _bus.MessageReceived += OnBusMessage;
    }

    public event Action<ComponentState>? StateChanged;

    /// <summary>Fires on the bus poller thread — see the interface doc. Raised from <see
    /// cref="OnBusMessage"/>'s FrameReady case, after the SAME per-instance binding re-check <see
    /// cref="StateChanged"/>'s case already applies.</summary>
    public event Action<SurfaceFrame>? FrameReady;

    public async Task<ComponentState> ConnectAsync(ComponentInstance instance, CancellationToken ct)
    {
        lock (_gate) _instanceId = instance.InstanceId;

        var first = new TaskCompletionSource<ComponentState>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Capture(ComponentState s)
        {
            if (s.InstanceId == instance.InstanceId) first.TrySetResult(s);
        }

        StateChanged += Capture;

        // A component may publish before the bar finishes connecting — the bus pump runs on its own
        // thread — so an already-received state must satisfy this connect rather than being missed.
        lock (_gate)
            if (_last is { } cached && cached.InstanceId == instance.InstanceId)
                first.TrySetResult(cached);
        try
        {
            using var timeout = new CancellationTokenSource(_connectTimeoutMs);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var delay = Task.Delay(Timeout.Infinite, linked.Token);

            var done = await Task.WhenAny(first.Task, delay).ConfigureAwait(false);
            if (done == first.Task) return await first.Task.ConfigureAwait(false);

            // The delay ended either because the connect timeout elapsed or because the CALLER's own
            // token was cancelled (bar teardown, window closing mid-connect). Those are different
            // outcomes and must not be conflated: a deliberate cancel has to propagate as
            // OperationCanceledException, not come back indistinguishable from "this component is
            // unresponsive" — otherwise the health budget would quarantine a component that was
            // perfectly fine, because the bar gave up on it rather than the reverse.
            ct.ThrowIfCancellationRequested();

            // Timed out (not cancelled): inert, so the slot shows a placeholder instead of freezing.
            return new ComponentState(instance.InstanceId, new Dictionary<string, string>(), Inert: true);
        }
        finally { StateChanged -= Capture; }
    }

    public Task SendAsync(ComponentInput input, CancellationToken ct)
    {
        var ev = new InputEvent
        {
            InstanceId = input.InstanceId, PrimitiveKey = input.PrimitiveKey, Kind = input.Kind,
        };
        // Task 5 (bevel-me9b): populated ONLY when the bar actually computed one — a surface
        // primitive's gesture. Every other primitive's ComponentInput.Position is null, and the
        // proto field (a message type) is left unset rather than defaulted to (0,0), which is what
        // lets a component tell "no position" from "the top-left pixel" on the wire.
        if (input.Position is { } p) ev.Position = new SurfacePosition { X = p.X, Y = p.Y };
        var env = new ComponentEnvelope { Input = ev };
        try
        {
            _bus.SendTo(_peerIdentity, env.ToByteArray());
        }
        catch (ObjectDisposedException)
        {
            // Whole-branch review Fix 8: SendTo enqueues onto the bus's NetMQQueue, which
            // ComponentBusServer.Dispose() disposes. This channel's own teardown order is not
            // guaranteed to run before every caller's — a settings re-apply or a bar shutdown can
            // race this against the bus's own Dispose — and a send into a torn-down bus must cost
            // this one input event, not throw out of a component's input path.
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Pushes the active theme, and the bar's current composite <paramref name="scale"/> (spec
    /// §3.3 rule 3, stacks-switchover Task 4), down to the component as a <c>ThemePush</c> envelope.
    /// Bar→component only (see the interface doc and <c>ComponentBusServer</c>'s own doc on
    /// <c>ThemePush</c>) — the bus's <c>SendTo</c> is the SAME outbound queue <see cref="SendAsync"/>
    /// already uses, so the identical "bus torn down mid-send costs this one push, not an exception"
    /// handling applies.
    /// </summary>
    public Task PushThemeAsync(
        IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
    {
        var env = new ComponentEnvelope { Theme = new ThemePush { Revision = (uint)revision, Scale = scale } };
        foreach (var (key, value) in argb) env.Theme.Argb[key] = value;
        try
        {
            _bus.SendTo(_peerIdentity, env.ToByteArray());
        }
        catch (ObjectDisposedException)
        {
            // Same race as SendAsync above: SendTo enqueues onto the bus's NetMQQueue, which
            // ComponentBusServer.Dispose() disposes, and that teardown is not guaranteed to run
            // after this channel's own.
        }
        return Task.CompletedTask;
    }

    // internal (not private): Bevel.Taskbar.csproj already declares
    // <InternalsVisibleTo Include="Bevel.Taskbar.Tests" /> for WorkAreaMitigator. The bus itself
    // binds an authenticated identity to its claimed instance, so a wrong-instance envelope never
    // reaches this handler over the wire — this seam lets a test drive the handler directly and
    // isolate THIS guard from that bus-level one.
    internal void OnBusMessage(string identity, ComponentEnvelope env)
    {
        if (identity != _peerIdentity) return;

        switch (env.PayloadCase)
        {
            case ComponentEnvelope.PayloadOneofCase.State:
                HandleState(env.State);
                break;

            case ComponentEnvelope.PayloadOneofCase.FrameReady:
                HandleFrameReady(env.FrameReady);
                break;

            case ComponentEnvelope.PayloadOneofCase.Heartbeat:
                HandleHeartbeat(env.Heartbeat);
                break;

            case ComponentEnvelope.PayloadOneofCase.Theme:
                // ThemePush is bar→component ONLY (see PushThemeAsync above and the .proto comment).
                // ComponentBusServer already drops an inbound Theme before MessageReceived ever
                // fires (OnReceiveReady), so this arm is unreachable over the real wire — it is kept
                // explicit, rather than falling into `default`, so an inbound Theme is refused HERE
                // too, for the identical reason, instead of silently relying on the bus never being
                // wrong about it.
                break;

            default:
                // Hello is intercepted by the bus before MessageReceived ever fires (repeat or
                // initial); anything else is a payload this channel does not understand yet.
                break;
        }
    }

    /// <summary>A peer may only speak for the instance this channel was created for. Before
    /// ConnectAsync has run there is no instance yet, so cache it and let the connect validate.</summary>
    private void HandleState(StatePublish statePublish)
    {
        var state = new ComponentState(
            statePublish.InstanceId,
            new Dictionary<string, string>(statePublish.Values),
            statePublish.Inert,
            // proto3 `optional` gives these HasX presence: a peer that never sets the field maps to
            // null (not published), not empty string — which is what lets ComponentSlot.Live and the
            // bar's live-update path fall back to the manifest DisplayName (Review Focus 4).
            statePublish.HasAccessibleName ? statePublish.AccessibleName : null,
            statePublish.HasTooltip ? statePublish.Tooltip : null);

        lock (_gate)
        {
            if (_instanceId is not null && state.InstanceId != _instanceId) return;
            _last = state;
        }

        StateChanged?.Invoke(state);
    }

    /// <summary>
    /// Re-checks the SAME per-instance binding <see cref="HandleState"/> does — the bus already
    /// validated it once (<c>ComponentBusServer.InstanceOf</c> covers FrameReady), but the two run
    /// in different processes in some configurations, so the channel re-validates on purpose (see
    /// the security context this task was written against). <see cref="FrameReady"/> carries no
    /// pixels, only the slot/frame-number pair <see cref="SurfaceHost.TryAcceptFrame"/> validates —
    /// pixels never traverse the bus.
    /// </summary>
    private void HandleFrameReady(Bevel.Components.V1.FrameReady fr)
    {
        lock (_gate)
            if (_instanceId is not null && fr.InstanceId != _instanceId) return;

        FrameReady?.Invoke(new SurfaceFrame(fr.InstanceId, fr.PrimitiveKey, fr.Slot, fr.Frame, fr.Width, fr.Height));
    }

    /// <summary>
    /// Re-checks the same binding as <see cref="HandleFrameReady"/>. Recording this against
    /// <c>ComponentHealth</c>'s watchdog budget is separate wiring (bevel-g7wa's notes track it) —
    /// this channel only re-validates who may speak for the instance today, which is the seam that
    /// watchdog wiring will hang off later without having to touch this method's shape again.
    /// </summary>
    private void HandleHeartbeat(Heartbeat heartbeat)
    {
        lock (_gate)
            if (_instanceId is not null && heartbeat.InstanceId != _instanceId) return;
    }

    public ValueTask DisposeAsync()
    {
        _bus.MessageReceived -= OnBusMessage;
        // Revoke the peer's authentication. A Dealer picks its own identity, so leaving it
        // authenticated after the component exits would let any later local process reuse that
        // identity and skip the handshake entirely — on loopback TCP that is the whole threat model.
        _bus.Revoke(_peerIdentity);
        return ValueTask.CompletedTask;
    }
}
