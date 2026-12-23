using System.Collections.Concurrent;
using System.Text;
using Bevel.Components.V1;
using Bevel.ShellCore.Ipc;
using Google.Protobuf;
using NetMQ;
using NetMQ.Sockets;
using Xunit;

namespace Bevel.ComponentBus.Tests;

/// <summary>
/// bevel-aqr7 Task 10: on Windows NetMQ has no ipc://, so the bus is loopback TCP and ANY local
/// process can connect. The HMAC is therefore the only barrier, not defence-in-depth — and because
/// a Dealer picks its own identity, authentication must also be revocable and bound to an instance.
/// </summary>
[Collection("NetMQ")]
public class ComponentBusAuthTests
{
    private static readonly byte[] Nonce = Encoding.UTF8.GetBytes("test-nonce-0123456789");
    private const string Cap = "components";
    private static byte[] Key(string instance) => ComponentBusServer.InstanceKey(Nonce, instance);
    private static readonly string Peer1 = ComponentBusServer.PeerIdentity(Key("inst-1"));
    private static readonly string Peer2 = ComponentBusServer.PeerIdentity(Key("inst-2"));

    private static DealerSocket Peer(int port, string identity)
    {
        var s = new DealerSocket();
        s.Options.Identity = Encoding.UTF8.GetBytes(identity);
        s.Connect($"tcp://127.0.0.1:{port}");
        return s;
    }

    [Fact]
    public void A_correct_handshake_authenticates_and_binds_the_instance()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));

        Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));
        Assert.True(server.TryGetInstance(Peer1, out var instance));
        Assert.Equal("inst-1", instance);
    }

    [Fact]
    public void A_wrong_hmac_is_rejected_and_discloses_nothing()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        var forged = new ComponentEnvelope
        {
            Hello = new Hello
            {
                InstanceId = "inst-1",
                Handshake = ByteString.CopyFrom(Encoding.UTF8.GetBytes($"{Cap}:deadbeef")),
                ContractVersion = 1,
            },
        }.ToByteArray();
        client.SendFrame(forged);

        Assert.False(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(1)));
        Assert.DoesNotContain(Peer1, server.AuthenticatedPeers);
        Assert.False(client.TryReceiveFrameBytes(TimeSpan.FromMilliseconds(300), out _));
    }

    [Fact]
    public void A_handshake_for_a_different_capability_is_rejected()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        // Correctly HMAC'd, but for a capability this bus does not serve.
        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), "some.other.capability", 1));

        Assert.False(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void A_non_hello_first_frame_is_rejected()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        client.SendFrame(ComponentBusServer.BuildState("inst-1"));

        Assert.False(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(1)));
    }

    // A Dealer chooses its own identity. If authentication is never revoked, then after the
    // legitimate component exits — and crashing is the EXPECTED path, since quarantine exists —
    // any local process may reconnect under the same identity and skip the handshake entirely.
    [Fact]
    public void Revoking_an_identity_forces_the_next_connection_to_handshake_again()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();

        using (var first = Peer(port, Peer1))
        {
            first.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
            Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));
        }

        server.Revoke(Peer1);
        Assert.DoesNotContain(Peer1, server.AuthenticatedPeers);
        Assert.False(server.TryGetInstance(Peer1, out _));

        // An impostor reusing the identity with no handshake stays unauthenticated.
        using var impostor = Peer(port, Peer1);
        impostor.SendFrame(ComponentBusServer.BuildState("inst-1"));
        Assert.False(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void A_zero_contract_version_is_rejected()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 0));

        Assert.False(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void A_malformed_frame_is_dropped_without_killing_the_bus()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var noise = Peer(port, "noise");
        noise.SendFrame(new byte[] { 0xff, 0xfe, 0xfd, 0xfc });

        // The bus must still accept a legitimate peer afterwards.
        using var good = Peer(port, Peer2);
        good.SendFrame(ComponentBusServer.BuildHello("inst-2", Key("inst-2"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer2, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void The_two_buses_use_different_nonces_so_a_component_nonce_does_not_open_the_internal_bus()
    {
        var internalNonce = Encoding.UTF8.GetBytes("internal-nonce-xxxxx");
        Assert.NotEqual(Handshake.ComputeHmac(Nonce, Cap), Handshake.ComputeHmac(internalNonce, Cap));
    }

    [Fact]
    public void The_endpoint_file_round_trips_port_and_nonce()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bevel-bus-{Guid.NewGuid():n}.json");
        try
        {
            File.WriteAllText(path, "left over from an earlier session");
            ComponentBusEndpointFile.Write(path, 54321, Key("inst-1"));
            var (port, key, identity) = ComponentBusEndpointFile.Read(path);
            Assert.Equal(54321, port);
            Assert.Equal(Key("inst-1"), key);
            Assert.Equal(Peer1, identity);
            Assert.Single(Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*"));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
        finally { File.Delete(path); }
    }

    // Component A holds its own key only. It must not get in as B, whichever half of the claim it forges.
    [Fact]
    public void A_component_cannot_authenticate_as_another_instance()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();

        using var wrongKey = Peer(port, Peer2);
        wrongKey.SendFrame(ComponentBusServer.BuildHello("inst-2", Key("inst-1"), Cap, 1));
        using var wrongIdentity = Peer(port, "anything-else");
        wrongIdentity.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
        Assert.False(server.WaitForPeer(Peer2, TimeSpan.FromMilliseconds(500)));
        Assert.Empty(server.AuthenticatedPeers);

        using var honest = Peer(port, Peer1);
        honest.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Nothing_is_sent_to_a_peer_that_is_not_authenticated()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);
        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));

        server.SendTo(Peer1, [1]);
        Assert.True(client.TryReceiveFrameBytes(TimeSpan.FromSeconds(5), out _));
        server.Revoke(Peer1);
        server.SendTo(Peer1, [2]);
        Assert.False(client.TryReceiveFrameBytes(TimeSpan.FromMilliseconds(500), out _));
    }

    [Fact]
    public void Oversized_messages_are_refused_before_and_after_the_handshake()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        var states = new ConcurrentBag<int>();
        server.MessageReceived += (_, env) => states.Add(env.State.Values.Count);

        // A valid Hello padded past the limit. Unknown fields are legal protobuf, so only its size is wrong.
        using var padded = Peer(port, Peer2);
        padded.SendFrame([.. ComponentBusServer.BuildHello("inst-2", Key("inst-2"), Cap, 1),
            .. State("inst-2", ComponentBusServer.MaxHelloBytes)]);
        Assert.False(server.WaitForPeer(Peer2, TimeSpan.FromMilliseconds(500)));

        using var client = Peer(port, Peer1);
        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));
        client.SendFrame(State("inst-1", ComponentBusServer.MaxMessageBytes / 2));
        Assert.True(SpinWait.SpinUntil(() => states.Count == 1, TimeSpan.FromSeconds(5)));
        client.SendFrame(State("inst-1", ComponentBusServer.MaxMessageBytes + 1));
        Thread.Sleep(500);
        Assert.Single(states);

        static byte[] State(string instance, int size)
        {
            var env = new ComponentEnvelope { State = new StatePublish { InstanceId = instance } };
            env.State.Values.Add("text", new string('x', size));
            return env.ToByteArray();
        }
    }

    // Fix round 1, Finding 1 + 2: InstanceOf omitted InputEvent, so an authenticated peer could
    // claim ANY instance id in an InputEvent with no rejection — the exact "speak for a different
    // instance" case the binding check exists to prevent. This is the regression guard: it must
    // fail (the InputEvent reaches the handler) before the InstanceOf fix and pass after it.
    [Fact]
    public void An_authenticated_peer_cannot_speak_for_a_different_instance()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        var received = new ConcurrentBag<ComponentEnvelope>();
        server.MessageReceived += (_, env) => received.Add(env);

        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));

        // (a) A StatePublish claiming a different instance must never reach the handler.
        client.SendFrame(new ComponentEnvelope
        {
            State = new StatePublish { InstanceId = "inst-2" },
        }.ToByteArray());

        // (b) An InputEvent claiming a different instance must never reach the handler.
        client.SendFrame(new ComponentEnvelope
        {
            Input = new InputEvent { InstanceId = "inst-2", PrimitiveKey = "start-button", Kind = "click" },
        }.ToByteArray());

        // A matching-instance message DOES reach the handler — proving the guard discriminates
        // rather than silently dropping everything.
        client.SendFrame(new ComponentEnvelope
        {
            Heartbeat = new Heartbeat { InstanceId = "inst-1" },
        }.ToByteArray());

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline
               && !received.Any(e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.Heartbeat))
        {
            Thread.Sleep(20);
        }

        Assert.Contains(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.Heartbeat);
        Assert.DoesNotContain(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.State);
        Assert.DoesNotContain(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.Input);
    }

    /// <summary>
    /// Waits until <paramref name="expected"/> has been observed, then returns everything received.
    /// A positive control is ALWAYS part of these tests: "nothing arrived" is indistinguishable from
    /// "the bus dropped everything", and a guard that drops indiscriminately is not a guard. So each
    /// test below sends a legitimate message of a comparable shape and waits for THAT, which also
    /// pins the moment by which the refused messages would have arrived had they been accepted.
    /// </summary>
    private static void WaitFor(
        ConcurrentBag<ComponentEnvelope> received, Func<ComponentEnvelope, bool> expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && !received.Any(expected)) Thread.Sleep(20);
        Assert.Contains(received, e => expected(e));
    }

    // fix-wave item 7 (whole-branch review Finding 12). ComponentBusServer drops an inbound ThemePush by
    // PayloadCase BEFORE the per-instance binding check, because ThemePush carries no instance_id at
    // all (it is bar→component only) — so the generic binding check structurally CANNOT cover it, and
    // InstanceOf would return null for it, letting it through completely unbound. That reasoning was
    // written down and verified by reading; nothing tested it.
    [Fact]
    public void An_inbound_ThemePush_from_a_peer_is_refused_while_its_other_payloads_still_pass()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        var received = new ConcurrentBag<ComponentEnvelope>();
        server.MessageReceived += (_, env) => received.Add(env);

        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));

        // A component trying to push a theme UPSTREAM — the direction the contract forbids.
        var theme = new ComponentEnvelope { Theme = new ThemePush { Revision = 7 } };
        theme.Theme.Argb["Bevel.Brush.TaskbarBackground"] = "#FFBADA55";
        client.SendFrame(theme.ToByteArray());

        // Positive control: the SAME authenticated peer's legitimate State still reaches the handler.
        client.SendFrame(ComponentBusServer.BuildState("inst-1"));

        WaitFor(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.State);
        Assert.DoesNotContain(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.Theme);
    }

    // Finding 7. A repeat Hello is dropped before the binding check: InstanceOf has no Hello arm, so
    // without that early return a repeat Hello reaches the binding check with a NULL claimed
    // instance, passes it trivially, and lands on every MessageReceived subscriber as an
    // instance-claiming envelope bound to nothing — which is the rebind attempt succeeding as far as
    // anything downstream can tell. Observed with the guard removed: the Hello for inst-2 arrives at
    // the handler. Asserted from both directions — the stored binding never moves, and the unbound
    // Hello never reaches a subscriber — with inst-1's own traffic as the positive control.
    [Fact]
    public void A_repeat_Hello_cannot_rebind_an_authenticated_identity_to_another_instance()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        var received = new ConcurrentBag<ComponentEnvelope>();
        server.MessageReceived += (_, env) => received.Add(env);

        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));

        // The attempted rebind: same identity, correct HMAC, different instance.
        client.SendFrame(ComponentBusServer.BuildHello("inst-2", Key("inst-2"), Cap, 1));

        // Then speak for the instance the rebind tried to claim, and for the one actually bound.
        client.SendFrame(ComponentBusServer.BuildState("inst-2"));
        client.SendFrame(new ComponentEnvelope
        {
            Heartbeat = new Heartbeat { InstanceId = "inst-1" },
        }.ToByteArray());

        // Positive control: inst-1 — the original binding — still gets through.
        WaitFor(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.Heartbeat);

        Assert.True(server.TryGetInstance(Peer1, out var bound));
        Assert.Equal("inst-1", bound);                       // the binding never moved
        Assert.DoesNotContain(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.Hello);
        Assert.DoesNotContain(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.State);
    }

    // Stacks-switchover Task 5 (bevel-me9b): InputEvent just grew a `position` field — the exact
    // payload type whose InstanceOf omission shipped once before (Finding 1/2 above). Re-confirms
    // the SAME per-instance binding still holds for InputEvent specifically, now that it carries
    // more data, with BOTH halves of discrimination exercised on InputEvent alone rather than mixed
    // with State/Heartbeat as the earlier test does: a wrong-instance InputEvent (position included)
    // must never reach the handler, and the peer's OWN InputEvent — same Kind, same shape — must.
    [Fact]
    public void An_authenticated_peer_cannot_send_input_for_a_different_instance_but_its_own_still_arrives()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        var received = new ConcurrentBag<ComponentEnvelope>();
        server.MessageReceived += (_, env) => received.Add(env);

        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));

        // (a) An InputEvent — with a position, same as a real surface click — claiming an instance
        // this peer never authenticated as must never reach the handler.
        client.SendFrame(new ComponentEnvelope
        {
            Input = new InputEvent
            {
                InstanceId = "inst-2", PrimitiveKey = "previews", Kind = "tapped",
                Position = new SurfacePosition { X = 12, Y = 34 },
            },
        }.ToByteArray());

        // (b) The SAME peer's input for the instance it actually claimed — discrimination, not a
        // blanket drop of every InputEvent this connection ever sends.
        client.SendFrame(new ComponentEnvelope
        {
            Input = new InputEvent
            {
                InstanceId = "inst-1", PrimitiveKey = "previews", Kind = "tapped",
                Position = new SurfacePosition { X = 12, Y = 34 },
            },
        }.ToByteArray());

        WaitFor(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.Input);

        var inputs = received
            .Where(e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.Input)
            .Select(e => e.Input)
            .ToList();
        Assert.Single(inputs);
        Assert.Equal("inst-1", inputs[0].InstanceId);
        Assert.Equal(12, inputs[0].Position.X);
        Assert.Equal(34, inputs[0].Position.Y);
    }

    // Finding 7, and the arm this branch newly made load-bearing: FrameReady is how a component
    // claims it has painted pixels into a surface slot, so a peer naming an instance it did not
    // claim must be dropped at the bus. ComponentBusAuthTests covered State and Input only — and the
    // InputEvent omission that once shipped silently is the precedent for wanting one test per
    // InstanceOf arm.
    [Fact]
    public void A_FrameReady_for_an_unclaimed_instance_is_dropped_but_the_peers_own_frames_pass()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        var received = new ConcurrentBag<ComponentEnvelope>();
        server.MessageReceived += (_, env) => received.Add(env);

        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));

        Frame("inst-2", frame: 1);   // another instance's surface — must never reach the handler
        Frame("inst-1", frame: 2);   // positive control: its OWN surface must

        WaitFor(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.FrameReady);

        var frames = received
            .Where(e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.FrameReady)
            .Select(e => e.FrameReady)
            .ToList();
        Assert.Single(frames);
        Assert.Equal("inst-1", frames[0].InstanceId);
        Assert.Equal(2ul, frames[0].Frame);

        void Frame(string instanceId, ulong frame) => client.SendFrame(new ComponentEnvelope
        {
            FrameReady = new FrameReady
            {
                InstanceId = instanceId, PrimitiveKey = "previews", Slot = 4, Frame = frame,
                Width = 320, Height = 98,
            },
        }.ToByteArray());
    }

    // Stacks-switchover Task 6b: ComponentRequest is the NEW component→bar payload — one envelope
    // carrying every "ask the bar about MY instance" kind (flyout dismissal, intrinsic-size change)
    // in an inner oneof. It carries an instance_id, so it MUST appear in InstanceOf; an omission
    // there returns null and silently disables binding for the whole payload type, which is exactly
    // what shipped once for InputEvent. Mutation-verified: deleting the Request arm from InstanceOf
    // makes the wrong-instance dismissal below reach the handler and this test fail.
    //
    // Both halves on ComponentRequest alone, not mixed with State/Heartbeat: a peer must not be able
    // to dismiss ANOTHER instance's flyout, and its own request — same kind, same shape — must still
    // arrive.
    [Fact]
    public void An_authenticated_peer_cannot_request_for_another_instance_but_its_own_requests_arrive()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        var received = new ConcurrentBag<ComponentEnvelope>();
        server.MessageReceived += (_, env) => received.Add(env);

        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));

        // (a) "Close inst-2's flyout" — an instance this peer never authenticated as.
        client.SendFrame(new ComponentEnvelope
        {
            Request = new ComponentRequest
            {
                InstanceId = "inst-2", PrimitiveKey = "grid", DismissFlyout = new DismissFlyout(),
            },
        }.ToByteArray());

        // (b) "Resize inst-2's surface" — the other request kind, through the same envelope, so the
        // binding is proven to cover the TYPE rather than one of its cases.
        client.SendFrame(new ComponentEnvelope
        {
            Request = new ComponentRequest
            {
                InstanceId = "inst-2", PrimitiveKey = "previews",
                IntrinsicSize = new IntrinsicSize { Width = 316, Height = 102 },
            },
        }.ToByteArray());

        // (c) Its OWN request, same kind and shape as (a) — discrimination, not a blanket drop.
        client.SendFrame(new ComponentEnvelope
        {
            Request = new ComponentRequest
            {
                InstanceId = "inst-1", PrimitiveKey = "grid", DismissFlyout = new DismissFlyout(),
            },
        }.ToByteArray());

        WaitFor(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.Request);

        var requests = received
            .Where(e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.Request)
            .Select(e => e.Request)
            .ToList();
        Assert.Single(requests);
        Assert.Equal("inst-1", requests[0].InstanceId);
        Assert.Equal(ComponentRequest.RequestOneofCase.DismissFlyout, requests[0].RequestCase);
    }

    // Stacks-switchover Task 6b: SurfaceAssignment is bar→component ONLY, and dropped by PayloadCase
    // before the binding check — like ThemePush, but for a different reason worth stating, since this
    // one DOES carry an instance_id and so the generic binding check COULD validate it. The slot a
    // surface may publish into is bar-private (SurfaceOwnership's monotonic counter); a peer allowed
    // to send an assignment upward would be claiming a slot, which defeats the whole ownership check
    // that stops one component writing another's pixels. Direction is therefore answered by
    // PayloadCase, not by what the payload happens to contain. Mutation-verified: removing the
    // Surface arm from OnReceiveReady lets the assignment below reach the handler.
    [Fact]
    public void An_inbound_SurfaceAssignment_from_a_peer_is_refused_while_its_other_payloads_pass()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        var received = new ConcurrentBag<ComponentEnvelope>();
        server.MessageReceived += (_, env) => received.Add(env);

        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));

        // A component assigning itself a slot — including one it legitimately claims to own, which
        // is what makes this a DIRECTION test rather than a binding test.
        client.SendFrame(new ComponentEnvelope
        {
            Surface = new SurfaceAssignment
            {
                InstanceId = "inst-1", PrimitiveKey = "previews", Slot = 9,
                RegionPath = "/tmp/anything.sfb", MaxBgraBytes = 1024,
                DeviceWidth = 16, DeviceHeight = 16,
            },
        }.ToByteArray());

        // Positive control: the SAME authenticated peer's legitimate State still reaches the handler.
        client.SendFrame(ComponentBusServer.BuildState("inst-1"));

        WaitFor(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.State);
        Assert.DoesNotContain(received, e => e.PayloadCase == ComponentEnvelope.PayloadOneofCase.Surface);
    }

    // Fix round 1, Finding 3: nothing previously subscribed a throwing handler, so the catch in
    // OnReceiveReady that is supposed to keep the poller alive was unverified.
    [Fact]
    public void A_throwing_subscriber_does_not_take_the_poller_down()
    {
        using var server = new ComponentBusServer(Nonce, Cap);
        var port = server.BindLoopback();
        using var client = Peer(port, Peer1);

        server.MessageReceived += (_, _) => throw new InvalidOperationException("boom");

        client.SendFrame(ComponentBusServer.BuildHello("inst-1", Key("inst-1"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer1, TimeSpan.FromSeconds(5)));

        // Trigger the throwing handler.
        client.SendFrame(new ComponentEnvelope
        {
            Heartbeat = new Heartbeat { InstanceId = "inst-1" },
        }.ToByteArray());

        // The poller must still be alive afterwards: an unrelated second peer can still
        // authenticate. One bad component must not take the whole bus — and therefore the bar —
        // down.
        using var good = Peer(port, Peer2);
        good.SendFrame(ComponentBusServer.BuildHello("inst-2", Key("inst-2"), Cap, 1));
        Assert.True(server.WaitForPeer(Peer2, TimeSpan.FromSeconds(5)));
    }
}
