using Bevel.Core;
using Bevel.Desktop;
using Bevel.FileManager;
using Bevel.Pal.Abstractions;
using Bevel.Taskbar;
using Bevel.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Bevel.App;

/// <summary>
/// DI composition helpers. This is the only place concrete PALs are named (ARCH-03/DI-02).
///
/// <para>Also the role-aware home of <see cref="Bevel.Core.ISettingsService"/> (core-owns-settings,
/// bevel-6nve): Core (and the Fake PAL) binds the real DB-backed <c>SettingsService</c> — the sole
/// opener + writer of settings.db; Taskbar/Filer/Desktop bind <c>RemoteSettingsService</c>, a peer that
/// reads the core's pushed snapshot and sends changed-keys merge patches to the core over a shell-core
/// client. Taskbar reuses its existing client; Filer/Desktop add a settings-only client (their
/// window/app/tray stay direct-PAL). The Core builds NO client — it is the server.</para>
/// </summary>
public static class CompositionRoot
{
    /// <summary>Update checking, CORE ROLE ONLY (bevel-rkxb). Core already owns settings.db and serves
    /// peers; if each peer polled its own feed a five-process shell would make five times the requests and
    /// five processes would each have to decide what to do with the answer.
    ///
    /// Velopack-backed when running from an installed .app bundle (bevel-ym0 / UPD-01);
    /// <see cref="Bevel.Core.Updates.NoUpdateSource"/> for dev builds (dotnet run / tests) so they
    /// never phone home. Registered explicitly rather than left unbound so "no update source on this
    /// build" is a stated fact in the container, not a resolve-time failure.</summary>
    private static void AddUpdateChecking(IServiceCollection services)
    {
        // bevel-4b2v/bevel-ym0: Velopack owns installed updates on Windows/macOS/Linux now. The source is
        // harmless in a dev/portable run — an empty updateFeedUrl short-circuits before any network call.
        services.AddSingleton<Bevel.Core.Updates.IUpdateSource>(_ => new Updates.VelopackUpdateSource());
        services.AddSingleton<Bevel.Core.Updates.IUpdatePreparer, Updates.VelopackUpdatePreparer>();
        services.AddSingleton(_ => new Bevel.Core.Updates.UpdateCheckState(BevelConfigDir.Path));
        // Registered by TYPE rather than through a factory so the descriptor carries the implementation
        // name: RoleSelectorTests tells the helper apart from other hosted services that way, and a
        // factory registration is opaque to it.
        services.AddHostedService<Updates.UpdateCheckService>();
    }

    /// <summary>Settings for a PEER role — Taskbar / Filer / Desktop (core-owns-settings, bevel-6nve):
    /// reads and writes flow through the shell core so the peer never opens settings.db. Three pieces:
    /// <list type="bullet">
    ///   <item>The process's ONE shell-core client (bevel-4zfs), shared with the taskbar's window/app/tray
    ///     adapters when the taskbar registered it first. Filer / Desktop have no other client at all (their
    ///     window/app/tray stay direct-PAL), so for them this IS the only link to the core.</item>
    ///   <item>The on-disk snapshot cache (bevel-7s9n) the peer paints its FIRST frame from, with zero IPC,
    ///     and writes every applied snapshot through to. Rooted at the real config dir: this is the one
    ///     place a peer touches <c>~/.config/bevel</c>, and it is a cache of the core's state, not a store.</item>
    ///   <item>The remote service itself, constructed from that client and the cache.</item>
    /// </list>
    /// DI owns the client's disposal.</summary>
    private static void AddSettingsPeer(IServiceCollection services)
    {
        // ONE client per process (bevel-4zfs). The old DI-keyed second "settings" connection existed only
        // because the core pushed its snapshot burst on CONNECT — so the settings peer's early LoadAsync
        // connect would eat the tray snapshot before the tray adapter subscribed. The session protocol
        // deleted that race: nothing is pushed on connect, so the peer shares the SAME client as the
        // window/app/tray adapters (the taskbar branch registers it first; TryAdd keeps that one).
        services.TryAddSingleton(_ => ShellCore.ShellCoreEndpoint.CreateClient());
        services.AddSingleton(_ => new SettingsSnapshotCache(BevelConfigDir.Path));
        // Both ctor params are the registered singletons: the shared client + the snapshot cache.
        services.AddSingleton<ISettingsService, ShellCore.RemoteSettingsService>();
    }

    /// <summary>The taskbar process's link to the shell core: ONE client (one UDS connection) backing the
    /// window manager and app environment, and the link-health source the tray indicator tracks. The core
    /// owns the real helper stream and app watchers; the taskbar only mirrors them.</summary>
    private static void AddShellCoreClient(IServiceCollection services)
    {
        services.AddSingleton(_ => ShellCore.ShellCoreEndpoint.CreateClient());
        services.AddSingleton<IWindowManager, ShellCore.ShellCoreWindowManager>();
        services.AddSingleton<IAppEnvironment, ShellCore.ShellCoreAppEnvironment>();
        services.AddSingleton<IShellConnectionStatus>(sp => sp.GetRequiredService<ShellCore.ShellCoreClient>());
        // Only so that Properties can say whether this copy updates itself. The core does the checking.
        services.AddSingleton<Bevel.Core.Updates.IUpdatePreparer, Updates.VelopackUpdatePreparer>();
    }

    // Shared icon-pool geometry (bevel-gww.6). Co-located with the shell-core runtime dir so a
    // supervisor cleaning that dir clears the pool too. 2048 slots × up to 96×96 BGRA (covers 48pt@2x
    // Retina) ≈ 75 MB, sparse: only pages for actually-published icons ever become resident
    // (bevel-web5 raised it from 512 ≈ 19 MB; a full pool silently stops sharing). Internal so the
    // launcher's boot-time reset uses the same values (Program.RunLauncher).
    internal static string IconPoolPath => Path.Combine(BevelRuntimeDir.CoreDir, "icons.pool");
    internal const int IconPoolSlotCapacity = 2048;
    internal const int IconPoolMaxBgraBytes = 96 * 96 * 4;

    /// <summary>Creates/attaches the pool; the writer also gets a one-shot fill log 60 s after start
    /// (bevel-web5) so pool pressure is measurable instead of silent.</summary>
    private static MmfBgraPool CreatePool(bool isWriter)
    {
        var pool = MmfBgraPool.CreateOrOpen(
            IconPoolPath, IconPoolSlotCapacity, IconPoolMaxBgraBytes, isWriter: isWriter);
        if (isWriter)
        {
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false); }
                catch { return; }
                RestartDiag.Log($"icon pool: {pool.PublishedCount}/{pool.SlotCapacity} slots published");
            });
        }
        return pool;
    }

    /// <summary>
    /// Registers the selected concrete PAL's implementation of every abstraction. <paramref name="role"/>
    /// gates only what must be started EAGERLY (the helper hosted service): the plain singletons stay
    /// registered for every role but are lazy, so a role that never resolves them costs nothing.
    /// </summary>
    public static IServiceCollection AddBevelPlatform(
        this IServiceCollection services, PalKind pal, ShellRole role)
    {
        return pal switch
        {
            PalKind.MacOS => services.AddMacOSPal(role),
            PalKind.Windows => services.AddWindowsPal(role),
            PalKind.Linux => services.AddLinuxPal(role),
            // Filer shows real files, so on Linux even the demo needs the real trash.
            _ when OperatingSystem.IsLinux() => services.AddFakePal(role).AddSingleton(PreviewNotice.Demo).AddLinuxFiles(),
            _ => services.AddFakePal(role).AddSingleton(PreviewNotice.Demo),
        };
    }

    /// <summary>The Linux preview. Bevel cannot see windows or tray icons there yet, so it shows none and says
    /// so. The later registrations replace the fakes.</summary>
    private static IServiceCollection AddLinuxPal(this IServiceCollection services, ShellRole role)
    {
        services.AddFakePal(role).AddLinuxFiles();
        services.AddSingleton<IWindowManager>(_ => new Pal.Fake.FakeWindowManager([]));
        services.AddSingleton<ISystemTrayHost>(_ => new Pal.Fake.FakeSystemTrayHost([], new(false, TrayCapability.Authoritative, [])));
        services.AddSingleton<IShellSession, Bevel.Core.LogindShellSession>();
        services.AddSingleton<IAppEnvironment>(_ => new Bevel.Core.XdgAppEnvironment(new Bevel.Core.XdgFileOpener()));
        services.AddSingleton<IThumbnailProvider>(_ => NullThumbnailProvider.Instance);
        services.AddSingleton(PreviewNotice.Linux);
        if (role is ShellRole.Core) AddUpdateChecking(services);
        return services;
    }

    /// <summary>Filer shows the user's real files, so the trash and opening a file have to be real too.
    /// There is also no Dock, no menu bar to mirror and no permission to grant, so Properties must not offer
    /// them. Registered after the fakes, which they replace.</summary>
    internal static IServiceCollection AddLinuxFiles(this IServiceCollection services) => services
        .AddSingleton<ITrashStore, Bevel.Core.Vfs.XdgTrashStore>()
        .AddSingleton<IFileOpener, Bevel.Core.XdgFileOpener>()
        .AddSingleton<IDockController>(_ => new Pal.Fake.FakeDockController(Capabilities.None))
        .AddSingleton<ISystemTrayHost>(_ => new Pal.Fake.FakeSystemTrayHost(capabilities: new(true, TrayCapability.Authoritative, [])))
        .AddSingleton<IPermissionBroker>(_ => new Pal.Fake.FakePermissionBroker(PermissionState.NotApplicable))
        .AddSingleton<IAppEnvironment>(sp => new Pal.Fake.FakeAppEnvironment(sp.GetRequiredService<IFileOpener>().OpenPathAsync));

    private static IServiceCollection AddFakePal(this IServiceCollection services, ShellRole role)
    {
        services.AddSingleton<IWindowManager, Pal.Fake.FakeWindowManager>();
        services.AddSingleton<ISystemTrayHost, Pal.Fake.FakeSystemTrayHost>();
        services.AddSingleton<IDesktopEnvironment, Pal.Fake.FakeDesktopEnvironment>();
        services.AddSingleton<IShellSession, Pal.Fake.FakeShellSession>();
        services.AddSingleton<IFileOperations, Pal.Fake.FakeFileOperations>();
        services.AddSingleton<IIconProvider, Pal.Fake.FakeIconProvider>();
        services.AddSingleton<IThumbnailProvider, Pal.Fake.FakeThumbnailProvider>();
        services.AddSingleton<IAppEnvironment, Pal.Fake.FakeAppEnvironment>();
        services.AddSingleton<IFileOpener, Pal.Fake.FakeFileOpener>();
        services.AddSingleton<IPermissionBroker, Pal.Fake.FakePermissionBroker>();
        services.AddSingleton<IAudioPlayback, Pal.Fake.FakeAudioPlayback>();
        services.AddSingleton<IDockController, Pal.Fake.FakeDockController>();
        services.AddSingleton<IShellConnectionStatus, AlwaysConnectedShellStatus>();
        services.AddSingleton<ITabProvider, Pal.Fake.FakeTabProvider>();
        // Unread badges (bevel-ijln): starts empty — the scripted fake desktop invents no counts.
        services.AddSingleton<Pal.Fake.FakeAppBadgeSource>();
        services.AddSingleton<IAppBadgeSource>(sp => sp.GetRequiredService<Pal.Fake.FakeAppBadgeSource>());
        // Only the core opens settings.db, as with the real PALs: a second owner would write its old copy
        // over what another process just changed (bevel-6nve).
        if (role is ShellRole.Core) services.AddSingleton<ISettingsService, Bevel.Core.SettingsService>();
        else AddSettingsPeer(services);
        return services;
    }

    private static IServiceCollection AddMacOSPal(this IServiceCollection services, ShellRole role)
    {
        // In-process macOS PAL services (AppKit/NSWorkspace in-proc) — every role uses these directly;
        // they're lazy, so a role that never resolves one never constructs it.
        services.AddSingleton<IDesktopEnvironment, Pal.MacOS.MacOSDesktopEnvironment>();
        services.AddSingleton<IShellSession, Pal.MacOS.MacOSShellSession>();
        services.AddSingleton<IFileOperations, Pal.MacOS.MacOSFileOperations>();

        // Icons go through the shared, memory-mapped BGRA pool (bevel-gww.6): each icon is rendered once
        // and published to a file the other role processes map read-only, so a UI process never
        // re-decodes an icon the owner already has. The pool is SINGLE-WRITER — only the shell-core
        // owner publishes; the UI roles are readers (miss -> private render). The pool
        // is a container-owned singleton (disposed with the container); the decorator just borrows it.
        // The isWriter flag is now ALSO passed to the pool itself so a reader role opens the file
        // read-only and never creates/resizes/inits it (ce-review bevel-lha4).
        //
        // THE WRITER IS THE TASKBAR, NOT THE CORE (bevel-3gad). The pool was designed with Core as the
        // single writer, but RunShellCore resolves only IWindowManager/IAppEnvironment/ISystemTrayHost/
        // ISettingsService (Program.cs) and never IIconProvider. DI singletons are lazy, so the core
        // never constructed PooledIconProvider and never called TryAdd — meaning NOTHING ever wrote a
        // slot. Every role was a reader, readers never create the file, and a reader with no file
        // degrades to a detached always-misses pool (MmfBgraPool.OpenReadOnly). The shared icon cache
        // was fully implemented, correct, and completely inert: no icons.pool existed on disk at all.
        //
        // The taskbar is the right owner on both counts: it is a supervised singleton, so the
        // single-WRITER invariant still holds, and it is the process that actually renders icons. The
        // core is headless and would have to render through NSWorkspace with no UI session to justify
        // keeping it — a bigger change for no extra benefit here.
        //
        // This also survives a restart: the writer path only re-initialises when the file is new or the
        // geometry mismatches, so a taskbar crash respawn or RestartAll re-attaches to a populated pool
        // instead of re-rendering everything.
        var poolIsWriter = role is ShellRole.Taskbar;
        services.AddSingleton(_ => CreatePool(poolIsWriter));
        services.AddSingleton<IIconProvider>(sp => new PooledIconProvider(
            new Pal.MacOS.MacOSIconProvider(),
            sp.GetRequiredService<MmfBgraPool>(),
            isWriter: poolIsWriter));

        // Content previews (bevel-9elh) stay OUT of the shared icon pool: a thumbnail is per-file
        // content, not a reusable type icon, and the taskbar is the only consumer today. Purely local
        // (ImageIO / CGPDFDocument read the file in-process), so every role gets it directly.
        services.AddSingleton<IThumbnailProvider, Pal.MacOS.MacOSThumbnailProvider>();

        services.AddSingleton<IPermissionBroker, Pal.MacOS.MacOSPermissionBroker>();
        // Opening a document is a purely local `open`(1) spawn — no shell-core proxy, every role direct.
        services.AddSingleton<IFileOpener, Pal.MacOS.MacOSFileOpener>();
        services.AddSingleton<ISystemControls, Pal.MacOS.MacOSSystemControls>();
        services.AddSingleton<IAudioPlayback, Pal.MacOS.MacOSAudioPlayback>();
        services.AddSingleton<IDockController, Pal.MacOS.MacOSDockController>();
        services.AddSingleton<IVolumeLabelSource, Pal.MacOS.MacOSVolumeLabelSource>();
        // Tabs are enumerated by talking Apple Events to the target app — purely local (an osascript
        // child), so like IFileOpener every role gets the direct implementation, no core proxy.
        services.AddSingleton<ITabProvider, Pal.MacOS.MacOSTabProvider>();
        // Unread badges (bevel-ijln): read from the Dock's accessibility tree in-process — no helper
        // hop, so every role gets it direct (the taskbar process is the one that needs it).
        services.AddSingleton<IAppBadgeSource, Pal.MacOS.MacOSAppBadgeSource>();

        // Window management + app environment: the single-source-of-truth split. In the taskbar
        // process these are shell-core CLIENTS (one UDS connection to the core, which owns the helper
        // stream + the /Applications watchers). In the Core role and the (lazy, unused) filer/desktop
        // roles they are the DIRECT macOS implementations.
        if (role is ShellRole.Taskbar)
        {
            AddShellCoreClient(services);
            // The split taskbar mirrors the tray via the shell core (bevel-m3.1.1): the core owns the
            // real TrayService stream and pushes items here, exactly like windows. The NATIVE hide applies
            // IN this taskbar process (bevel-qpir): the macOS control NSStatusItem needs a serviced AppKit
            // run loop, which the headless core lacks — that is what wedged the helper's copy. Routed through
            // the host's local seam so TrayViewModel needs no platform branch.
            services.AddSingleton<ISystemTrayHost>(sp => new ShellCore.ShellCoreSystemTrayHost(
                sp.GetRequiredService<ShellCore.ShellCoreClient>(),
                applyLocalHide: hidden => Pal.MacOS.MacMenuBarControl.SetHidden(hidden)));
            // Settings peer: the same client (TryAdd keeps the one registered above) + the first-paint
            // snapshot cache + the remote service.
            AddSettingsPeer(services);
        }
        else
        {
            services.AddSingleton<IWindowManager, Pal.MacOS.MacOSWindowManager>();
            services.AddSingleton<IAppEnvironment, Pal.MacOS.MacOSAppEnvironment>();
            // Direct tray host: talks to the helper's TrayService (needs HelperLifecycle, below).
            services.AddSingleton<ISystemTrayHost, Pal.MacOS.MacOSSystemTrayHost>();
            services.AddSingleton<Pal.MacOS.HelperLifecycle>();
            // In-process window management: no link to lose, so the indicator stays hidden.
            services.AddSingleton<IShellConnectionStatus, AlwaysConnectedShellStatus>();

            if (role is ShellRole.Core)
            {
                // The shell core is the SOLE opener + writer of settings.db (core-owns-settings,
                // bevel-6nve).
                services.AddSingleton<ISettingsService, Bevel.Core.SettingsService>();
                AddUpdateChecking(services);
                // Host the helper EAGERLY only where window management actually runs: the headless core.
                // Filer/Desktop keep the singleton lazy, never started.
                services.AddHostedService(sp => sp.GetRequiredService<Pal.MacOS.HelperLifecycle>());
            }
            else
            {
                // Filer / Desktop are settings PEERS but keep window/app/tray DIRECT-PAL (in-process):
                // a settings-ONLY shell-core client so ONLY the core opens the DB; their window manager /
                // app environment / tray above are unaffected (core-owns-settings, bevel-6nve).
                AddSettingsPeer(services);
            }
        }

        return services;
    }

    /// <summary>
    /// Windows PAL wiring (bevel-ncfp, the Windows port). Mirrors <see cref="AddMacOSPal"/>'s role split
    /// exactly — same shared icon pool (single-writer = Taskbar), same shell-core CLIENT wiring for the
    /// Taskbar/peer roles, same core-owns-settings gating — but with the <c>Windows*</c> PAL impls and
    /// NO Swift helper: on Windows, window discovery is in-process (the Core owns an EnumWindows +
    /// SetWinEventHook pump thread, U3), so there is no helper lifecycle to host. U1 ships stubs.
    /// </summary>
    private static IServiceCollection AddWindowsPal(this IServiceCollection services, ShellRole role)
    {
        // In-process Windows PAL services — every role resolves these directly; lazy, so a role that
        // never resolves one never constructs it.
        services.AddSingleton<Pal.Windows.WindowsDesktopEnvironment>();
        services.AddSingleton<IDesktopEnvironment>(sp => sp.GetRequiredService<Pal.Windows.WindowsDesktopEnvironment>());
        services.AddSingleton<IShellSession, Pal.Windows.WindowsShellSession>();
        services.AddSingleton<IFileOperations, Pal.Windows.WindowsFileOperations>();
        services.AddSingleton<ITrashStore, Pal.Windows.WindowsRecycleBin>();

        // Shared memory-mapped BGRA icon pool (bevel-gww.6), identical to macOS: single-writer = the
        // TASKBAR, which owns the pool; other UI roles are readers (miss -> private render), and the
        // isWriter flag also gates whether the pool file is created/resized. See the macOS branch above
        // for why this is the taskbar and not the core (bevel-3gad): the core never resolves
        // IIconProvider, so with Core as writer nothing ever wrote a slot and the cache was inert.
        var poolIsWriter = role is ShellRole.Taskbar;
        services.AddSingleton(_ => CreatePool(poolIsWriter));
        services.AddSingleton<IIconProvider>(sp => new PooledIconProvider(
            new Pal.Windows.WindowsIconProvider(),
            sp.GetRequiredService<MmfBgraPool>(),
            isWriter: poolIsWriter));

        services.AddSingleton<IPermissionBroker, Pal.Windows.WindowsPermissionBroker>();
        services.AddSingleton<IFileOpener, Pal.Windows.WindowsFileOpener>();
        services.AddSingleton<ISystemControls, Pal.Windows.WindowsSystemControls>();
        services.AddSingleton<IAudioPlayback, Pal.Windows.WindowsAudioPlayback>();
        services.AddSingleton<IDockController>(sp => new Pal.Windows.WindowsDockController(
            sp.GetRequiredService<Pal.Windows.WindowsDesktopEnvironment>()));
        services.AddSingleton<IVolumeLabelSource, Pal.Windows.WindowsVolumeLabelSource>();
        services.AddSingleton<ITabProvider, Pal.Windows.WindowsTabProvider>();
        // No badge source on Windows yet (bevel-ijln): the shell-integration taskbar overlay-icon API is
        // per-owning-process like NSDockTile, so there is nothing to read cross-app. Empty, never invented.
        services.AddSingleton<IAppBadgeSource>(_ => NullAppBadgeSource.Instance);
        services.AddSingleton<IThumbnailProvider, Pal.Windows.WindowsThumbnailProvider>();

        // Window management + app environment: the same single-source-of-truth split as macOS. In the
        // taskbar process these are shell-core CLIENTS (one UDS connection to the core); in the Core and
        // (lazy) filer/desktop roles they are the DIRECT Windows implementations.
        if (role is ShellRole.Taskbar)
        {
            AddShellCoreClient(services);
            // Same local-hide seam as macOS (bevel-qpir): the Windows TrayNotifyWnd toggle is in-proc Win32,
            // so the split taskbar applies it directly — the headless core must not be the one to.
            services.AddSingleton<Pal.Windows.WindowsSystemTrayHost>();
            services.AddSingleton<ISystemTrayHost>(sp => new ShellCore.ShellCoreSystemTrayHost(
                sp.GetRequiredService<ShellCore.ShellCoreClient>(),
                applyLocalHide: hidden => { _ = sp.GetRequiredService<Pal.Windows.WindowsSystemTrayHost>()
                    .SetNativeTrayHiddenAsync(hidden); }));
            // Settings peer on the same client + first-paint cache (bevel-6nve / 7s9n), as on macOS.
            AddSettingsPeer(services);
        }
        else
        {
            services.AddSingleton<IWindowManager, Pal.Windows.WindowsWindowManager>();
            services.AddSingleton<IAppEnvironment, Pal.Windows.WindowsAppEnvironment>();
            services.AddSingleton<ISystemTrayHost, Pal.Windows.WindowsSystemTrayHost>();
            // In-process window management: no link to lose, so the indicator stays hidden.
            services.AddSingleton<IShellConnectionStatus, AlwaysConnectedShellStatus>();

            if (role is ShellRole.Core)
            {
                // The shell core is the SOLE opener + writer of settings.db (bevel-6nve). No helper to
                // host — Windows discovery is in-process (U3), unlike the macOS Swift helper.
                services.AddSingleton<ISettingsService, Bevel.Core.SettingsService>();
                AddUpdateChecking(services);
            }
            else
            {
                // Filer / Desktop are settings PEERS but keep window/app/tray DIRECT-PAL.
                AddSettingsPeer(services);
            }
        }

        return services;
    }

    /// <summary>Lets each feature module self-register its services (DI-01).</summary>
    public static IServiceCollection AddBevelModules(this IServiceCollection services, ShellRole role)
    {
        IModule[] modules =
        {
            new DesktopModule(),
            new TaskbarModule(),
            new FileManagerModule(),
        };

        foreach (var module in modules)
        {
            module.ConfigureServices(services);
        }

        // File > New Window (Ctrl+N): builds additional independent FileManagerWindow
        // instances sharing the VfsRoot/SettingsService singletons registered above by
        // FileManagerModule. Singleton so App and any window's NewWindow hook resolve the
        // same factory.
        services.AddSingleton<FileManagerWindowRegistry>();
        services.AddSingleton<FileManagerWindowFactory>();

        // Automation command model (08-os-interop.md §3.1 / M4): the single seam every inbound
        // surface (Apple Events, bevelctl, bevel://) funnels through. The window-coupled verbs reach a
        // file-manager surface; the filesystem verbs run on the VFS.
        services.AddSingleton<Bevel.Interop.IKnownFolders>(Bevel.Interop.SystemKnownFolders.Instance);
        // The window seam is ROLE-AWARE (bevel-e7a7). The Filer process owns a live in-process
        // FileManagerWindow graph, so it uses FileManagerShellSurface (addresses windows by registry id).
        // Every other role — crucially the persistent TASKBAR that now hosts the socket — has no such
        // graph, so it uses SpawningShellSurface, whose open/reveal verbs spawn a --role=filer process
        // instead of building a malformed window in-process. This is what lets bevelctl/bevel:// open &
        // reveal with NO Filer already running.
        if (role is ShellRole.Filer)
            services.AddSingleton<Bevel.Interop.IShellSurface, FileManagerShellSurface>();
        else
            // The persistent host's surface (bevel-e7a7): open/reveal spawn a Filer; the
            // window-coupled verbs are forwarded to the live Filers over the taskbar↔Filer channel
            // (bevel-uldj) when its client is registered (Taskbar role, below). SpawningShellSurface's
            // channel-client ctor parameter is optional (defaults to null), so the Desktop/Core roles
            // that also bind this surface but never wire the channel keep the clear "no window" fallback.
            services.AddSingleton<Bevel.Interop.IShellSurface, SpawningShellSurface>();
        // Supervised opens go through the launcher's SpawnFiler verb (bevel-t48y); the registration
        // self-degrades to the in-process spawner when unsupervised, so one registration covers both.
        services.AddSingleton<IFilerSpawner>(sp => new LauncherFilerSpawner());
        // bevel-hsvx: the taskbar stack's "Open folder" routes through the SAME supervised Filer
        // spawn as the Start menu (App.SpawnFilerSupervised), not Finder. TaskbarViewModel takes it
        // as an optional constructor parameter, so tests/hosts without the registration get null.
        services.AddSingleton<Action<string>>(sp => path => App.SpawnFilerSupervised(sp, path));

        // Taskbar↔Filer automation channel (bevel-uldj). The Filer process REGISTERS by hosting a
        // control server that answers forwarded select/query against its own in-process
        // FileManagerShellSurface; the Taskbar process resolves the client that discovers + dials those
        // Filers. Both reuse the shell-core UDS transport + HMAC-nonce auth (FilerControlEndpoint).
        if (role is ShellRole.Filer)
        {
            if (services.Any(d => d.ServiceType == typeof(ShellCore.ShellCoreClient)))
                services.AddSingleton<ShellCore.FilerActivityPublisher>();
            services.AddHostedService<FilerControlServer>();
            // Parked pre-warm (bevel-t48y): the --park Filer's hidden window waits on this host for
            // the launcher's Show dial. Non-Filer roles never register it (the server isn't hosted).
            // The concrete class is registered too — App.CreateFilerSurfaceCore hands the built window
            // to the concrete host, while FilerControlServer reads it through the interface.
            services.AddSingleton<ParkedFilerWindowHost>();
            services.AddSingleton<IParkedFilerWindowHost>(sp => sp.GetRequiredService<ParkedFilerWindowHost>());
        }
        else if (role is ShellRole.Taskbar)
            services.AddSingleton(_ => new TaskbarFilerControlClient(
                ShellCore.FilerControlEndpoint.Dir,
                ShellCore.FilerControlEndpoint.ResolveNonce()));
        services.AddSingleton<Bevel.Interop.IProgramSurface, AppEnvironmentProgramSurface>();
        // `bevelctl quit` → the launcher's Quit verb, i.e. the same teardown as Start ▸ Turn Off.
        services.AddSingleton<Bevel.Interop.IShellLifecycle, LauncherShellLifecycle>();
        services.AddSingleton<Bevel.Interop.IShellAutomation, Bevel.Interop.ShellAutomation>();
        // The bevelctl + bevel:// execution core (M4-D): both surfaces parse into a ParsedCommand and
        // run it through this router → the one IShellAutomation seam. The transports that feed it (the
        // bevelctl socket, the macOS bevel:// URL-event handler) resolve this singleton.
        services.AddSingleton<Bevel.Interop.Cli.AutomationCommandRouter>();

        // Serve the bevelctl socket from the PERSISTENT host — the always-up TASKBAR (bevel-e7a7), NOT
        // the on-demand Filer that only exists once a window is open. The taskbar has the full
        // automation DI graph; its filesystem/program verbs run directly, and its window verbs spawn an
        // Filer via SpawningShellSurface. Exactly one process binds the fixed socket path, so there is
        // never a second server on it. A bind failure is logged, never fatal.
        if (role is ShellRole.Taskbar)
            services.AddHostedService<AutomationSocketHost>();

        return services;
    }
}
