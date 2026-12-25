using Bevel.Pal.Abstractions;

namespace Bevel.Pal.Fake;

// Deterministic in-memory implementations of every PAL interface. Everything here
// returns canned, side-effect-free data so the app can boot and tests can assert
// against a fixed scripted desktop. No randomness, no clocks, no I/O (DI-05/06).

internal static class FakeData
{
    public static Capabilities Caps { get; } = new(
        Available: true,
        TrayMode: TrayCapability.Mirrored,
        Notes: new[] { "fake-pal" },
        SupportsReposition: true);
}

public sealed class FakeWindowManager : IWindowManager
{
    // Per-instance and mutable so a reposition is observable: the work-area nudge engine
    // (WorkAreaMitigator) reads bounds back through EnumerateAsync to decide whether its
    // correction took, so a Reposition that silently did nothing made the whole Nudge strategy
    // untestable — and invisible under --pal=fake (bevel-yv2m). Ordering is preserved (the
    // taskbar's window strip is order-sensitive), so this is a list, not a dictionary.
    private readonly List<ForeignWindow> _windows;

    public FakeWindowManager() : this(Scripted) { }

    /// <param name="windows">An empty list stands for a platform whose windows Bevel cannot see.</param>
    public FakeWindowManager(IReadOnlyList<ForeignWindow> windows)
    {
        _windows = [.. windows];
        Capabilities = windows.Count > 0 ? FakeData.Caps : Capabilities.None;
    }

    private static readonly ForeignWindow[] Scripted =
    {
        new ForeignWindow(new ForeignWindowId("w1"), "Untitled - Notepad", "fake.notepad", false, true, new PalRect(100, 100, 800, 600)),
        new ForeignWindow(new ForeignWindowId("w2"), "My Computer", "fake.filer", false, false, new PalRect(200, 200, 1024, 768)),
        // A window whose bundle id FakeTabProvider supports, so the Tabs submenu is reachable (and
        // demoable) under --pal=fake — without it the tab feature only exists against real browsers.
        new ForeignWindow(new ForeignWindowId("w3"), "Welcome — Fake Browser", FakeTabProvider.TabApp, false, false, new PalRect(300, 150, 1200, 800)),
    };

    public Capabilities Capabilities { get; }

    public ValueTask<IReadOnlyList<ForeignWindow>> EnumerateAsync(CancellationToken ct = default)
    {
        lock (_windows) return ValueTask.FromResult<IReadOnlyList<ForeignWindow>>(_windows.ToArray());
    }

    public Task ActivateAsync(ForeignWindowId id, CancellationToken ct = default) => Task.CompletedTask;
    public Task MinimizeAsync(ForeignWindowId id, CancellationToken ct = default) => Task.CompletedTask;
    public Task RestoreAsync(ForeignWindowId id, CancellationToken ct = default) => Task.CompletedTask;
    // One atomic op in the real PAL (bevel-nxic); in-memory it's a no-op like Restore+Activate.
    public Task RestoreAndActivateAsync(ForeignWindowId id, CancellationToken ct = default) => Task.CompletedTask;
    public Task CloseAsync(ForeignWindowId id, CancellationToken ct = default) => Task.CompletedTask;
    // bevel-kpkx: no native zoom in the in-memory desktop — a no-op like Minimize/Restore/Close.
    public Task ZoomAsync(ForeignWindowId id, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Applies the move/resize to the in-memory desktop and announces it, the way a real
    /// window server would: the caller can read the new frame back from
    /// <see cref="EnumerateAsync"/> and sees the same WindowChanged it would get on-device. An
    /// unknown id is ignored (the window closed) rather than throwing.</summary>
    public Task RepositionAsync(ForeignWindowId id, PalRect bounds, PalRect? expected = null,
        CancellationToken ct = default)
    {
        ForeignWindow? moved = null;
        lock (_windows)
        {
            var i = _windows.FindIndex(w => w.Id == id);
            if (i >= 0 && (expected is not { } e || FrameGuard.Matches(_windows[i].Bounds, e)))
                _windows[i] = moved = _windows[i] with { Bounds = bounds };
        }
        if (moved is not null) WindowChanged?.Invoke(this, moved);
        return Task.CompletedTask;
    }

    public event EventHandler<ForeignWindow>? WindowOpened;
    public event EventHandler<ForeignWindow>? WindowClosed;
    public event EventHandler<ForeignWindow>? WindowChanged;
    public event EventHandler<ForeignWindow>? ForegroundChanged;
}

/// <param name="items">An empty list stands for a platform whose tray icons Bevel cannot see.</param>
public sealed class FakeSystemTrayHost(IReadOnlyList<TrayItem>? items = null, Capabilities? capabilities = null) : ISystemTrayHost
{
    private static readonly TrayItem[] Scripted =
    {
        new TrayItem(new TrayItemId("t1"), "Volume"),
        new TrayItem(new TrayItemId("t2"), "Network"),
    };

    public Capabilities Capabilities { get; } = capabilities ?? FakeData.Caps;

    public ValueTask<IReadOnlyList<TrayItem>> GetItemsAsync(CancellationToken ct = default)
        => ValueTask.FromResult(items ?? Scripted);

    public Task SetNativeTrayHiddenAsync(bool hidden, CancellationToken ct = default) => Task.CompletedTask;

    public event EventHandler<TrayItem>? ItemAdded;
    public event EventHandler<TrayItem>? ItemRemoved;
    public event EventHandler<TrayItem>? ItemUpdated;
}

/// <summary>Scripted tabs for "fake.browser" (bevel-a40b); records the last activation so tests can
/// assert the menu wired the command. Deterministic, no I/O.</summary>
public sealed class FakeTabProvider : ITabProvider
{
    public const string TabApp = "fake.browser";

    // A real (tiny) 16×16 PNG so the menu's favicon path renders in fake mode and headless tests
    // can decode a genuine bitmap. Navy square, white border.
    public static readonly byte[] FaviconPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAYAAAAf8/9hAAAAHklEQVR4nGP4TyFgABPGM8nCowaMGjBqALUNoAQAAGo8TpsOEZTKAAAAAElFTkSuQmCC");

    private static readonly IReadOnlyList<AppTab> Tabs = new[]
    {
        new AppTab(TabApp, "1", 1, "Welcome — Fake Browser", "https://example.test/welcome", FaviconPng),
        new AppTab(TabApp, "1", 2, "Docs", "https://example.test/docs", FaviconPng),
        new AppTab(TabApp, "2", 1, "Second Window Tab", "https://example.test/two"),
    };

    public Capabilities Capabilities => FakeData.Caps;

    public AppTab? LastActivated { get; private set; }

    /// <summary>bevel-bw1v: the outcome the next ActivateAsync reports (tests flip it to NotFound).</summary>
    public TabActivationResult NextOutcome { get; set; } = TabActivationResult.Activated;

    public bool SupportsApp(string? bundleId) => bundleId == TabApp;

    public ValueTask<IReadOnlyList<AppTab>> GetTabsAsync(string bundleId, CancellationToken ct = default)
        => ValueTask.FromResult(SupportsApp(bundleId) ? Tabs : Array.Empty<AppTab>());

    public Task<TabActivationResult> ActivateAsync(AppTab tab, CancellationToken ct = default)
    {
        LastActivated = tab;
        return Task.FromResult(NextOutcome);
    }
}

public sealed class FakeDesktopEnvironment : IDesktopEnvironment
{
    private static readonly IReadOnlyList<MonitorInfo> Monitors = new[]
    {
        new MonitorInfo(new MonitorId("m1"), 0, 0, 1920, 1080, true),
    };

    public Capabilities Capabilities => FakeData.Caps;

    public ValueTask<IReadOnlyList<MonitorInfo>> GetMonitorsAsync(CancellationToken ct = default)
        => ValueTask.FromResult(Monitors);

    public Task ReserveWorkAreaAsync(MonitorId monitor, DockEdge edge, int thicknessPx, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task SetWallpaperVisibleToHostAsync(bool hostWallpaperHidden, CancellationToken ct = default)
        => Task.CompletedTask;

    public event EventHandler? MonitorsChanged;
}

public sealed class FakeShellSession : IShellSession
{
    /// <summary>It cannot lock or shut down, so the UI must not offer to.</summary>
    public Capabilities Capabilities => Capabilities.None;

    public ValueTask<bool> IsRegisteredAsShellAsync(CancellationToken ct = default) => ValueTask.FromResult(false);
    public Task RegisterAsShellAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task UnregisterAsync(CancellationToken ct = default) => Task.CompletedTask;
    private bool _runAtLogin;
    public Task SetRunAtLoginAsync(bool enabled, CancellationToken ct = default) { _runAtLogin = enabled; return Task.CompletedTask; }
    public ValueTask<bool> IsRunAtLoginEnabledAsync(CancellationToken ct = default) => ValueTask.FromResult(_runAtLogin);
    public Task LogOutAsync(LogoutKind kind, CancellationToken ct = default) => Task.CompletedTask;

    public event EventHandler? SessionChanged;
}

public sealed class FakeFileOperations : IFileOperations
{
    public Capabilities Capabilities => FakeData.Caps;

    public Task CopyAsync(IReadOnlyList<string> sources, string destDir, CancellationToken ct = default) => Task.CompletedTask;
    public Task MoveAsync(IReadOnlyList<string> sources, string destDir, CancellationToken ct = default) => Task.CompletedTask;
    public Task DeleteAsync(IReadOnlyList<string> paths, DeleteMode mode, CancellationToken ct = default) => Task.CompletedTask;
    public Task RenameAsync(string path, string newName, CancellationToken ct = default) => Task.CompletedTask;
}

public sealed class FakeIconProvider : IIconProvider
{
    // A single fully-transparent 16x16 BGRA tile; deterministic and allocation-cheap.
    private static readonly PalImage Blank = new(16, 16, new byte[16 * 16 * 4]);

    public ValueTask<PalImage> GetIconAsync(string pathOrExtension, int size, CancellationToken ct = default)
        => ValueTask.FromResult(Blank);

    public event EventHandler? IconInvalidated;
}

/// <summary>
/// Deterministic stand-in for real content previews (bevel-9elh): the Fake PAL has no decoder, so it
/// synthesizes a preview tile for the formats a real backend would preview and returns null for the
/// rest. That gives tests BOTH branches of the stack grid — the preview cell and the type-icon
/// fallback — with no Quick Look, no ImageIO and no fixture files, and the pixels are a pure function
/// of the path so a render test is stable.
/// </summary>
public sealed class FakeThumbnailProvider : IThumbnailProvider
{
    private static readonly HashSet<string> Previewable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".tif", ".tiff", ".bmp", ".heic", ".webp", ".pdf",
    };

    public bool CanPreview(string path)
        => !string.IsNullOrEmpty(path) && Previewable.Contains(Path.GetExtension(path));

    public ValueTask<PalImage?> GetThumbnailAsync(string path, int maxPixelSize, CancellationToken ct = default)
    {
        if (!CanPreview(path)) return ValueTask.FromResult<PalImage?>(null);
        if (maxPixelSize <= 0) maxPixelSize = 64;

        // A landscape tile (4:3) — the common photo shape, so aspect-fit layout is exercised, not just
        // the square case. Colour is derived from the path: distinct per file, identical per run.
        var w = maxPixelSize;
        var h = Math.Max(1, maxPixelSize * 3 / 4);
        var seed = (uint)StringComparer.Ordinal.GetHashCode(path);
        byte b = (byte)(40 + seed % 180), g = (byte)(40 + (seed >> 8) % 180), r = (byte)(40 + (seed >> 16) % 180);

        var bgra = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            bgra[i * 4 + 0] = b;
            bgra[i * 4 + 1] = g;
            bgra[i * 4 + 2] = r;
            bgra[i * 4 + 3] = 255;   // opaque: premultiplied, fully covered
        }
        return ValueTask.FromResult<PalImage?>(new PalImage(w, h, bgra));
    }
}

/// <param name="open">Opens a real file or folder. Without it, launching does nothing.</param>
public sealed class FakeAppEnvironment(Func<string, CancellationToken, Task>? open) : IAppEnvironment
{
    public FakeAppEnvironment() : this(null) { }

    private static readonly IReadOnlyList<RunningApp> Running = new[]
    {
        new RunningApp("fake.notepad", "Notepad", 1001),
    };

    private static readonly IReadOnlyList<InstalledApp> Installed = new[]
    {
        new InstalledApp("fake.notepad", "Notepad", null),
        new InstalledApp("fake.explorer", "Windows Explorer", null),
    };

    public ValueTask<IReadOnlyList<RunningApp>> GetRunningAppsAsync(CancellationToken ct = default)
        => ValueTask.FromResult(Running);

    public ValueTask<IReadOnlyList<InstalledApp>> EnumerateInstalledAppsAsync(CancellationToken ct = default)
        => ValueTask.FromResult(Installed);

    public Task LaunchAsync(string appIdOrPath, CancellationToken ct = default) =>
        open is not null && Path.IsPathRooted(appIdOrPath) ? open(appIdOrPath, ct) : Task.CompletedTask;

    public event EventHandler<RunningApp>? AppLaunched;
    public event EventHandler<RunningApp>? AppTerminated;
    public event EventHandler<IReadOnlyList<InstalledApp>>? InstalledAppsChanged;
}

public sealed class FakePermissionBroker(PermissionState initial = PermissionState.Granted) : IPermissionBroker
{
    // The fake environment grants everything so zero-permission code paths and
    // granted code paths both exercise cleanly.
    private readonly Dictionary<ShellPermission, PermissionState> _states = new();

    public ValueTask<PermissionState> GetStateAsync(ShellPermission permission, CancellationToken ct = default)
        => ValueTask.FromResult(_states.TryGetValue(permission, out var state) ? state : initial);

    /// <summary>bevel-sdss: flips a permission state and raises <see cref="PermissionChanged"/>,
    /// so consumers of the live-update contract are testable through the fake.</summary>
    public void SetState(ShellPermission permission, PermissionState state)
    {
        _states[permission] = state;
        PermissionChanged?.Invoke(this, permission);
    }

    public Task<PermissionState> RequestAsync(ShellPermission permission, CancellationToken ct = default)
        => Task.FromResult(initial);

    public event EventHandler<ShellPermission>? PermissionChanged;
}

public sealed class FakeAudioPlayback : IAudioPlayback
{
    public Capabilities Capabilities => FakeData.Caps;
    public bool Muted { get; set; }

    public Task PlayAsync(string wavPath, CancellationToken ct = default) => Task.CompletedTask;
}

public sealed class FakeDockController(Capabilities? capabilities = null) : IDockController
{
    public Capabilities Capabilities { get; } = capabilities ?? FakeData.Caps;

    public Task SetAutoHideAsync(bool enabled, CancellationToken ct = default) => Task.CompletedTask;
}
