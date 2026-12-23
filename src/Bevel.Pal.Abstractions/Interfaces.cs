namespace Bevel.Pal.Abstractions;

// Capability-oriented, async PAL interfaces (PAL-01/03). The signatures name the shell's
// needs, not any platform mechanism; contracts are pinned by Bevel.Pal.ContractTests.

/// <summary>Foreign top-level windows: enumeration and control (taskbar backend).</summary>
public interface IWindowManager
{
    Capabilities Capabilities { get; }

    ValueTask<IReadOnlyList<ForeignWindow>> EnumerateAsync(CancellationToken ct = default);

    /// <summary>Seed-grade variant of <see cref="EnumerateAsync"/> (bevel-wheq, the window twin of
    /// <see cref="ISystemTrayHost.TrySeedItemsAsync"/>): returns <c>null</c> when the window source could NOT
    /// be reached (e.g. the helper is down), and a list — possibly empty — only when the source actually
    /// answered. <see cref="EnumerateAsync"/> may swallow an unreachable source into an empty list for its
    /// UI callers; a snapshot publisher must not mistake that for "no windows are open". The default reports
    /// every <see cref="EnumerateAsync"/> result as an answer, which is right for managers whose enumeration
    /// cannot fail softly.</summary>
    async ValueTask<IReadOnlyList<ForeignWindow>?> TrySeedWindowsAsync(CancellationToken ct = default)
        => await EnumerateAsync(ct).ConfigureAwait(false);

    /// <summary>Submit once against a validated live target. Completion only confirms dispatch.
    /// The caller still has to observe the new window state before recording an undo.</summary>
    Task ApplyLiveAsync(LiveWindowRequest request, CancellationToken ct = default) => request.Action switch
    {
        LiveWindowAction.Minimize => MinimizeAsync(request.Id, ct),
        LiveWindowAction.Restore => RestoreAsync(request.Id, ct),
        LiveWindowAction.RestoreAndActivate => RestoreAndActivateAsync(request.Id, ct),
        LiveWindowAction.Activate => ActivateAsync(request.Id, ct),
        LiveWindowAction.Close => CloseAsync(request.Id, ct),
        LiveWindowAction.Reposition when request.Bounds is { } bounds
            => RepositionAsync(request.Id, bounds, request.ExpectedBounds, ct),
        _ => throw new ArgumentOutOfRangeException(nameof(request))
    };

    Task ActivateAsync(ForeignWindowId id, CancellationToken ct = default);
    Task MinimizeAsync(ForeignWindowId id, CancellationToken ct = default);
    Task RestoreAsync(ForeignWindowId id, CancellationToken ct = default);
    Task CloseAsync(ForeignWindowId id, CancellationToken ct = default);

    /// <summary>Zoom/maximize a window (bevel-kpkx): on macOS the green-button zoom — the helper
    /// presses the window's AXZoomButton, toggling it between its user state and the zoomed state;
    /// on Windows <c>ShowWindow(SW_MAXIMIZE)</c>. The platforms differ in toggle semantics:
    /// macOS <b>toggles</b> (a second ZoomAsync press un-zooms back to the user state), while
    /// Windows SW_MAXIMIZE is <b>one-way</b> — it maximizes only and never restores the previous
    /// frame. Default: unsupported — backends and test stubs without a native zoom verb no-op.</summary>
    Task ZoomAsync(ForeignWindowId id, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>De-miniaturize (if minimized) and activate in ONE atomic operation (bevel-nxic): the
    /// taskbar's minimized→click path. Backends that own the real activation collapse this into a single
    /// helper round-trip whose order is "raise the clicked window LAST", so it reliably ends frontmost
    /// instead of a two-RPC <see cref="RestoreAsync"/>+<see cref="ActivateAsync"/> racing the
    /// de-miniaturize animation. Default: the sequential fallback, correct for in-memory/test backends.</summary>
    async Task RestoreAndActivateAsync(ForeignWindowId id, CancellationToken ct = default)
    {
        await RestoreAsync(id, ct).ConfigureAwait(false);
        await ActivateAsync(id, ct).ConfigureAwait(false);
    }
    /// <summary>Moves/resizes a window to <paramref name="bounds"/>. With <paramref name="expected"/>, it is
    /// a compare-and-set (bevel-tm1n): the move lands only if the window's LIVE frame still matches
    /// <paramref name="expected"/> (<see cref="FrameGuard"/>), and is otherwise a silent no-op (callers get no
    /// signal that it was skipped). A caller that computed <paramref name="bounds"/> from a snapshot passes the
    /// snapshot's frame, so an out-of-date snapshot can never stamp its stale x/y/width onto the window.</summary>
    Task RepositionAsync(ForeignWindowId id, PalRect bounds, PalRect? expected = null, CancellationToken ct = default);

    /// <summary>Capture a PNG thumbnail of a window's current pixels for hover previews (bevel-cust).
    /// Null when unavailable (no Screen Recording permission, window gone, or unsupported PAL).
    /// Default: unsupported — non-macOS backends and test stubs need not implement it.</summary>
    Task<byte[]?> CaptureWindowAsync(ForeignWindowId id, int maxWidth, int maxHeight, CancellationToken ct = default)
        => Task.FromResult<byte[]?>(null);

    /// <summary>Quit (<paramref name="force"/>=false → graceful terminate, may prompt to save) or
    /// force-quit (true) a whole app by bundle id — the app-level action every taskbar button offers,
    /// including windowless-running ones (bevel-ww71). Default: unsupported (non-macOS backends / stubs).</summary>
    Task TerminateAppAsync(string bundleId, bool force, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>Hide a whole app by bundle id (bevel-d2j9): on macOS <c>NSRunningApplication.hide()</c> —
    /// the Cmd-H equivalent; the app keeps running with no visible windows. On Windows the closest
    /// analog is minimizing every window of the app. Default: unsupported (stubs).</summary>
    Task HideAppAsync(string bundleId, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>List every Mission Control Space on every display (bevel-44vg SPIKE): on macOS the
    /// helper reads them from private SkyLight (<c>CGSCopyManagedDisplaySpaces</c>); an empty list
    /// means "unknown/unavailable", never "no Spaces". When <paramref name="windowId"/> is given, the
    /// reply also names the Space that window currently lives on (the helper reads it via
    /// <c>SkyLight.spaceIDs(ofWindow:)</c>), so the caller can disable that row in its "Move to
    /// Space" menu — the disabled row is the WINDOW's Space, not the display's current one.
    /// Default: unsupported — stubs and non-macOS backends answer empty.</summary>
    ValueTask<SpaceList> ListSpacesAsync(ForeignWindowId? windowId = null, CancellationToken ct = default)
        => ValueTask.FromResult(new SpaceList(Array.Empty<SpaceInfo>()));

    /// <summary>Move a window onto another Mission Control Space (bevel-44vg SPIKE): on macOS the
    /// helper calls private SkyLight <c>CGSMoveWindowsToManagedSpace</c> — the window is re-parented
    /// onto the target Space without switching any display. No public API and no entitlement is
    /// involved; a symbol miss or refusal is a silent no-op. <paramref name="ownerPid"/> (the pid the
    /// caller saw when it enumerated the window, 0 = unknown) is verified against the resolved
    /// window before moving, so a recycled window id is never moved. Default: unsupported (stubs).</summary>
    Task MoveWindowToSpaceAsync(ForeignWindowId id, ulong spaceId, int ownerPid = 0, CancellationToken ct = default)
        => Task.CompletedTask;

    event EventHandler<ForeignWindow>? WindowOpened;
    event EventHandler<ForeignWindow>? WindowClosed;
    event EventHandler<ForeignWindow>? WindowChanged;
    event EventHandler<ForeignWindow>? ForegroundChanged;
}

/// <summary>Host-OS tray/status-item capture and mirroring (macOS pillar 3).</summary>
public interface ISystemTrayHost
{
    Capabilities Capabilities { get; }

    ValueTask<IReadOnlyList<TrayItem>> GetItemsAsync(CancellationToken ct = default);

    /// <summary>Seed-grade variant of <see cref="GetItemsAsync"/> (bevel-ri8c): returns <c>null</c> when the
    /// tray source could NOT be reached (e.g. the helper is down), and a list — possibly empty — only when
    /// the source actually answered. <see cref="GetItemsAsync"/> swallows an unreachable source into an empty
    /// list for its UI callers; a snapshot publisher must not mistake that for "the tray is empty". The
    /// default reports every <see cref="GetItemsAsync"/> result as an answer, which is right for hosts whose
    /// listing cannot fail softly.</summary>
    async ValueTask<IReadOnlyList<TrayItem>?> TrySeedItemsAsync(CancellationToken ct = default)
        => await GetItemsAsync(ct).ConfigureAwait(false);

    Task SetNativeTrayHiddenAsync(bool hidden, CancellationToken ct = default);

    /// <summary>Forwards a click on a mirrored item to the real status item so its menu/popover opens
    /// (spec §5.5). Returns false if the item is gone / couldn't be located. Default no-op for hosts
    /// that don't own a real tray source. <paramref name="park"/> (bevel-6fin) means the item is
    /// currently hidden off-screen by consolidation: the host should relocate JUST this one item to a
    /// visible slot that survives the re-hide (Ice's self-addressed-event move) and press it there —
    /// single-item reveal, no full-bar flash.</summary>
    Task<bool> ForwardClickAsync(TrayItemId id, TrayButton button, TrayModifiers modifiers, bool park = false,
        CancellationToken ct = default)
        => Task.FromResult(false);

    event EventHandler<TrayItem>? ItemAdded;
    event EventHandler<TrayItem>? ItemRemoved;
    event EventHandler<TrayItem>? ItemUpdated;
}

/// <summary>Which mouse button a tray click forwards (status items differentiate by button).</summary>
public enum TrayButton { Left, Right }

/// <summary>Keyboard modifiers to mirror into a forwarded tray click (status items differentiate by
/// modifier — spec §5.9). Bit values match the helper's wire encoding.</summary>
[Flags]
public enum TrayModifiers { None = 0, Shift = 1, Control = 2, Option = 4, Command = 8 }

/// <summary>Wallpaper, monitors and work-area reservation.</summary>
public interface IDesktopEnvironment
{
    Capabilities Capabilities { get; }

    ValueTask<IReadOnlyList<MonitorInfo>> GetMonitorsAsync(CancellationToken ct = default);
    Task ReserveWorkAreaAsync(MonitorId monitor, DockEdge edge, int thicknessPx, CancellationToken ct = default);
    Task SetWallpaperVisibleToHostAsync(bool hostWallpaperHidden, CancellationToken ct = default);

    event EventHandler? MonitorsChanged;
}

/// <summary>Being (and stopping being) the user's shell; login/session integration.</summary>
public interface IShellSession
{
    Capabilities Capabilities { get; }

    ValueTask<bool> IsRegisteredAsShellAsync(CancellationToken ct = default);
    Task RegisterAsShellAsync(CancellationToken ct = default);
    Task UnregisterAsync(CancellationToken ct = default);
    Task SetRunAtLoginAsync(bool enabled, CancellationToken ct = default);

    /// <summary>Whether the OS currently has the app registered to launch at login. Reflects real
    /// login-item state (not the persisted preference), so a UI toggle can show what will happen.</summary>
    ValueTask<bool> IsRunAtLoginEnabledAsync(CancellationToken ct = default);
    Task LogOutAsync(LogoutKind kind, CancellationToken ct = default);

    event EventHandler? SessionChanged;
}

/// <summary>File operations backing the file manager (copy/move/delete/rename).</summary>
public interface IFileOperations
{
    Capabilities Capabilities { get; }

    Task CopyAsync(IReadOnlyList<string> sources, string destDir, CancellationToken ct = default);
    Task MoveAsync(IReadOnlyList<string> sources, string destDir, CancellationToken ct = default);
    Task DeleteAsync(IReadOnlyList<string> paths, DeleteMode mode, CancellationToken ct = default);
    Task RenameAsync(string path, string newName, CancellationToken ct = default);
}

/// <summary>Icons for files, folders, apps and devices at multiple sizes.</summary>
public interface IIconProvider
{
    ValueTask<PalImage> GetIconAsync(string pathOrExtension, int size, CancellationToken ct = default);

    event EventHandler? IconInvalidated;
}

/// <summary>
/// Content previews (thumbnails) for user files — the Finder/Quick Look thumbnail equivalent, as
/// distinct from <see cref="IIconProvider"/>'s generic file-TYPE icons (bevel-9elh). A preview shows
/// what is IN the file (the photo itself, the first PDF page); an icon shows what KIND of file it is.
/// A backend previews only the formats it can actually decode, so a null result is the normal
/// "no preview for this file" answer rather than an error — callers fall back to a larger type icon.
/// Purely local (a file read + decode, like <see cref="IFileOpener"/>), so every process gets the
/// direct implementation; no shell-core round-trip.
/// </summary>
public interface IThumbnailProvider
{
    /// <summary>A content preview of <paramref name="path"/> whose LONGEST side is at most
    /// <paramref name="maxPixelSize"/>, aspect ratio preserved (a landscape photo comes back wider
    /// than tall). Null when this backend cannot preview that file — unsupported format, unreadable,
    /// or no preview engine at all. Never throws; the decode runs off the calling thread.</summary>
    ValueTask<PalImage?> GetThumbnailAsync(string path, int maxPixelSize, CancellationToken ct = default);

    /// <summary>Cheap, no-I/O gate: whether this backend would even attempt a preview for
    /// <paramref name="path"/> (an extension check). Lets a UI skip a pointless async hop for the
    /// files that have no preview at all.</summary>
    bool CanPreview(string path);
}

/// <summary>No-preview backend for platforms with no thumbnail engine wired yet.
/// Mirrors <see cref="NullAppBadgeSource"/>: an explicit null object registered in the container beats
/// leaving the capability unregistered and relying on an optional constructor parameter resolving to
/// null, which makes "no previews here" an accident of DI rather than a stated fact. Consumers already
/// fall back to a larger file-TYPE icon, so this degrades to the pre-grid look rather than an empty cell.</summary>
public sealed class NullThumbnailProvider : IThumbnailProvider
{
    public static NullThumbnailProvider Instance { get; } = new();

    public ValueTask<PalImage?> GetThumbnailAsync(string path, int maxPixelSize, CancellationToken ct = default)
        => ValueTask.FromResult<PalImage?>(null);

    public bool CanPreview(string path) => false;
}

/// <summary>App launching and the running/installed application registries.</summary>
public interface IAppEnvironment
{
    ValueTask<IReadOnlyList<RunningApp>> GetRunningAppsAsync(CancellationToken ct = default);
    ValueTask<IReadOnlyList<InstalledApp>> EnumerateInstalledAppsAsync(CancellationToken ct = default);
    Task LaunchAsync(string appIdOrPath, CancellationToken ct = default);

    event EventHandler<RunningApp>? AppLaunched;
    event EventHandler<RunningApp>? AppTerminated;

    /// <summary>Raised when the set of INSTALLED apps changes (an app added to or removed from the
    /// application folders), carrying the fresh full list. UI processes reconcile the Start menu's
    /// Programs from it, so the list stays live instead of a one-shot startup snapshot.</summary>
    event EventHandler<IReadOnlyList<InstalledApp>>? InstalledAppsChanged;
}

/// <summary>Opens a filesystem path with the OS default handler — what double-clicking a document (or
/// the "Open" verb) does in a file manager. A purely local operation (no shell-core round-trip), so
/// every process implements it directly rather than proxying through the owner.</summary>
public interface IFileOpener
{
    Task OpenPathAsync(string path, CancellationToken ct = default);

    /// <summary>Show a lightweight preview of the path (macOS Quick Look) without opening it in its
    /// default app — what Space does in Finder. Local, no shell-core round-trip.</summary>
    Task PreviewAsync(string path, CancellationToken ct = default);

    // ── "Open With" + reveal (bevel-wxt) ─────────────────────────────────────
    // Default-implemented so the Fake PAL and any non-macOS backend stay valid without change.

    /// <summary>Opens <paramref name="path"/> with a SPECIFIC application (its bundle/app path),
    /// e.g. <c>open -a &lt;app&gt; &lt;path&gt;</c> — the chosen row of the "Open With" submenu.</summary>
    Task OpenWithAsync(string path, string appPath, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Reveals <paramref name="path"/> in the system file browser (Finder), selecting it —
    /// <c>open -R</c>. Falls back to opening the path if the backend can't reveal.</summary>
    Task RevealAsync(string path, CancellationToken ct = default) => OpenPathAsync(path, ct);

    /// <summary>What the user calls the browser <see cref="RevealAsync"/> opens, for menu labels.
    /// Names the system's browser, never Bevel's own Filer.</summary>
    string FileBrowserName => "File Browser";

    /// <summary>What a shortcut file's name ends with: ".lnk" on Windows. Empty where a shortcut is a symlink.</summary>
    string ShortcutExtension => "";

    /// <summary>Creates a shortcut at <paramref name="shortcutPath"/> that opens <paramref name="target"/>.</summary>
    Task CreateShortcutAsync(string target, string shortcutPath, CancellationToken ct = default) => Task.Run(() =>
    {
        if (Directory.Exists(target)) Directory.CreateSymbolicLink(shortcutPath, target);
        else File.CreateSymbolicLink(shortcutPath, target);
    }, ct);

    /// <summary>Enumerates the applications that can open <paramref name="path"/> (LaunchServices),
    /// default handler first. Empty when the backend can't enumerate (Fake PAL, headless).</summary>
    ValueTask<IReadOnlyList<OpenWithHandler>> GetHandlersAsync(string path, CancellationToken ct = default)
        => ValueTask.FromResult<IReadOnlyList<OpenWithHandler>>(System.Array.Empty<OpenWithHandler>());
}

/// <summary>
/// An optional companion to <see cref="IWindowManager"/> for a manager that is a PROXY over
/// something else's window list and keeps a local projection of it (bevel-ougs).
///
/// <para>In the split shell the taskbar's <c>IWindowManager</c> is a client of the shell core, so
/// every <see cref="IWindowManager.EnumerateAsync"/> is a JSON round-trip to the core and from there
/// a fresh CG + AX enumeration in the Swift helper — the same helper that has to answer the next
/// Activate promptly. The core already maintains an authoritative window projection from the live
/// delta stream, so a caller that only needs "where are the windows right now" can read that
/// instead, with icons omitted (nobody who asks this question wants a base64 PNG per window).</para>
///
/// <para><b>This is not a faster EnumerateAsync.</b> A projection is built from the same events a
/// reconcile exists to double-check, so a backstop that polls it would only ever confirm itself —
/// <c>ShellModel</c>'s reconcile loop must keep using <see cref="IWindowManager.EnumerateAsync"/>.
/// Implement this only where the projection is genuinely a cache of a remote source; a PAL that IS
/// the source leaves it unimplemented, and callers then simply use the ordinary enumerate.</para>
/// </summary>
public interface IProjectedWindowSource
{
    /// <summary>The current window list from the local projection: no round trip to the real source,
    /// and <see cref="ForeignWindow.IconPng"/> omitted. As fresh as the delta stream, which is what
    /// makes it right for a consumer that is itself reacting to those deltas.</summary>
    ValueTask<IReadOnlyList<ForeignWindow>> EnumerateProjectedAsync(CancellationToken ct = default);
}

/// <summary>Per-app tab enumeration and activation for tab-capable apps — browsers and terminals
/// (bevel-a40b). Purely process-local (like <see cref="IFileOpener"/>): the macOS backend talks
/// Apple Events to the target app, so no shell-core round-trip and no helper involvement. The
/// first query per target app triggers the OS Automation consent prompt ("Bevel wants to control
/// iTerm2"); a denial surfaces as an empty tab list, never an error.</summary>
public interface ITabProvider
{
    Capabilities Capabilities { get; }

    /// <summary>Whether this provider speaks <paramref name="bundleId"/>'s dialect. Callers gate on
    /// this BEFORE <see cref="GetTabsAsync"/> so unsupported apps never pay a query (or a consent
    /// prompt) for a guaranteed-empty answer.</summary>
    bool SupportsApp(string? bundleId);

    /// <summary>All tabs across all of the app's windows, in window-then-tab order. Empty when the
    /// app is not running, has no tabs, or Automation consent is denied. Never throws for those —
    /// the taskbar menu treats "no tabs" and "can't ask" identically.</summary>
    ValueTask<IReadOnlyList<AppTab>> GetTabsAsync(string bundleId, CancellationToken ct = default);

    /// <summary>Focuses <paramref name="tab"/>: selects it inside its window, raises the window,
    /// activates the app. The row may be stale (tab closed/reordered since enumeration), so the tab
    /// is re-resolved by identity first (bevel-6asm), per engine:
    /// <list type="bullet">
    /// <item>AppleScript browsers (Chromium family, Safari): identity is the URL (title only when the
    /// row has no url). If the remembered window+position still carries it, that tab is selected
    /// even when twins exist elsewhere; otherwise a match that is UNIQUE across ALL windows is
    /// selected, and zero or several matches select nothing.</item>
    /// <item>iTerm2: identity is <see cref="AppTab.SessionId"/> (session unique id); same position-
    /// then-unique-across-all-windows rule; a row without a session id selects nothing.</item>
    /// <item>Gecko (Zen/Firefox, accessibility): identity is the title, searched ONLY in the
    /// remembered window — the remembered index if it still carries the title, else a unique title
    /// match in that window, else nothing.</item>
    /// </list>
    /// "Selects nothing" is reported, not silent (bevel-bw1v): the returned
    /// <see cref="TabActivationResult"/> tells the caller whether the tab was activated, the row was
    /// stale (<see cref="TabActivationResult.NotFound"/> — refresh the list), or the attempt failed
    /// (<see cref="TabActivationResult.Failed"/>). The method still never throws for those.</summary>
    Task<TabActivationResult> ActivateAsync(AppTab tab, CancellationToken ct = default);
}

/// <summary>TCC / permission brokering — macOS-heavy, no-op elsewhere.</summary>
public interface IPermissionBroker
{
    ValueTask<PermissionState> GetStateAsync(ShellPermission permission, CancellationToken ct = default);
    Task<PermissionState> RequestAsync(ShellPermission permission, CancellationToken ct = default);

    event EventHandler<ShellPermission>? PermissionChanged;
}

/// <summary>Minimal audio playback for theme sounds (R10): play a WAV, respect mute.</summary>
public interface IAudioPlayback
{
    Capabilities Capabilities { get; }
    bool Muted { get; set; }

    Task PlayAsync(string wavPath, CancellationToken ct = default);
}

/// <summary>Native display labels for mounted volumes (My Computer, bevel-1cc). .NET on Unix reports
/// DriveInfo.VolumeLabel as the mount path itself, so real labels ("Macintosh HD") need a
/// platform lookup. Implementations must be cheap and synchronous — called once per volume
/// during enumeration; cache anything slow.
/// </summary>
public interface IVolumeLabelSource
{
    /// <summary>The user-facing label of the volume mounted at <paramref name="mountPath"/>,
    /// or null when the platform has none (callers fall back to the mount path).</summary>
    string? LabelFor(string mountPath);
}

/// <summary>
/// macOS Dock control. Lets the shell claim the bottom edge by auto-hiding the Dock while the
/// taskbar is visible, restoring the user's original preference when the shell quits (bevel-3kz).
/// </summary>
public interface IDockController
{
    Capabilities Capabilities { get; }

    /// <summary>
    /// Enables (<paramref name="enabled"/>=true) or disables (false) Dock auto-hide. On enable,
    /// the current user preference is captured once and restored on the matching disable — so
    /// Bevel never leaves the Dock hidden if the user had it showing.
    /// </summary>
    Task SetAutoHideAsync(bool enabled, CancellationToken ct = default);
}

/// <summary>
/// Health of a split UI process's link to the shell-core owner. The taskbar reaches window
/// management and app actions over a single UDS connection; when that connection drops, commands
/// fail and the strip goes stale until it reconnects. The taskbar shell surfaces this as a tray
/// indicator. In the all-in-one process there is no link (window management is in-process), so a
/// stub reports <see cref="IsConnected"/>=true forever.
/// </summary>
public interface IShellConnectionStatus
{
    /// <summary>True while the link to the core is live. Read it for the initial state, then track
    /// <see cref="ConnectionChanged"/>. May be read from any thread.</summary>
    bool IsConnected { get; }

    /// <summary>Raised when the link goes down or comes back up (arg: connected?). Fires on a
    /// transport/reconnect thread — marshal onto your UI dispatcher before touching bound state.</summary>
    event EventHandler<bool>? ConnectionChanged;
}

/// <summary>Stub <see cref="IShellConnectionStatus"/> for processes with no core link (all-in-one,
/// fake PAL): always connected, never raises.</summary>
public sealed class AlwaysConnectedShellStatus : IShellConnectionStatus
{
    public bool IsConnected => true;
    public event EventHandler<bool>? ConnectionChanged { add { } remove { } }
}
