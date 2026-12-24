using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Bevel.Components.V1;
using Bevel.ShellCore.Ipc;
using Google.Protobuf;
using NetMQ;
using NetMQ.Sockets;

namespace Bevel.ComponentBus;

/// <summary>
/// The component bus. Loopback TCP, because NetMQ has no ipc:// on Windows — which makes the HMAC
/// the ONLY barrier rather than the second one. Four consequences are designed for here:
/// a peer failing the handshake learns nothing; every instance has its OWN key and socket identity, both
/// derived from the bus nonce, so no component can claim to be another and a stranger cannot take over
/// the identity of one that crashed; authentication is REVOCABLE, because crashing is the expected
/// component lifecycle; and an authenticated peer is bound to the instance it claimed, so it cannot
/// later speak for another. The nonce itself never leaves the bar.
/// </summary>
public sealed class ComponentBusServer : IDisposable
{
    /// <summary>Largest message a peer may send. Pixels never travel here, so real ones are far smaller.</summary>
    internal const int MaxMessageBytes = 256 * 1024;
    /// <summary>Largest message read from a peer that has not authenticated: a Hello is a few hundred bytes.</summary>
    internal const int MaxHelloBytes = 1024;

    private readonly byte[] _nonce;
    private readonly string _capability;

    // ALL socket I/O happens on the poller thread. NetMQ sockets are not thread-safe, so outbound
    // sends are posted through a NetMQQueue rather than touching the socket from a caller's thread.
    private readonly NetMQQueue<(string Identity, byte[] Payload)> _outbound = new();
    private readonly RouterSocket _socket = new();
    private readonly NetMQPoller _poller;
    private readonly ConcurrentDictionary<string, Peer> _authenticated = new(StringComparer.Ordinal);

    private sealed class Peer(string instanceId)
    {
        public string InstanceId => instanceId;
        public volatile StatePublish? LastState;
    }

    public ComponentBusServer(byte[] nonce, string capability)
    {
        _nonce = nonce;
        _capability = capability;
        _socket.Options.MaxMsgSize = MaxMessageBytes;
        _socket.Options.ReceiveHighWatermark = 64;   // messages buffered per connection
        _poller = new NetMQPoller { _socket, _outbound };
        _socket.ReceiveReady += OnReceiveReady;
        _outbound.ReceiveReady += OnSendReady;
    }

    /// <summary>The secret one instance proves itself with. The launcher hands it over in that instance's
    /// <see cref="ComponentBusEndpointFile"/>.</summary>
    public static byte[] InstanceKey(byte[] nonce, string instanceId) =>
        HMACSHA256.HashData(nonce, Encoding.UTF8.GetBytes("bevel.components.v1/instance:" + instanceId));

    /// <summary>The Dealer identity the holder of <paramref name="instanceKey"/> must connect with. Not
    /// guessable, and different for every instance.</summary>
    public static string PeerIdentity(byte[] instanceKey) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(instanceKey, Encoding.UTF8.GetBytes("bevel.components.v1/identity")));

    /// <summary>Identities that have passed the handshake.</summary>
    public IReadOnlySet<string> AuthenticatedPeers => _authenticated.Keys.ToHashSet(StringComparer.Ordinal);

    /// <summary>Raised for authenticated peers only. Fires on the poller thread.</summary>
    public event Action<string, ComponentEnvelope>? MessageReceived;

    /// <summary>Binds an EPHEMERAL loopback port and starts the poller. Returns the chosen port.</summary>
    public int BindLoopback()
    {
        var port = _socket.BindRandomPort("tcp://127.0.0.1");
        // BACKGROUND thread: RunAsync defaults to a foreground thread, which keeps a test host or
        // the app alive forever if a bus is ever leaked.
        _poller.RunAsync("bevel-component-bus", isBackgroundThread: true);
        return port;
    }

    /// <summary>Queues an envelope for one peer, dropped if that peer is not authenticated when its turn
    /// comes. Safe to call from any thread.</summary>
    public void SendTo(string identity, byte[] payload) => _outbound.Enqueue((identity, payload));

    /// <summary>The instance id an authenticated peer claimed in its Hello.</summary>
    public bool TryGetInstance(string identity, out string instanceId)
    {
        var found = _authenticated.TryGetValue(identity, out var peer);
        instanceId = peer?.InstanceId!;
        return found;
    }

    /// <summary>The state an authenticated peer published last, or null. A component publishes when something
    /// changes, so a channel created later would otherwise wait for a message that already came.</summary>
    public StatePublish? LastState(string identity) =>
        _authenticated.TryGetValue(identity, out var peer) ? peer.LastState : null;

    /// <summary>
    /// Drops an identity's authentication and its last state. The launcher MUST call this when the component's
    /// PROCESS exits or is quarantined, so the next process has to handshake again. Not when a channel is
    /// closed: the bar replaces channels on a settings change while the process keeps running, and a running
    /// component does not say Hello twice.
    /// </summary>
    public void Revoke(string identity) => _authenticated.TryRemove(identity, out _);

    private void OnSendReady(object? sender, NetMQQueueEventArgs<(string Identity, byte[] Payload)> e)
    {
        while (e.Queue.TryDequeue(out var item, TimeSpan.Zero))
        {
            if (!_authenticated.ContainsKey(item.Identity)) continue;
            try { _socket.SendMoreFrame(Encoding.UTF8.GetBytes(item.Identity)).SendFrame(item.Payload); }
            catch (NetMQException) { /* peer vanished mid-send; the watchdog handles the slot */ }
        }
    }

    private void OnReceiveReady(object? sender, NetMQSocketEventArgs e)
    {
        if (!e.Socket.TryReceiveFrameBytes(out var identityBytes)) return;
        if (!e.Socket.TryReceiveFrameBytes(out var payload, out var hasMore)) return;

        if (hasMore)
        {
            // The protocol is fixed at exactly two frames (identity, stripped by the Router, plus
            // one payload frame). Any peer sending a third frame is malformed — this socket is
            // reachable by any local process, so drain and drop the whole message rather than
            // leaving trailing frames to desync the next read.
            while (e.Socket.TryReceiveFrameBytes(out _, out hasMore) && hasMore) { }
            return;
        }

        var identity = Encoding.UTF8.GetString(identityBytes!);
        var known = _authenticated.TryGetValue(identity, out var peer);
        if (!known && payload!.Length > MaxHelloBytes) return;
        ComponentEnvelope env;
        try { env = ComponentEnvelope.Parser.ParseFrom(payload); }
        catch (InvalidProtocolBufferException) { return; }   // malformed: drop, never throw

        if (!known)
        {
            if (env.PayloadCase != ComponentEnvelope.PayloadOneofCase.Hello) return;
            if (env.Hello.ContractVersion < 1) return;

            if (string.IsNullOrEmpty(env.Hello.InstanceId)) return;

            // The key is the claimed instance's own, so a component can only ever prove it is itself.
            // Reuse the shipped, reviewed handshake: it parses "capability:hmacHex", decodes the
            // hex and compares with CryptographicOperations.FixedTimeEquals.
            var key = InstanceKey(_nonce, env.Hello.InstanceId);
            var presented = Handshake.ValidateHello(key, env.Hello.Handshake.Span);
            if (presented is null || presented != _capability) return;
            if (identity != PeerIdentity(key)) return;

            _authenticated[identity] = new Peer(env.Hello.InstanceId);
            return;
        }

        // A repeat Hello is dropped HERE, before the instance-binding check below ever runs for it
        // — that check does NOT "still apply" to it (whole-branch review Fix 8: the prior comment
        // was wrong about this). InstanceOf's switch has no Hello case, so if this early return were
        // removed a repeat Hello would fall through to line 119 with InstanceOf(env) returning null,
        // trivially passing the binding check — letting an already-authenticated identity attempt to
        // REBIND to a different instanceId merely by resending Hello. This return is the actual
        // guard against repeating that past Critical, not a redundant belt-and-suspenders on top of
        // a check that would have caught it anyway.
        if (env.PayloadCase == ComponentEnvelope.PayloadOneofCase.Hello) return;

        // ThemePush is bar→component ONLY — the server pushes it DOWN to components via SendTo
        // (whole-branch review Fix 8). It carries no instance_id (see ThemePush in the .proto), so
        // InstanceOf below returns null for it and the generic binding check can never validate it:
        // a peer sending ThemePush upstream would reach MessageReceived completely unbound to any
        // instance. Drop it outright here rather than relying on a binding check that structurally
        // cannot cover it.
        if (env.PayloadCase == ComponentEnvelope.PayloadOneofCase.Theme) return;

        // SurfaceAssignment is bar→component ONLY, for the same reason and dropped the same way
        // (stacks-switchover Task 6b). It is the message that tells a component which shared-memory
        // slot and region its surface owns, so a peer allowed to send one UPWARD would be telling
        // the bar what it had assigned — i.e. claiming a slot, which is precisely what
        // SurfaceOwnership exists to keep bar-private. Unlike ThemePush it DOES carry an
        // instance_id, so the generic binding check below could validate it; it is dropped here
        // anyway, because "can this payload travel in this direction" is a different question from
        // "may this peer speak for this instance", and answering it by PayloadCase keeps the gate
        // structural rather than dependent on what the payload happens to contain.
        if (env.PayloadCase == ComponentEnvelope.PayloadOneofCase.Surface) return;

        // An authenticated peer may only speak for the instance it claimed.
        if (InstanceOf(env) is { } claimed && claimed != peer!.InstanceId) return;
        if (env.PayloadCase == ComponentEnvelope.PayloadOneofCase.State) peer!.LastState = env.State;

        try { MessageReceived?.Invoke(identity, env); }
        catch (Exception)
        {
            // A subscriber that throws must not kill the poller: that would take the whole bus —
            // and therefore the bar — down with one bad component (spec §6).
        }
    }

    /// <summary>
    /// The instance id a non-Hello payload claims, or null for a payload with no instance_id field.
    /// INVARIANT: every NON-HELLO payload type that carries an instance_id MUST appear in this
    /// switch — an omission does not fail loudly, it returns null, which silently disables the
    /// peer-to-instance binding check in <see cref="OnReceiveReady"/> for that payload type. Hello
    /// itself is handled separately (it is dropped outright once authenticated, never reaching this
    /// switch) and never belongs here. <c>ThemePush</c> is the one payload that structurally CANNOT
    /// appear in this switch — it carries no instance_id field at all (.proto) because it is
    /// bar→component only — so <see cref="OnReceiveReady"/> drops it by PayloadCase before this
    /// method is ever consulted, rather than this switch silently returning null for it.
    /// </summary>
    private static string? InstanceOf(ComponentEnvelope env) => env.PayloadCase switch
    {
        ComponentEnvelope.PayloadOneofCase.State => env.State.InstanceId,
        ComponentEnvelope.PayloadOneofCase.Input => env.Input.InstanceId,
        ComponentEnvelope.PayloadOneofCase.FrameReady => env.FrameReady.InstanceId,
        ComponentEnvelope.PayloadOneofCase.Heartbeat => env.Heartbeat.InstanceId,
        // Stacks-switchover Task 6b. ONE arm covers every component→bar request kind — flyout
        // dismissal, intrinsic-size change, and whatever a later contract version adds — because
        // they share one envelope with the kind in an inner oneof. That is the whole point of the
        // direction split: a new request kind is instance-bound by construction, instead of
        // depending on someone remembering to extend this switch (the omission that shipped for
        // InputEvent). SurfaceAssignment is the mirror case: it carries an instance_id but is
        // bar→component, so OnReceiveReady drops it by PayloadCase before this is consulted.
        ComponentEnvelope.PayloadOneofCase.Request => env.Request.InstanceId,
        _ => null,
    };

    /// <summary>Blocks until <paramref name="identity"/> authenticates, or the timeout elapses. Tests only
    /// (whole-branch review Fix 8: <c>internal</c>, not <c>public</c> — this assembly already grants
    /// <c>InternalsVisibleTo Bevel.ComponentBus.Tests</c>).</summary>
    internal bool WaitForPeer(string identity, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (_authenticated.ContainsKey(identity)) return true;
            Thread.Sleep(20);
        }
        return false;
    }

    /// <summary>Builds a Hello carrying the standard handshake payload, keyed with the instance's own
    /// <see cref="InstanceKey"/>.</summary>
    public static byte[] BuildHello(string instanceId, byte[] instanceKey, string capability, int contractVersion)
        => new ComponentEnvelope
        {
            Hello = new Hello
            {
                InstanceId = instanceId,
                Handshake = ByteString.CopyFrom(Handshake.BuildHelloPayload(instanceKey, capability)),
                ContractVersion = contractVersion,
            },
        }.ToByteArray();

    public static byte[] BuildState(string instanceId)
        => new ComponentEnvelope { State = new StatePublish { InstanceId = instanceId } }.ToByteArray();

    public void Dispose()
    {
        if (_poller.IsRunning) _poller.Stop();
        _poller.Dispose();
        _outbound.Dispose();
        _socket.Dispose();
    }
}
