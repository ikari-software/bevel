using Bevel.ComponentBus;
using Bevel.Components.V1;
using Bevel.Core.Components;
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

    /// <summary>Fires on the bus poller thread — see the interface doc. Raised from <see
    /// cref="OnBusMessage"/>'s Request case, after the SAME per-instance binding re-check every
    /// other inbound payload gets.</summary>
    public event Action<ComponentRequest>? RequestReceived;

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
        // thread — or long before, when this channel replaces another after a settings change. Either
        // way an already-received state must satisfy this connect rather than being missed.
        lock (_gate)
            if ((_last ??= _bus.LastState(_peerIdentity) is { } sent ? StateOf(sent) : null) is { } cached && cached.InstanceId == instance.InstanceId)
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

    /// <summary>
    /// Sends the bar's <see cref="SurfaceAssignment"/> for one of this component's surfaces down to
    /// the peer (stacks-switchover Task 6b). Bar→component only — the bus drops an inbound one by
    /// PayloadCase, exactly as it does <c>ThemePush</c> — and over the SAME outbound queue
    /// <see cref="SendAsync"/> and <see cref="PushThemeAsync"/> use, so the identical "bus torn down
    /// mid-send costs this one message, not an exception" handling applies.
    /// </summary>
    public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var env = new ComponentEnvelope
        {
            Surface = new Bevel.Components.V1.SurfaceAssignment
            {
                InstanceId = assignment.InstanceId,
                PrimitiveKey = assignment.PrimitiveKey,
                Slot = assignment.Slot,
                RegionPath = assignment.RegionPath ?? "",
                MaxBgraBytes = assignment.MaxBgraBytes,
                DeviceWidth = assignment.DeviceWidth,
                DeviceHeight = assignment.DeviceHeight,
                // Fix round 1, finding 1: dropping this on the wire would silently restore the
                // permanent stall for REMOTE components only — a third-party component would have
                // every assignment arrive as revision 0, so after the first one every later push
                // would look stale and be rejected. Caught by the conformance theory's own
                // Revision assertion the moment it was added, which is the whole reason that
                // assertion is there.
                Revision = assignment.Revision,
            },
        };
        try
        {
            _bus.SendTo(_peerIdentity, env.ToByteArray());
        }
        catch (ObjectDisposedException)
        {
            // Same race as SendAsync/PushThemeAsync: SendTo enqueues onto the bus's NetMQQueue,
            // which ComponentBusServer.Dispose() disposes, and that teardown is not guaranteed to
            // run after this channel's own. A lost assignment costs this one message; the bar
            // re-sends on the next change, and a component with no assignment simply does not
            // publish (see SurfaceAssignment's own doc) rather than publishing something wrong.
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

            case ComponentEnvelope.PayloadOneofCase.Request:
                HandleRequest(env.Request);
                break;

            case ComponentEnvelope.PayloadOneofCase.Surface:
                // SurfaceAssignment is bar→component ONLY (see AssignSurfaceAsync above and the
                // .proto). ComponentBusServer already drops an inbound one before MessageReceived
                // fires, so this arm is unreachable over the real wire — kept explicit, rather than
                // falling into `default`, for the identical reason the Theme arm below is: a reader
                // sees the direction rule stated at the site instead of having to infer it from an
                // absence. A component that could assign its own slot would defeat SurfaceOwnership
                // entirely.
                //
                // THIS ARM IS DOCUMENTATION, NOT BEHAVIOUR, and that is measured rather than
                // assumed (fix round 1, finding 4): deleting it outright leaves
                // RemoteComponentChannelTests 10/10 green, because `default:` is equally inert. No
                // test can distinguish the two, so do not add one that claims to —
                // OnBusMessage_routes_an_inbound_surface_assignment_to_no_handler is named for what
                // it does cover (the payload reaching a handler, which is the plausible mistake).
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
        var state = StateOf(statePublish);

        lock (_gate)
        {
            if (_instanceId is not null && state.InstanceId != _instanceId) return;
            _last = state;
        }

        StateChanged?.Invoke(state);
    }

    private static ComponentState StateOf(StatePublish statePublish) => new(
        statePublish.InstanceId,
        new Dictionary<string, string>(statePublish.Values),
        statePublish.Inert,
        // proto3 `optional` gives these HasX presence: a peer that never sets the field maps to
        // null (not published), not empty string — which is what lets ComponentSlot.Live and the
        // bar's live-update path fall back to the manifest DisplayName (Review Focus 4).
        statePublish.HasAccessibleName ? statePublish.AccessibleName : null,
        statePublish.HasTooltip ? statePublish.Tooltip : null);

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
    /// Re-checks the SAME per-instance binding every other inbound payload gets, then maps the wire
    /// message onto the closed <see cref="ComponentRequest"/> hierarchy (stacks-switchover Task 6b).
    /// The binding re-check is what stops a peer dismissing ANOTHER instance's flyout or resizing
    /// another instance's surface even if the bus's own check were ever bypassed — and the local leg
    /// applies the identical one (<c>LocalComponentChannel.Request</c>), so neither leg is
    /// privileged.
    ///
    /// <para>An UNRECOGNISED request kind — a newer contract version's addition, or a peer sending
    /// the envelope with no inner case set at all — is DROPPED, not forwarded: there is nothing the
    /// bar could honour, and the alternative (forwarding a request whose kind is unknown) is how a
    /// gate ends up defaulting to "allowed".</para>
    /// </summary>
    private void HandleRequest(Bevel.Components.V1.ComponentRequest request)
    {
        lock (_gate)
            if (_instanceId is not null && request.InstanceId != _instanceId) return;

        ComponentRequest? mapped = request.RequestCase switch
        {
            Bevel.Components.V1.ComponentRequest.RequestOneofCase.DismissFlyout =>
                new DismissFlyoutRequest(request.InstanceId, request.PrimitiveKey),
            Bevel.Components.V1.ComponentRequest.RequestOneofCase.IntrinsicSize =>
                new IntrinsicSizeRequest(
                    request.InstanceId, request.PrimitiveKey,
                    request.IntrinsicSize.Width, request.IntrinsicSize.Height),
            Bevel.Components.V1.ComponentRequest.RequestOneofCase.DragPayload
                when request.DragPayload.Position is { } at =>
                new DragPayloadRequest(
                    request.InstanceId, request.PrimitiveKey,
                    new SurfacePoint(at.X, at.Y), request.DragPayload.Paths.ToArray()),
            Bevel.Components.V1.ComponentRequest.RequestOneofCase.SurfaceTip =>
                new SurfaceTipRequest(request.InstanceId, request.PrimitiveKey, request.SurfaceTip.Text),
            _ => null,
        };
        if (mapped is null) return;

        RequestReceived?.Invoke(mapped);
    }

    /// <summary>
    /// Re-checks the same binding as <see cref="HandleFrameReady"/>. Recording this against
    /// <c>ComponentHealth</c>'s watchdog budget is separate wiring (bevel-g7wa's notes track it) —
    /// this channel only re-validates who may speak for the instance today, which is the seam that
    /// watchdog wiring will hang off later without having to touch this method's shape again.
    /// </summary>
    /// <remarks>Fix round 1, finding 5: this comment was orphaned above <see cref="HandleRequest"/>
    /// when that method was inserted, leaving <c>HandleRequest</c> carrying two
    /// <c>&lt;summary&gt;</c> blocks — the first of them about watchdogs — and this method with
    /// none. Restored to the method it describes, because a doc comment on the wrong member is read
    /// as intent and is therefore worse than no comment at all.</remarks>
    private void HandleHeartbeat(Heartbeat heartbeat)
    {
        lock (_gate)
            if (_instanceId is not null && heartbeat.InstanceId != _instanceId) return;
    }

    public ValueTask DisposeAsync()
    {
        // Not a Revoke: the component may still be running, and the next channel for it would then hear
        // nothing. Whoever ends the process revokes it (see ComponentBusServer.Revoke).
        _bus.MessageReceived -= OnBusMessage;
        return ValueTask.CompletedTask;
    }
}
