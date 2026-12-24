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
/// bevel-aqr7 Task 13: the conformance suite. Every assertion runs against BOTH channel
/// implementations, because that identity is the whole argument for the contract being public rather
/// than theoretical — if a built-in can do something a third-party component cannot, the contract has
/// grown a privileged shortcut and this suite fails.
/// </summary>
// [Collection("NetMQ")] is REQUIRED, not decorative: this suite stands up a real
// ComponentBusServer, and NetMqAssemblyFixture's Cleanup must not run until every NetMQ-using
// test in the assembly has finished. Without joining that collection xUnit may finish the "NetMQ"
// collection first and tear down the shared context while these remote cases still need it.
// DisableTestParallelization prevents concurrent corruption but NOT this ordering dependency.
[Collection("NetMQ")]
public class ComponentConformanceTests
{
    public static IEnumerable<object[]> Channels() => new[]
    {
        new object[] { "local" },
        new object[] { "remote" },   // a REAL bus and a real socket, not an in-process double
    };

    /// <summary>
    /// Builds a channel plus whatever must stay alive behind it. "remote" stands up an actual
    /// ComponentBusServer and a Dealer peer, because a conformance suite that compares a built-in
    /// against a test double proves nothing about the IPC path.
    /// </summary>
    /// <param name="beforeStart">
    /// Runs after the channel exists but before the remote peer's one-shot handshake+publish (local's
    /// callback runs before <c>ConnectAsync</c> is ever invoked, which is the only point its own event
    /// can fire, so the hook's placement is a no-op there). Exists ONLY for
    /// <see cref="Connect_returns_state_for_the_instance_that_asked"/>, which must subscribe to
    /// <c>StateChanged</c> before the remote peer's single publish — not after — because that publish
    /// happens synchronously inside <c>Start</c>, on its own schedule, same as a real component process.
    /// Subscribing afterward races the bus's own processing thread: under load (see bevel-aqr7 fix
    /// round 1, Finding 2) the publish is frequently already cached by the time a late subscriber
    /// attaches, so the external listener never observes the live firing even though
    /// <c>ConnectAsync</c>'s return value is still correct via <c>RemoteComponentChannel</c>'s cache.
    /// The other four theories don't call this overload and are unaffected: they only read
    /// <c>ConnectAsync</c>'s return value, which the cache already makes order-independent by design
    /// (ambiguity #3 in the original brief — the one-shot publish deliberately races ahead of connect).
    /// </param>
    /// <param name="publish">Task 2 (bevel-k3pr): the exact <see cref="ComponentState"/> each leg
    /// should produce on connect, when a test cares about more than the default folder-settings
    /// state — e.g. a published <see cref="ComponentState.AccessibleName"/>/<see
    /// cref="ComponentState.Tooltip"/>. Null (the default) keeps every existing caller's behaviour:
    /// the folder-settings state the local projection and the remote peer's publish already built.
    /// Threading the SAME <paramref name="publish"/> through both legs (rather than two separate
    /// per-kind constructions) is what lets a test written once assert identically on both — the
    /// local leg returns it verbatim from its projection function; the remote leg round-trips it
    /// through a real <c>StatePublish</c> envelope over the wire.</param>
    private static (IComponentChannel Channel, IDisposable Scope) Make(
        string kind, ComponentInstance inst, Action<IComponentChannel>? beforeStart = null,
        ComponentState? publish = null)
    {
        if (kind == "local")
        {
            var local = new LocalComponentChannel(i => publish is { } p && p.InstanceId == i.InstanceId
                ? p
                : new ComponentState(i.InstanceId,
                    new Dictionary<string, string> { ["folder"] = i.Settings.GetValueOrDefault("folder", "") },
                    false));
            beforeStart?.Invoke(local);
            return (local, new NullScope());
        }

        // Start() is separate from the constructor on purpose: an assertion thrown inside a ctor
        // leaves the half-built scope unreachable by `using`, so the bus is never disposed and the
        // test host hangs on NetMQ's threads.
        var scope = new RemoteScope(inst, publish);
        beforeStart?.Invoke(scope.Channel);
        try { scope.Start(inst); }
        catch { scope.Dispose(); throw; }
        return (scope.Channel, scope);
    }

    private sealed class NullScope : IDisposable { public void Dispose() { } }

    /// <summary>Owns the bus and the peer for one remote-channel case, and answers its state.</summary>
    private sealed class RemoteScope : IDisposable
    {
        private static readonly byte[] Nonce = Encoding.UTF8.GetBytes("conformance-nonce-012");
        private const string Cap = "components";

        private readonly ComponentBusServer _bus;
        private readonly DealerSocket _peer = new();
        private readonly int _port;
        private readonly ComponentState? _publish;
        public RemoteComponentChannel Channel { get; }

        /// <summary>Allocates only. Anything that can throw belongs in <see cref="Start"/>.</summary>
        public RemoteScope(ComponentInstance inst, ComponentState? publish = null)
        {
            _bus = new ComponentBusServer(Nonce, Cap);
            _port = _bus.BindLoopback();
            Channel = new RemoteComponentChannel(_bus, ComponentBusServer.PeerIdentity(ComponentBusServer.InstanceKey(Nonce, inst.InstanceId)), connectTimeoutMs: 4000);
            _publish = publish;
        }

        /// <summary>Handshakes and publishes the instance's state, as a real component process would.
        /// With no <see cref="_publish"/> override, sends the default folder-settings state every
        /// pre-existing caller already relied on; otherwise round-trips the GIVEN
        /// <see cref="ComponentState"/> through a real <c>StatePublish</c> envelope, AccessibleName
        /// and Tooltip included — see <see cref="Make"/>'s own doc on why this is the same object
        /// the local leg returns verbatim.</summary>
        public void Start(ComponentInstance inst)
        {
            var identity = ComponentBusServer.PeerIdentity(ComponentBusServer.InstanceKey(Nonce, inst.InstanceId));
            _peer.Options.Identity = Encoding.UTF8.GetBytes(identity);
            _peer.Connect($"tcp://127.0.0.1:{_port}");
            _peer.SendFrame(ComponentBusServer.BuildHello(inst.InstanceId, ComponentBusServer.InstanceKey(Nonce, inst.InstanceId), Cap, 1));
            Assert.True(_bus.WaitForPeer(identity, TimeSpan.FromSeconds(5)));

            StatePublish statePublish;
            if (_publish is { } p)
            {
                statePublish = new StatePublish { InstanceId = p.InstanceId, Inert = p.Inert };
                foreach (var (key, value) in p.Values) statePublish.Values.Add(key, value);
                // proto3 `optional`: only SET the field when the given state actually published one,
                // so a null AccessibleName/Tooltip round-trips as "not published" (HasX false) rather
                // than as an empty string.
                if (p.AccessibleName is not null) statePublish.AccessibleName = p.AccessibleName;
                if (p.Tooltip is not null) statePublish.Tooltip = p.Tooltip;
            }
            else
            {
                statePublish = new StatePublish { InstanceId = inst.InstanceId };
                statePublish.Values.Add("folder", inst.Settings.GetValueOrDefault("folder", ""));
            }

            var env = new ComponentEnvelope { State = statePublish };
            _peer.SendFrame(env.ToByteArray());
        }

        /// <summary>
        /// Reads one InputEvent the bar forwarded to this peer, or null if none arrives in time.
        /// Exists so the input leg of the conformance suite can assert DELIVERY rather than merely
        /// that SendAsync did not throw.
        /// </summary>
        public ComponentInput? TryReceiveInput(TimeSpan timeout)
        {
            if (!_peer.TryReceiveFrameBytes(timeout, out var payload)) return null;
            ComponentEnvelope env;
            try { env = ComponentEnvelope.Parser.ParseFrom(payload); }
            catch (InvalidProtocolBufferException) { return null; }
            if (env.PayloadCase != ComponentEnvelope.PayloadOneofCase.Input) return null;
            // Task 5 (bevel-me9b): round-trips Position too, the same proto3-presence pattern
            // HandleState already uses for AccessibleName/Tooltip — a message-typed field's null-
            // ness IS its presence, no HasX needed.
            var position = env.Input.Position is { } p ? new SurfacePoint(p.X, p.Y) : (SurfacePoint?)null;
            return new ComponentInput(env.Input.InstanceId, env.Input.PrimitiveKey, env.Input.Kind, position);
        }

        /// <summary>Publishes a FrameReady envelope as the real component process would — pixels
        /// never travel here, only the slot/frame-number notification.</summary>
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
            _peer.SendFrame(env.ToByteArray());
        }

        /// <summary>
        /// Sends a <c>ComponentRequest</c> as a real component process would (stacks-switchover
        /// Task 6b) — the component→bar half of the metadata channel. <paramref name="instanceId"/>
        /// is a parameter, not <c>inst.InstanceId</c>, specifically so a test can send one naming
        /// ANOTHER instance and assert the channel refuses it.
        /// </summary>
        public void PublishRequest(string instanceId, string primitiveKey, int? width = null, int? height = null)
        {
            var request = new Bevel.Components.V1.ComponentRequest
            {
                InstanceId = instanceId, PrimitiveKey = primitiveKey,
            };
            if (width is { } w && height is { } h)
                request.IntrinsicSize = new IntrinsicSize { Width = w, Height = h };
            else
                request.DismissFlyout = new DismissFlyout();

            _peer.SendFrame(new ComponentEnvelope { Request = request }.ToByteArray());
        }

        public void PublishTip(string instanceId, string primitiveKey, string text)
            => _peer.SendFrame(new ComponentEnvelope
            {
                Request = new Bevel.Components.V1.ComponentRequest
                {
                    InstanceId = instanceId, PrimitiveKey = primitiveKey,
                    SurfaceTip = new SurfaceTip { Text = text },
                },
            }.ToByteArray());

        public void PublishDragPayload(string instanceId, string primitiveKey, SurfacePosition? position, params string[] paths)
        {
            var payload = new DragPayload { Position = position };
            payload.Paths.AddRange(paths);
            _peer.SendFrame(new ComponentEnvelope
            {
                Request = new Bevel.Components.V1.ComponentRequest
                {
                    InstanceId = instanceId, PrimitiveKey = primitiveKey, DragPayload = payload,
                },
            }.ToByteArray());
        }

        /// <summary>Reads one envelope the BAR sent DOWN to this peer (a ThemePush), or null if none
        /// arrives in time — the downstream counterpart of <see cref="TryReceiveInput"/>.</summary>
        public ComponentEnvelope? TryReceiveDownstream(TimeSpan timeout)
        {
            if (!_peer.TryReceiveFrameBytes(timeout, out var payload)) return null;
            try { return ComponentEnvelope.Parser.ParseFrom(payload); }
            catch (InvalidProtocolBufferException) { return null; }
        }

        public void Dispose()
        {
            _peer.Dispose();
            _bus.Dispose();
        }
    }

    private static ComponentInstance StackInstance(string folder) => new(
        ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
        new Dictionary<string, string> { ["folder"] = folder }, Visible: true);

    [Theory]
    [MemberData(nameof(Channels))]
    public async Task Connect_returns_state_for_the_instance_that_asked(string kind)
    {
        var inst = StackInstance("/Downloads");

        // Subscribe BEFORE the remote peer's one-shot publish (not merely before ConnectAsync — see
        // Make's beforeStart doc), and assert the event fired with the same state the connect
        // returned. Without this, deleting `StateChanged?.Invoke(state)` from LocalComponentChannel
        // would leave every conformance case passing — the event is part of the contract a
        // third-party component relies on, so it has to be observed.
        //
        // Captured via a TaskCompletionSource rather than a plain field assigned from the handler:
        // `StateChanged` fires on the NetMQ poller thread (see RemoteComponentChannel's own docs),
        // so a bare `captured = s` field write observed later by a plain read on the test thread has
        // no synchronizing operation tying the two together and was intermittently stale under load
        // even with subscribe-before-publish correctly ordered. TrySetResult/await is the same
        // completion-signalling primitive RemoteComponentChannel's own ConnectAsync already uses
        // internally (its `first`/`Capture` pair) — reusing it here is the proven-correct fix, not a
        // new pattern. The bounded wait below still cannot hang: it races the capture against a 5s
        // timeout and fails explicitly rather than blocking forever.
        var capturedTcs = new TaskCompletionSource<ComponentState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (ch, scope) = Make(kind, inst, c => c.StateChanged += s => capturedTcs.TrySetResult(s));
        using (scope)
        await using (ch)
        {
            var state = await ch.ConnectAsync(inst, CancellationToken.None);
            Assert.Equal(inst.InstanceId, state.InstanceId);
            Assert.False(state.Inert);

            var winner = await Task.WhenAny(capturedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(capturedTcs.Task, winner);
            var captured = await capturedTcs.Task;
            Assert.Equal(state.InstanceId, captured.InstanceId);
            Assert.Equal(state.Inert, captured.Inert);
        }
    }

    [Theory]
    [MemberData(nameof(Channels))]
    public async Task An_instances_own_settings_reach_its_state(string kind)
    {
        var inst = StackInstance("/Pictures");
        var (ch, scope) = Make(kind, inst);
        using (scope)
        await using (ch)
        {
            var state = await ch.ConnectAsync(inst, CancellationToken.None);
            Assert.Equal("/Pictures", state.Values["folder"]);
        }
    }

    [Theory]
    [MemberData(nameof(Channels))]
    public async Task Two_instances_do_not_share_state(string kind)
    {
        var ia = StackInstance("/one");
        var ib = StackInstance("/two");
        var (ca, sa) = Make(kind, ia);
        var (cb, sb) = Make(kind, ib);
        using (sa) using (sb)
        await using (ca)
        await using (cb)
        {
            var a = await ca.ConnectAsync(ia, CancellationToken.None);
            var b = await cb.ConnectAsync(ib, CancellationToken.None);
            Assert.NotEqual(a.InstanceId, b.InstanceId);
            Assert.Equal("/one", a.Values["folder"]);
            Assert.Equal("/two", b.Values["folder"]);
        }
    }

    // Named for what it actually proves. "Does not throw" is nearly vacuous: LocalComponentChannel's
    // SendAsync is `=> Task.CompletedTask` by construction, so nothing could make the local leg fail,
    // and an implementation that silently dropped every input would pass. The remote leg therefore
    // asserts the envelope REACHES the peer; the local leg cannot be strengthened further until a
    // real built-in stack implementation exists to observe, which is out of this task's scope.
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task Input_reaches_a_remote_peer_and_is_accepted_locally(string kind)
    {
        var inst = StackInstance("/Downloads");
        var (ch, scope) = Make(kind, inst);
        using (scope)
        await using (ch)
        {
            await ch.ConnectAsync(inst, CancellationToken.None);
            await ch.SendAsync(new ComponentInput(inst.InstanceId, "grid", "tapped"), CancellationToken.None);

            if (scope is RemoteScope remote)
            {
                var delivered = remote.TryReceiveInput(TimeSpan.FromSeconds(5));
                Assert.NotNull(delivered);
                Assert.Equal(inst.InstanceId, delivered!.InstanceId);
                Assert.Equal("grid", delivered.PrimitiveKey);
                Assert.Equal("tapped", delivered.Kind);
                // Task 5 (bevel-me9b): a non-surface input (no Position given) must round-trip as
                // NO position, not (0,0) — a message-typed proto3 field defaults to absent, never a
                // zeroed value standing in for "unset".
                Assert.Null(delivered.Position);
            }
        }
    }

    /// <summary>
    /// Task 5 (bevel-me9b): the position half of the conformance pair above — a surface gesture's
    /// <see cref="ComponentInput.Position"/> must reach the remote peer intact, field for field.
    ///
    /// <para>Fix round 2: restored to a two-leg <c>[Theory]</c> over <see cref="Channels"/>, per
    /// spec §7. Fix round 1 had downgraded this to a remote-only <c>[Fact]</c> on the grounds that
    /// <c>LocalComponentChannel.SendAsync</c> captured nothing to assert against — true at the time,
    /// but the identical problem was already solved ONE task earlier: Task 4 gave
    /// <c>LocalComponentChannel.PushThemeAsync</c> a <c>LastPushed</c> capture for exactly this
    /// reason. <c>LocalComponentChannel.LastInput</c> applies the same pattern to
    /// <c>SendAsync</c>, so both legs can now assert the SAME observable property —
    /// <c>ComponentInput.Position</c> — rather than the local leg asserting nothing at all.</para>
    ///
    /// <para>Genuinely discriminating on BOTH legs (verified by breaking each in turn): on the
    /// REMOTE leg, remove <see cref="RemoteComponentChannel.SendAsync"/>'s
    /// <c>if (input.Position is { } p) ...</c> line and the wire-delivered position arrives absent.
    /// On the LOCAL leg, remove <c>LocalComponentChannel.SendAsync</c>'s <c>LastInput = input;</c>
    /// assignment and <c>LastInput</c> stays null forever, so this assertion fails there instead.
    /// </para>
    /// </summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task A_surfaces_input_position_reaches_a_remote_peer_intact(string kind)
    {
        var inst = StackInstance("/Downloads");
        var (ch, scope) = Make(kind, inst);
        using (scope)
        await using (ch)
        {
            await ch.ConnectAsync(inst, CancellationToken.None);
            await ch.SendAsync(
                new ComponentInput(inst.InstanceId, "previews", "tapped", new SurfacePoint(12, 34)),
                CancellationToken.None);

            if (scope is RemoteScope remote)
            {
                var delivered = remote.TryReceiveInput(TimeSpan.FromSeconds(5));
                Assert.NotNull(delivered);
                Assert.Equal("previews", delivered!.PrimitiveKey);
                Assert.Equal(new SurfacePoint(12, 34), delivered.Position);
            }
            else
            {
                var local = Assert.IsType<LocalComponentChannel>(ch);
                Assert.NotNull(local.LastInput);
                Assert.Equal("previews", local.LastInput!.PrimitiveKey);
                Assert.Equal(new SurfacePoint(12, 34), local.LastInput.Position);
            }
        }
    }


    // Task 3 (bevel-g7wa): the surface pixel path. Pixels never traverse the bus — only this
    // notification does — so what the conformance suite can assert is the NOTIFICATION reaching
    // FrameReady, exactly the shape ComponentBarHost.OnFrameReady consumes.
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task A_published_frame_surfaces_through_FrameReady_only_for_a_real_publish(string kind)
    {
        var inst = StackInstance("/Downloads");
        var (ch, scope) = Make(kind, inst);
        using (scope)
        await using (ch)
        {
            await ch.ConnectAsync(inst, CancellationToken.None);

            var tcs = new TaskCompletionSource<SurfaceFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            ch.FrameReady += f => tcs.TrySetResult(f);

            // 1. THE NEGATIVE, on both legs: connecting is not publishing. A channel that
            //    manufactured a frame of its own would be claiming a surface had painted when
            //    nothing had — and on the remote leg this additionally pins that the StatePublish
            //    RemoteScope.Start really did send is not mistaken for a frame.
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            Assert.False(tcs.Task.IsCompleted);

            // 2. THE POSITIVE, on both legs, with IDENTICAL assertions.
            //
            // Stacks-switchover Task 6, fix round 1. This arm used to exist only for the remote leg,
            // while the local leg asserted the NEGATIVE and nothing else, on the stated grounds that
            // "FrameReady on this leg is a documented no-op seam". Task 6 then wrote the built-in
            // surface that seam was reserved for, and gave LocalComponentChannel the internal
            // RaiseFrame its own doc had predicted — at which point asserting the absence of a
            // capability that now EXISTS is worse than the original gap: a local leg that dropped,
            // reordered or mangled a frame notification would have passed. §7's rule is identical
            // assertions on both legs, and the capability to honour it is now present, so it is used.
            if (scope is RemoteScope remote)
                remote.PublishFrame(inst.InstanceId, "previews", slot: 4, frame: 1, width: 320, height: 98);
            else
                Assert.IsType<LocalComponentChannel>(ch).RaiseFrame(
                    new SurfaceFrame(inst.InstanceId, "previews", Slot: 4, Frame: 1, Width: 320, Height: 98));

            var frame = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(inst.InstanceId, frame.InstanceId);
            Assert.Equal("previews", frame.PrimitiveKey);
            Assert.Equal(4u, frame.Slot);
            Assert.Equal(1ul, frame.Frame);
            Assert.Equal(320u, frame.Width);
            Assert.Equal(98u, frame.Height);
        }
    }

    /// <summary>
    /// fix-wave item 6 (whole-branch review Finding 9). Fix round 1 asked for an assertion on both legs and
    /// got <c>Assert.True(task.IsCompletedSuccessfully)</c>, which discriminates on the remote leg
    /// (<c>SendTo</c> only enqueues) but is TAUTOLOGICAL on the local one, where
    /// <c>PushThemeAsync</c> is <c>=&gt; Task.CompletedTask</c> by construction — an assertion that
    /// reads as coverage on a leg where no implementation of that body could fail it.
    ///
    /// <para>The shared property that DOES discriminate on both legs is the one the bar's own
    /// lifecycle actually depends on: <c>a theme push may arrive at any point in a channel's life,
    /// including BEFORE ConnectAsync has returned, and must neither throw nor disturb the channel</c>.
    /// That window is real and narrow — <c>ComponentBarHost.ApplyCoreAsync</c> adds a channel to
    /// <c>_channels</c> (making it visible to <c>OnThemeChanged</c>, which runs on the UI thread)
    /// several lines BEFORE it awaits <c>ConnectAsync</c>, so a theme switch landing inside a connect
    /// pushes into a channel that has no instance bound yet. An implementation on either leg that
    /// assumed connect-state — dereferencing a cached instance id, or resetting the state cache on a
    /// push — fails here, and fails identically on both. Spec §7's "identical assertions" is then met
    /// by something with teeth rather than by a shared tautology.</para>
    /// </summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task Pushing_a_theme_reaches_a_remote_peer_as_a_ThemePush_envelope(string kind)
    {
        var inst = StackInstance("/Downloads");
        var (ch, scope) = Make(kind, inst);
        using (scope)
        await using (ch)
        {
            var argb = new Dictionary<string, string> { ["Bevel.Brush.TaskbarBackground"] = "#FFD4D0C8" };

            // (1) BEFORE connect — the bar's real interleaving. Must not throw, on either leg.
            var early = ch.PushThemeAsync(argb, revision: 4, scale: 1.5, CancellationToken.None);
            Assert.True(early.IsCompletedSuccessfully);   // never blocks a theme switch on a component
            await early;

            // (2) And the channel is undisturbed by it: connect still returns THIS instance's own
            // state, with its own settings. Discriminating on both legs — a push that cleared or
            // rebound the channel's state fails here whichever implementation did it.
            var state = await ch.ConnectAsync(inst, CancellationToken.None);
            Assert.Equal(inst.InstanceId, state.InstanceId);
            Assert.Equal("/Downloads", state.Values["folder"]);
            Assert.False(state.Inert);

            // (3) A second push, now connected, behaves the same way — and carries a DIFFERENT
            // scale (stacks-switchover Task 4), so a bug that hardcoded or coalesced scale away
            // cannot hide behind the first push's value happening to already be right.
            var task = ch.PushThemeAsync(argb, revision: 5, scale: 2.0, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);
            await task;

            if (scope is RemoteScope remote)
            {
                // Additional, STRONGER evidence for the remote leg only: the envelope actually
                // reaches the peer over a real socket, with every field intact. More assertions on
                // one leg is fine; the point Finding 5 raised is a leg with none at all.
                // The FIRST downstream envelope is the pre-connect push at revision 4 — proving (1)
                // was really delivered, not merely swallowed without throwing.
                var env = remote.TryReceiveDownstream(TimeSpan.FromSeconds(5));
                Assert.NotNull(env);
                Assert.Equal(ComponentEnvelope.PayloadOneofCase.Theme, env!.PayloadCase);
                Assert.Equal("#FFD4D0C8", env.Theme.Argb["Bevel.Brush.TaskbarBackground"]);
                Assert.Equal(4u, env.Theme.Revision);
                Assert.Equal(1.5, env.Theme.Scale);

                var second = remote.TryReceiveDownstream(TimeSpan.FromSeconds(5));
                Assert.NotNull(second);
                Assert.Equal(ComponentEnvelope.PayloadOneofCase.Theme, second!.PayloadCase);
                Assert.Equal(5u, second.Theme.Revision);
                Assert.Equal(2.0, second.Theme.Scale);
            }
            else if (ch is LocalComponentChannel local)
            {
                // Stacks-switchover Task 4: the genuinely-discriminating counterpart for the LOCAL
                // leg (see this method's own doc on why "did not throw" alone is tautological here).
                // LocalComponentChannel.LastPushed is the accessor this leg needs to exist AT ALL for
                // "the local leg received the scale" to be a checkable claim — delete the assignment
                // inside PushThemeAsync and THIS assertion fails, on this leg only.
                Assert.Equal(2.0, local.LastPushed!.Value.Scale);
                Assert.Equal(5, local.LastPushed!.Value.Revision);
            }
        }
    }

    /// <summary>
    /// Task 2 (bevel-k3pr), Step 1.5: a component publishing its OWN accessible name must have it
    /// observable through <c>ConnectAsync</c>'s returned state on BOTH the local and the remote leg
    /// — the defect this task closes is <c>ComponentSlot.Live</c> always announcing
    /// <c>type.DisplayName</c> regardless of what the instance itself published.
    ///
    /// <para>This discriminates genuinely on both legs, not trivially (see this class's own
    /// <see cref="Pushing_a_theme_reaches_a_remote_peer_as_a_ThemePush_envelope"/> doc on why that
    /// matters): on the LOCAL leg, breaking <c>Make</c>'s forwarding of <paramref name="kind"/>'s
    /// published <c>ComponentState</c> — e.g. reverting to the unconditional folder-only
    /// construction — makes <c>state.AccessibleName</c> null and this assertion fails. On the
    /// REMOTE leg, removing <c>RemoteComponentChannel.HandleState</c>'s mapping of
    /// <c>StatePublish.AccessibleName</c> onto <c>ComponentState.AccessibleName</c> has the
    /// identical effect — verified by temporarily deleting each path in turn and watching this
    /// theory fail on exactly the leg whose path was removed, and only that leg.</para>
    /// </summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task A_components_published_accessible_name_is_observable_on_either_channel_leg(string kind)
    {
        var inst = StackInstance("/Downloads");
        var published = new ComponentState(inst.InstanceId, new Dictionary<string, string>(), Inert: false,
            AccessibleName: "Downloads", Tooltip: "/Users/x/Downloads");
        var (ch, scope) = Make(kind, inst, publish: published);
        using (scope)
        await using (ch)
        {
            var state = await ch.ConnectAsync(inst, CancellationToken.None);
            Assert.Equal("Downloads", state.AccessibleName);
            Assert.Equal("/Users/x/Downloads", state.Tooltip);
        }
    }

    /// <summary>
    /// The negative half of the conformance pair above, on the SAME two legs: a component that
    /// publishes NEITHER field must round-trip as null (not empty string) on both — which is what
    /// lets <c>ComponentSlot.ApplyIdentity</c> fall back to the manifest DisplayName (Review Focus
    /// 4) rather than seeing a published-but-empty name. Genuinely discriminating on the remote leg
    /// specifically: proto3 `optional` presence (<c>HasAccessibleName</c>/<c>HasTooltip</c>) is what
    /// RemoteComponentChannel.HandleState must check — mapping the plain field unconditionally would
    /// still read back as <c>""</c>, not null, and this assertion is what would catch that.
    /// </summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task A_component_publishing_neither_field_round_trips_as_null_not_empty_on_either_leg(string kind)
    {
        var inst = StackInstance("/Downloads");
        var published = new ComponentState(inst.InstanceId, new Dictionary<string, string>(), Inert: false);
        var (ch, scope) = Make(kind, inst, publish: published);
        using (scope)
        await using (ch)
        {
            var state = await ch.ConnectAsync(inst, CancellationToken.None);
            Assert.Null(state.AccessibleName);
            Assert.Null(state.Tooltip);
        }
    }

    /// <summary>
    /// Stacks-switchover Task 6b (bevel-gfsi), the §2.1 one: a component must be TOLD its surface's
    /// shared-memory slot, region file and device size, because every one of them is a bar decision
    /// and <c>SurfaceHost.TryAcceptFrame</c> / <c>SurfaceFrameReader</c> refuse anything else. Before
    /// this message the only way to learn the slot was an injected delegate over the bar's own
    /// <c>SurfaceHost</c> — which made the surface primitive built-in-only.
    ///
    /// <para>Identical assertions on both legs, per §7, on the observable property that actually
    /// matters (the assignment ARRIVED, field for field) rather than on "did not throw" — the local
    /// leg reads it back through <c>LocalComponentChannel.LastAssigned</c>, the same capture pattern
    /// <c>LastPushed</c>/<c>LastInput</c> established for exactly this problem; the remote leg reads
    /// the envelope off a real socket. Genuinely discriminating on both, verified by breaking each in
    /// turn: delete <c>LastAssigned = assignment;</c> and the local leg fails; delete
    /// <c>RemoteComponentChannel.AssignSurfaceAsync</c>'s <c>_bus.SendTo</c> and the remote leg
    /// fails.</para>
    /// </summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task A_surface_assignment_reaches_a_remote_peer_and_is_observable_locally(string kind)
    {
        var inst = StackInstance("/Downloads");
        var (ch, scope) = Make(kind, inst);
        using (scope)
        await using (ch)
        {
            await ch.ConnectAsync(inst, CancellationToken.None);

            var assignment = new Bevel.Taskbar.Components.SurfaceAssignment(
                inst.InstanceId, "previews", Slot: 4, RegionPath: "/tmp/bevel-previews-320x98.sfb",
                MaxBgraBytes: 320 * 98 * 4, DeviceWidth: 320, DeviceHeight: 98, Revision: 6);
            var task = ch.AssignSurfaceAsync(assignment, CancellationToken.None);
            Assert.True(task.IsCompletedSuccessfully);   // never blocks the bar on a component
            await task;

            if (scope is RemoteScope remote)
            {
                // The first downstream envelope: nothing else was pushed in this test.
                var env = remote.TryReceiveDownstream(TimeSpan.FromSeconds(5));
                Assert.NotNull(env);
                Assert.Equal(ComponentEnvelope.PayloadOneofCase.Surface, env!.PayloadCase);
                Assert.Equal(inst.InstanceId, env.Surface.InstanceId);
                Assert.Equal("previews", env.Surface.PrimitiveKey);
                Assert.Equal(4u, env.Surface.Slot);
                Assert.Equal("/tmp/bevel-previews-320x98.sfb", env.Surface.RegionPath);
                Assert.Equal(320 * 98 * 4, env.Surface.MaxBgraBytes);
                Assert.Equal(320u, env.Surface.DeviceWidth);
                Assert.Equal(98u, env.Surface.DeviceHeight);
                // Fix round 1, finding 1: the revision is what lets a component reject a stale
                // assignment, so losing it on the wire would silently restore a permanent stall.
                Assert.Equal(6u, env.Surface.Revision);
            }
            else
            {
                var local = Assert.IsType<LocalComponentChannel>(ch);
                Assert.Equal(assignment, local.LastAssigned);
            }
        }
    }

    /// <summary>
    /// Stacks-switchover Task 6b (bevel-pka3, bevel-kn5g): the component→bar direction of the same
    /// channel — one envelope, two request kinds. Both must surface through
    /// <c>RequestReceived</c> mapped onto the closed <see cref="ComponentRequest"/> hierarchy, on
    /// BOTH legs, with identical assertions.
    ///
    /// <para>Discriminating on both legs: on the remote leg, deleting
    /// <c>RemoteComponentChannel.HandleRequest</c>'s <c>RequestReceived?.Invoke</c> (or its mapping
    /// of either oneof case) fails here; on the local leg, deleting
    /// <c>LocalComponentChannel.Request</c>'s own <c>RequestReceived?.Invoke</c> does.</para>
    /// </summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task Both_request_kinds_surface_through_RequestReceived_on_either_leg(string kind)
    {
        var inst = StackInstance("/Downloads");
        var (ch, scope) = Make(kind, inst);
        using (scope)
        await using (ch)
        {
            await ch.ConnectAsync(inst, CancellationToken.None);

            var seen = new List<Bevel.Taskbar.Components.ComponentRequest>();
            var arrived = new SemaphoreSlim(0);
            ch.RequestReceived += r =>
            {
                lock (seen) seen.Add(r);
                arrived.Release();
            };

            if (scope is RemoteScope remote)
            {
                remote.PublishRequest(inst.InstanceId, "grid");
                remote.PublishRequest(inst.InstanceId, "previews", width: 316, height: 102);
            }
            else
            {
                var local = Assert.IsType<LocalComponentChannel>(ch);
                Assert.True(local.Request(new DismissFlyoutRequest(inst.InstanceId, "grid")));
                Assert.True(local.Request(
                    new IntrinsicSizeRequest(inst.InstanceId, "previews", 316, 102)));
            }

            Assert.True(await arrived.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(await arrived.WaitAsync(TimeSpan.FromSeconds(5)));

            lock (seen)
            {
                var dismiss = Assert.IsType<DismissFlyoutRequest>(
                    seen.Single(r => r is DismissFlyoutRequest));
                Assert.Equal(inst.InstanceId, dismiss.InstanceId);
                Assert.Equal("grid", dismiss.PrimitiveKey);

                var resize = Assert.IsType<IntrinsicSizeRequest>(
                    seen.Single(r => r is IntrinsicSizeRequest));
                Assert.Equal(inst.InstanceId, resize.InstanceId);
                Assert.Equal("previews", resize.PrimitiveKey);
                Assert.Equal(316, resize.Width);
                Assert.Equal(102, resize.Height);
            }
        }
    }

    /// <summary>
    /// The SECURITY half, on both legs with identical assertions: a component cannot dismiss another
    /// instance's flyout. DISCRIMINATION, not a blanket drop — the wrong-instance request is refused
    /// AND the channel's own identical request still arrives, in the same test, so a channel that
    /// simply dropped every request would fail here.
    ///
    /// <para>Why BOTH legs need it. For a remote peer the bus already refuses this
    /// (<c>ComponentBusAuthTests</c> covers that independently), and this asserts the channel's own
    /// re-check — the two run in different processes in some configurations. For a BUILT-IN there is
    /// no bus at all, so <c>LocalComponentChannel</c>'s check is the ONLY one, and without it a
    /// built-in would hold a capability no third party has: exactly the privileged shortcut spec
    /// §2.1 forbids (§5.1 licenses in-process BINDING, not in-process authority).</para>
    /// </summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task A_request_naming_another_instance_is_refused_while_its_own_still_arrives(string kind)
    {
        var inst = StackInstance("/Downloads");
        var (ch, scope) = Make(kind, inst);
        using (scope)
        await using (ch)
        {
            await ch.ConnectAsync(inst, CancellationToken.None);

            var seen = new List<Bevel.Taskbar.Components.ComponentRequest>();
            var arrived = new SemaphoreSlim(0);
            ch.RequestReceived += r =>
            {
                lock (seen) seen.Add(r);
                arrived.Release();
            };

            const string Other = "somebody-elses-instance";
            if (scope is RemoteScope remote)
            {
                remote.PublishRequest(Other, "grid");            // refused
                remote.PublishRequest(inst.InstanceId, "grid");  // the positive control
            }
            else
            {
                var local = Assert.IsType<LocalComponentChannel>(ch);
                Assert.False(local.Request(new DismissFlyoutRequest(Other, "grid")));
                Assert.True(local.Request(new DismissFlyoutRequest(inst.InstanceId, "grid")));
            }

            // Waiting for the LEGITIMATE one also pins the moment by which the refused one would
            // have arrived had it been accepted.
            Assert.True(await arrived.WaitAsync(TimeSpan.FromSeconds(5)));

            lock (seen)
            {
                Assert.Single(seen);
                Assert.Equal(inst.InstanceId, seen[0].InstanceId);
            }
        }
    }

    /// <summary>bevel-aop4: naming the files a press would drag works the same from either leg, and only
    /// for the component's own instance.</summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task A_drag_payload_arrives_whole_and_only_for_its_own_instance(string kind)
    {
        var inst = StackInstance("/Downloads");
        var (ch, scope) = Make(kind, inst);
        using (scope)
        await using (ch)
        {
            await ch.ConnectAsync(inst, CancellationToken.None);
            var seen = new List<Bevel.Taskbar.Components.ComponentRequest>();
            var arrived = new SemaphoreSlim(0);
            ch.RequestReceived += r => { lock (seen) seen.Add(r); arrived.Release(); };

            if (scope is RemoteScope remote)
            {
                var at = new SurfacePosition { X = 12, Y = 34 };
                remote.PublishDragPayload("somebody-elses-instance", "previews", at, "/a");
                remote.PublishDragPayload(inst.InstanceId, "previews", null, "/a");   // answers no press
                remote.PublishDragPayload(inst.InstanceId, "previews", at, "/a", "/b");
            }
            else
            {
                var local = Assert.IsType<LocalComponentChannel>(ch);
                var at = new SurfacePoint(12, 34);
                Assert.False(local.Request(new DragPayloadRequest("somebody-elses-instance", "previews", at, ["/a"])));
                Assert.True(local.Request(new DragPayloadRequest(inst.InstanceId, "previews", at, ["/a", "/b"])));
            }

            Assert.True(await arrived.WaitAsync(TimeSpan.FromSeconds(5)));
            lock (seen)
            {
                var drag = Assert.IsType<DragPayloadRequest>(Assert.Single(seen));
                Assert.Equal((inst.InstanceId, "previews"), (drag.InstanceId, drag.PrimitiveKey));
                Assert.Equal(new SurfacePoint(12, 34), drag.Position);
                Assert.Equal(["/a", "/b"], drag.Paths);
            }
        }
    }

    /// <summary>bevel-7ad3: hover travels both ways on either leg.</summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task Hover_input_reaches_the_component_and_its_tip_comes_back(string kind)
    {
        var inst = StackInstance("/Downloads");
        var (ch, scope) = Make(kind, inst);
        using (scope)
        await using (ch)
        {
            await ch.ConnectAsync(inst, CancellationToken.None);
            var arrived = new TaskCompletionSource<Bevel.Taskbar.Components.ComponentRequest>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            ch.RequestReceived += r => arrived.TrySetResult(r);

            await ch.SendAsync(
                new ComponentInput(inst.InstanceId, "previews", "pointer-moved", new SurfacePoint(3, 4)),
                CancellationToken.None);
            if (scope is RemoteScope remote)
            {
                var got = remote.TryReceiveDownstream(TimeSpan.FromSeconds(5))?.Input;
                Assert.Equal(("pointer-moved", 3, 4), (got?.Kind, got?.Position.X, got?.Position.Y));
                remote.PublishTip(inst.InstanceId, "previews", "a.png");
            }
            else
            {
                var local = Assert.IsType<LocalComponentChannel>(ch);
                Assert.Equal(("pointer-moved", new SurfacePoint(3, 4)),
                    (local.LastInput!.Kind, local.LastInput.Position!.Value));
                Assert.True(local.Request(new SurfaceTipRequest(inst.InstanceId, "previews", "a.png")));
            }
            Assert.Equal(new SurfaceTipRequest(inst.InstanceId, "previews", "a.png"),
                await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Theory]
    [MemberData(nameof(Channels))]
    public async Task Disposing_twice_is_safe(string kind)
    {
        var inst = StackInstance("/Downloads");
        var (ch, scope) = Make(kind, inst);
        using (scope)
        {
            await ch.DisposeAsync();
            await ch.DisposeAsync();
        }
    }

    [Fact]
    public void The_stack_manifest_is_valid_and_multi_instance()
    {
        var m = StackComponentManifest.Create();
        Assert.True(ManifestValidator.Validate(m).IsValid);
        Assert.True(m.MultiInstance);
        Assert.Equal(TaskbarComponentTypes.Stack, m.Id);
        Assert.Contains(m.SettingsSchema, f => f.Key == "folder");
    }
}
