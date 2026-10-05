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
    /// <summary>
    /// How long a published frame keeps waiting for its surface to exist before giving up on
    /// ANNOUNCING it — 10 attempts, 50 ms apart, so about half a second (the pixels are already in
    /// the region either way).
    ///
    /// <para>The slot a <see cref="SurfaceFrame"/> must name is assigned by
    /// <c>SurfaceHost.CreateView</c>, which runs in <c>ApplyCoreAsync</c>'s UI-thread hop — strictly
    /// AFTER this channel's <see cref="ConnectAsync"/> returns. So "no slot yet" is an ordinary
    /// answer for a component's first frame rather than an error, and retrying is what stops that
    /// first frame being the one that is silently lost.</para>
    ///
    /// <para><b>A timer, not a dispatcher repost.</b> Reposting onto the dispatcher looks tidier —
    /// the queue is FIFO, so a repost lands behind the hop that creates the view — but it is BOTH
    /// untestable and ineffective: <c>Dispatcher.RunJobs</c> drains jobs queued while it is draining,
    /// so a whole repost chain burns through in one turn, and in production the same chain spins the
    /// UI thread hot for as many attempts as it is given. Waiting in real time off the dispatcher
    /// covers the actual gap (a window measured in milliseconds of apply work, not in turns) and is
    /// what makes the wait assertable at all.</para>
    /// </summary>
    private const int MaxSlotWaitAttempts = 10;

    private static readonly TimeSpan SlotWaitInterval = TimeSpan.FromMilliseconds(50);

    private static readonly IReadOnlyDictionary<string, string> NoTokens =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private readonly string _instanceId;
    private readonly string _surfaceKey;
    private readonly string _regionDirectory;
    private readonly StackViewModel _viewModel;
    private readonly LocalComponentChannel _local;
    private readonly Func<string, uint?>? _resolveSlot;
    private readonly Action<string, string?, int>? _announceRegion;

    /// <summary>Serializes the SINGLE-WRITER half of the transport: the region swap, the frame
    /// numbering and <c>TryPublish</c> itself. Never held across an <c>await</c>, a dispatcher call,
    /// or either callback — <see cref="_announceRegion"/> and <c>RaiseFrame</c> both run outside
    /// it, because the latter reaches <c>SurfaceHost</c>'s own lock.</summary>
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

    private double _scale = 1.0;
    private IReadOnlyDictionary<string, string> _tokens = NoTokens;
    private int _focusedIndex = -1;
    private long _paintSeq;
    private int _repaintPending;
    private int _statePending;
    private int _syncPending;
    private int _disposed;

    /// <param name="instance">The placement this component serves. Its <c>folder</c> setting is the
    /// stack's folder, and its <c>InstanceId</c> is half of the surface key the bar reads frames
    /// under.</param>
    /// <param name="resolveSlot">Primitive key → the shared-memory slot the bar assigned that
    /// surface, or null while none exists yet. The LOCAL stand-in for the one fact a surface-painting
    /// component must be told and the contract has no wire field for yet (see
    /// <see cref="MaxSlotWaitAttempts"/>); deliberately a one-value delegate rather than a reference to
    /// the bar's <see cref="SurfaceHost"/>, which would hand a built-in the ability to create views,
    /// mark instances inert and read other components' bitmaps — the privileged shortcut this whole
    /// exercise exists to avoid.</param>
    /// <param name="announceRegion">Called with (surface key, region path, per-buffer byte ceiling)
    /// when this component creates or replaces its region, and with a null path when it retires it.
    /// A PATH, not the buffer object, so the bar maps the region read-only exactly as it would a
    /// separate process's — see <see cref="SurfaceRegionCache"/>, which is the intended receiver.</param>
    /// <param name="regionDirectory">Where region files live. Defaults to a <c>bevel-surfaces</c>
    /// directory under the system temp dir; the shell passes its own runtime dir.</param>
    public StackComponent(
        ComponentInstance instance,
        IAppEnvironment? appEnv,
        IIconProvider? icons,
        IThumbnailProvider? thumbnails,
        Func<string, uint?>? resolveSlot = null,
        Action<string, string?, int>? announceRegion = null,
        string? regionDirectory = null)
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
        _surfaceKey = SurfaceFrameReader.KeyFor(_instanceId, StackComponentManifest.PreviewsKey);
        _resolveSlot = resolveSlot;
        _announceRegion = announceRegion;
        _regionDirectory = string.IsNullOrWhiteSpace(regionDirectory)
            ? Path.Combine(Path.GetTempPath(), "bevel-surfaces")
            : regionDirectory!;

        // One IconLoader + one PreviewLoader for THIS stack: the per-instance runtime state spec §3.2
        // puts on the instance rather than the type, and the reason two stacks never evict each
        // other's cell images.
        var iconLoader = new IconLoader(icons);
        _viewModel = new StackViewModel(
            folder, appEnv, iconLoader, new PreviewLoader(iconLoader, thumbnails));

        _local = new LocalComponentChannel(_ => Project(), OnInput);

        _viewModel.PropertyChanged += OnViewModelChanged;
        _viewModel.Items.CollectionChanged += OnItemsChanged;
    }

    /// <summary>The surface key the bar reads this component's frames under — the same value passed to
    /// <see cref="StackComponent(ComponentInstance, IAppEnvironment?, IIconProvider?, IThumbnailProvider?, Func{string, uint?}?, Action{string, string?, int}?, string?)"/>'s
    /// <c>announceRegion</c>, exposed so a caller can pre-register or assert against it.</summary>
    public string SurfaceKey => _surfaceKey;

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
        // CLAMPED, not merely sign-checked. Every value here is bar input to a component, and the
        // component is the thing that must not break on it: a non-positive scale collapses
        // DeviceSize, and a wild one (0 is the obvious case, but so is a garbage 1e6 off a future
        // wire decoder) makes `width * height * 4` in EnsureRegion overflow a 32-bit int and wrap
        // POSITIVE, which would get past that method's own `needed <= 0` guard. The ceiling is far
        // above any real display — Avalonia's RenderScaling is 1 or 2 on macOS and a multiple of
        // 0.25 up to about 4 on Windows.
        Volatile.Write(ref _scale, double.IsFinite(scale) ? Math.Clamp(scale, 0.5, 8.0) : 1.0);

        // Repaint on EVERY push, not only on a scale change: a theme or colourway switch changes the
        // tokens the grid paints with, and a surface gets no automatic recolouring (spec §3.3). The
        // coalescing in RequestRepaint is what keeps that cheap. A SCALE change additionally MUST
        // repaint, because SurfaceHost has just rebuilt its bitmap at the new device size and the
        // old-size frames it already holds are refused from here on.
        RequestRepaint();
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
        },
        Inert: false,
        AccessibleName: _viewModel.Name,
        Tooltip: _viewModel.Name);

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // HasNew is the only published field that changes: Name is fixed for the life of the
        // instance, and FolderIcon feeds the legacy bitmap path this component does not use.
        if (e.PropertyName == nameof(StackViewModel.HasNew)) RequestPublishState();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Runs on the UI thread: StackViewModel rebuilds Items inside its own InvokeAsync hop.
        RewatchItems();
        RequestRepaint();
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
                RequestSync();
                break;

            case StackComponentManifest.OpenFolderKey when input.Kind == "tapped":
                _viewModel.OpenFolderCommand.Execute(null);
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
            case "tapped" when input.Position is { } position:
            {
                // The bar handed us a point in OUR painted space and knows nothing else about the
                // grid; resolving it to a cell is the component's job and the geometry lives in one
                // place (StackGridPainter.CellIndexAt) with the painter that produced it.
                var (deviceWidth, deviceHeight) = StackGridPainter.DeviceSize(Volatile.Read(ref _scale));
                var index = StackGridPainter.CellIndexAt(position, deviceWidth, deviceHeight, count);
                if (index < 0) return;
                SetFocus(index);
                _viewModel.Items[index].OpenCommand.Execute(null);
                break;
            }

            case "tapped":
                // Positionless: a keyboard activation. "Activate whichever cell you consider focused"
                // — the component's own notion, because the bar cannot synthesize a coordinate for
                // "the third thumbnail" without learning cell geometry (spec §3.3).
                var focused = Volatile.Read(ref _focusedIndex);
                if (focused >= 0 && focused < count)
                    _viewModel.Items[focused].OpenCommand.Execute(null);
                break;

            case "focus-left": MoveFocus(-1, count); break;
            case "focus-right": MoveFocus(+1, count); break;
            case "focus-up": MoveFocus(-StackGridPainter.Columns, count); break;
            case "focus-down": MoveFocus(+StackGridPainter.Columns, count); break;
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

    private void SetFocus(int index)
    {
        if (Volatile.Read(ref _focusedIndex) == index) return;
        Volatile.Write(ref _focusedIndex, index);
        RequestRepaint();
    }

    // ── Enumeration ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Queues ONE re-enumeration + repaint. Coalesced for the same reason the repaint is: the
    /// directory walk is real work off-thread and a storm of taps or folder events must not stack up
    /// a walk each. Never awaited by a caller — <see cref="StackViewModel.RefreshAsync"/> does its
    /// enumeration off-thread and marshals only the item rebuild back.
    /// </summary>
    private void RequestSync()
    {
        if (IsDisposed) return;
        if (Interlocked.Exchange(ref _syncPending, 1) == 1) return;
        _ = Task.Run(SyncAsync);
    }

    private async Task SyncAsync()
    {
        Interlocked.Exchange(ref _syncPending, 0);   // cleared BEFORE the work
        if (IsDisposed) return;
        try
        {
            // Review Focus 5: a deleted folder, or one whose permissions were revoked, comes back from
            // RecentEntries as an EMPTY list rather than an exception — so this path degrades to an
            // honest empty grid instead of throwing on whichever thread drove it.
            await _viewModel.RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"stack component refresh {_instanceId}", ex);
        }
        RequestRepaint();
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

            image = StackGridPainter.Render(
                cells, Volatile.Read(ref _focusedIndex), Volatile.Read(ref _scale),
                Volatile.Read(ref _tokens));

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
        string? newRegionPath = null;
        var newRegionBytes = 0;
        bool published;
        try
        {
            lock (_publishGate)
            {
                if (IsDisposed) return;
                var region = EnsureRegion(image.Width, image.Height, out var created);
                if (region is null) return;
                if (created) { newRegionPath = _regionPath; newRegionBytes = _regionBytes; }

                // A paint that lost the race to a newer one must not overwrite it: the transport
                // stores whatever frame number it is given and does not enforce monotonicity itself.
                if (sequence <= _published) return;
                published = region.TryPublish(image, sequence);
                if (published) _published = sequence;
            }
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"stack component publish {_instanceId}", ex);
            return;
        }

        // Outside the monitor, in this order: the bar must be able to MAP the region before it is
        // told there are pixels in it, or the first frame after a scale change is dropped.
        if (newRegionPath is not null) AnnounceRegion(newRegionPath, newRegionBytes);
        if (published) NotifyFrame(sequence, image.Width, image.Height, attempt: 0);
    }

    /// <summary>The region for a <paramref name="width"/>x<paramref name="height"/> frame, creating a
    /// fresh one when the device size changed (a DPI switch) — sized EXACTLY for the current frame
    /// rather than for some assumed maximum scale, and at a size-stamped path so a replacement never
    /// has to truncate a file other processes still have mapped. Caller holds
    /// <see cref="_publishGate"/>.</summary>
    private SurfaceFrameBuffer? EnsureRegion(int width, int height, out bool created)
    {
        created = false;
        var needed = width * height * 4;
        if (needed <= 0) return null;
        if (_region is not null && _regionBytes == needed) return _region;

        var previous = _region;
        _region = null;
        _regionPath = null;
        _regionBytes = 0;
        previous?.Dispose();

        var path = Path.Combine(
            _regionDirectory,
            $"stack-{Sanitize(_instanceId)}-{StackComponentManifest.PreviewsKey}-{width}x{height}.sfb");
        try
        {
            Directory.CreateDirectory(_regionDirectory);
            var region = SurfaceFrameBuffer.CreateOrOpen(path, needed, isWriter: true);
            _region = region;
            _regionPath = path;
            _regionBytes = needed;
            // A new region starts with no published frames, so the ordering baseline resets with it.
            _published = 0;
            created = true;
            return region;
        }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"stack component region {_instanceId}", ex);
            return null;
        }
    }

    private void AnnounceRegion(string? path, int maxBgraBytes)
    {
        try { _announceRegion?.Invoke(_surfaceKey, path, maxBgraBytes); }
        catch (Exception ex) { TaskbarLog.Swallowed($"stack component region announce {_instanceId}", ex); }
    }

    /// <summary>
    /// Announces frame <paramref name="sequence"/> once the bar has a slot for this surface, waiting
    /// and retrying while it does not (see <see cref="MaxSlotWaitAttempts"/>). A frame whose
    /// announcement is overtaken by a newer one is simply refused by
    /// <c>SurfaceHost.TryAcceptFrame</c>'s ordering check, which is correct: the region holds the
    /// newest pixels either way, and the newer announcement already painted them.
    /// </summary>
    private void NotifyFrame(ulong sequence, int width, int height, int attempt)
    {
        if (IsDisposed) return;

        uint? slot;
        try { slot = _resolveSlot?.Invoke(StackComponentManifest.PreviewsKey); }
        catch (Exception ex)
        {
            TaskbarLog.Swallowed($"stack component slot {_instanceId}", ex);
            return;
        }

        if (slot is { } assigned)
        {
            try
            {
                _local.RaiseFrame(new SurfaceFrame(
                    _instanceId, StackComponentManifest.PreviewsKey, assigned, sequence,
                    (uint)width, (uint)height));
            }
            catch (Exception ex)
            {
                TaskbarLog.Swallowed($"stack component frame {_instanceId}", ex);
            }
            return;
        }

        if (attempt + 1 >= MaxSlotWaitAttempts) return;
        _ = Task.Delay(SlotWaitInterval)
                .ContinueWith(
                    _ => NotifyFrame(sequence, width, height, attempt + 1),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default)
                .ContinueWith(
                    t => TaskbarLog.Swallowed($"stack component frame retry {_instanceId}", t.Exception!),
                    TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>Instance ids are 12 hex characters (<see cref="ComponentInstance.NewId"/>), but a
    /// hand-edited settings.db can carry anything, and this value becomes a FILE NAME.</summary>
    private static string Sanitize(string value)
    {
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (!char.IsAsciiLetterOrDigit(chars[i]) && chars[i] is not ('-' or '_')) chars[i] = '_';
        return chars.Length == 0 ? "anon" : new string(chars);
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

        region?.Dispose();
        // Tell the bar to stop reading BEFORE deleting, so the delete is not racing a live mapping
        // (and, where it still is, the failure below is swallowed rather than thrown).
        AnnounceRegion(null, 0);
        if (path is not null)
        {
            try { File.Delete(path); }
            catch (Exception ex) { TaskbarLog.Swallowed($"stack component region delete {_instanceId}", ex); }
        }

        _viewModel.Dispose();
        await _local.DisposeAsync().ConfigureAwait(false);
    }
}
