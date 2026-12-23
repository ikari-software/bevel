using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.Desktop;
using Bevel.FileManager;
using Microsoft.Extensions.DependencyInjection;

namespace Bevel.App;

public partial class App : Application
{
    public static IServiceProvider? Services { get; set; }

    /// <summary>Which surface this process hosts. Always set in <see cref="Program"/> from the resolved
    /// <c>--role</c> before the lifetime starts; each surface process runs exactly one role. The Taskbar
    /// default is just a placeholder for the never-used unset case — Program always overwrites it.</summary>
    public static ShellRole Role { get; set; } = ShellRole.Taskbar;

    /// <summary>Captured desktop lifetime, used to drive a clean shutdown from a signal handler.</summary>
    private static IClassicDesktopStyleApplicationLifetime? _lifetime;
    private static int _restartRequested;

    public static bool RestartRequested => Volatile.Read(ref _restartRequested) != 0;

    /// <summary>Requests a clean Avalonia shutdown. Safe to call before the UI is up (no-op).
    /// Marshals to the UI thread because signal handlers run on a foreign thread.</summary>
    public static void RequestExit()
    {
        // Under a launcher (split shell), quitting means quitting the WHOLE shell: hand it to the
        // launcher, which tears every process down. Standalone (all-in-one) falls through to this
        // process's own Avalonia shutdown.
        // Latch quit intent FIRST so a failed control send (stale launcher.sock) cannot look
        // like a taskbar crash — the monitor honors the marker and will not respawn (bevel-0md2).
        // Only for our own launcher: the marker now ends the shell that sees it, and a process started on
        // its own (a dev run) must not end the user's installed Bevel.
        if (Supervision.LauncherControl.IsSupervised) Supervision.QuitRequest.Write();
        if (Supervision.LauncherControl.TrySend(Supervision.LauncherControl.Command.Quit))
            return;

        ShutdownLocal();
    }

    /// <summary>
    /// Shuts down THIS process's Avalonia lifetime directly, without fanning out to the launcher. This
    /// is what a supervised child does on SIGTERM: the launcher already decided to stop it, so it must
    /// tear its own windows down cleanly (restoring the Dock, stopping the helper) rather than telling
    /// the launcher to quit again. Safe before the UI is up (no-op).
    /// </summary>
    public static void ShutdownLocal()
    {
        var lifetime = _lifetime;
        if (lifetime is null) return;
        // Signal handlers execute on a non-UI thread; Avalonia shutdown must run on the UI thread.
        Dispatcher.UIThread.Post(() => lifetime.Shutdown());
    }

    /// <summary>
    /// Targeted repair for a lost core link (bevel-corepulse): ask the launcher to respawn ONLY the
    /// shell-core process. That rebinds <c>core.sock</c>, which is what a peer needs to reconnect — a
    /// core whose socket path was unlinked keeps running and serving nobody, so the taskbar shows no
    /// windows and no tray while the process looks perfectly healthy in <c>ps</c>.
    ///
    /// <para>Returns false when there is no launcher to ask, so the caller can offer the whole-shell
    /// restart instead rather than silently doing nothing.</para>
    /// </summary>
    public static bool RequestRestartCore()
    {
        if (Supervision.LauncherControl.TrySend(Supervision.LauncherControl.Command.RestartCore))
        {
            RestartDiag.Log("RequestRestartCore: launcher-control send=true → launcher is respawning the core");
            return true;
        }

        RestartDiag.Log("RequestRestartCore: send failed (supervised=" +
                        Supervision.LauncherControl.IsSupervised + ") → caller should offer a full restart");
        return false;
    }

    /// <summary>
    /// Start ▸ "Restart to update" (bevel-ym0). Keep the launcher round-trip off the UI thread.
    /// If arming fails or the launcher disappears, leave the session running and say so.
    /// </summary>
    public static void RequestApplyUpdate(string feedUrl, Action<string> failed)
    {
        _ = Task.Run(() =>
        {
            var armed = Supervision.LauncherControl.TryApplyUpdate(feedUrl);
            RestartDiag.Log(armed
                ? "RequestApplyUpdate: update armed, shell will restart"
                : "RequestApplyUpdate: no acknowledgement, leaving the shell running");
            if (!armed) failed(Updates.UpdateAttempt.NotStartedText(RestartDiag.LogPath));
        });
    }

    /// <summary>
    /// Requests a clean shutdown followed by relaunch. Under a launcher this fans out to EVERY process
    /// (each re-execs the current binary, so the whole shell comes back on the latest build). Standalone,
    /// Program performs the in-place relaunch after the host stops, so the old helper and shell windows
    /// cannot overlap the new version.
    /// </summary>
    public static void RequestRestart()
    {
        if (Supervision.LauncherControl.TrySend(Supervision.LauncherControl.Command.RestartAll))
        {
            RestartDiag.Log("RequestRestart: launcher-control send=true → launcher restarts children in-place");
            return;
        }

        // The send didn't land. A launcher-SUPERVISED child must NOT re-exec itself — that spawns an
        // orphan standalone process (e.g. a taskbar with no core → localhost:80 gRPC failures) that races
        // the launcher's own respawn, which is exactly the intermittent "restart crashed" (bevel-1fvn).
        // Just exit; the launcher's crash-monitor brings us back on the current binary. Only a TRULY
        // standalone process (no launcher) does the in-place re-exec.
        if (Supervision.LauncherControl.IsSupervised)
        {
            // Exit THIS process only. Do NOT go through RequestExit — that writes the quit
            // marker (bevel-0md2) and the monitor would refuse to bring us back.
            RestartDiag.Log("RequestRestart: supervised but send failed → exit only (launcher monitor respawns); NO standalone re-exec");
            ShutdownLocal();
            return;
        }

        RestartDiag.Log("RequestRestart: standalone (no launcher) → in-place re-exec after host stop");
        Interlocked.Exchange(ref _restartRequested, 1);
        RequestExit();
    }

    /// <summary>
    /// Start ▸ "Show/Hide Desktop" (bevel-gdie): flip the desktop child on demand via the launcher control
    /// socket. Runs entirely OFF the UI thread — both the state query and the spawn/close command do a
    /// bounded synchronous UDS round-trip (up to a few seconds each), and the caller is a Start-menu click
    /// on the UI thread. Fire-and-forget: the desktop process appears/disappears under the launcher's
    /// supervision, nothing here awaits it. Unsupervised (all-in-one / no launcher): the query returns null
    /// and the send returns false, so this degrades to a harmless no-op instead of crashing.
    /// </summary>
    public static void ToggleDesktop()
    {
        Task.Run(() =>
        {
            var running = Supervision.LauncherControl.QueryDesktopRunning() ?? false;
            Supervision.LauncherControl.TrySend(running
                ? Supervision.LauncherControl.Command.CloseDesktop
                : Supervision.LauncherControl.Command.SpawnDesktop);
        });
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _lifetime = desktop;
            var services = Services
                ?? throw new InvalidOperationException("DI container not initialized before UI startup.");

            // Settings were loaded in Program.Main BEFORE Avalonia took over this thread as the
            // UI thread, so nothing blocks the dispatcher here (core rule: never block the UI
            // thread). Apply the whitelisted theme overrides (bevel-wym) from the loaded snapshot.
            // All roles render themed UI, so this is common to every surface.
            var settings = services.GetRequiredService<ISettingsService>();

            // Cross-process live re-theming (bevel-dob / core-owns-settings bevel-6nve): a peer role's
            // Settings/Onboarding dialog sends its change to the shell core (sole writer), which applies it
            // and BROADCASTS a fresh snapshot to every UI process; RemoteSettingsService decodes it and
            // raises Changed here, so a theme switch reskins every shell surface (taskbar, desktop, …), not
            // just the process that owns the dialog. The 750 ms DB poll this used to ride is retired —
            // the push replaces it; no process polls settings.db any more.
            //
            // Changed is raised on the shell-core TRANSPORT thread (the receive loop), and ThemeService /
            // ThemeVariants / FontService mutate Application resources + Styles, which re-templates live
            // controls — UI-thread-only work. Marshal every apply, and subscribe BEFORE the startup apply
            // below: a peer paints from its on-disk settings cache (bevel-7s9n) and the core's live snapshot
            // can land at any moment after LoadAsync — including between this subscription and the startup
            // read of Current. Subscribing first means such a snapshot is applied by the (posted) handler
            // right after this method returns; the same theme applied twice is a no-op in ThemeService.
            settings.Changed += () => Dispatcher.UIThread.Post(() =>
            {
                var s = settings.Current;
                // Gate the theme-coupled engines on the template swap succeeding (see the startup
                // apply below) so a failed live re-template can't desync the recolour engines.
                if (UI.ThemeService.Apply(s.ThemeId))
                {
                    UI.ThemeVariants.Apply(s);
                    UI.ThemeOptions.ApplyCrispBevels(this, settings.ThemeOverridesFor(s.ThemeId).CrispBevels ?? false);
                }
                UI.FontService.Apply(s.UiFontFamily);

                // Folder Options → apply live to every open file-manager window: update the app-wide
                // extension-hiding flag and re-list each window (also re-runs the hidden-file filter).
                // Null in non-FM roles (taskbar/desktop), where the fan-out is a no-op.
                Bevel.FileManager.Components.ItemViewModel.HideKnownExtensions = s.HideKnownExtensions;
                if (services.GetService<FileManagerWindowRegistry>() is { } fmReg)
                    foreach (var w in fmReg.All())
                        w.ApplyFolderOptions();   // info-pane style + column + re-list
            });

            // The system's high contrast setting overrides the theme while it is on.
            if (PlatformSettings is { } platform)
                platform.ColorValuesChanged += (_, _) => Dispatcher.UIThread.Post(() =>
                {
                    if (UI.ThemeService.Apply(settings.Current.ThemeId)) UI.ThemeVariants.Apply(settings.Current);
                });

            // Theme token bundle first (PKG-03) — the baseline the user overrides layer on top of.
            // Gate the theme-COUPLED engines (colour variant + crisp bevels) on the template swap
            // actually succeeding: applying a theme's colour variant while its template failed to load
            // leaves the two recolour engines disagreeing about the active theme (ce-review).
            if (UI.ThemeService.Apply(settings.Current.ThemeId))
            {
                UI.ThemeOptions.ApplyCrispBevels(
                    this, settings.ThemeOverridesFor(settings.Current.ThemeId).CrispBevels ?? false);
                // The active theme's appearance variant (W2K-01 colour scheme / Luna colour+gloss). The
                // theme owns its options via ThemeVariants, which routes to the right engine and clears
                // the others so shared chrome keys don't bleed across themes.
                UI.ThemeVariants.Apply(settings.Current);
            }
            // UI font override (FNT-01) — orthogonal to the theme, so applied regardless.
            UI.FontService.Apply(settings.Current.UiFontFamily);
            // Folder Options is an app-wide flag read by every ItemViewModel; seed it before the first
            // filer window lists a directory so a persisted "hide extensions" is honoured on first paint.
            Bevel.FileManager.Components.ItemViewModel.HideKnownExtensions = settings.Current.HideKnownExtensions;

            // Create only this process's surface. The shell always runs split (--role=…), so exactly
            // one block below runs and sets MainWindow to its own window. Only the taskbar role resolves
            // the window manager / app environment, so in the other roles those singletons (and the
            // helper) are never constructed.
            var role = Role;

            // Split-mode chrome (the taskbar and desktop processes) is the environment, not an app:
            // it must have no Dock tile and stay out of Cmd-Tab. Marking the process .accessory also
            // fixes bevel-nji — the Swift helper enumerates only .regular apps' windows, so the
            // chrome's own transient popups (tooltips, menus) stop leaking into the taskbar's
            // foreign-window list (where they registered as windows, shifted the bar, and dismissed
            // themselves). NOT applied to the Filer role: its file-manager window SHOULD appear in
            // the taskbar.
            if (OperatingSystem.IsMacOS() && role is ShellRole.Taskbar or ShellRole.Desktop)
                Pal.MacOS.ShellActivation.HideFromDock();

            if (role is ShellRole.Desktop)
                CreateDesktopSurface(desktop);
            if (role is ShellRole.Taskbar)
            {
                // Publish the taskbar↔Filer channel's rendezvous dir + shared nonce into this
                // process's env BEFORE any Filer is spawned (Start-menu places, open/reveal), so every
                // spawned Filer inherits the same discovery root + secret and its control server binds
                // where this taskbar's client will look (bevel-uldj).
                ShellCore.FilerControlEndpoint.PublishForChildren();
                CreateTaskbarSurface(services, settings, desktop);
            }
            if (role is ShellRole.Filer)
                CreateFilerSurface(services, desktop);

            // bevel:// URL handler (M4-D.2 / bevel-6dc) + inbound Apple Events (M4-C / bevel-376): wired
            // in the PERSISTENT host — the always-up TASKBAR that also serves the bevelctl socket
            // (bevel-e7a7) — so both funnel through the one AutomationCommandRouter with NO Filer
            // window required. The router's window verbs resolve to SpawningShellSurface here (open/reveal
            // spawn a Filer); filesystem/program verbs run directly. Wiring these only in the taskbar
            // (never the on-demand Filer) keeps exactly one process handling inbound automation.
            if (role is ShellRole.Taskbar)
            {
                UrlActivation.Wire(this, services);
                AppleEventBridge.Wire(services);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Desktop surface: wallpaper + icon grid, behind everything. Self-contained (no PAL
    /// services resolved here — the window does its own in-process AppKit work).</summary>
    private static void CreateDesktopSurface(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            var desktopWin = new DesktopWindow { Content = new DesktopView() };
            desktopWin.Show();
            desktop.MainWindow = desktopWin;
            var connected = Services?.GetService<Bevel.Pal.Abstractions.IShellConnectionStatus>();
            Supervision.RoleHeartbeatStore.ReportReady(ShellRole.Desktop, connected?.IsConnected ?? true);
            if (connected is not null)
                connected.ConnectionChanged += (_, c) => Supervision.RoleHeartbeatStore.ReportCore(c);
        }
        catch (Exception ex)
        {
            Supervision.RoleHeartbeatStore.ReportFailed(ShellRole.Desktop, ex.ToString());
            throw;
        }
    }

    /// <summary>Taskbar right-click → "Lock the Taskbar": flips the setting and pushes it onto the live
    /// bar (bevel-cust.ctxmenu). async void, so the settings I/O is guarded — a SaveAsync failure must
    /// not crash the shell from a context-menu click (review: reliability).</summary>
    private static async void ToggleTaskbarLock(ISettingsService settings, Taskbar.TaskbarView taskbarView)
    {
        try
        {
            await settings.UpdateAsync(s => s.TaskbarLocked = !s.TaskbarLocked);
            taskbarView.ApplyLocalSettings(settings.Current);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[app] ToggleTaskbarLock failed (swallowed): {ex.Message}");
        }
    }

    /// <summary>Fire-and-forget session start, OBSERVED (bevel-j5mr). A start waits for its link's Hello to
    /// be answered and rethrows that Hello's failure (the link dropped mid-Hello, or the core never answered
    /// within the bound) where it used to return quietly. Not fatal: the reconnect supervisor re-Hellos on
    /// the next link by itself. So log it rather than let it surface as an unobserved task exception.</summary>
    private static async Task StartCoreSessionAsync(ShellCore.ShellCoreClient core)
    {
        try { await core.StartSessionAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            RestartDiag.Log($"StartSessionAsync failed ({ex.GetType().Name}: {ex.Message}); the reconnect re-Hello recovers");
        }
    }

    /// <summary>Persist the taskbar row count off a resize drag. async void, guarded — a SaveAsync
    /// fault must not surface as an unobserved task exception (ce-review: reliability).</summary>
    private static async void PersistRows(ISettingsService settings, int rows)
    {
        try { await settings.UpdateAsync(s => s.TaskbarRows = rows); }
        catch (Exception ex) { Console.Error.WriteLine($"[app] persist TaskbarRows failed (swallowed): {ex.Message}"); }
    }

    /// <summary>Opens the Taskbar Properties dialog (Start ▸ Settings ▸ Taskbar and Start Menu…),
    /// wiring it to apply clock changes to THIS live taskbar instantly — the dialog and the clock live
    /// in the same process, so no cross-process settings broadcast is needed. A fresh transient window
    /// each time is fine: it's a modeless properties sheet.</summary>
    private static void OpenTaskbarSettings(IServiceProvider services, Taskbar.TaskbarView taskbarView)
    {
        var win = services.GetRequiredService<Taskbar.OnboardingWindow>();
        // ShellModel is a singleton, so this is the same instance driving the live Start menu. The
        // frequent-count cap lives on it, and settings.Changed only fires on EXTERNAL writes — so route
        // the dialog's live-apply through here too, otherwise a local frequent-count change wouldn't
        // re-cap the Start menu until a restart.
        var shellModel = services.GetRequiredService<Taskbar.ShellModel>();
        win.SetToolbarPrograms(shellModel, services.GetRequiredService<Taskbar.TaskbarViewModel>());
        win.ApplyLive = s =>
        {
            taskbarView.ApplyLocalSettings(s);
            shellModel.FrequentCap = s.TaskbarStartMenuFrequentCount;
            shellModel.FrequentExcludeOpen = s.TaskbarStartMenuFrequentExcludeOpen;   // bevel-xrx6
        };
        win.Show();
        win.Activate();
    }

    /// <summary>Taskbar surface: the bottom bar plus the machinery that drives window management
    /// (the ShellModel, the window-manager poll, and the work-area mitigator). This is the only
    /// role that resolves <c>IWindowManager</c>/<c>IAppEnvironment</c>, so only here does the helper
    /// spin up.</summary>
    private static void CreateTaskbarSurface(
        IServiceProvider services, ISettingsService settings, IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            CreateTaskbarSurfaceCore(services, settings, desktop);
        }
        catch (Exception ex)
        {
            Supervision.RoleHeartbeatStore.ReportFailed(ShellRole.Taskbar, ex.ToString());
            throw;
        }
    }

    private static void CreateTaskbarSurfaceCore(
        IServiceProvider services, ISettingsService settings, IClassicDesktopStyleApplicationLifetime desktop)
    {
        var activity = services.GetRequiredService<Taskbar.ShellModel>().Activity;
        void ReportProblem(string text) => Dispatcher.UIThread.Post(() => activity.Report(text, problem: true));
        // Blocks on the launcher's answer, so never call it on the UI thread.
        bool RepairCore()
        {
            var accepted = RequestRestartCore();
            Dispatcher.UIThread.Post(() => activity.RepairRequested(accepted));
            return accepted;
        }
        var updateNeedsAdministrator = Task.Run(Updates.InstallRoot.NeedsAdministrator);

        Taskbar.TaskbarView CreateView(Taskbar.TaskbarViewModel presentation)
        {
            var taskbarView = new Taskbar.TaskbarView
            {
                DataContext = presentation,
            };
            taskbarView.Initialize(
                settings.Current,
                services.GetService<Bevel.Pal.Abstractions.IAppEnvironment>(),
                services.GetService<Bevel.Pal.Abstractions.IIconProvider>(),
                // Content previews for the stacks' grid cells (bevel-9elh). A platform without an
                // engine binds NullThumbnailProvider, which degrades the grid to type icons.
                services.GetService<Bevel.Pal.Abstractions.IThumbnailProvider>(),
                quit: RequestExit,
                restart: RequestRestart,
                // Only offered when a launcher is actually there to respawn the core; otherwise the repair
                // menu falls back to the whole-shell restart above.
                restartCore: Supervision.LauncherControl.IsSupervised ? () => _ = Task.Run(RepairCore) : null,
                openSettings: () => OpenTaskbarSettings(services, taskbarView),
                toggleLock: () => ToggleTaskbarLock(settings, taskbarView),
                // Start-menu "places" (My Documents/Pictures/Music/Computer) open a Bevel Filer window
                // at that folder — in-process in the single-process shell, or as its own --role=filer
                // process in a split launch (the taskbar process has no filer surface).
                openFolder: path => OpenFilerAt(services, path),
                // Task-button "Show in Filer" (bevel-4nct): reveal the owning app's bundle path in a
                // Filer window — parent folder open, the bundle selected.
                revealInFiler: path => RevealInFiler(services, path),
                // Start ▸ Search → open a Bevel Filer already in Find mode (bevel-x6pv).
                openSearch: () => OpenFilerSearch(services),
                // Start ▸ Hide Bevel Desktop (bevel-gdie): stop the --role=desktop child via the launcher, and a
                // state probe, because the item only shows while that child runs.
                toggleDesktop: ToggleDesktop,
                desktopRunning: Supervision.LauncherControl.QueryDesktopRunning,
                // Tab enumeration for the task-button menu's Tabs section (bevel-a40b).
                tabProvider: services.GetService<Bevel.Pal.Abstractions.ITabProvider>(),
                // Start-menu Log Off / Shut Down dialog OS entries (bevel-4vce).
                session: services.GetService<Bevel.Pal.Abstractions.IShellSession>() is { } shellSession and not
                    (Pal.Fake.FakeShellSession or Core.LogindShellSession { Capabilities.Available: false })
                    ? (Func<Bevel.Pal.Abstractions.LogoutKind, Task>)(kind => shellSession.LogOutAsync(kind))
                    : null,
                // A peer's settings.Current can be stale at this exact moment (a cold/stale on-disk cache,
                // or the core connect still in flight) — handing the service itself lets TaskbarView catch
                // up on its OWN ISettingsService.Changed the moment the real snapshot lands, instead of
                // staying frozen at whatever TaskbarRows/etc. Initialize saw here (bevel-kclq regression).
                settingsService: settings,
                // bevel-ij3n: Start-menu update badge — query the core's UpdateCheckService.Latest.
                queryUpdate: services.GetService<ShellCore.ShellCoreClient>() is { } core
                    ? async () =>
                    {
                        await updateNeedsAdministrator.ConfigureAwait(false);
                        var resp = await core.SendAsync(new ShellCore.CoreCommand(ShellCore.CoreCommandKind.GetUpdateAvailability)).ConfigureAwait(false);
                        return (resp.UpdateAvailable ?? false, resp.UpdateVersion, resp.UpdateReady ?? false);
                    }
                    : null,
                // bevel-ym0: Start ▸ "Restart to update" applies the downloaded package via the launcher.
                applyUpdate: () => RequestApplyUpdate(settings.Current.UpdateFeedUrl, ReportProblem),
                updateNeedsAdministrator: () => updateNeedsAdministrator is { IsCompletedSuccessfully: true, Result: true });
            return taskbarView;
        }

        var taskbarView = CreateView(services.GetRequiredService<Taskbar.TaskbarViewModel>());
        // Start the background shell model's window side (subscribes to window events + starts the
        // reconcile loop) BEFORE the window manager's stream/poll, so its initial snapshot is
        // captured; then start the poll so events flow into the model. The installed-apps side
        // (StartProgramsAsync) is deferred to taskbarWin.Opened below (bevel-qf95).
        var shellModel = services.GetRequiredService<Taskbar.ShellModel>();
        shellModel.FrequentCap = settings.Current.TaskbarStartMenuFrequentCount;
        shellModel.FrequentExcludeOpen = settings.Current.TaskbarStartMenuFrequentExcludeOpen;   // bevel-xrx6
        settings.Changed += () => shellModel.FrequentCap = settings.Current.TaskbarStartMenuFrequentCount;
        settings.Changed += () => shellModel.FrequentExcludeOpen = settings.Current.TaskbarStartMenuFrequentExcludeOpen;
        shellModel.Start();
        // Stop the reconcile loop + PAL event subscriptions at exit, before the DI container is
        // torn down — otherwise they keep posting to the dispatcher into the shutdown window
        // (the class this project already hit as the bevel-fu5 SIGTERM shutdown race).
        desktop.Exit += (_, _) => shellModel.Dispose();
        if (services.GetService<Bevel.Pal.Abstractions.IWindowManager>() is Pal.MacOS.MacOSWindowManager macWm)
            _ = macWm.StartPollAsync();
        // Start the tray Changes stream where the tray is helper-backed (all-in-one / core), so the
        // mirrored menu-bar items flow to the taskbar's tray (bevel-m3.1).
        if (services.GetService<Bevel.Pal.Abstractions.ISystemTrayHost>() is Pal.MacOS.MacOSSystemTrayHost macTray)
            _ = macTray.StartPollAsync();
        var taskbarWin = new Taskbar.TaskbarWindow(
            services.GetService<Bevel.Pal.Abstractions.IDockController>(),
            settings.Current.TaskbarRows,
            services.GetService<Bevel.Pal.Abstractions.IDesktopEnvironment>())
        {
            Content = taskbarView,
        };

        // bevel-hprv: a core that is alive-but-not-serving never trips the crash-monitor (it
        // only watches HasExited). After a sustained disconnect, ask the launcher to respawn
        // just the core — same verb as the pulsing-indicator click, without waiting for one.
        var connection = services.GetService<Bevel.Pal.Abstractions.IShellConnectionStatus>();
        if (Supervision.LauncherControl.IsSupervised && connection is not null)
        {
            var autoRepair = new Supervision.LostCoreAutoRepair(
                connection, RepairCore, log: RestartDiag.Log);
            desktop.Exit += (_, _) => autoRepair.Dispose();
        }
        // Persist the row count when the user drags the bar taller/shorter (bevel-0ml). Guarded like
        // ToggleTaskbarLock — a bare `_ = UpdateAsync(...)` swallowed a SaveAsync fault into an
        // unobserved task exception (ce-review: reliability).
        taskbarWin.UserResized += rows => PersistRows(settings, rows);
        // Session protocol (bevel-4zfs): the core pushes NOTHING on connect. Every adapter (windows /
        // apps / tray / settings) is now constructed and subscribed, so START THE SESSION — the Hello
        // snapshot burst lands on a fully-wired client and can never be eaten by a too-early connect.
        // (The connection is the ShellCoreClient only in split mode; on the Fake PAL it's the always-
        // connected stub and this is a no-op.) Fire-and-forget: the burst arrives on the transport
        // thread and the adapters marshal onto their own dispatchers.
        if (connection is ShellCore.ShellCoreClient coreSession)
        {
            void OnActivity(ShellCore.CoreEvent evt)
            {
                if (evt.Kind == ShellCore.CoreEventKind.ActivitySnapshot && evt.Operations is { } items)
                    Dispatcher.UIThread.Post(() => shellModel.Activity.Apply(items));
            }
            void OnLink(object? sender, bool connected)
            {
                if (!connected) Dispatcher.UIThread.Post(shellModel.Activity.Disconnected);
            }
            coreSession.EventReceived += OnActivity;
            coreSession.ConnectionChanged += OnLink;
            shellModel.Activity.ShowOperation = async id => coreSession.IsConnected &&
                (await coreSession.SendLiveAsync(new(ShellCore.CoreCommandKind.ShowOperation, ShowOperation: id))).Ok;
            desktop.Exit += (_, _) =>
            {
                coreSession.EventReceived -= OnActivity;
                coreSession.ConnectionChanged -= OnLink;
            };
            _ = StartCoreSessionAsync(coreSession);
        }
        // bevel-qf95: stagger the post-paint work. The installed-app enumeration + icon rendering
        // (StartProgramsAsync) runs only once the window has opened — posted at Background priority
        // so it never competes with first paint/layout. No timers or sleeps: the Opened event is the
        // signal that the first frame is on its way.
        taskbarWin.Opened += (_, _) =>
            Dispatcher.UIThread.Post(shellModel.StartProgramsAsync, DispatcherPriority.Background);
        taskbarWin.SetPlacement(settings.Current.TaskbarEdge, settings.Current.TaskbarAutoHide,
            settings.Current.TaskbarReplaceExplorer);
        taskbarWin.Show();
        desktop.MainWindow = taskbarWin;
        services.GetService<PreviewNotice>()?.ShowOnce();
        Supervision.RoleHeartbeatStore.ReportReady(ShellRole.Taskbar, connection?.IsConnected ?? true);
        if (Supervision.LauncherControl.IsSupervised)
            _ = Task.Run(() =>
            {
                var running = Supervision.BuildStamp.VersionString().Split('+')[0];
                if (new Updates.UpdateAttempt(BevelConfigDir.Path).TakeFailure(running) is { } target)
                    ReportProblem(Updates.UpdateAttempt.FailedText(target, running, Updates.UpdateAttempt.LogPath()));
            });
        // Idempotent fallback kick (ce-review bevel-qf95): if the Opened post above never fired, this
        // ContextIdle post after ReportReady still starts the app enumeration, so ProgramsLoaded can
        // never stay unlatched ("(Loading…)" forever). The _programsStarted guard makes the double-kick safe.
        Dispatcher.UIThread.Post(shellModel.StartProgramsAsync, DispatcherPriority.ContextIdle);
        if (connection is not null)
            connection.ConnectionChanged += (_, c) => Supervision.RoleHeartbeatStore.ReportCore(c);

        var displays = new Taskbar.TaskbarDisplays(taskbarWin, settings, display =>
        {
            var vm = ActivatorUtilities.CreateInstance<Taskbar.TaskbarViewModel>(services,
                new Taskbar.StartMenuViewModel(shellModel));
            try
            {
                var extra = new Taskbar.TaskbarWindow(rows: settings.Current.TaskbarRows, secondary: display)
                    { Content = CreateView(vm) };
                extra.UserResized += rows => PersistRows(settings, rows);
                return extra;
            }
            catch { vm.Dispose(); throw; }
        });
        desktop.Exit += (_, _) => displays.Dispose();
        if (services.GetService<Bevel.Pal.Abstractions.IWindowManager>() is { } mitigationWm)
        {
            var mitigator = new Taskbar.WorkAreaMitigator(mitigationWm, settings, displays.Reservations);
            mitigator.Start();
            displays.Changed += mitigator.RequestMitigation;
            desktop.Exit += (_, _) => mitigator.Dispose();
        }
    }

    /// <summary>Opens a Bevel Filer window at <paramref name="path"/>. In the single-process shell the
    /// filer surface lives in THIS process, so open in-process; in a split launch the taskbar has no
    /// filer surface, so spawn the file manager as its own --role=filer process (correct window +
    /// menu setup) instead of building a malformed window in the taskbar process.</summary>
    private static void OpenFilerAt(IServiceProvider services, VfsPath path)
    {
        if (Role is ShellRole.Filer)
            services.GetRequiredService<FileManagerWindowFactory>().Create(path);
        else
            SpawnFilerSupervised(services, Program.OpenPathArg(path));
    }

    /// <summary>Spawns a Filer through the SUPERVISED launcher path, off the UI thread (bevel-hsvx).
    ///
    /// <para>Why not <see cref="Program.SpawnFiler"/> directly, which is what this used to call: that is
    /// the unsupervised dev fallback — a bare <c>Process.Start</c>. A Filer spawned that way is not
    /// respawned if it crashes, not torn down on Quit, and not restarted by RestartAll, so it keeps
    /// running the OLD binary after an update. It also never claims the pre-warmed <c>--park</c> window,
    /// so the commonest "open a folder" click paid a full process cold start while the handoff
    /// bevel-t48y built sat unused — the automation path (<see cref="SpawningShellSurface"/>) was the
    /// only caller going through the launcher.</para>
    ///
    /// <para>Why <see cref="Task.Run"/> is NOT optional here. <c>LauncherControl.TrySendPayload</c> ends
    /// in <c>.GetAwaiter().GetResult()</c> on a 3s-budgeted round trip; its own internal
    /// <c>Task.Run</c> only detaches the SynchronizationContext to avoid a deadlock, it does not make the
    /// call non-blocking for the CALLER. Every caller here is a Start-menu click handler on the UI
    /// thread, so calling <c>Spawn</c> inline would trade a cold start for a UI freeze of up to three
    /// seconds whenever the control socket is stale — a worse bug than the one being fixed.</para>
    ///
    /// <para>The chain never throws (<c>TrySendPayload</c> and <c>SpawnFiler</c> both swallow and
    /// degrade), and <see cref="LauncherFilerSpawner"/> falls back to the in-process spawner on a NACK,
    /// so an open can never silently die; the catch is belt-and-braces against an unobserved task
    /// exception if that ever stops being true.</para></summary>
    internal static void SpawnFilerSupervised(IServiceProvider services, string path, bool search = false, string? selectPath = null)
    {
        var spawner = services.GetService<IFilerSpawner>() ?? new ProcessFilerSpawner();
        _ = Task.Run(() =>
        {
            try { spawner.Spawn(path, selectPath: selectPath, search: search); }
            catch (Exception ex) { Console.Error.WriteLine($"[App] filer spawn failed: {ex.Message}"); }
        });
    }

    /// <summary>Task-button "Show in Filer" (bevel-4nct): reveal the owning app's bundle path in a
    /// Filer — the parent folder opens with the bundle selected, i.e. a reveal, not a plain open.
    /// Goes through the supervised spawn path (a spawn with <c>selectPath</c>, same as the automation
    /// seam's reveal), off the UI thread like every other filer spawn.</summary>
    private static void RevealInFiler(IServiceProvider services, string path)
    {
        // Only a rooted path can be revealed — a relative or blank one would open a filer at a
        // meaningless parent. Normalize first so the parent and the selection share one form.
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathRooted(path)) return;
        var full = System.IO.Path.GetFullPath(path);
        var parent = System.IO.Path.GetDirectoryName(full) ?? System.IO.Path.GetPathRoot(full) ?? "/";
        SpawnFilerSupervised(services, parent, selectPath: full);
    }

    /// <summary>Start ▸ Search → "For Files or Folders": open a Bevel Filer at Home already in Find
    /// mode (bevel-x6pv). In-process the factory hands back the window so we focus its Find pane; in a
    /// split launch the filer spawns with --search and enters Find mode itself.</summary>
    private static void OpenFilerSearch(IServiceProvider services)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Role is ShellRole.Filer)
            services.GetRequiredService<FileManagerWindowFactory>().Create(new VfsPath("file", home)).BeginSearch();
        else
            SpawnFilerSupervised(services, home, search: true);
    }

    /// <summary>Filer surface: the initial file-manager window (opened at the user's home) plus
    /// the Ctrl+N new-window wiring. Built via the shared factory so the SAME object graph the
    /// modules register drives the running app (VfsRoot with file + computer providers, settings,
    /// file operations).</summary>
    private static void CreateFilerSurface(
        IServiceProvider services, IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            CreateFilerSurfaceCore(services, desktop);
        }
        catch (Exception ex)
        {
            RestartDiag.Log($"filer surface failed to start: {ex}"); // supervisor-only liveness: no heartbeat write (bevel-t48y)
            throw;
        }
    }

    private static void CreateFilerSurfaceCore(
        IServiceProvider services, IClassicDesktopStyleApplicationLifetime desktop)
    {
        var factory = services.GetRequiredService<FileManagerWindowFactory>();
        var cmdArgs = Environment.GetCommandLineArgs();
        // Parked pre-warm (bevel-t48y): a --park filer builds its window HIDDEN and hands it to the
        // parked host — the launcher's Show dial later navigates it to the requested path and shows
        // it, turning an open into a frame instead of a process cold start. The open/search/select
        // argv below is the COLD path (a supervised spawn or the unsupervised fallback).
        var parked = cmdArgs.Any(a => a.Equals("--park", StringComparison.OrdinalIgnoreCase));
        // A spawned filer process (Start-menu "places") passes the folder to open via --open-path;
        // otherwise land on the user's home.
        var openArg = cmdArgs
            .FirstOrDefault(a => a.StartsWith("--open-path=", StringComparison.OrdinalIgnoreCase));
        var startPath = !string.IsNullOrEmpty(openArg)
            ? Program.ParseOpenPath(openArg.Substring("--open-path=".Length))
            : VfsPath.Home;
        var fm = factory.Create(startPath, show: !parked);
        if (parked)
            services.GetRequiredService<ParkedFilerWindowHost>().SetWindow(fm);
        // Spawned by `bevelctl open --view`.
        if (cmdArgs.FirstOrDefault(a => a.StartsWith("--view=", StringComparison.OrdinalIgnoreCase)) is { } viewArg
            && Enum.TryParse<Bevel.Interop.ViewMode>(viewArg["--view=".Length..], out var view))
            fm.SetViewMode(FileManagerShellSurface.ToFiler(view));
        // Spawned via Start ▸ Search → open straight into Find mode (bevel-x6pv).
        if (!parked && cmdArgs.Any(a => a.Equals("--search", StringComparison.OrdinalIgnoreCase)))
            fm.BeginSearch();
        // Spawned by the automation `reveal` verb (bevel-e7a7): --select=<item> queues a selection that
        // the FileManagerWindow applies once the target folder's listing finishes (SelectAfterLoad) —
        // the same model→view highlight the in-process reveal uses. Split-mode `reveal` is thus a plain
        // Filer spawn: no live in-process window required, no cross-process IPC.
        var selectArg = cmdArgs
            .FirstOrDefault(a => a.StartsWith("--select=", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(selectArg))
            fm.SelectAfterLoad(new[] { new VfsPath("file", selectArg.Substring("--select=".Length)) });
        // A parked filer must NOT set MainWindow: Avalonia's classic lifetime AUTO-SHOWS MainWindow
        // at startup (StartCore → ShowMainWindow), so assigning the hidden window materializes it on
        // screen — the user then sees a Filer they never opened, and every close is answered by the
        // supervisor's keep-1 respawn: an uncloseable window (live bug, bevel-t48y Task 5). With no
        // MainWindow the app stays headless like the core role (ShutdownMode is the default
        // OnLastWindowClose: the app runs with zero shown windows and exits when the handed-off
        // window is closed — the normal close that must never respawn).
        if (!parked)
            desktop.MainWindow = fm;

        // File > New Window (Ctrl+N): FileManagerWindow lives in Bevel.FileManager, which
        // Bevel.App references but not vice versa, so it cannot call the factory directly.
        // It instead raises this static event with the directory the new window should
        // open at (its current directory); every window's request is served by the same
        // factory, reusing the shared VfsRoot/SettingsService with fresh per-window
        // navigation/undo state.
        FileManagerWindow.NewWindowRequested += path => factory.Create(path);
        FileManagerWindow.AboutRequested += owner => _ = new Bevel.Taskbar.AboutDialog().ShowDialog(owner);
        // No Filer heartbeat writes (bevel-t48y, supervisor-only liveness): N filer instances would
        // clobber the single ShellRole.Filer slot in RoleHeartbeatStore — the FilerSupervisor reads
        // exit codes instead, and liveness/diagnostics flow through RestartDiag + per-child stderr.
    }
}