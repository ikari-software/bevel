using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Avalonia;
using Bevel.App.Supervision;
using Bevel.Core.Vfs;
using Bevel.ShellCore.Ipc;
using Bevel.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Velopack;

namespace Bevel.App;

internal static class Program
{
    // Avalonia needs an STA thread on Windows; harmless elsewhere.
    [STAThread]
    public static void Main(string[] args)
    {
        var pal = PalSelector.FromArgs(args);
        var role = RoleSelector.FromArgs(args);
        // Stash the role for App.OnFrameworkInitializationCompleted (same process, set before the
        // lifetime starts — mirrors App.Services). Restart replays argv verbatim, so --role survives.
        App.Role = role;
        RestartDiag.Log($"boot: role={role} pal={pal}");

        // bevel-vy3i: `--version` prints the stamped assembly version and exits. Packaging gates use
        // it to prove the artifact matches the tag; it must run before the Velopack hook so a query
        // never applies a pending update.
        if (args.Contains("--version"))
        {
            Console.WriteLine(Supervision.BuildStamp.VersionString());
            Environment.Exit(0);
        }

        // bevel-aqr7 Task 1: a reachable NetMQ round-trip shipped IN the app (not just a test
        // project) so an AOT publish can't trim it away — the actual gate for whether NetMQ
        // survives NativeAOT with no JIT. Before any windowing/DI setup, same as the other verbs.
        if (args.Contains("--selftest-bus"))
        {
            var ok = Bevel.ComponentBus.BusSelfTest.RoundTrip();
            Console.WriteLine(ok ? "bus-selftest: ok" : "bus-selftest: FAILED");
            Environment.Exit(ok ? 0 : 1);
        }

        // bevel-q3l (ENG-040): `Bevel --uninstall [--dry-run] [--keep-settings]`. Handled here, before
        // role dispatch, because it must work when the shell is DEAD — no DI, no PAL, no bevelctl verb.
        // This is pre-UI Main, so the blocking wait is fine (the UI thread does not exist yet).
        if (args.Contains("--uninstall"))
        {
            var env = Uninstall.UninstallEnvironment.Production(keepSettings: args.Contains("--keep-settings"));
            var plan = Uninstall.UninstallPlan.Build(env);
            var removed = Uninstall.Uninstaller.RunAsync(plan, dryRun: args.Contains("--dry-run")).GetAwaiter().GetResult();
            Environment.Exit(removed ? 0 : 1);
        }

        // bevel-9oyd (spec REQ-W3): `Bevel.App.exe --restore-shell` — the Windows escape hatch.
        // Registry-only: no DI, PAL, Avalonia, IPC or settings, so it works from Task Manager's Run
        // box when the shell is broken. Deletes HKCU Winlogon\Shell (never writes explorer.exe back
        // — that pins the fallback) and the HKCU Run value. WindowsShellSession guards every call on
        // OperatingSystem.IsWindows.
        if (args.Contains("--restore-shell"))
        {
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("--restore-shell is Windows-only.");
                Environment.Exit(2);
            }

            Environment.Exit(Uninstall.RestoreShell.RunOnWindows());
        }

        // Single instance, before Velopack (bevel-wio0): a second launch must not update the files of the
        // shell that is already running, clear its quit marker or bind its sockets. The kernel releases the
        // lock on any exit, so a crash never wedges the next launch. The installer's own hook runs
        // (--veloapp-…) start no shell and take no lock.
        ShellInstanceLock? instance = null;
        if (role == ShellRole.Launcher && !IsInstallerHook(args))
        {
            instance = TryTakeInstanceLock(out var incumbentPid, out var lockUnavailable);
            if (instance is null && !lockUnavailable)
            {
                var who = incumbentPid > 0 ? $" (launcher pid {incumbentPid})" : "";
                Console.Error.WriteLine($"[launcher] Bevel is already running{who}; this launch is exiting.");
                RestartDiag.Log($"launcher: instance lock held by another shell{who} — exiting");
                return;
            }
        }

        // Every role needs its Velopack locator. Only a whole-shell launch may auto-apply a
        // pending package. Opening a Filer or respawning a peer must never swap files mid-session.
        try
        {
            var mayApply = Updates.InstallRoot.MayApplyAtStart(
                holdsInstanceLock: instance is not null,
                needsAdministrator: instance is not null && Updates.InstallRoot.NeedsAdministrator());
            var velopack = VelopackApp.Build().SetAutoApplyOnStartup(mayApply);
            if (OperatingSystem.IsWindows())
                velopack.OnBeforeUninstallFastCallback(_ =>
                {
                    Uninstall.Uninstaller.DeleteTemporaryFiles();
                    foreach (var failed in Bevel.Pal.Windows.WindowsUninstall.Cleanup())
                        RestartDiag.Log($"uninstall: {failed}");
                });
            velopack.Run();
            if (mayApply) Updates.VelopackUpdateApplier.RecordFailedStartUpdate(new Updates.UpdateAttempt(Bevel.Core.BevelConfigDir.Path));
        }
        catch { /* an update failure must never block launch */ }

        // bevel-4b2v: Velopack shortcuts cannot pass arguments, so the installed app creates the
        // Start-menu 'Restore Windows Explorer shell' entry (Bevel.App.exe --restore-shell) itself.
        // Launcher only, idempotent, and a no-op outside a Velopack install.
        if (role == ShellRole.Launcher && OperatingSystem.IsWindows())
        {
            try { Bevel.Pal.Windows.WindowsRestoreShortcut.Ensure(); }
            catch { /* a shortcut failure must never block the shell */ }
        }

        // Last-ditch crash forensics. An unhandled exception in a peer process abandons the managed stack
        // entirely: the OS crash report shows only IL_Throw -> DispatchManagedException -> PROCAbort with
        // the managed frames unsymbolicated, so "which exception, from where" is unrecoverable unless the
        // child's stderr happened to be captured. Mirror it into the persistent diag log, which every role
        // can write and which survives the process (bevel-ejon / bevel-bxol were diagnosed only because a
        // LaunchAgent's StandardErrorPath caught them by luck).
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            RestartDiag.Log($"FATAL unhandled ({role}): {e.ExceptionObject}");
            // bevel-tak: also drop a durable per-crash file (survives reboot, unlike the temp log above).
            Bevel.Core.Diagnostics.CrashLog.Write(Bevel.Core.Diagnostics.CrashLog.DefaultDir, role.ToString(),
                Environment.ProcessId, Supervision.BuildStamp.VersionString(), e.ExceptionObject as Exception, "unhandled exception");
            // Filers skip heartbeat writes entirely (bevel-t48y, supervisor-only liveness): N
            // instances would clobber the single ShellRole.Filer slot — the supervisor's close-vs-
            // crash policy reads the EXIT CODE, so a crashed filer is still fully diagnosed via
            // RestartDiag (pid-stamped above) + its per-child stderr file.
            if (role != ShellRole.Launcher && role != ShellRole.Filer)
                RoleHeartbeatStore.ReportFailed(role, e.ExceptionObject?.ToString() ?? "unhandled");
        };

        // bevel-tak: an unobserved task exception is a crash-in-waiting — log it durably, then mark it
        // observed so the finalizer does not escalate it to an unhandled one (double-counting).
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Bevel.Core.Diagnostics.CrashLog.Write(Bevel.Core.Diagnostics.CrashLog.DefaultDir, role.ToString(),
                Environment.ProcessId, Supervision.BuildStamp.VersionString(), e.Exception, "unobserved task exception");
            e.SetObserved();
        };

        if (role != ShellRole.Launcher && role != ShellRole.Filer)
            RoleHeartbeatStore.ReportStarting(role);

        // The launcher supervises OTHER processes and hosts no PAL/DI/UI of its own — branch before the
        // host is even built so it never constructs platform services.
        if (role == ShellRole.Launcher)
        {
            using (instance) RunLauncher(args);
            return;
        }

        // Compose via Microsoft.Extensions.Hosting (DI-01). The PAL is selected here,
        // at the composition root, and nowhere else (DI-02).
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services
            .AddBevelPlatform(pal, role)
            .AddBevelModules(role);

        using var host = builder.Build();
        App.Services = host.Services;

        // The shell-core owner runs HEADLESS — no Avalonia, no window. It owns the single window/app
        // projection and serves it to the UI role processes over the shell-core IPC.
        if (role == ShellRole.Core)
        {
            RunShellCore(host);
            return;
        }

        // Kick the persisted-settings load off-thread NOW so its SQLite open + WAL + parse overlaps the
        // Avalonia app construction and hosted-service start below, instead of running serially just
        // before first paint (bevel-gwb4). It's awaited before StartWithClassicDesktopLifetime — still on
        // THIS thread, before the dispatcher pumps — so it's loaded by the time theme apply reads it, and
        // nothing else touches the service until then (no concurrency, no UI-thread block).
        var settingsLoad = Task.Run(() =>
            host.Services.GetRequiredService<Bevel.Core.ISettingsService>().LoadAsync());

        // Let a termination signal (SIGTERM / SIGINT / Ctrl-C) drive a clean Avalonia
        // shutdown so window OnClosed handlers and hosted-service Dispose run (e.g. the
        // Dock controller restores the user's Dock preference). .NET on macOS does NOT
        // surface SIGTERM via Console.CancelKeyPress/AppDomain.ProcessExit, so register a
        // POSIX signal handler explicitly (bevel-3kz).
        var appBuilder = BuildAvaloniaApp();
        // Keep the registrations rooted for the whole process lifetime: PosixSignalRegistration
        // unregisters its handler once the instance is garbage-collected.
        // A SIGTERM here means "shut THIS process down" — from the launcher tearing the shell down, or
        // a bare kill. Shut down locally (don't fan back out to the launcher, which sent it): the child
        // must run its own window teardown so the Dock is restored and the helper stopped.
        // ctx.Cancel = true is REQUIRED (matching the headless sites below): it cancels .NET's
        // default SIGTERM action, which would otherwise terminate the process right after this
        // handler returns — BEFORE Avalonia's dispatcher processes the Shutdown() that ShutdownLocal
        // posts, so window OnClosed / hosted-service Dispose (Dock restore, helper stop) never run
        // (sigterm-poll-signal-cancel; this UI-process handler was the one site missing it).
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; App.ShutdownLocal(); });
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; App.ShutdownLocal(); });
        // Windows has no SIGTERM a parent can send a headless child (bevel-ncfp.2): the launcher signals
        // a named event instead. Drive the SAME local teardown so window OnClosed / hosted-service Dispose
        // still run. No-op off Windows or when unsupervised.
        using var winStop = Supervision.WindowsShutdownSignal.Register(App.ShutdownLocal);

        // Start the host so IHostedServices run (e.g. the macOS HelperLifecycle). This is
        // non-blocking — hosted services degrade gracefully rather than aborting boot.
        host.Start();

        // Ensure the settings load (kicked off-thread above) has finished before StartWithClassicDesktop-
        // Lifetime turns this into the Avalonia UI thread — theme apply in OnFrameworkInitializationCompleted
        // reads them. Blocking here is safe: no dispatcher is pumping yet (doing it INSIDE
        // OnFrameworkInitializationCompleted blocked — and once deadlocked — the UI thread instead).
        settingsLoad.GetAwaiter().GetResult();

        try
        {
            appBuilder.StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            // Stop hosted services cleanly on exit (kills the helper, restores the Dock).
            // Run on the thread pool, NOT this thread: after the desktop lifetime returns,
            // Avalonia's SynchronizationContext is still installed here, so a plain
            // .GetResult() would post StopAsync's await-continuations back to this blocked
            // main thread and deadlock — the helper never stops and the process hangs on
            // SIGTERM (only kill -9 works). Task.Run detaches from that context (bevel-fu5).
            Task.Run(() => host.StopAsync(TimeSpan.FromSeconds(5))).GetAwaiter().GetResult();
        }

        if (App.RestartRequested)
        {
            RestartDiag.Log("Program: RestartRequested flag set → in-place re-exec after host stop");
            // Let the old helper socket and NSWindows tear down before the child connects.
            Thread.Sleep(400);
            Relaunch(args);
        }
    }

    /// <summary>
    /// The <c>--role=core</c> entry point: a headless process that owns the single live window/app
    /// projection and serves it to the UI roles over the shell-core IPC. No Avalonia, no dispatcher —
    /// window management runs off the Swift helper's background gRPC stream and NSWorkspace, neither of
    /// which needs an AppKit UI run loop. The main thread simply parks on a termination signal.
    /// </summary>
    private static void RunShellCore(IHost host)
    {
        // BEVEL_DEBUG_WINDOWS=1 mirror (Kiro/Nessie focus hunt): persist the helper's window
        // diagnostics in the diag log — its stderr is the only AX-level witness we have.
        Bevel.Pal.MacOS.HelperDiagnostics.DebugLine += line => RestartDiag.Log($"helper: {line}");
        var services = host.Services;
        // The helper inherits the core process environment. Install privacy preferences before
        // its first launch, including a replacement helper started by the crash supervisor.
        var settings = services.GetRequiredService<Bevel.Core.ISettingsService>();
        settings.LoadAsync().GetAwaiter().GetResult();
        if (OperatingSystem.IsMacOS())
        {
            var exclusions = Bevel.Core.TrayPolicy.Exclusions(settings.Current.TaskbarTrayExclusions);
            if (exclusions.Length > 0)
                Environment.SetEnvironmentVariable("BEVEL_TRAY_DENY", string.Join(",",
                    new[] { Environment.GetEnvironmentVariable("BEVEL_TRAY_DENY") }.Concat(exclusions)));
            if (!settings.Current.TaskbarTrayLiveCapture)
                Environment.SetEnvironmentVariable("BEVEL_TRAY_CAPTURE", "0");
        }
        host.Start();

        var windows = services.GetRequiredService<Bevel.Pal.Abstractions.IWindowManager>();
        var apps = services.GetRequiredService<Bevel.Pal.Abstractions.IAppEnvironment>();
        var tray = services.GetRequiredService<Bevel.Pal.Abstractions.ISystemTrayHost>();

        // Warm the window + tray streams BEFORE the server enumerates (same ordering as all-in-one):
        // the polls subscribe to the helper and prime the first enumerate.
        if (windows is Pal.MacOS.MacOSWindowManager macWm)
            _ = macWm.StartPollAsync();
        if (tray is Pal.MacOS.MacOSSystemTrayHost macTray)
            _ = macTray.StartPollAsync();

        var (socketPath, nonce) = ShellCore.ShellCoreEndpoint.ForServer();
        var updateCheck = services.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<Updates.UpdateCheckService>().FirstOrDefault();
        var server = new ShellCore.ShellCoreServer(windows, apps, tray, settings, socketPath, nonce,
            updateLatest: updateCheck is null ? null : () => updateCheck.Latest);

        // Signal handling is armed BEFORE the (helper-dependent, up to ~7.5 s) seed in StartAsync (bevel-wheq
        // review): a SIGTERM/SIGINT during the seed cancels it and still reaches the ordered teardown below,
        // instead of the default action killing the process mid-seed (which orphans the helper). Cancel the
        // default action so .NET does NOT terminate the process before that teardown runs.
        using var stop = new ManualResetEventSlim(false);
        using var shutdown = new CancellationTokenSource();
        void RequestStop()
        {
            try { shutdown.Cancel(); } catch (ObjectDisposedException) { /* already tearing down */ }
            stop.Set();
        }
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; RequestStop(); });
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; RequestStop(); });
        using var winStop = Supervision.WindowsShutdownSignal.Register(RequestStop); // Windows graceful-stop (bevel-ncfp.2)
        try
        {
            server.StartAsync(shutdown.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            // Shut down while seeding: skip ReportReady and go straight to the ordered teardown.
        }
        catch (UdsSocketBusyException ex)
        {
            // Another core is LIVE on this path (bevel-wio0). Standing down is the whole fix: the old
            // code unlinked and rebound, orphaning the incumbent with settings.db still open. A
            // supervised core reports the failure so its launcher Holds + alerts instead of
            // respawning into the same wall; a bare `--role=core` just says so and exits.
            var msg = $"another shell-core is already serving {ex.SocketPath}; this core is standing down";
            Console.Error.WriteLine($"[core] {msg}");
            RestartDiag.Log($"core: {msg}");
            if (LauncherControl.IsSupervised)
                RoleHeartbeatStore.ReportFailed(ShellRole.Core, msg);
            Task.Run(() => server.DisposeAsync().AsTask()).GetAwaiter().GetResult(); // never bound → never unlinks
            Task.Run(() => host.StopAsync(TimeSpan.FromSeconds(5))).GetAwaiter().GetResult();
            Environment.ExitCode = 3;
            return;
        }
        if (!shutdown.IsCancellationRequested)
            RoleHeartbeatStore.ReportReady(ShellRole.Core, coreConnected: true);

        // Park until SIGTERM/SIGINT (handlers armed above). The supervisor (bevel-gww.4) signals this to swap
        // the core to a newer binary; a bare shell sends it on quit.
        stop.Wait();

        // Ordered teardown: stop serving + drop PAL subscriptions first, then stop the helper. Both
        // run off the thread pool to dodge any lingering synchronization context (bevel-fu5 pattern).
        Task.Run(() => server.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        Task.Run(() => host.StopAsync(TimeSpan.FromSeconds(5))).GetAwaiter().GetResult();
    }

    /// <summary>
    /// The <c>--role=launcher</c> entry point (bevel-gww.4): the multi-process shell's parent. It spawns
    /// the shell-core owner and the UI role processes in order, crash-restarts them, and listens on a
    /// control socket so a taskbar-initiated quit/restart fans out to the whole set. A restart re-execs
    /// this same binary for every child, so the shell comes back on the latest build.
    /// </summary>
    /// <param name="args">This launcher's arguments. The caller holds the instance lock.</param>
    private static void RunLauncher(string[] args)
    {
        // Endpoints the launcher owns and hands to its children via env: the shell-core socket + nonce
        // (so core and taskbar share one authenticated channel with no token-file race) and the
        // launcher's own control socket + nonce (so the taskbar can reach us to quit/restart).
        var coreSocket = ShellCore.ShellCoreEndpoint.SocketPath;
        var coreNonce = RandomNumberGenerator.GetBytes(16);
        var coreToken = Convert.ToHexString(coreNonce);
        var (controlSocket, controlNonce) = LauncherControl.CreateServerEndpoint();

        // bevel-hprc: the stamp this launcher started with — RestartAll compares it against the
        // on-disk bundle to decide "stale launcher → whole-shell relaunch" vs "restart children".
        var startStamp = BuildStamp.Current();
        var childEnv = new Dictionary<string, string>
        {
            ["BEVEL_CORE_SOCKET"] = coreSocket,
            ["BEVEL_CORE_TOKEN"] = coreToken,
            [LauncherControl.SocketEnv] = controlSocket,
            [LauncherControl.TokenEnv] = Convert.ToHexString(controlNonce),
            [BuildStamp.EnvVar] = startStamp,
        };

        // The launcher is ALSO a spawn parent (bevel-t48y: Filer windows it opens via SpawnFiler inherit
        // this process's environment, NOT the per-child childEnv injection). Export the shell-control
        // pairs into our OWN env so launcher-spawned children get everything a supervised child gets —
        // without this, a launcher-spawned Filer found no core token (the supervised flow never writes
        // the core.token file) and died after ReadNonce's 5s poll (the pid-46808 SIGABRT). Idempotent for
        // the supervised children: CreateRoleStartInfo re-applies the same values.
        foreach (var (key, value) in childEnv)
            Environment.SetEnvironmentVariable(key, value);
        // Same for the taskbar↔Filer rendezvous: the LAUNCHER now spawns Filers, so IT must publish the
        // shared dir + nonce the taskbar dials with (PublishForChildren is idempotent — the taskbar
        // reuses the inherited pair instead of minting its own, so both parents agree).
        ShellCore.FilerControlEndpoint.PublishForChildren();

        // Dependency + z-order: the shell-core owner (brings up the helper + owns window/app state)
        // first, then the UI surfaces — desktop behind, taskbar in front (the full shell the user
        // expects). Filer stays on-demand (a window the user opens), not a supervised surface.
        //
        // The desktop surface is OFF by default (user preference: it's not useful today and just gets in
        // the way — it's launched on demand from the Start menu, bevel-gdie). Set BEVEL_ENABLE_DESKTOP=1
        // to spawn it at boot. The core is always required (the taskbar is an IPC client of it); if the
        // desktop is enabled it sits at index 1 — behind the taskbar, in front of the core.
        ShellRole[] roles = Environment.GetEnvironmentVariable("BEVEL_ENABLE_DESKTOP") == "1"
            ? [ShellRole.Core, ShellRole.Desktop, ShellRole.Taskbar]
            : [ShellRole.Core, ShellRole.Taskbar];

        var processes = roles
            .Select(r => (IRoleProcess)new RoleProcess(r, CreateRoleStartInfo(r, args, childEnv)))
            .ToArray();

        // The stop latch exists BEFORE the supervisor so the skew hook can close over it: a
        // VersionSkew verdict means the RUNNING launcher predates the on-disk bundle (children
        // always respawn from the current bundle, so only the launcher side can be stale). One
        // clean whole-shell relaunch replaces the old burn-3-restarts-then-Hold cascade that
        // flickered the shell 2-3 times on every version switch.
        using var stop = new ManualResetEventSlim(false);
        var launcherStale = false;
        RoleProcessSupervisor supervisor = null!;

        // Filer supervision (bevel-t48y): a SIBLING of the role supervisor — the user opens N Filer
        // windows, so these children are keyed by instance, not by role. Close-vs-crash policy
        // (exit 0 = the user closed the window, never respawn — bevel-gdie; anything else = crash,
        // respawn at last-open-path with backoff), stderr captured per child, torn down on Quit,
        // restarted by RestartAll. Liveness is supervisor-only: filers write NO role heartbeats (N
        // instances would clobber the single Filer slot and phantom-gap the health monitor).
        var filerSupervisor = new FilerSupervisor(args, childEnv, log: msg => RestartDiag.Log(msg));

        // The whole-shell stop: latch BOTH supervisors closed before waking the main thread for the
        // ordered teardown below, so neither can respawn a child that exits during it (bevel-ply).
        void StopShell()
        {
            supervisor.RequestStop();
            filerSupervisor.RequestStop();
            stop.Set();
        }

        supervisor = new RoleProcessSupervisor(
            processes,
            pollInterval: ShellHealthMonitor.SupervisorTick,   // the tick the ready timeout counts in
            coreReadyProbe: ct => CoreSocketProbe.WaitUntilServingAsync(coreSocket, coreNonce, TimeSpan.FromSeconds(5), ct),
            log: LauncherLog,
            onLauncherStale: () =>
            {
                launcherStale = true;
                StopShell();
            },
            launcherIsStale: () => BuildStamp.Current() != startStamp,
            // bevel-hprv: process-alive is not "serving". A core that lost core.sock stays up in ps
            // while every peer shows the disconnected indicator. And (bevel-wio0) a socket that
            // EXISTS — even one that accepts connections — is not proof it is OUR core: the probe is
            // an authenticated handshake with this session's nonce, so a hijacked/foreign core.sock
            // reads as unhealthy instead of being certified.
            coreHealthyProbe: ct => CoreSocketProbe.IsServingAsync(coreSocket, coreNonce, ct),
            quitRequested: QuitRequest.Exists,
            onQuitRequested: StopShell,
            health: new ShellHealthMonitor(BuildStamp.Current),
            // bevel-f4g5: a Hold dialog now offers a way forward — Restart takes the same whole-shell
            // relaunch path as onLauncherStale, Quit just stops the launcher (ordered teardown below).
            onAlert: v => ShellHealthAlert.Show(v, choice =>
            {
                if (choice == HealthAlertChoice.Restart) launcherStale = true;
                StopShell();
            }));

        // bevel-web5: reclaim a nearly-full shared icon pool at launcher boot — the one moment no
        // reader can be mapped (instance lock held above, no children spawned yet). A pool ≥80% full
        // is deleted here; the writer recreates it empty on first use.
        MmfBgraPool.DeleteIfNearlyFull(
            CompositionRoot.IconPoolPath, CompositionRoot.IconPoolSlotCapacity, CompositionRoot.IconPoolMaxBgraBytes, threshold: 0.8);

        // Stand down BEFORE anything is spawned or cleared (bevel-9790). The lock above and a live socket
        // are independent detectors — an orphaned core can still serve core.sock (2026-10-12). The gate
        // probes BOTH sockets, and only on "nobody home" clears the previous session's quit marker /
        // heartbeats (they must not suppress crash-respawn or look like a live child) and starts the
        // children, in that order. Everything above only builds objects and sets this process's env.
        if (IncumbentProbe.Gate(controlSocket, coreSocket,
                IncumbentProbe.RecoveryStep(OperatingSystem.IsMacOS(), OperatingSystem.IsWindows(), AppContext.BaseDirectory,
                    RoleHeartbeatStore.Read(ShellRole.Core) is { Stale: false } core ? core.Pid : 0),
                log: LauncherLog,
                alert: ShellHealthAlert.ShowNativeThenKill,
                clearQuitMarker: () => { QuitRequest.Clear(); RoleHeartbeatStore.ClearAll(); },
                spawnChildren: () => supervisor.StartAsync().GetAwaiter().GetResult()) is { } standDownExit)
        {
            Environment.ExitCode = standDownExit;
            return;
        }

        filerSupervisor.Start();

        const int RestartAckFlushMs = 50;

        // Control server: the taskbar's quit/restart buttons arrive here and fan out to the whole shell.
        var control = new UdsMessageServer(controlSocket, controlNonce, async (_clientId, payload, ct) =>
        {
            if (payload.Length >= 1)
            {
                switch ((LauncherControl.Command)payload.Span[0])
                {
                    case LauncherControl.Command.RestartAll:
                        // bevel-fy9z: NEVER run the restart inside the control request. The REQUESTER is
                        // itself a supervised child this restart tears down, so an ack sent after killing
                        // can never be delivered (the sender then times out and shuts itself down,
                        // racing the respawn); and any throw inside this handler would, on the installed
                        // build, kill the launcher after every child was already killed — nothing comes
                        // back and, with only stderr logging, nothing is recorded. Reply first, restart
                        // on a background task, swallow EVERYTHING: the launcher must survive RestartAll.
                        RestartDiag.Log("launcher: received RestartAll → ack + scheduling restart");
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                // Give the ack frame time to flush to the sender before it is killed.
                                await Task.Delay(RestartAckFlushMs, CancellationToken.None).ConfigureAwait(false);
                                var relaunching = await supervisor.RestartAllAsync(CancellationToken.None).ConfigureAwait(false);
                                if (relaunching)
                                    // bevel-hprc: stale launcher — the whole-shell relaunch hook fired; skip the
                                    // filer restart too, the relaunch teardown owns all child teardown.
                                    RestartDiag.Log("launcher: RestartAll escalated to whole-shell relaunch");
                                else
                                {
                                    await filerSupervisor.RestartAllAsync(CancellationToken.None).ConfigureAwait(false);
                                    RestartDiag.Log("launcher: RestartAllAsync completed (children respawned in-place)");
                                }
                            }
                            catch (Exception ex)
                            {
                                // Restart is best-effort; the crash-monitor backstop respawns anything left
                                // down. The launcher itself must NEVER exit from a restart request.
                                RestartDiag.Log($"launcher: RestartAllAsync failed ({ex.GetType().Name}: {ex.Message}); launcher stays up, monitor will respawn");
                            }
                        });
                        break;
                    case LauncherControl.Command.ApplyUpdate:
                        var feedUrl = LauncherControl.DecodeApplyUpdate(payload.Span);
                        if (string.IsNullOrEmpty(feedUrl))
                        {
                            RestartDiag.Log("launcher: ApplyUpdate payload undecodable — NACK");
                            return new byte[] { 0 };
                        }
                        if (!Updates.VelopackUpdateApplier.TryApply(feedUrl, args, RestartDiag.Log,
                                new Updates.UpdateAttempt(Bevel.Core.BevelConfigDir.Path)))
                        {
                            RestartDiag.Log("launcher: update not armed — NACK, shell stays up");
                            return new byte[] { 0 };
                        }
                        // Reply before teardown kills the requesting taskbar.
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(RestartAckFlushMs, CancellationToken.None).ConfigureAwait(false);
                            StopShell();
                        });
                        break;
                    case LauncherControl.Command.RestartCore:
                        // Answer first: starting a core can outlast the sender's wait, which then reports a
                        // repair that is working as failed.
                        _ = Task.Run(async () =>
                        {
                            try { await supervisor.RestartCoreAsync(CancellationToken.None).ConfigureAwait(false); }
                            catch (Exception ex) { RestartDiag.Log($"launcher: RestartCore failed ({ex.Message}); the monitor will retry"); }
                        });
                        break;
                    case LauncherControl.Command.Quit:
                        // Latch BEFORE waking the waiter — without RequestStop the monitor can
                        // respawn a child that exits during teardown, and Quit looks like Restart
                        // (bevel-0md2 / the bevel-ply race on the quit path only).
                        StopShell();
                        break;
                    // Desktop Show/Hide toggle (bevel-gdie): spawn/kill the --role=desktop child on demand.
                    // The factory re-uses CreateRoleStartInfo so the runtime desktop inherits the EXACT same
                    // core socket/token + control env as a boot-time desktop (BEVEL_ENABLE_DESKTOP=1) — it's
                    // a client of the already-running core, torn down cleanly by the supervisor on Hide/quit.
                    case LauncherControl.Command.SpawnDesktop:
                        RestartDiag.Log("launcher: received SpawnDesktop → supervisor.SpawnRoleAsync(Desktop)");
                        await supervisor.SpawnRoleAsync(
                            ShellRole.Desktop,
                            () => new RoleProcess(ShellRole.Desktop, CreateRoleStartInfo(ShellRole.Desktop, args, childEnv)),
                            ct).ConfigureAwait(false);
                        break;
                    case LauncherControl.Command.CloseDesktop:
                        RestartDiag.Log("launcher: received CloseDesktop → supervisor.CloseRoleAsync(Desktop)");
                        await supervisor.CloseRoleAsync(ShellRole.Desktop, ct).ConfigureAwait(false);
                        break;
                    case LauncherControl.Command.QueryDesktop:
                        // Reply byte carries state (1 up / 0 down) instead of the plain ack below.
                        return new[] { (byte)(await supervisor.IsRoleRunningAsync(ShellRole.Desktop, ct).ConfigureAwait(false) ? 1 : 0) };
                    // bevel-t48y: the taskbar (or any supervised role) asks the launcher to open a
                    // Filer. The FilerSupervisor spawns it as a supervised launcher child (direct start
                    // for TCC attribution, captured stderr, teardown/restart/close-vs-crash policy).
                    // A failed spawn NACKs (0) so the caller's fallback runs instead of a silent loss —
                    // and the old invisible-failure class (Process.Start of a detached shell "succeeding")
                    // is gone: a false ack now MEANS a live supervised child.
                    case LauncherControl.Command.SpawnFiler:
                        if (LauncherControl.DecodeSpawnFiler(payload.Span) is { } open)
                        {
                            RestartDiag.Log($"launcher: received SpawnFiler → {open.OpenPath} (search={open.Search}, select={open.SelectPath ?? "-"})");
                            return new[] { (byte)(await filerSupervisor.OpenAsync(open.OpenPath, open.Search, open.SelectPath, ct, open.View).ConfigureAwait(false) ? 1 : 0) };
                        }
                        RestartDiag.Log("launcher: SpawnFiler payload undecodable — NACK");
                        return new byte[] { 0 };
                }
            }
            return new byte[] { 1 }; // ack
        });
        try
        {
            control.Start();
        }
        catch (UdsSocketBusyException ex)
        {
            // Another launcher is LIVE on our control socket. Standing down is already the INTENT —
            // the exception's own message says "standing down instead of hijacking" (bevel-wio0) —
            // but nothing caught it on this path, so standing down was implemented as SIGABRT. That
            // is the crash this catch exists for: pid 51828, 2026-10-12 12:41:27, and twice more
            // minutes earlier.
            //
            // The teardown below is the half that actually matters. By the time we get here
            // supervisor.StartAsync has ALREADY spawned core and taskbar, so aborting re-parented
            // them to launchd still holding core.sock and settings.db — which is exactly what makes
            // the NEXT launch collide the same way. One crash compounded into a stuck shell with a
            // hidden Dock and no owner. Kill our own children before leaving, in the same order as
            // the normal teardown.
            //
            // Note this is reachable even though the single-instance lock was acquired moments ago:
            // the lock (a file lease) and the socket probe (an authenticated handshake) are
            // INDEPENDENT detectors and can disagree — the incumbent launcher can be gone while its
            // socket is still served. The early IncumbentProbe (bevel-9790, right after
            // CreateServerEndpoint) now catches this before anything is spawned; this catch remains
            // as belt-and-braces for the race where the incumbent binds between that probe and here.
            var msg = $"another launcher is already serving {ex.SocketPath}; this launch is standing down";
            Console.Error.WriteLine($"[launcher] {msg}");
            RestartDiag.Log($"launcher: {msg}");
            Task.Run(async () =>
            {
                await supervisor.DisposeAsync().ConfigureAwait(false);
                await filerSupervisor.DisposeAsync().ConfigureAwait(false);
                await control.DisposeAsync().ConfigureAwait(false);  // never bound → owner-only unlink keeps the incumbent's socket
            }).GetAwaiter().GetResult();
            Environment.ExitCode = IncumbentProbe.StandDownExitCode;
            return;
        }

        // Parked pre-warm (bevel-t48y): ONE hidden --park filer so the user's first "open folder"
        // is a Show dial — a frame — instead of a process cold start. Spawned AFTER core+taskbar
        // are ready and the control server is up (off the first-paint critical path); a failure is
        // logged, never fatal — opens then take the cold-spawn path until the monitor re-parks.
        if (!filerSupervisor.ParkAsync().GetAwaiter().GetResult())
            RestartDiag.Log("launcher: initial park spawn failed — opens cold-spawn until re-park");

        // Cancel the default signal action so the ordered teardown below actually runs — without this,
        // .NET terminates the launcher before it can reap its children, orphaning the whole shell.
        // RequestStop() latches the supervisor closed SYNCHRONOUSLY here so it can't respawn a child that
        // exited on its own SIGTERM before the async teardown runs (bevel-ply).
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; StopShell(); });
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; StopShell(); });
        using var winStop = Supervision.WindowsShutdownSignal.Register(StopShell); // bevel-ncfp.2
        stop.Wait();

        // Ordered teardown off the thread pool (no lingering sync context — bevel-fu5): kill every child
        // FIRST (supervisor stop), so a slow control-server disposal can never leave the shell running
        // headless; then dispose the control server.
        Task.Run(async () =>
        {
            await supervisor.DisposeAsync().ConfigureAwait(false);
            await filerSupervisor.DisposeAsync().ConfigureAwait(false);
            await control.DisposeAsync().ConfigureAwait(false);
        }).GetAwaiter().GetResult();

        // Whole-shell relaunch AFTER teardown (bevel-t48y follow-up): the new instance's
        // single-instance lock wait (3s) covers the milliseconds between Relaunch() returning and
        // this process exiting (the lock releases at exit) — and LaunchServices `open -n` keeps
        // the app's TCC identity, so Accessibility/Screen-Recording grants carry across the swap.
        if (launcherStale)
        {
            RestartDiag.Log("launcher: skew teardown complete → whole-shell relaunch from the current bundle");
            Relaunch(args);
        }
    }

    /// <summary>Velopack starts the app with these to announce an install step, then expects it to exit.</summary>
    internal static bool IsInstallerHook(IReadOnlyList<string> args) =>
        args.Count > 0 && (args[0].StartsWith("--veloapp-", StringComparison.OrdinalIgnoreCase)
            || args[0].StartsWith("--squirrel-", StringComparison.OrdinalIgnoreCase));

    /// <summary>Takes the single-instance lock. Contention (another shell) returns null with the
    /// incumbent's pid. A lock that cannot be created AT ALL (unwritable config dir, exotic filesystem)
    /// also returns null but flags <paramref name="unavailable"/>: the shell then boots unguarded with a
    /// logged warning rather than refusing to start over a permissions quirk.</summary>
    internal static ShellInstanceLock? TryTakeInstanceLock(out int incumbentPid, out bool unavailable,
        string? path = null, TimeSpan? wait = null)
    {
        unavailable = false;
        try
        {
            return ShellInstanceLock.TryAcquire(path ?? ShellInstanceLock.DefaultPath, wait ?? ShellInstanceLock.DefaultWait, out incumbentPid);
        }
        catch (Exception ex) when (ex is not IOException)
        {
            incumbentPid = 0;
            unavailable = true;
            Console.Error.WriteLine($"[launcher] single-instance lock unavailable ({ex.Message}); continuing unguarded");
            RestartDiag.Log($"launcher: instance lock unavailable: {ex}");
            return null;
        }
    }

    /// <summary>Builds the start info for one child role process: the launcher's argv with its own
    /// <c>--role</c> replaced by the child's, plus the inherited control/shell-core environment.
    /// <paramref name="extraChildArgs"/> (bevel-t48y) appends role-specific extras — a filer child's
    /// <c>--open-path</c>/<c>--search</c>/<c>--select</c> — AFTER the role arg, so the supervised spawn
    /// path composes children with the same builder as core/taskbar/desktop.</summary>
    internal static ProcessStartInfo CreateRoleStartInfo(
        ShellRole role, IReadOnlyList<string> launcherArgs, IReadOnlyDictionary<string, string> env,
        IReadOnlyList<string>? extraChildArgs = null)
    {
        var processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot determine process path to launch role processes.");
        var entryAssemblyPath = EntryAssemblyLocation();

        var childArgs = launcherArgs
            .Where(a => !a.StartsWith("--role=", StringComparison.OrdinalIgnoreCase))
            .Append("--role=" + RoleToArg(role))
            .ToList();
        if (extraChildArgs is not null)
            childArgs.AddRange(extraChildArgs);

        var startInfo = CreateRestartStartInfo(processPath, entryAssemblyPath, childArgs);
        SetChildWorkingDirectory(startInfo, processPath, entryAssemblyPath);

        foreach (var (key, value) in env)
            startInfo.Environment[key] = value;

        return startInfo;
    }

    // Assembly.Location is empty under single-file / NativeAOT (IL3000) — which is exactly the signal
    // the relaunch path wants: no side-by-side managed DLL to re-invoke through `dotnet`, so the empty
    // string flows to CreateRestartStartInfo, which then launches the native ProcessPath directly.
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "Empty Location under single-file/AOT is handled: relaunch falls back to ProcessPath.")]
    private static string EntryAssemblyLocation() => Assembly.GetEntryAssembly()?.Location ?? "";

    private static string RoleToArg(ShellRole role) => role switch
    {
        ShellRole.Core => "core",
        ShellRole.Taskbar => "taskbar",
        ShellRole.Filer => "filer",
        ShellRole.Desktop => "desktop",
        ShellRole.Launcher => "launcher",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown shell role"),
    };

    private static void Relaunch(IReadOnlyList<string> args)
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath)) return;

        try
        {
            // macOS packaged .app: relaunch through LaunchServices (`open -n`) so the new instance keeps
            // the app's TCC identity. A raw re-exec (posix_spawn via nohup) is attributed to the spawning
            // shell, not to pl.ikari.bevel, so a granted Accessibility/Screen-Recording stops applying
            // after a restart — the tray dies and it re-prompts. `open` launches it as a real app.
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) && TryGetAppBundle(processPath) is { } bundle)
            {
                var open = new ProcessStartInfo { FileName = "/usr/bin/open", UseShellExecute = false };
                open.ArgumentList.Add("-n");        // new instance even though one is (briefly) still exiting
                open.ArgumentList.Add(bundle);
                if (args.Count > 0)
                {
                    open.ArgumentList.Add("--args");
                    foreach (var a in args) open.ArgumentList.Add(a);
                }
                RestartDiag.Log($"Relaunch: LaunchServices `open -n {bundle}` (preserves TCC identity)");
                Process.Start(open);
                return;
            }

            var entryAssemblyPath = EntryAssemblyLocation();
            var startInfo = CreateRestartStartInfo(processPath, entryAssemblyPath, args);
            SetChildWorkingDirectory(startInfo, processPath, entryAssemblyPath);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                startInfo = CreateDetachedMacOSStartInfo(startInfo);

            RestartDiag.Log($"Relaunch: exec FileName={startInfo.FileName} args=[{string.Join(' ', startInfo.ArgumentList)}] cwd={startInfo.WorkingDirectory}");
            var child = Process.Start(startInfo);
            RestartDiag.Log($"Relaunch: Process.Start returned pid={(child?.Id.ToString() ?? "null")}");
        }
        catch (Exception ex)
        {
            RestartDiag.Log($"Relaunch FAILED: {ex}");
            Console.Error.WriteLine($"Bevel restart failed: {ex.Message} (see {RestartDiag.LogPath})");
        }
    }

    /// <summary>A child runs from the entry assembly's directory (a dotnet-hosted DLL) or else from the
    /// executable's; the working directory is left as is when neither yields one. On Windows it runs from
    /// the user's home instead: a working directory is locked while in use and passes to whatever the
    /// child starts, so an app left open would keep an update from replacing the install folder.</summary>
    private static void SetChildWorkingDirectory(ProcessStartInfo startInfo, string? processPath, string? entryAssemblyPath)
        => startInfo.WorkingDirectory = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : !string.IsNullOrEmpty(entryAssemblyPath)
            ? Path.GetDirectoryName(entryAssemblyPath) ?? startInfo.WorkingDirectory
            : Path.GetDirectoryName(processPath) ?? startInfo.WorkingDirectory;

    /// <summary>Launcher supervision steps go to BOTH stderr AND the durable restart trace (bevel-fy9z):
    /// on an installed build stderr goes nowhere, which is exactly how a launcher dying inside
    /// RestartAllAsync left no trace.</summary>
    private static void LauncherLog(string msg)
    {
        Console.Error.WriteLine($"[launcher] {msg}");
        RestartDiag.Log(msg);
    }

    /// <summary>The <c>--open-path</c> text for a location: a plain path for a folder, the
    /// <c>vfs://</c> form for anything else, such as the drive list of My Computer.</summary>
    internal static string OpenPathArg(VfsPath path) => path.Scheme == "file" ? path.Value : path.ToString();

    /// <summary>Reads what <see cref="OpenPathArg"/> wrote.</summary>
    internal static VfsPath ParseOpenPath(string text) =>
        VfsPath.TryParse(text, out var path) ? path : new VfsPath("file", text);

    /// <summary>Builds a filer child's argv from the parent's own: the parent's args minus the
    /// filer-scoped switches, plus <c>--role=filer</c> and the open target (and find mode / reveal-select
    /// when given). Used by the unsupervised spawn (<see cref="SpawnFiler"/>); the launcher's supervised
    /// spawn composes its children through <see cref="CreateRoleStartInfo"/> instead (bevel-t48y).</summary>
    internal static IReadOnlyList<string> BuildFilerArgs(
        IEnumerable<string> parentArgs, string filePath, bool search = false, string? selectPath = null,
        Bevel.Interop.ViewMode? view = null)
    {
        var childArgs = parentArgs
            .Where(a => !a.StartsWith("--role=", StringComparison.OrdinalIgnoreCase)
                     && !a.StartsWith("--open-path=", StringComparison.OrdinalIgnoreCase)
                     && !a.StartsWith("--select=", StringComparison.OrdinalIgnoreCase)
                     && !a.StartsWith("--view=", StringComparison.OrdinalIgnoreCase)
                     && !a.Equals("--search", StringComparison.OrdinalIgnoreCase))
            .Append("--role=filer")
            .Append("--open-path=" + filePath)
            .ToList();
        if (search) childArgs.Add("--search");   // open the new window straight into Find mode (bevel-x6pv)
        if (!string.IsNullOrEmpty(selectPath))
            childArgs.Add("--select=" + selectPath);   // highlight this item once its folder loads (bevel-e7a7)
        if (view is not null) childArgs.Add("--view=" + view);
        return childArgs;
    }

    /// <summary>Opens a Bevel Filer window at <paramref name="filePath"/> as its OWN
    /// <c>--role=filer</c> process — the way the split shell hosts the file manager. Called from the
    /// taskbar's Start-menu "places" and from the automation command model's window verbs
    /// (<c>open</c>/<c>reveal</c>, bevel-e7a7): creating the window in the taskbar process instead gives
    /// it none of the filer surface setup, so its menu mis-renders. Reuses this process's argv (minus
    /// role / open-path / select), so the child inherits the same PAL + control/shell-core environment.
    /// <paramref name="selectPath"/> (a <c>reveal</c> target) is handed to the child via
    /// <c>--select=</c>, which <see cref="App.CreateFilerSurface"/> turns into a
    /// <c>SelectAfterLoad</c> once the folder lists.</summary>
    internal static void SpawnFiler(string filePath, bool search = false, string? selectPath = null,
        Bevel.Interop.ViewMode? view = null)
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath)) return;

        var childArgs = BuildFilerArgs(Environment.GetCommandLineArgs().Skip(1), filePath, search, selectPath, view);

        try
        {
            var entryAssemblyPath = EntryAssemblyLocation();
            var startInfo = CreateRestartStartInfo(processPath, entryAssemblyPath, childArgs);
            SetChildWorkingDirectory(startInfo, processPath, entryAssemblyPath);

            // DIRECT start — never the /bin/sh + nohup detach (bevel-t48y): a detached child loses
            // the spawning app's TCC identity (Accessibility grants stop applying to its windows)
            // and its stderr vanishes. The spawner here is the shell app itself, which outlives the
            // child in every unsupervised flow, so the child inherits our stderr like any role child.
            Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Bevel filer spawn failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Reconstructs the current launch for both a published app executable and a framework-
    /// dependent <c>dotnet Bevel.App.dll</c> invocation, preserving the original arguments.
    /// </summary>
    internal static ProcessStartInfo CreateRestartStartInfo(
        string processPath,
        string entryAssemblyPath,
        IReadOnlyList<string> args)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = processPath,
            UseShellExecute = false,
            WorkingDirectory = Environment.CurrentDirectory,
        };

        if (string.Equals(
                Path.GetFileNameWithoutExtension(processPath),
                "dotnet",
                StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(entryAssemblyPath))
        {
            startInfo.ArgumentList.Add(entryAssemblyPath);
        }

        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        return startInfo;
    }

    /// <summary>If <paramref name="processPath"/> lives inside a macOS .app bundle
    /// (…/Foo.app/Contents/MacOS/Foo), returns the bundle path (…/Foo.app); otherwise null (e.g. a dev
    /// <c>dotnet run</c>). Used so a restart of the packaged app relaunches via LaunchServices and keeps
    /// its TCC grants, instead of a raw re-exec that loses them.</summary>
    private static string? TryGetAppBundle(string processPath)
    {
        const string marker = ".app/Contents/MacOS/";
        var idx = processPath.IndexOf(marker, StringComparison.Ordinal);
        return idx >= 0 ? processPath[..(idx + ".app".Length)] : null;
    }

    /// <summary>
    /// Wraps a launch in <c>nohup … &amp;</c> so the relaunched shell survives the exiting
    /// parent process (macOS process-group / terminal session teardown).
    /// </summary>
    internal static ProcessStartInfo CreateDetachedMacOSStartInfo(ProcessStartInfo inner)
    {
        var command = new System.Text.StringBuilder("nohup ");
        command.Append(QuoteShellArgument(inner.FileName));
        foreach (var arg in inner.ArgumentList)
        {
            command.Append(' ');
            command.Append(QuoteShellArgument(arg));
        }
        var logPath = RestartDiag.LogPath;
        command.Append($" >>{QuoteShellArgument(logPath)} 2>&1 &");   // quote: TMPDIR may contain spaces/metachars (ce-review)

        return new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            WorkingDirectory = inner.WorkingDirectory,
            ArgumentList = { "-c", command.ToString() },
        };
    }

    internal static string QuoteShellArgument(string value)
        => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    // Referenced by name by the Avalonia XAML previewer/designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions { UseDBusMenu = false })   // Bevel has no system menu bar on Linux
            .LogToTrace();
}
