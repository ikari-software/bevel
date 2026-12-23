using System.Text;
using Bevel.ComponentBus;
using Bevel.Components.V1;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Google.Protobuf;
using NetMQ;
using NetMQ.Sockets;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// bevel-aqr7 Task 11: the bar-side handle for a component running in another process. The bar hosts
/// the bus (RouterSocket) and the component connects to it (DealerSocket), so this drives a real
/// socket — no in-process double.
/// </summary>
[Collection("NetMQ")]
public class RemoteComponentChannelTests
{
    private static readonly byte[] Nonce = Encoding.UTF8.GetBytes("remote-nonce-01234567");
    private const string Cap = "components";

    private static string IdOf(string instance) =>
        ComponentBusServer.PeerIdentity(ComponentBusServer.InstanceKey(Nonce, instance));

    // A settings change replaces the channel while the component keeps running and says nothing new.
    [Fact]
    public async Task A_new_channel_for_a_running_component_connects_at_once_and_still_hears_it()
    {
        using var bus = new ComponentBusServer(Nonce, Cap);
        var port = bus.BindLoopback();
        var inst = new ComponentInstance("inst-1", TaskbarComponentTypes.Stack, new Dictionary<string, string>(), true);
        using var peer = new FakePeer(port, IdOf("inst-1"), inst.InstanceId);
        Assert.True(bus.WaitForPeer(IdOf("inst-1"), TimeSpan.FromSeconds(5)));
        await using (var first = new RemoteComponentChannel(bus, IdOf("inst-1")))
        {
            peer.PublishFolder(inst.InstanceId, "/Downloads");
            Assert.False((await first.ConnectAsync(inst, CancellationToken.None)).Inert);
        }

        await using var second = new RemoteComponentChannel(bus, IdOf("inst-1"));
        var state = await second.ConnectAsync(inst, CancellationToken.None);
        Assert.False(state.Inert);
        Assert.Equal("/Downloads", state.Values["folder"]);

        var next = new TaskCompletionSource<ComponentState>();
        second.StateChanged += s => next.TrySetResult(s);
        peer.PublishFolder(inst.InstanceId, "/Desktop");
        Assert.Equal("/Desktop", (await next.Task.WaitAsync(TimeSpan.FromSeconds(5))).Values["folder"]);
    }

    /// <summary>A stand-in for the component PROCESS: connects, says Hello, then answers with state.</summary>
    private sealed class FakePeer : IDisposable
    {
        private readonly DealerSocket _sock = new();
        public FakePeer(int port, string identity, string instanceId)
        {
            _sock.Options.Identity = Encoding.UTF8.GetBytes(identity);
            _sock.Connect($"tcp://127.0.0.1:{port}");
            _sock.SendFrame(ComponentBusServer.BuildHello(instanceId, ComponentBusServer.InstanceKey(Nonce, instanceId), Cap, 1));
        }
        public void PublishFolder(string instanceId, string folder)
        {
            var env = new ComponentEnvelope { State = new StatePublish { InstanceId = instanceId, Inert = false } };
            env.State.Values.Add("folder", folder);
            _sock.SendFrame(env.ToByteArray());
        }

        /// <summary>Publishes a FrameReady envelope, as the real component process would after
        /// writing BGRA into the shared pool. No pixels here — only the notification.</summary>
        public void PublishFrame(string instanceId, string primitiveKey, uint slot, ulong frame, uint width, uint height)
        {
            var env = new ComponentEnvelope
            {
                FrameReady = new FrameReady
                {
                    InstanceId = instanceId, PrimitiveKey = primitiveKey, Slot = slot, Frame = frame,
                    Width = width, Height = height,
                },
            };
            _sock.SendFrame(env.ToByteArray());
        }

        /// <summary>Reads one envelope the BAR sent DOWN to this peer (e.g. a ThemePush), or null.</summary>
        public ComponentEnvelope? TryReceive(TimeSpan timeout)
        {
            if (!_sock.TryReceiveFrameBytes(timeout, out var payload)) return null;
            try { return ComponentEnvelope.Parser.ParseFrom(payload); }
            catch (InvalidProtocolBufferException) { return null; }
        }

        public void Dispose() => _sock.Dispose();
    }

    [Fact]
    public async Task Connect_surfaces_the_state_the_remote_peer_publishes()
    {
        using var bus = new ComponentBusServer(Nonce, Cap);
        var port = bus.BindLoopback();
        var inst = new ComponentInstance("inst-1", TaskbarComponentTypes.Stack,
            new Dictionary<string, string> { ["folder"] = "/Downloads" }, true);

        using var peer = new FakePeer(port, IdOf("inst-1"), inst.InstanceId);
        Assert.True(bus.WaitForPeer(IdOf("inst-1"), TimeSpan.FromSeconds(5)));

        await using var channel = new RemoteComponentChannel(bus, IdOf("inst-1"));
        var connect = channel.ConnectAsync(inst, CancellationToken.None);
        peer.PublishFolder(inst.InstanceId, "/Downloads");

        var state = await connect.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(inst.InstanceId, state.InstanceId);
        Assert.Equal("/Downloads", state.Values["folder"]);
        Assert.False(state.Inert);
    }

    [Fact]
    public async Task A_peer_that_never_answers_yields_an_inert_state_rather_than_hanging_forever()
    {
        using var bus = new ComponentBusServer(Nonce, Cap);
        var port = bus.BindLoopback();
        var inst = new ComponentInstance("inst-2", TaskbarComponentTypes.Stack,
            new Dictionary<string, string>(), true);

        using var peer = new FakePeer(port, IdOf("inst-2"), inst.InstanceId);   // says Hello, never publishes
        Assert.True(bus.WaitForPeer(IdOf("inst-2"), TimeSpan.FromSeconds(5)));

        await using var channel = new RemoteComponentChannel(bus, IdOf("inst-2"), connectTimeoutMs: 500);
        var state = await channel.ConnectAsync(inst, CancellationToken.None);
        Assert.True(state.Inert);   // a hang is a failure: the slot goes inert, it does not freeze
    }

    [Fact]
    public async Task State_published_for_a_different_instance_is_ignored()
    {
        using var bus = new ComponentBusServer(Nonce, Cap);
        var port = bus.BindLoopback();
        var mine = new ComponentInstance("inst-mine", TaskbarComponentTypes.Stack,
            new Dictionary<string, string>(), true);

        using var peer = new FakePeer(port, IdOf("inst-mine"), mine.InstanceId);
        Assert.True(bus.WaitForPeer(IdOf("inst-mine"), TimeSpan.FromSeconds(5)));

        await using var channel = new RemoteComponentChannel(bus, IdOf("inst-mine"), connectTimeoutMs: 600);
        var connect = channel.ConnectAsync(mine, CancellationToken.None);
        peer.PublishFolder("someone-else", "/Elsewhere");

        var state = await connect.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(state.Inert);                       // our instance never got state
        Assert.DoesNotContain("folder", state.Values);  // and did not absorb another instance's
    }

    /// <summary>
    /// Review fix round 1, Finding 1: a caller that cancels deliberately (bar teardown, a window
    /// closing mid-connect) must see that cancellation, not an inert state indistinguishable from
    /// "this component is unresponsive" — otherwise the health budget would quarantine a component
    /// that was perfectly healthy, because the bar gave up on it rather than the reverse.
    /// </summary>
    [Fact]
    public async Task Caller_cancellation_propagates_instead_of_reporting_inert()
    {
        using var bus = new ComponentBusServer(Nonce, Cap);
        var port = bus.BindLoopback();
        var inst = new ComponentInstance("inst-4", TaskbarComponentTypes.Stack,
            new Dictionary<string, string>(), true);

        using var peer = new FakePeer(port, IdOf("inst-4"), inst.InstanceId);   // says Hello, never publishes
        Assert.True(bus.WaitForPeer(IdOf("inst-4"), TimeSpan.FromSeconds(5)));

        // A long connect timeout, so only the caller's own cancellation can end the wait — a passing
        // test here must be because of the cancel, not a race against the timeout.
        await using var channel = new RemoteComponentChannel(bus, IdOf("inst-4"), connectTimeoutMs: 10_000);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => channel.ConnectAsync(inst, cts.Token)).WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Review fix round 1, Item 3: the wire path can never exercise this — <c>ComponentBusServer</c>
    /// binds an authenticated identity to the instance it claimed in its Hello, so a wrong-instance
    /// envelope is dropped by the BUS before <c>MessageReceived</c> fires (see
    /// <see cref="State_published_for_a_different_instance_is_ignored"/>, which proves that bus-level
    /// behaviour but never reaches this channel's own guard). Driving <c>OnBusMessage</c> directly —
    /// via the same <c>InternalsVisibleTo</c> seam this test assembly already uses for
    /// WorkAreaMitigator — isolates the channel's guard from the bus's.
    /// </summary>
    [Fact]
    public async Task OnBusMessage_ignores_state_for_a_different_instance_even_bypassing_the_bus()
    {
        using var bus = new ComponentBusServer(Nonce, Cap);
        bus.BindLoopback();
        var mine = new ComponentInstance("inst-direct", TaskbarComponentTypes.Stack,
            new Dictionary<string, string>(), true);

        await using var channel = new RemoteComponentChannel(bus, "peer-direct", connectTimeoutMs: 600);
        var connect = channel.ConnectAsync(mine, CancellationToken.None);

        var wrongInstance = new ComponentEnvelope { State = new StatePublish { InstanceId = "someone-else" } };
        wrongInstance.State.Values.Add("folder", "/Elsewhere");
        channel.OnBusMessage("peer-direct", wrongInstance);

        var state = await connect.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(state.Inert);
        Assert.DoesNotContain("folder", state.Values);
    }

    /// <summary>
    /// Task 3 (bevel-g7wa): the wire path, end to end — a real peer publishes a FrameReady envelope
    /// over a real socket, and it surfaces through <see cref="RemoteComponentChannel.FrameReady"/>
    /// with every field intact. Pixels never travel here, only this notification.
    /// </summary>
    [Fact]
    public async Task A_real_peer_publishing_a_frame_surfaces_through_FrameReady()
    {
        using var bus = new ComponentBusServer(Nonce, Cap);
        var port = bus.BindLoopback();
        var inst = new ComponentInstance("inst-5", TaskbarComponentTypes.Stack,
            new Dictionary<string, string>(), true);

        using var peer = new FakePeer(port, IdOf("inst-5"), inst.InstanceId);
        Assert.True(bus.WaitForPeer(IdOf("inst-5"), TimeSpan.FromSeconds(5)));

        await using var channel = new RemoteComponentChannel(bus, IdOf("inst-5"));
        var connect = channel.ConnectAsync(inst, CancellationToken.None);
        peer.PublishFolder(inst.InstanceId, "/Downloads");
        await connect.WaitAsync(TimeSpan.FromSeconds(5));

        var tcs = new TaskCompletionSource<SurfaceFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.FrameReady += f => tcs.TrySetResult(f);

        peer.PublishFrame(inst.InstanceId, "previews", slot: 3, frame: 7, width: 320, height: 98);

        var frame = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(inst.InstanceId, frame.InstanceId);
        Assert.Equal("previews", frame.PrimitiveKey);
        Assert.Equal(3u, frame.Slot);
        Assert.Equal(7ul, frame.Frame);
        Assert.Equal(320u, frame.Width);
        Assert.Equal(98u, frame.Height);
    }

    /// <summary>
    /// The FrameReady counterpart of <see
    /// cref="OnBusMessage_ignores_state_for_a_different_instance_even_bypassing_the_bus"/>: the wire
    /// path can never exercise this (the bus binds identity to the claimed instance first), so this
    /// isolates the channel's OWN re-check by driving <c>OnBusMessage</c> directly.
    /// </summary>
    [Fact]
    public async Task OnBusMessage_ignores_a_frame_for_a_different_instance_even_bypassing_the_bus()
    {
        using var bus = new ComponentBusServer(Nonce, Cap);
        bus.BindLoopback();
        var mine = new ComponentInstance("inst-direct-2", TaskbarComponentTypes.Stack,
            new Dictionary<string, string>(), true);

        await using var channel = new RemoteComponentChannel(bus, "peer-direct-2", connectTimeoutMs: 600);
        var connect = channel.ConnectAsync(mine, CancellationToken.None);

        var received = new List<SurfaceFrame>();
        channel.FrameReady += received.Add;

        var wrongInstance = new ComponentEnvelope
        {
            FrameReady = new FrameReady
            {
                InstanceId = "someone-else", PrimitiveKey = "previews", Slot = 1, Frame = 1, Width = 10, Height = 10,
            },
        };
        channel.OnBusMessage("peer-direct-2", wrongInstance);

        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.Empty(received);

        await connect.WaitAsync(TimeSpan.FromSeconds(5));   // let the never-answered connect resolve (inert)
    }

    /// <summary>
    /// The <c>ComponentRequest</c> counterpart of the two guards above (stacks-switchover Task 6b),
    /// and it exists because MEASURED: with the channel's own binding re-check deleted, the
    /// conformance suite's wrong-instance request theory still PASSED on the remote leg — the bus
    /// drops the forged request before <c>OnBusMessage</c> is ever reached, exactly as its own
    /// comment says it does for State and FrameReady. So the channel's re-check needs this
    /// bus-bypassing test to be covered at all. Discrimination in one test: the forged request is
    /// refused, the channel's OWN identical request still arrives.
    /// </summary>
    [Fact]
    public async Task OnBusMessage_ignores_a_request_for_a_different_instance_even_bypassing_the_bus()
    {
        using var bus = new ComponentBusServer(Nonce, Cap);
        bus.BindLoopback();
        var mine = new ComponentInstance("inst-direct-3", TaskbarComponentTypes.Stack,
            new Dictionary<string, string>(), true);

        await using var channel = new RemoteComponentChannel(bus, "peer-direct-3", connectTimeoutMs: 600);
        var connect = channel.ConnectAsync(mine, CancellationToken.None);

        var received = new List<Bevel.Taskbar.Components.ComponentRequest>();
        channel.RequestReceived += received.Add;

        channel.OnBusMessage("peer-direct-3", Dismiss("someone-else"));
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.Empty(received);

        channel.OnBusMessage("peer-direct-3", Dismiss(mine.InstanceId));
        Assert.Equal(mine.InstanceId, Assert.Single(received).InstanceId);

        await connect.WaitAsync(TimeSpan.FromSeconds(5));   // let the never-answered connect resolve (inert)

        static ComponentEnvelope Dismiss(string instanceId) => new()
        {
            Request = new Bevel.Components.V1.ComponentRequest
            {
                InstanceId = instanceId, PrimitiveKey = "grid", DismissFlyout = new DismissFlyout(),
            },
        };
    }

    /// <summary>
    /// Stacks-switchover Task 6b: an inbound <c>SurfaceAssignment</c> is bar→component only, so one
    /// travelling upward must be ROUTED NOWHERE — not to <c>FrameReady</c>, not to
    /// <c>RequestReceived</c>. A component that could assign itself a slot would defeat
    /// <c>SurfaceOwnership</c>, the only thing stopping one component writing into another's pixels.
    /// Unreachable over the real wire (the bus drops it by PayloadCase — <c>ComponentBusAuthTests</c>
    /// covers that half), which is why this drives the handler directly.
    ///
    /// <para><b>Renamed for what it actually covers (fix round 1, finding 4).</b> It was called
    /// "…ignores an inbound surface assignment even bypassing the bus", which reads as covering the
    /// explicit <c>case …Surface:</c> arm in <c>OnBusMessage</c>. It does not, and no test can:
    /// MEASURED — deleting that entire arm (all 10 lines) leaves this file 10/10 GREEN, because an
    /// unhandled payload falls into <c>default:</c>, which is equally inert. The arm is therefore
    /// DOCUMENTATION — it states the direction rule at the site instead of leaving a reader to infer
    /// it from an absence — and not behaviour. What this test DOES catch is the plausible mistake,
    /// which is routing the payload somewhere: wiring the Surface case into <c>HandleRequest</c>
    /// makes it fail (measured, mutation G of the previous round). Named for that.</para>
    /// </summary>
    [Fact]
    public async Task OnBusMessage_routes_an_inbound_surface_assignment_to_no_handler()
    {
        using var bus = new ComponentBusServer(Nonce, Cap);
        bus.BindLoopback();
        var mine = new ComponentInstance("inst-direct-4", TaskbarComponentTypes.Stack,
            new Dictionary<string, string>(), true);

        await using var channel = new RemoteComponentChannel(bus, "peer-direct-4", connectTimeoutMs: 600);
        var connect = channel.ConnectAsync(mine, CancellationToken.None);

        var frames = new List<SurfaceFrame>();
        var requests = new List<Bevel.Taskbar.Components.ComponentRequest>();
        channel.FrameReady += frames.Add;
        channel.RequestReceived += requests.Add;

        // Its OWN instance id, so this is a DIRECTION refusal and not the binding check firing.
        channel.OnBusMessage("peer-direct-4", new ComponentEnvelope
        {
            Surface = new Bevel.Components.V1.SurfaceAssignment
            {
                InstanceId = mine.InstanceId, PrimitiveKey = "previews", Slot = 9,
                RegionPath = "/tmp/anything.sfb", MaxBgraBytes = 1024,
                DeviceWidth = 16, DeviceHeight = 16,
            },
        });
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.Empty(frames);
        Assert.Empty(requests);

        // Discrimination: the peer's legitimate upward traffic on the same channel still arrives.
        channel.OnBusMessage("peer-direct-4", new ComponentEnvelope
        {
            Request = new Bevel.Components.V1.ComponentRequest
            {
                InstanceId = mine.InstanceId, PrimitiveKey = "grid", DismissFlyout = new DismissFlyout(),
            },
        });
        Assert.Single(requests);

        await connect.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Task 3 (bevel-g7wa): the outbound half of the theme seam — <see
    /// cref="RemoteComponentChannel.PushThemeAsync"/> must actually reach the peer as a ThemePush
    /// envelope, with the tokens, revision AND SCALE (stacks-switchover Task 4) intact, not merely
    /// complete without throwing.
    /// </summary>
    [Fact]
    public async Task PushThemeAsync_sends_a_ThemePush_envelope_the_peer_can_read()
    {
        using var bus = new ComponentBusServer(Nonce, Cap);
        var port = bus.BindLoopback();
        var inst = new ComponentInstance("inst-6", TaskbarComponentTypes.Stack,
            new Dictionary<string, string>(), true);

        using var peer = new FakePeer(port, IdOf("inst-6"), inst.InstanceId);
        Assert.True(bus.WaitForPeer(IdOf("inst-6"), TimeSpan.FromSeconds(5)));

        await using var channel = new RemoteComponentChannel(bus, IdOf("inst-6"));

        var argb = new Dictionary<string, string> { ["Bevel.Brush.TaskbarBackground"] = "#FFD4D0C8" };
        await channel.PushThemeAsync(argb, revision: 9, scale: 2.0, CancellationToken.None);

        var env = peer.TryReceive(TimeSpan.FromSeconds(5));
        Assert.NotNull(env);
        Assert.Equal(ComponentEnvelope.PayloadOneofCase.Theme, env!.PayloadCase);
        Assert.Equal("#FFD4D0C8", env.Theme.Argb["Bevel.Brush.TaskbarBackground"]);
        Assert.Equal(9u, env.Theme.Revision);
        // Stacks-switchover Task 4: the scale travels in the SAME envelope, intact, over the wire.
        Assert.Equal(2.0, env.Theme.Scale);
    }
}
