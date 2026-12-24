namespace Bevel.Pal.Abstractions;

// Immutable record DTOs and enums shared across every PAL surface (PAL-04).
// These deliberately model only what the M0 interface stubs reference; the full
// DTO set (thumbnails, progress, conflict responses, ...) lands with each track.

/// <summary>Opaque identifier for a foreign (non-shell) top-level window.</summary>
public readonly record struct ForeignWindowId(string Value);

/// <summary>Rectangle with integer coordinates, independent of any UI framework.</summary>
public readonly record struct PalRect(int X, int Y, int Width, int Height);

/// <summary>Opaque identifier for a host-OS tray / status item.</summary>
public readonly record struct TrayItemId(string Value);

/// <summary>Opaque identifier for a monitor.</summary>
public readonly record struct MonitorId(string Value);

/// <summary>
/// How authoritative the shell's tray is on this platform: it either owns the real
/// tray protocol (<see cref="Authoritative"/>, e.g. Windows Shell_TrayWnd, Linux SNI)
/// or it mirrors a host-owned tray it cannot replace (<see cref="Mirrored"/>, macOS).
/// </summary>
public enum TrayCapability
{
    Authoritative,
    Mirrored,
}

public enum ShellPermission
{
    Accessibility,
    ScreenRecording,
    FullDiskAccess,
    AppleEvents,
    InputMonitoring,
}

public enum PermissionState
{
    Unknown,
    Granted,
    Denied,
    NotApplicable,
}

public enum LogoutKind
{
    LogOut,
    Restart,
    Shutdown,
    Lock,
}

public enum DockEdge
{
    Left,
    Top,
    Right,
    Bottom,
}

public enum DeleteMode
{
    Trash,
    Permanent,
}

/// <summary>
/// Capability descriptor every PAL interface exposes so UI code feature-detects
/// instead of branching on <c>OperatingSystem.Is*</c> (PAL-02).
/// </summary>
public sealed record Capabilities(
    bool Available,
    TrayCapability TrayMode,
    IReadOnlyList<string> Notes,
    bool SupportsReposition = false,
    // True when the feed can distinguish windows on another workspace from the current one.
    bool SupportsWorkspaceFilter = false,
    // True when the feed reports windows that ask for attention (ForeignWindow.AttentionAt).
    bool SupportsAttention = false,
    // True when the feed lists running apps that have no window (ForeignWindow.IsAppPresence).
    bool SupportsAppPresence = false)
{
    public static Capabilities None { get; } =
        new(Available: false, TrayMode: TrayCapability.Mirrored, Notes: Array.Empty<string>());
}

/// <summary>A foreign top-level window as seen by the taskbar window list.</summary>
public sealed record ForeignWindow(
    ForeignWindowId Id,
    string Title,
    string? AppId,
    bool IsMinimized,
    bool IsFocused,
    PalRect Bounds,
    /// <summary>App icon PNG bytes (from the owning app), or empty when unavailable.</summary>
    byte[]? IconPng = null,
    /// <summary>True for a synthetic app-presence entry (bevel-ww71): a regular app running with no
    /// window. Its <see cref="Id"/> is <c>app:&lt;bundle&gt;</c>; the taskbar renders it dim + icon-only
    /// and a click reopens the app. Suppressed by the projector when a real window for the same app
    /// exists.</summary>
    bool IsAppPresence = false,
    /// <summary>Owning app's bundle id (a stable machine key), used for app-level actions like Quit
    /// (bevel-ww71). Distinct from <see cref="AppId"/>, which is the friendly display name.</summary>
    string? BundleId = null,
    /// <summary>True when the window is in native (green-button) fullscreen, which puts it on its own
    /// Space. Distinct from a zoomed/maximized window, which merely fills the usable area of the
    /// current Space. Consumers that act on geometry must treat the two differently: a fullscreen
    /// window's rect is the whole display by definition, so it "overlaps" any shell chrome without
    /// being in its way (bevel-ex8n). <b>False when unknown</b> — never guessed.</summary>
    bool IsFullscreen = false,
    /// <summary>True when the window's Mission Control Space is known and no display is currently
    /// showing it. Such a window is still enumerated (CGWindowList <c>.optionAll</c>) and carries its
    /// last-known rect, which is stale as a position on the screen you are looking at. <b>False when
    /// unknown</b> — a missing Spaces symbol must not make every window look remote.</summary>
    bool IsOnOtherSpace = false,
    /// <summary>Owning app's bundle path on disk (e.g. <c>/Applications/Safari.app</c>; the exe path
    /// on Windows), carried from the window manager so the taskbar's "Show in Finder" verb can reveal
    /// it without re-asking the PAL (bevel-4nct). <b>Null when unknown</b> — the verb is then omitted,
    /// never guessed.</summary>
    string? BundlePath = null,
    /// <summary>Unix-ms timestamp of the last attention-raising event for this window (bevel-qb19):
    /// the window newly appeared or its title changed while its app was not foreground. <b>0 = none.</b>
    /// Sticky across snapshots; a NEWER non-zero value is a new attention event. Never inferred from
    /// title content — only the fact of appearance/change.</summary>
    long AttentionAt = 0,
    /// <summary>Owning process id, carried from the window manager (bevel-44vg review): lets a
    /// move-to-Space request prove the window id has not been recycled since enumeration.
    /// <b>0 when unknown</b> — the check is then skipped, never guessed.</summary>
    int Pid = 0)
{
    /// <summary>What <see cref="IWindowManager.ForegroundChanged"/> carries when the user went to the desktop
    /// itself, so that no window has focus. Recognised by its empty id.</summary>
    public static ForeignWindow None { get; } = new(new(""), "", null, false, false, default);
}

/// <summary>One Mission Control Space (macOS; bevel-44vg). <see cref="Id"/> is the WindowServer
/// Space id (id64); <see cref="Type"/> is the CGSSpaceType (0 = user "Desktop", 2 = system/dashboard,
/// 4 = native fullscreen). <see cref="Name"/> is a best-effort label ("Desktop 2" synthesized when
/// WindowServer carries none) — null/empty only when even that fails. <see cref="DisplayUuid"/> is
/// the CGDisplay UUID of the display the Space lives on (null when unknown); <see cref="IsCurrent"/>
/// is true when THAT display is currently showing the Space (per-display, multi-monitor).</summary>
public sealed record SpaceInfo(
    ulong Id,
    int Type,
    string? Name,
    string? DisplayUuid,
    bool IsCurrent);

/// <summary>The result of <see cref="IWindowManager.ListSpacesAsync"/> (bevel-44vg): the Spaces plus,
/// when a window was named, the id of the Space that window currently lives on — the row its
/// "Move to Space" menu disables. <see cref="WindowSpaceId"/> is null when unknown or no window was
/// requested; an empty <see cref="Spaces"/> means "unknown/unavailable", never "no Spaces".</summary>
public sealed record SpaceList(
    IReadOnlyList<SpaceInfo> Spaces,
    ulong? WindowSpaceId = null);

/// <summary>A host-OS tray / status item (mirrored on macOS, owned elsewhere). On macOS the id is
/// <c>ownerPID:windowNumber</c>; <see cref="IconPng"/> is a live ScreenCaptureKit grab when
/// <see cref="IsLive"/>, else the owning app's icon (limited mode, spec §5.5); <see cref="Bounds"/>
/// is the real item's screen rect used for click-forwarding.</summary>
public sealed record TrayItem(
    TrayItemId Id,
    string Tooltip,
    string? OwnerBundleId = null,
    string? OwnerName = null,
    byte[]? IconPng = null,
    PalRect? Bounds = null,
    bool IsLive = false);

/// <summary>Physical monitor geometry.</summary>
public sealed record MonitorInfo(
    MonitorId Id,
    int X,
    int Y,
    int WidthPx,
    int HeightPx,
    bool IsPrimary);

/// <summary>A currently running application (taskbar registry).</summary>
public sealed record RunningApp(
    string AppId,
    string DisplayName,
    int ProcessId);

/// <summary>An installed application (start-menu enumeration). <paramref name="Subtitle"/> is an optional
/// short category label (e.g. "Developer Tools") shown as a second line under featured Start-menu entries.</summary>
public sealed record InstalledApp(
    string AppId,
    string DisplayName,
    string? IconPath,
    string? Subtitle = null,
    string? WindowAppId = null);

/// <summary>An application that can open a given file — one entry per row of the "Open With" submenu
/// (bevel-wxt). Deliberately icon-free: the icon comes from <c>IIconProvider</c> keyed on
/// <see cref="AppPath"/>, the same path that renders app-bundle icons elsewhere.</summary>
public sealed record OpenWithHandler(
    string AppName,
    string AppPath,
    string? BundleId = null,
    bool IsDefault = false);

/// <summary>A decoded BGRA image handed across the PAL (icons, tray pixels).</summary>
public sealed record PalImage(
    int Width,
    int Height,
    byte[] Bgra);

/// <summary>One tab inside a tab-capable app (browser window, terminal window) as enumerated by
/// <see cref="ITabProvider"/> (bevel-a40b). <see cref="WindowRef"/> is the provider's own opaque
/// window token (an AppleScript window id or index on macOS) — it is NOT a
/// <see cref="ForeignWindowId"/>; scripting window identity and the window server's never align,
/// so tabs attach to the app, not to a specific taskbar button's window. Refs are only guaranteed
/// valid short-term (menu-open to click), not across enumerations — which is why activation
/// re-resolves the tab by identity before acting (bevel-6asm): browsers by url (title only when the
/// url is empty), iTerm2 by <see cref="SessionId"/>. See <see cref="ITabProvider.ActivateAsync"/> for
/// the exact per-engine outcome.</summary>
/// <param name="IconPng">The tab's favicon as an encoded PNG, when the platform can source one
/// (browser on-disk favicon caches; bevel-l17f) — raster because favicons ARE raster sources,
/// like app icons. Null when the app has no favicon store or the page has no cached icon.
/// Note: as a byte[] this field gives the record REFERENCE semantics for equality/hashing —
/// don't compare AppTabs by value.</param>
/// <param name="SessionId">The terminal session's stable identity (iTerm2's <c>unique id of session</c>,
/// captured at enumeration) — the only thing that identifies a terminal tab across re-fetches, since
/// its title is a volatile job name. Null for browsers (their identity is the url, else the title).</param>
public sealed record AppTab(
    string BundleId,
    string WindowRef,
    int TabIndex,
    string Title,
    string? Url = null,
    byte[]? IconPng = null,
    string? SessionId = null,
    /// <summary>bevel-l17f: iTerm session background colour as "#RRGGBB", shown as a swatch when the row
    /// has no favicon. Null for browsers.</summary>
    string? Tint = null);

/// <summary>bevel-bw1v: what <see cref="ITabProvider.ActivateAsync"/> actually did, so the UI can
/// tell a silent no-op apart from a success. <see cref="NotFound"/> means the re-resolve found nothing
/// (tab closed/reordered, refs invalid, app gone) — the prefetched list is stale and should be
/// refreshed; <see cref="Failed"/> means the attempt itself failed (spawn/timeout); both are reported,
/// never thrown.</summary>
public enum TabActivationResult
{
    Activated,
    NotFound,
    Failed,
}

/// <summary>The one rule for "is this window still where the caller thinks" (bevel-tm1n). Every PAL's
/// compare-and-set reposition uses it, and the Swift helper mirrors it (<c>FrameGuard.swift</c>).</summary>
public static class FrameGuard
{
    /// <summary>Points of slack per edge: AX and CoreGraphics round fractional frames differently.</summary>
    public const int Tolerance = 2;

    public static bool Matches(PalRect live, PalRect expected)
        => Math.Abs(live.X - expected.X) <= Tolerance
        && Math.Abs(live.Y - expected.Y) <= Tolerance
        && Math.Abs(live.Width - expected.Width) <= Tolerance
        && Math.Abs(live.Height - expected.Height) <= Tolerance;
}
