using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using Bevel.Core.Components;
using Bevel.Pal.Abstractions;
using Bevel.UI;

namespace Bevel.Taskbar.Components;

/// <summary>
/// The Downloads stack as a REAL component — the proof that the component contract can express the
/// shell's own flagship bar item without growing a privileged shortcut for it (spec §2.1).
///
/// <para><b>Everything goes through the third-party path.</b> This is a built-in: it runs inside the
/// taskbar process and could, in principle, hand the bar a <c>StackFlyoutView</c> and be done. It
/// deliberately does not. The glyph, the attention cue, the flyout and the "Open folder" row are
/// declared primitives the BAR renders with the bar's own themed controls (so a theme or colourway
/// switch recolours them for free); the per-instance accessible name and tooltip travel as
/// <see cref="ComponentState"/>; the preview grid is rasterized to BGRA and shipped through this
/// surface's <c>SurfaceFrameBuffer</c> — a memory-mapped region the bar then maps READ-ONLY and
/// reads back, in this same process. That round trip is not waste; it is the point. If the stack can
/// be built this way, a third-party component can be built this way, and nothing about the stack's
/// being first-party is load-bearing.</para>
///
/// <para><b>What it owns.</b> One <see cref="StackViewModel"/> per instance, with its own
/// <see cref="IconLoader"/>/<see cref="PreviewLoader"/> pair — per-instance deliberately, so two
/// stacks never evict each other's cell images (<c>StacksViewModel</c>'s own note), and one
/// <c>SurfaceFrameBuffer</c> sized for the device size the bar last pushed a scale for.</para>
///
/// <para><b>Threading.</b> Three jobs, three homes:</para>
/// <list type="bullet">
/// <item><b>Enumeration and thumbnail decode</b> stay where <see cref="StackViewModel"/> already put
/// them: off-thread, marshalling only the item rebuild back (bevel-gs8l).</item>
/// <item><b>Rasterization</b> must be on the UI thread, because Avalonia asserts thread access in
/// <c>AvaloniaObject</c>'s constructor — building a control tree anywhere else throws "Call from
/// invalid thread" (measured). It runs as a POSTED, COALESCED dispatcher job: at most one repaint is
/// ever queued, so a folder changing in a storm cannot flood the dispatcher, and the job that
/// eventually runs paints the newest state rather than working through a backlog. Same discipline,
/// and the same clear-the-mark-before-the-work ordering, as
/// <c>ComponentBarHost.PostBlitFor</c>.</item>
/// <item><b>Shared-memory write and the FrameReady fan-out</b> go back OFF the UI thread, which is
/// both cheaper there and the honest rehearsal of the remote path: the bar's handler is documented to
/// arrive on the bus poller thread, and here it genuinely arrives on a pool thread.</item>
/// </list>
///
/// <para><b>Failure is this component's own problem, never the bar's</b> (spec §6). Every callback the
/// bar can reach — input, state publication, paint, publish — is wrapped, and the folder going away
/// mid-session degrades to an honest empty grid (<see cref="StackGridPainter"/>'s empty state) because
/// <see cref="StackViewModel.RecentEntries"/> already answers a deleted or unreadable folder with an
/// empty list rather than an exception.</para>
/// </summary>
public sealed class StackComponent : IComponentChannel
{
    private static readonly IReadOnlyDictionary<string, string> NoTokens =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private readonly string _instanceId;
    private readonly StackViewModel _viewModel;
    private readonly LocalComponentChannel _local;

    /// <summary>Serializes the SINGLE-WRITER half of the transport: the region swap, the frame
    /// numbering and <c>TryPublish</c> itself. Never held across an <c>await</c>, a dispatcher call,
    /// or any callback — <c>RaiseFrame</c> runs outside it, because it reaches
    /// <c>SurfaceHost</c>'s own lock.</summary>
    private readonly object _publishGate = new();

    /// <summary>Guards <see cref="_watchedItems"/>. Needed, not belt-and-braces: the list is rebuilt
    /// on the UI thread (<see cref="OnItemsChanged"/>, inside the view model's own dispatcher hop)
    /// while <see cref="DisposeAsync"/> walks it to unsubscribe from whichever thread tore the bar
    /// down — <c>ComponentBarHost.DisposeChannelsAsync</c> runs on the apply thread. A
    /// <see cref="List{T}"/> mutated under an iteration is the exact corruption class this plan's
    /// predecessor shipped four times. Nothing inside this monitor awaits or touches the
    /// dispatcher.</summary>
    private readonly object _watchGate = new();

    private readonly List<StackFileViewModel> _watchedItems = new();

    private SurfaceFrameBuffer? _region;
    private string? _regionPath;
    private int _regionBytes;
    private ulong _published;

    /// <summary>
    /// The bar's current <see cref="SurfaceAssignment"/> for this component's one surface — the slot
    /// every frame must name, the region file the pixels go in, the byte ceiling it was created
    /// with, and the device size the bar's bitmap really is (stacks-switchover Task 6b). Null until
    /// the bar sends one, which is strictly AFTER <c>ConnectAsync</c>: that is not an error state, it
    /// is the ordinary start of a surface's life, and the right response is to paint nothing
    /// publishable rather than to wait on a timer (which is what this field replaced).
    ///
    /// <para><b>Lock-free, and that is a fix not a flourish</b> (fix round 1, finding 2). This was
    /// written under <see cref="_publishGate"/> — the monitor <see cref="PublishFrame"/> holds across
    /// <c>SurfaceFrameBuffer.CreateOrOpen</c> and a ~0.5 MB <c>TryPublish</c> memcpy — while
    /// <see cref="AssignSurfaceAsync"/> is called from <c>ComponentBarHost.ApplyRequest</c> ON THE UI
    /// THREAD. So the UI thread could block on file creation and a half-megabyte copy, which
    /// CLAUDE.md forbids unqualified. A single reference, published with
    /// <see cref="Interlocked.CompareExchange(ref object, object, object)"/> and read with
    /// <see cref="Volatile.Read{T}(ref T)"/>, needs no monitor: <see cref="PublishFrame"/> snapshots
    /// it ONCE and uses that snapshot for the whole publish, so a newer assignment landing mid-copy
    /// cannot tear the geometry it is working to — it simply triggers the next repaint. The region
    /// swap, frame numbering and <c>TryPublish</c> stay under the gate, which is what they actually
    /// needed it for.</para>
    ///
    /// <para>A CAS rather than a plain write, because the write also has to REJECT a stale
    /// assignment (see <see cref="SurfaceAssignment.Revision"/>) and "compare the revision, then
    /// store" has to be one step — two concurrent pushes, which is exactly the race finding 1 is
    /// about, could otherwise both pass the comparison and the loser store last.</para>
    /// </summary>
    private SurfaceAssignment? _assignment;

    /// <summary>The intrinsic HEIGHT this component last told the bar it wanted (bevel-kn5g), or 0
    /// before the first request. Compared before every request so a repaint storm does not become a
    /// request storm: the height only changes when the item COUNT crosses a row boundary.</summary>
    private int _announcedHeight;

    private double _scale = 1.0;
    private IReadOnlyDictionary<string, string> _tokens = NoTokens;
    private int _focusedIndex = -1;
    private string? _focusedPath;   // UI thread. The focus follows the file when a refresh moves it.

    /// <summary>The cell under the pointer, or -1, and the name last sent for it. UI thread only.</summary>
    private int _hoveredIndex = -1;
    private string _announcedTip = "";
    private long _paintSeq;
    private int _repaintPending;
    private int _statePending;
    private int _syncState;
    private int _syncConcurrency;
    private int _peakSyncConcurrency;
    private int _disposed;

    /// <summary>
    /// The most enumerations this component has ever had running at once. <b>1 is the contract</b>
    /// (see <see cref="RequestSync"/>); 2 is what the single-flag version measured at, and is the
    /// value a regression would show. <c>internal</c> rather than private for the same reason
    /// <c>ComponentBarHost.BlitJobsPosted</c> and <c>StateApplyJobsPosted</c> are — a coalescing
    /// bound is only an assertion if something can observe it, and every other coalescing gate in
    /// this feature already exposes exactly such a counter.
    /// </summary>
    internal int PeakSyncConcurrency => Volatile.Read(ref _peakSyncConcurrency);

    /// <param name="instance">The placement this component serves. Its <c>folder</c> setting is the
    /// stack's folder, and its <c>InstanceId</c> is half of the surface key the bar reads frames
    /// under.</param>
    /// <remarks>
    /// <b>Stacks-switchover Task 6b removed this constructor's last two privileges.</b> It used to
    /// take an injected <c>Func&lt;string, uint?&gt; resolveSlot</c> over the bar's own
    /// <see cref="SurfaceHost"/> plus a 500 ms bounded retry, because nothing in the contract carried
    /// the shared-memory slot back to a component; and an <c>Action announceRegion</c>, because
    /// nothing carried a region name either. Both were options no third-party process has, which is
    /// what made the surface primitive built-in-only — the privileged shortcut spec §2.1 forbids.
    /// Both are now ordinary contract messages (<see cref="SurfaceAssignment"/>), so this component
    /// is wired exactly as a separate process would be: it is TOLD its slot, its region path and its
    /// device size, and it tells the bar what it wants (<see cref="ComponentRequest"/>).
    /// </remarks>
    public StackComponent(
        ComponentInstance instance,
        IAppEnvironment? appEnv,
        IIconProvider? icons,
        IThumbnailProvider? thumbnails,
        Action<string>? openFolder = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var folder = instance.Settings.GetValueOrDefault(StackComponentManifest.FolderSetting, "");
        if (string.IsNullOrWhiteSpace(folder))
            // Loud, and the bar already does the right thing with it: ApplyCoreAsync catches a
            // throwing factory and gives this instance the inert placeholder, costing its own slot
            // and nothing else. A stack with no folder configured has nothing it could honestly show.
            throw new ArgumentException(
                $"Stack component instance '{instance.InstanceId}' has no "
                + $"'{StackComponentManifest.FolderSetting}' setting.", nameof(instance));

        _instanceId = instance.InstanceId;

        // One IconLoader + one PreviewLoader for THIS stack: the per-instance runtime state spec §3.2
        // puts on the instance rather than the type, and the reason two stacks never evict each
        // other's cell images.
        var iconLoader = new IconLoader(icons);
        _viewModel = new StackViewModel(
            folder, appEnv, iconLoader, new PreviewLoader(iconLoader, thumbnails), openFolder);

        _local = new LocalComponentChannel(_ => Project(), OnInput);

        _viewModel.PropertyChanged += OnViewModelChanged;
        _viewModel.Items.CollectionChanged += OnItemsChanged;
    }

    /// <summary>The folder's display name — what this component publishes as its accessible name and
    /// tooltip, so a stack announces as "Downloads" rather than as the type's "Folder stack"
    /// (bevel-k3pr).</summary>
    public string Name => _viewModel.Name;

    public event Action<ComponentState>? StateChanged
    {
        add => _local.StateChanged += value;
        remove => _local.StateChanged -= value;
    }

    public event Action<SurfaceFrame>? FrameReady
    {
        add => _local.FrameReady += value;
        remove => _local.FrameReady -= value;
    }

    public event Action<ComponentRequest>? RequestReceived
    {
        add => _local.RequestReceived += value;
        remove => _local.RequestReceived -= value;
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public async Task<ComponentState> ConnectAsync(ComponentInstance instance, CancellationToken ct)
    {
        var state = await _local.ConnectAsync(instance, ct).ConfigureAwait(false);
        // First enumeration + first paint. Kicked, never awaited: ConnectAsync is on ApplyCoreAsync's
        // critical path and a slow or TCC-prompting folder must not hold the whole bar's apply.
        RequestSync();
        return state;
    }

    public Task SendAsync(ComponentInput input, CancellationToken ct) => _local.SendAsync(input, ct);

    public Task PushThemeAsync(
        IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
    {
        // Forwarded first so LastPushed records it: the conformance suite reads that back as the
        // local leg's proof it received the push, and wrapping the channel must not hide it.
        var forwarded = _local.PushThemeAsync(argb, revision, scale, ct);

        Volatile.Write(ref _tokens, argb ?? NoTokens);
        // VERBATIM — no clamp, no sign check, no NaN substitution (fix round 1). An earlier version
        // clamped this to [0.5, 8.0] to stop `width * height * 4` overflowing in EnsureRegion, which
        // traded one silent failure for a worse one: SurfaceHost.DeviceSize clamps nothing, so for
        // any scale outside that range the bar's bitmap and this component's buffer were sized from
        // DIFFERENT scales, and SurfaceFrameReader's size-checked read then refused every frame with
        // nothing logged anywhere. Agreement with the bar is the property that matters, and it only
        // holds if both sides evaluate the same expression on the same input. The overflow is now
        // refused where it can be loud (StackGridPainter.MaxFrameBytes) and guarded in 64-bit
        // arithmetic where it would actually wrap (EnsureRegion).
        Volatile.Write(ref _scale, scale);

        // Repaint on EVERY push, not only on a scale change: a theme or colourway switch changes the
        // tokens the grid paints with, and a surface gets no automatic recolouring (spec §3.3). The
        // coalescing in RequestRepaint is what keeps that cheap. A SCALE change additionally MUST
        // repaint, because SurfaceHost has just rebuilt its bitmap at the new device size and the
        // old-size frames it already holds are refused from here on.
        RequestRepaint();
        return forwarded;
    }

    /// <summary>
    /// The bar has told this component which slot, region file and device size its surface has
    /// (stacks-switchover Task 6b). Everything that used to come from an injected
    /// <c>Func&lt;string, uint?&gt;</c> over the bar's own <see cref="SurfaceHost"/> — plus a 500 ms
    /// bounded retry for the fact that the slot does not exist until after <c>ConnectAsync</c> —
    /// arrives here instead, through the same message a third-party process receives over the bus.
    ///
    /// <para><b>Receiving one is a REPAINT signal</b>, and that is what replaces the retry: the
    /// component's first paint happens before any assignment exists, so its frame is correctly
    /// dropped (there is no legal slot to name and no region to write), and THIS is the event that
    /// produces a frame the bar can accept. Same for a re-assignment after a scale change or an
    /// accepted resize: the geometry moved, so the old pixels are unpublishable and a fresh paint is
    /// the only correct answer.</para>
    ///
    /// <para><b>A STALE assignment is detected and dropped</b> (fix round 1, finding 1). The bar
    /// pushes from two unordered places — the apply's post-hop fan-out on a pool thread, and an
    /// accepted resize on the UI thread — and a stale one winning that race used to be a PERMANENT,
    /// silent stall: the component kept painting at its content size, the bar's bitmap had the other
    /// size, every frame was refused by design, and nothing re-triggered the round trip because this
    /// component only reports an intrinsic size it has not already reported. The revision comparison
    /// below is what makes that detectable rather than survivable, and the drop is LOGGED, because a
    /// race that resolves silently is a race nobody will find the next time it matters.</para>
    ///
    /// <para>Forwarded to <see cref="LocalComponentChannel"/> first so <c>LastAssigned</c> records
    /// it — the conformance suite reads that back as this leg's proof the bar delivered one, and
    /// wrapping the channel must not hide it. Note it records what the bar SENT, which is correct
    /// even for an assignment this component then rejects as stale.</para>
    ///
    /// <para>Takes NO lock: see <see cref="_assignment"/>'s own doc. This runs on the UI thread in
    /// production, and the gate it used to take is held across file creation and a half-megabyte
    /// copy.</para>
    /// </summary>
    public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct)
    {
        var forwarded = _local.AssignSurfaceAsync(assignment, ct);

        // Only this component's own surface: the bar addresses assignments per (instance, primitive),
        // but a wrong key would otherwise have this component painting for a primitive it does not
        // own. Dropped rather than thrown — bar input must not fault a component (spec §6).
        if (assignment is null
            || !string.Equals(assignment.InstanceId, _instanceId, StringComparison.Ordinal)
            || !string.Equals(assignment.PrimitiveKey, StackComponentManifest.PreviewsKey, StringComparison.Ordinal))
            return forwarded;

        while (true)
        {
            var current = Volatile.Read(ref _assignment);
            if (current is not null && assignment.Revision <= current.Revision)
            {
                // Not an error anywhere: two correct bar-side pushes raced. Logged because the
                // alternative — dropping it quietly — is how finding 1 stayed invisible until
                // somebody probed the pixels.
                TaskbarLog.InfoOffThread(   // UI thread: ApplyRequest calls us (round 4, finding O)
                    $"stack component {_instanceId}: dropped a stale surface assignment "
                    + $"(revision {assignment.Revision} is not newer than {current.Revision}); "
                    + "keeping the newer geometry");
                return forwarded;
            }
            if (Interlocked.CompareExchange(ref _assignment, assignment, current) == current) break;
        }

        // Fix round 1, finding 1 — the second half, and the one a full-solution run caught that the
        // per-project run did not. The geometry the bar has just named may DISAGREE with what this
        // component's content needs, and the commonest way that happens is pure ordering: the
        // component's first paint reports its height before SurfaceHost.CreateView has run, so
        // TryResize finds no surface and silently declines, and then the apply's fan-out delivers the
        // manifest's declared size. Clearing the latch here means the repaint below RE-REPORTS the
        // height, which restarts the round trip against a bar that now definitely has the surface.
        //
        // Clearing it on the publish-side mismatch alone was NOT enough: that path has no repaint of
        // its own, so it needed some LATER unrelated trigger (a thumbnail landing, a focus move) to
        // re-ask — and a quiet one-file folder produces none, which is exactly how the stall came
        // back under load. Doing it here needs no external trigger.
        //
        // This cannot loop: a repaint is only ever triggered by an INCOMING assignment, and the bar
        // only sends one when something actually changed (TryResize returns null for a no-change
        // request, and PushAssignment is not called for null). So the worst case is one extra
        // request per assignment, which then settles.
        Volatile.Write(ref _announcedHeight, 0);

        RequestRepaint();   // the "you may publish now" signal; posts to the dispatcher
        return forwarded;
    }

    // ── Published state ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// This component's state: the folder's name as both accessible name and tooltip (the two
    /// explicit <see cref="ComponentState"/> members, not reserved dictionary keys), and the attention
    /// cue's boolean. Values are keyed by the manifest's own primitive keys, so a published value can
    /// only ever land on the primitive it was meant for.
    /// </summary>
    private ComponentState Project() => new(
        _instanceId,
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // "true"/"false": PrimitiveRenderer.IsTruthy is bool.TryParse, the one definition of
            // truthy in the vocabulary. Anything else would hide the cue rather than throw, which is
            // a silent bug — so the literal spelling matters.
            [StackComponentManifest.AttentionKey] = _viewModel.HasNew ? "true" : "false",
            // The focused cell's name, for the surface's accessible name (bevel-km83). Everything in
            // the grid is painted pixels, so this string is the ONLY thing assistive technology can
            // learn about where the focus cursor is — without it a blind user arrows across the grid
            // and launches a file with no idea which one. Position included because a painted grid
            // offers no other way to tell how far through it you are.
            [StackComponentManifest.PreviewsKey] = FocusedCellName(),
        },
        Inert: false,
        AccessibleName: _viewModel.Name,
        Tooltip: _viewModel.Name);

    /// <summary>
    /// What the surface should announce right now: the focused cell's filename and its position, or
    /// an empty string when nothing is focused — empty rather than a substitute, because the bar's
    /// own fallback is the manifest's declared name ("Recent items"), which is the honest thing to
    /// say when the cursor is not on a cell. An empty folder likewise announces the declared name
    /// rather than inventing a cell.
    /// </summary>
    private string FocusedCellName()
    {
        var items = _viewModel.Items;
        var index = Volatile.Read(ref _focusedIndex);
        if (index < 0 || index >= items.Count) return "";
        return $"{items[index].Name} ({index + 1} of {items.Count})";
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // HasNew is the only published field that changes: Name is fixed for the life of the
        // instance, and FolderIcon feeds the legacy bitmap path this component does not use.
        if (e.PropertyName == nameof(StackViewModel.HasNew)) RequestPublishState();
    }

    /// <summary>
    /// Runs on the UI thread: <see cref="StackViewModel"/> rebuilds Items inside its own InvokeAsync
    /// hop. Fix round 1: handles the change INCREMENTALLY rather than re-walking the whole list per
    /// event — a refresh is one Reset plus up to <see cref="StackViewModel.MaxItems"/> Adds, so the
    /// previous unconditional rewatch did ~17 full passes (unsubscribing and re-subscribing every
    /// surviving cell each time) for one enumeration. No behaviour change; the subscription set is
    /// identical either way.
    /// </summary>
    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                Watch(e.NewItems);
                break;
            case NotifyCollectionChangedAction.Remove:
                Unwatch(e.OldItems);
                break;
            case NotifyCollectionChangedAction.Replace:
                Unwatch(e.OldItems);
                Watch(e.NewItems);
                break;
            case NotifyCollectionChangedAction.Move:
                break;   // same objects, same subscriptions
            default:
                // Reset carries no item lists, so this is the one action that has to re-derive the
                // whole set from the collection itself.
                RewatchItems();
                break;
        }
        var focused = -1;
        for (var i = 0; _focusedPath != null && i < _viewModel.Items.Count && focused < 0; i++)
            if (_viewModel.Items[i].FullPath == _focusedPath) focused = i;
        Volatile.Write(ref _focusedIndex, focused);
        RequestRepaint();
        RequestPublishState();   // the spoken name carries the file's position, which may have changed
    }

    private void Watch(System.Collections.IList? items)
    {
        if (items is null) return;
        lock (_watchGate)
            foreach (var item in items)
                if (item is StackFileViewModel cell)
                {
                    cell.PropertyChanged += OnItemChanged;
                    _watchedItems.Add(cell);
                }
    }

    private void Unwatch(System.Collections.IList? items)
    {
        if (items is null) return;
        lock (_watchGate)
            foreach (var item in items)
                if (item is StackFileViewModel cell)
                {
                    cell.PropertyChanged -= OnItemChanged;
                    _watchedItems.Remove(cell);
                }
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A cell's thumbnail landing is the single most common repaint trigger — ~16 items x 2
        // properties per refresh — which is exactly why the repaint is coalesced rather than
        // per-event.
        if (e.PropertyName is nameof(StackFileViewModel.PreviewSource)
                           or nameof(StackFileViewModel.HasContentPreview))
            RequestRepaint();
    }

    /// <summary>Re-subscribes to the current cells' property changes, under
    /// <see cref="_watchGate"/> because teardown walks the same list from another thread.</summary>
    private void RewatchItems()
    {
        lock (_watchGate)
        {
            foreach (var item in _watchedItems) item.PropertyChanged -= OnItemChanged;
            _watchedItems.Clear();
            foreach (var item in _viewModel.Items)
            {
                item.PropertyChanged += OnItemChanged;
                _watchedItems.Add(item);
            }
        }
    }

    /// <summary>
    /// Queues ONE state publication. Coalesced for Review Focus 1's reason, matching
    /// <c>ComponentBarHost.OnStateChanged</c>: a folder churning in a storm must not post a
    /// dispatcher job per event. The mark is set OUTSIDE the job that clears it so a throwing
    /// <c>Post</c> cannot freeze this component's state forever.
    /// </summary>
    private void RequestPublishState()
    {
        if (IsDisposed) return;
        if (Interlocked.Exchange(ref _statePending, 1) == 1) return;
        try
        {
            Dispatcher.UIThread.Post(PublishStateNow);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _statePending, 0);
            TaskbarLog.Swallowed($"stack component state post {_instanceId}", ex);
        }
    }

    private void PublishStateNow()
    {
        Interlocked.Exchange(ref _statePending, 0);   // cleared BEFORE the work, same as the host's
        if (IsDisposed) return;
        try { _local.Publish(Project()); }
        catch (Exception ex) { TaskbarLog.Swallowed($"stack component state {_instanceId}", ex); }
    }

    // ── Input ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// One semantic input event from the bar. Marshalled to the UI thread before anything reads
    /// <see cref="StackViewModel.Items"/> (an <c>ObservableCollection</c> the view model only ever
    /// mutates there) and wrapped whole, because for a REMOTE component this arrives on the bus
    /// poller thread and spec §6 does not allow one component's handler to take the bar down.
    /// </summary>
    private void OnInput(ComponentInput input)
    {
        if (input is null || IsDisposed) return;
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                try { HandleInput(input); }
                catch (Exception ex) { TaskbarLog.Swallowed($"stack component input {input.PrimitiveKey}", ex); }
            });
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"stack component input post {input.PrimitiveKey}", ex);
        }
    }

    private void HandleInput(ComponentInput input)
    {
        if (IsDisposed) return;
        switch (input.PrimitiveKey)
        {
            case StackComponentManifest.FlyoutKey when input.Kind == "tapped":
                // Opening the flyout is the stack's "seen + refresh" signal — exactly what the legacy
                // flyout's own open did (RefreshAsync clears HasNew), which is why a watcher-driven
                // change sets the cue but does NOT silently re-enumerate behind the user's back.
                _viewModel.MarkSeen();
                RequestSync();
                break;

            case StackComponentManifest.OpenFolderKey when input.Kind == "tapped":
                _viewModel.OpenFolderCommand.Execute(null);
                RequestDismissFlyout();
                break;

            case StackComponentManifest.PreviewsKey:
                HandleSurfaceInput(input);
                break;
        }
    }

    private void HandleSurfaceInput(ComponentInput input)
    {
        var count = _viewModel.Items.Count;

        switch (input.Kind)
        {
            case "pressed" when input.Position is { } position:
            {
                // This press may become a drag: name the file now, before the pointer moves.
                var index = CellAt(position, count);
                if (index < 0) return;
                _local.Request(new DragPayloadRequest(
                    _instanceId, StackComponentManifest.PreviewsKey, position,
                    [_viewModel.Items[index].FullPath]));
                break;
            }

            case "tapped" when input.Position is { } position:
            {
                var index = CellAt(position, count);
                if (index < 0) return;
                SetFocus(index);
                OpenCell(index);
                break;
            }

            case "tapped":
                // Positionless: a keyboard activation. "Activate whichever cell you consider focused"
                // — the component's own notion, because the bar cannot synthesize a coordinate for
                // "the third thumbnail" without learning cell geometry (spec §3.3).
                var focused = Volatile.Read(ref _focusedIndex);
                if (focused >= 0 && focused < count) OpenCell(focused);
                break;

            case "pointer-moved" when input.Position is { } position:
                SetHover(CellAt(position, count));
                break;

            case "pointer-left": SetHover(-1); break;

            case "focus-left": MoveFocus(-1, count); break;
            case "focus-right": MoveFocus(+1, count); break;
            case "focus-up": MoveFocusRow(-1, count); break;
            case "focus-down": MoveFocusRow(+1, count); break;
        }
    }

    private void SetHover(int index)
    {
        if (_hoveredIndex == index) return;
        _hoveredIndex = index;
        RequestRepaint();
    }

    /// <summary>Names the hovered file for the bar's tooltip: labels are cut off at two lines. Called
    /// from the paint, so a folder change under a still pointer renames it too.</summary>
    private void AnnounceTip()
    {
        var items = _viewModel.Items;
        var name = _hoveredIndex >= 0 && _hoveredIndex < items.Count ? items[_hoveredIndex].Name : "";
        if (name == _announcedTip) return;
        _announcedTip = name;
        _local.Request(new SurfaceTipRequest(_instanceId, StackComponentManifest.PreviewsKey, name));
    }

    /// <summary>The cell at a point in OUR painted space, or -1. The bar knows nothing else about the
    /// grid; the geometry lives in one place (<see cref="StackGridPainter.CellIndexAt"/>) with the
    /// painter that produced it.</summary>
    private int CellAt(SurfacePoint position, int count)
    {
        var (width, height) = StackGridPainter.DeviceSizeFor(count, Volatile.Read(ref _scale));
        return StackGridPainter.CellIndexAt(position, width, height, count);
    }

    /// <summary>
    /// Opens cell <paramref name="index"/>'s file AND asks the bar to dismiss the flyout
    /// (stacks-switchover Task 6b, bevel-pka3) — the parity behaviour the legacy flyout had, where
    /// <c>StackFileViewModel.Opened</c> told <c>StackFlyoutView</c>'s host to close the popup. Both
    /// halves matter: opening the file without the dismissal leaves the flyout hanging over the
    /// app that just launched, which is WORSE than the behaviour the component path replaces.
    ///
    /// <para>The dismissal is a REQUEST, not something this component does: the bar owns the
    /// <c>Flyout</c> (<c>PrimitiveRenderer</c> builds it), and that is exactly right — a component
    /// that could reach into bar controls would be a component that can repaint the bar's chrome
    /// out of skin. It names <c>FlyoutKey</c>, not <c>PreviewsKey</c>: the flyout to close is the
    /// one this surface lives INSIDE.</para>
    ///
    /// <para>The open runs first. A launch that throws is already swallowed inside
    /// <c>StackFileViewModel.OpenAsync</c>, so the dismissal is not conditional on it — the legacy
    /// path raised <c>Opened</c> after a failed launch too, and a flyout left open over a file that
    /// did not open is the worst of both.</para>
    /// </summary>
    private void OpenCell(int index)
    {
        _viewModel.Items[index].OpenCommand.Execute(null);
        RequestDismissFlyout();
    }

    /// <summary>Asks the bar to close the flyout it opened for this instance. Wrapped whole: this
    /// reaches <c>ComponentBarHost.OnRequest</c> inline on the local leg, and spec §6 does not let
    /// one component's callback take the bar down.</summary>
    private void RequestDismissFlyout()
    {
        if (IsDisposed) return;
        try
        {
            _local.Request(new DismissFlyoutRequest(_instanceId, StackComponentManifest.FlyoutKey));
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"stack component dismiss request {_instanceId}", ex);
        }
    }

    /// <summary>
    /// Tells the bar this surface's intrinsic height when the item count has changed the number of
    /// rows it needs (stacks-switchover Task 6b, bevel-kn5g). The legacy flyout auto-sized, so a
    /// two-file stack was a two-cell flyout; the manifest can only declare ONE intrinsic size, so
    /// shrinking to the content is necessarily a message rather than a painter change.
    ///
    /// <para>Only on an actual change — a repaint storm (16 thumbnails landing) must not become a
    /// request storm. Called on the UI thread from <see cref="PaintNow"/>, immediately BEFORE the
    /// paint, so the bar's rebuild (a posted job) and this component's next paint converge: the
    /// frame painted at the new size cannot be published until the matching assignment arrives, and
    /// the assignment triggers the repaint that lands.</para>
    /// </summary>
    private void RequestIntrinsicSize(int count)
    {
        var height = StackGridPainter.IntrinsicHeightFor(count);
        if (Volatile.Read(ref _announcedHeight) == height) return;
        Volatile.Write(ref _announcedHeight, height);
        try
        {
            _local.Request(new IntrinsicSizeRequest(
                _instanceId, StackComponentManifest.PreviewsKey,
                StackGridPainter.IntrinsicWidth, height));
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"stack component size request {_instanceId}", ex);
        }
    }

    /// <summary>Moves this component's own focus cursor and repaints so the move is VISIBLE — the
    /// focus ring is drawn into the pixels the component already owns, which is the whole reason the
    /// positionless kinds can work without the bar knowing anything about cells. A first arrow press
    /// with nothing focused lands on the first cell rather than doing nothing.</summary>
    private void MoveFocus(int delta, int count)
    {
        if (count <= 0) return;
        var focused = Volatile.Read(ref _focusedIndex);
        var next = focused < 0 ? (delta > 0 ? 0 : count - 1) : focused + delta;
        SetFocus(Math.Clamp(next, 0, count - 1));
    }

    /// <summary>Up and Down stay in their column. Past the first or last row they do nothing, except that
    /// Down into a last row too short for this column lands on its last cell.</summary>
    private void MoveFocusRow(int rows, int count)
    {
        var focused = Volatile.Read(ref _focusedIndex);
        if (focused < 0) { MoveFocus(rows, count); return; }
        var next = focused + rows * StackGridPainter.Columns;
        if (next >= count && focused / StackGridPainter.Columns < (count - 1) / StackGridPainter.Columns) next = count - 1;
        if (next >= 0 && next < count) SetFocus(next);
    }

    private void SetFocus(int index)
    {
        if (Volatile.Read(ref _focusedIndex) == index) return;
        Volatile.Write(ref _focusedIndex, index);
        _focusedPath = _viewModel.Items[index].FullPath;
        RequestRepaint();
        // The SIGHTED cue and the SPOKEN one move together (bevel-km83). The repaint redraws the
        // dotted focus rectangle; this republishes the focused cell's name as the surface's
        // accessible name, which is the only thing a screen reader can learn about a painted grid.
        // Both are coalesced, so arrowing across 16 cells costs 16 of each at most.
        RequestPublishState();
    }

    // ── Enumeration ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Requests a re-enumeration + repaint, with AT MOST ONE enumeration in flight and at most one
    /// more queued behind it.
    ///
    /// <para><b>Fix round 1 — the code now does what the comment always claimed.</b> This used to
    /// copy <see cref="RequestRepaint"/>'s single-flag idiom, clearing the mark at the top of the
    /// async method; measured, 40 interleaved taps produced 40 <see cref="SyncAsync"/> entries with
    /// peak concurrency 2, because clearing a flag before an <c>await</c> bounds nothing — the next
    /// request simply starts a second walk. The repaint path gets away with that shape because its
    /// work is SYNCHRONOUS inside one dispatcher job; an awaiting method needs a three-state gate
    /// instead. Of the two ways out (describe the real behaviour, or make the behaviour match), this
    /// takes the second: a directory enumeration per tap is real off-thread work over a folder that
    /// may be large or network-backed, and "one walk at a time, with one re-run owed" loses nothing —
    /// the re-run always re-enumerates, so no request is ever answered with stale data.</para>
    ///
    /// <para><b>Folder events deliberately do NOT come here.</b> <see cref="StackViewModel"/>'s
    /// watcher only sets <c>HasNew</c>; nothing re-enumerates on a filesystem event, so the "folder
    /// changing rapidly" path flows entirely through the STATE channel (itself coalesced twice: the
    /// view model only posts while the cue is clear, and <see cref="RequestPublishState"/> keeps one
    /// job pending). That is intended, and not only for cost: <see cref="StackViewModel.RefreshAsync"/>
    /// CLEARS <c>HasNew</c>, so a component that re-enumerated on every change would wipe its own
    /// attention cue before the user ever saw it. Enumeration is tied to the flyout opening, exactly
    /// as the legacy flyout tied it.</para>
    /// </summary>
    private void RequestSync()
    {
        if (IsDisposed) return;
        while (true)
        {
            var state = Volatile.Read(ref _syncState);
            if (state == SyncRunningAgain) return;   // a re-run is already owed; a second adds nothing
            var next = state == SyncIdle ? SyncRunning : SyncRunningAgain;
            if (Interlocked.CompareExchange(ref _syncState, next, state) != state) continue;
            if (state == SyncIdle) _ = Task.Run(SyncAsync);
            return;
        }
    }

    private const int SyncIdle = 0;
    private const int SyncRunning = 1;
    private const int SyncRunningAgain = 2;

    private async Task SyncAsync()
    {
        while (true)
        {
            if (IsDisposed)
            {
                Volatile.Write(ref _syncState, SyncIdle);
                return;
            }

            var concurrent = Interlocked.Increment(ref _syncConcurrency);
            InterlockedMax(ref _peakSyncConcurrency, concurrent);
            try
            {
                // Review Focus 5: a deleted folder, or one whose permissions were revoked, comes back
                // from RecentEntries as an EMPTY list rather than an exception — so this path degrades
                // to an honest empty grid instead of throwing on whichever thread drove it.
                await _viewModel.RefreshAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TaskbarLog.Swallowed($"stack component refresh {_instanceId}", ex);
            }
            finally
            {
                Interlocked.Decrement(ref _syncConcurrency);
            }

            RequestRepaint();

            // Running -> Idle ends it. Running-again -> Running loops once more, for the request that
            // arrived while this walk was in flight.
            if (Interlocked.CompareExchange(ref _syncState, SyncIdle, SyncRunning) == SyncRunning) return;
            Volatile.Write(ref _syncState, SyncRunning);
        }
    }

    /// <summary>Monotonic maximum under contention. A plain compare-then-write would lose a peak to a
    /// racing thread, which for a diagnostic whose whole job is to witness concurrency would be
    /// precisely the wrong value to lose.</summary>
    private static void InterlockedMax(ref int target, int candidate)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            if (candidate <= current) return;
            if (Interlocked.CompareExchange(ref target, candidate, current) == current) return;
        }
    }

    // ── Pixels ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Queues ONE repaint. Identical coalescing contract to <c>ComponentBarHost.PostBlitFor</c>: at
    /// most one job in flight per surface, the mark cleared before the work (so a change landing
    /// mid-paint can queue a FRESH job rather than being dropped with nothing to supersede it), and
    /// the mark set outside the job so a throwing <c>Post</c> cannot wedge the surface permanently.
    /// </summary>
    internal void RequestRepaint()
    {
        if (IsDisposed) return;
        if (Interlocked.Exchange(ref _repaintPending, 1) == 1) return;
        try
        {
            Dispatcher.UIThread.Post(PaintNow);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _repaintPending, 0);
            TaskbarLog.Swallowed($"stack component repaint post {_instanceId}", ex);
        }
    }

    /// <summary>UI thread: snapshot the cells, rasterize, then hand the pixels off-thread. The
    /// rasterization has to be here (Avalonia controls cannot be constructed anywhere else); the
    /// shared-memory write and the notification deliberately are not.</summary>
    private void PaintNow()
    {
        Interlocked.Exchange(ref _repaintPending, 0);
        if (IsDisposed) return;

        PalImage? image;
        ulong sequence;
        try
        {
            var cells = new List<StackCell>(_viewModel.Items.Count);
            foreach (var item in _viewModel.Items)
                cells.Add(new StackCell(item.Name, item.PreviewSource, item.HasContentPreview));

            // Task 6b: the grid is as tall as its content needs, so tell the bar BEFORE painting it.
            // No-op unless the row count actually moved.
            RequestIntrinsicSize(cells.Count);

            image = StackGridPainter.Render(
                cells, Volatile.Read(ref _focusedIndex), Volatile.Read(ref _scale),
                Volatile.Read(ref _tokens), _hoveredIndex);
            AnnounceTip();

            // Numbered HERE, on the one strictly-ordered thread, not inside the off-thread publish:
            // two pool threads racing would otherwise be free to give an OLDER grid the HIGHER frame
            // number, and SurfaceHost's ordering check would then pin the surface to the stale one.
            sequence = (ulong)Interlocked.Increment(ref _paintSeq);
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"stack component paint {_instanceId}", ex);
            return;
        }

        if (image is null) return;   // no rasterizer on this platform (headless without drawing)
        _ = Task.Run(() => PublishFrame(sequence, image));
    }

    /// <summary>Off the UI thread: write the frame into shared memory and announce it. Mirrors what a
    /// separate component process does, including raising FrameReady from a non-UI thread — the exact
    /// contract <c>IComponentChannel.FrameReady</c> documents and the bar's handler is built for.</summary>
    private void PublishFrame(ulong sequence, PalImage image)
    {
        bool published;
        uint slot;

        // Task 6b: the bar's assignment is the ONLY licence to publish, and it is also the size
        // contract. No assignment yet (the ordinary state of a component's first paint, since the
        // slot does not exist until after ConnectAsync), or an assignment for a DIFFERENT device
        // size than this frame was painted at (a scale change, or a resize the bar has not applied
        // yet) — either way there is nothing legal to write or to announce. This is what replaced a
        // 500 ms retry loop.
        //
        // Snapshot read OUTSIDE the gate (fix round 1, finding 2 — see _assignment's own doc): ONE
        // read, used for this whole publish, so a newer assignment landing mid-copy cannot tear the
        // geometry this frame is being written against.
        if (Volatile.Read(ref _assignment) is not { } assignment) return;
        if (assignment.DeviceWidth != (uint)image.Width
            || assignment.DeviceHeight != (uint)image.Height)
        {
            // Fix round 1, finding 1 — the RECOVERY half, for a cause the revision check cannot
            // cover: the bar may simply never answer a size request (it declines one it will not
            // build, or the host went away mid-flight). Without this, "I already told them this
            // height" latches and no later paint ever re-asks, so the surface stalls exactly as it
            // did for the stale-assignment race. Clearing the latch makes the NEXT paint re-report,
            // and costs at most one extra request per mismatched frame — paints are coalesced.
            Volatile.Write(ref _announcedHeight, 0);
            return;
        }

        try
        {
            lock (_publishGate)
            {
                if (IsDisposed) return;

                // FIX ROUND 2 (BLOCKING) — RE-VALIDATE THE SNAPSHOT BEFORE TOUCHING THE REGION.
                // Reading the snapshot outside the gate is what unblocked the UI thread (round 1,
                // finding 2), but it also means this publish may have been overtaken while it was
                // rasterizing: `assignment` can be stale by the time we get here. Acting on a stale
                // assignment is not a wasted frame, it is DESTRUCTIVE — EnsureRegion below would
                // see a different region open and swap it out, and in the version that also deleted
                // the previous file it unlinked the LIVE one the component had just started writing.
                //
                // Platform-divergent in the worst direction, which is why this is worth a comment
                // rather than a line: on Windows the unlink of a mapped file FAILS, so the bug hides
                // on the machine this was developed on; on macOS and Linux it succeeds, orphaning
                // the bar's cached reader mapping (file-backed, mapName null — SurfaceRegionCache
                // never refreshes an open it already holds), and the surface then freezes on one
                // frame forever with nothing logged. That is finding 1's class exactly, reached by a
                // path that compared no revision. Bevel is macOS-first.
                //
                // Compared by REVISION, not by reference: a revision identifies one immutable
                // assignment (the invariant is stated normatively on SurfaceAssignment.revision in
                // the .proto), so equal revision means equal content — which is also what makes the
                // remote leg behave identically, where two pushes of one revision are two distinct
                // deserialized objects and ReferenceEquals would wrongly refuse the second.
                if (Volatile.Read(ref _assignment) is not { } live
                    || live.Revision != assignment.Revision) return;

                var region = EnsureRegion(assignment);
                if (region is null) return;

                // A paint that lost the race to a newer one must not overwrite it: the transport
                // stores whatever frame number it is given and does not enforce monotonicity itself.
                if (sequence <= _published) return;
                published = region.TryPublish(image, sequence);
                if (published) _published = sequence;
                slot = assignment.Slot;
            }
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"stack component publish {_instanceId}", ex);
            return;
        }

        // Outside the monitor: RaiseFrame reaches SurfaceHost's own lock.
        if (published) NotifyFrame(slot, sequence, image.Width, image.Height);
    }

    /// <summary>
    /// The region named by <paramref name="assignment"/>, opening (and creating) it on first use and
    /// replacing whatever this component had open for a previous assignment. Caller holds
    /// <see cref="_publishGate"/>.
    ///
    /// <para>Task 6b: the PATH and the byte ceiling are the BAR's, carried in the assignment, where
    /// this component used to compose a size-stamped name of its own and announce it back through an
    /// injected callback. The component is still the only WRITER of the pixels.</para>
    ///
    /// <para><b>It neither creates the parent directory nor deletes any region file</b>, and this
    /// doc used to say it did both — the exact instruction later rounds removed from the proto
    /// (<c>SurfaceAssignment</c>'s own comments) because a third-party component reading it would
    /// inherit two real defects. The directory is the BAR's: it creates and re-hardens it owner-only
    /// before sending any assignment naming a file inside it, because these files hold rendered
    /// previews of the user's own files and an obligation a third-party writer must remember to
    /// honour is one that will be missed. The delete is the bar's for a sharper reason: the bar holds
    /// a long-lived read-only MAPPING of the file, and a mapping does not follow an unlink, so a
    /// writer that deleted its own region left the bar reading a file nothing writes to again. A
    /// stale doc that contradicts the contract is worse than no doc, so: this method opens or
    /// re-opens a region at the path it is given, and disposes the mapping it is replacing. Nothing
    /// else.</para>
    /// </summary>
    private SurfaceFrameBuffer? EnsureRegion(SurfaceAssignment assignment)
    {
        if (assignment.MaxBgraBytes <= 0 || string.IsNullOrEmpty(assignment.RegionPath)) return null;
        if (_region is not null
            && _regionBytes == assignment.MaxBgraBytes
            && string.Equals(_regionPath, assignment.RegionPath, StringComparison.Ordinal))
            return _region;

        var previous = _region;
        var previousPath = _regionPath;
        _region = null;
        _regionPath = null;
        _regionBytes = 0;
        previous?.Dispose();

        // FIX ROUND 3 (BLOCKING, finding G) — A WRITER NEVER UNLINKS A REGION. NOT HERE, NOT AT
        // TEARDOWN, NOT ANYWHERE.
        //
        // Round 2 moved the unlink off the publish path to DisposeAsync and argued "no live file is
        // unlinked because no file is unlinked while the component is alive". True within one
        // component's life — and falsified by a third path: ComponentBarHost.ApplyCoreAsync tears
        // every channel down at the top of EVERY re-apply, while the host's SurfaceRegionCache
        // SURVIVES it. The rebuilt component has the same instance id and, at unchanged geometry,
        // the same region path, so its higher-revision Set hits the path/bytes idempotency
        // early-return (added as round 1's finding 3!) and the bar keeps the mapping it already
        // holds without re-opening the file. On macOS/Linux the unlink succeeds, the new component
        // creates a fresh inode, and the bar reads the unlinked one forever. Frozen surface,
        // nothing logged. Windows survives only because delete-while-mapped fails.
        //
        // That is the THIRD door onto one failure class, each previous fix locally correct. So this
        // round removes the CAPABILITY rather than the door: a component has no deletion code at
        // all, and the only process that unlinks a region is the bar, at startup, before it has
        // mapped anything (ComponentBarHost.SweepRegionDirectoryOnce). "A writer unlinks a file a
        // reader has mapped" then has nowhere left to happen — there is no writer-side unlink to
        // race. The .proto's instruction to third parties is changed to match, because it used to
        // tell them to do exactly this.
        _ = previousPath;   // kept for the mapping dispose above; nothing to retire any more

        try
        {
            // The DIRECTORY is not created here (fix round 1, finding 6): the bar creates and hardens
            // it owner-only before it ever sends a path inside it (ComponentBarHost
            // .EnsureRegionDirectory), and the .proto states that so a third-party writer does not
            // have to discover the obligation. A writer creates the FILE and nothing else — these
            // hold rendered previews of the user's files, so the permissions are the shell's
            // business, not a component's to get right.
            var region = SurfaceFrameBuffer.CreateOrOpen(
                assignment.RegionPath, assignment.MaxBgraBytes, isWriter: true);
            _region = region;
            _regionPath = assignment.RegionPath;
            _regionBytes = assignment.MaxBgraBytes;
            // A new region starts with no published frames, so the ordering baseline resets with it.
            _published = 0;
            return region;
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"stack component region {_instanceId}", ex);
            return null;
        }
    }

    /// <summary>
    /// Announces frame <paramref name="sequence"/>, naming the <paramref name="slot"/> the bar
    /// assigned. A frame whose announcement is overtaken by a newer one is simply refused by
    /// <c>SurfaceHost.TryAcceptFrame</c>'s ordering check, which is correct: the region holds the
    /// newest pixels either way, and the newer announcement already painted them.
    /// </summary>
    private void NotifyFrame(uint slot, ulong sequence, int width, int height)
    {
        if (IsDisposed) return;
        try
        {
            _local.RaiseFrame(new SurfaceFrame(
                _instanceId, StackComponentManifest.PreviewsKey, slot, sequence,
                (uint)width, (uint)height));
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"stack component frame {_instanceId}", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _viewModel.PropertyChanged -= OnViewModelChanged;
        _viewModel.Items.CollectionChanged -= OnItemsChanged;
        lock (_watchGate)
        {
            foreach (var item in _watchedItems) item.PropertyChanged -= OnItemChanged;
            _watchedItems.Clear();
        }

        SurfaceFrameBuffer? region;
        string? path;
        lock (_publishGate)
        {
            region = _region;
            path = _regionPath;
            _region = null;
            _regionPath = null;
            _regionBytes = 0;
        }

        // Outside the gate, like every other access to it (fix round 1, finding 2).
        //
        // TEARDOWN IS DELIBERATELY EXEMPT FROM THE CAS PROTOCOL (fix round 2, finding E), and that
        // is sound rather than an oversight. The monotonic rule answers "which of two assignments
        // wins"; this answers "there will be no more", which no revision can express — a CAS would
        // have to refuse null for want of one. It is safe because end-of-life was already claimed
        // (Interlocked.Exchange on _disposed, at the top of this method) BEFORE this write, and
        // every path that could act on an assignment re-checks IsDisposed inside the gate, so a
        // push still in flight cannot resurrect publishing whichever order it lands in. The write
        // exists only to drop the reference.
        Volatile.Write(ref _assignment, null);

        // The WRITER mapping is closed — restored here after a fix-round-3 edit dropped it, which
        // leaked a mapped view per component AND (on Windows, where delete-while-mapped fails)
        // masked finding G's own mutation, so the test that should have caught the regression below
        // passed instead. Found by a mutation that failed to fail.
        region?.Dispose();

        // Closing our WRITER mapping is the whole of teardown's filesystem work. The region FILE is
        // left alone — deliberately, and this is the fix for finding G (see EnsureRegion's own note
        // for the full trace). Deleting it here is what froze a surface across a re-apply: the bar's
        // region cache outlives the channel teardown, keeps the mapping it already holds because the
        // rebuilt component re-registers the identical path, and on macOS/Linux then reads an
        // unlinked inode forever. The bar reclaims the directory at startup instead
        // (ComponentBarHost.SweepRegionDirectoryOnce), which also cleans up after a crash — a path
        // teardown could never cover, since TaskbarWindow.Closed is not reached on one.
        _ = path;

        _viewModel.Dispose();
        await _local.DisposeAsync().ConfigureAwait(false);
    }
}
