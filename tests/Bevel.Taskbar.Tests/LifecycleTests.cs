using System.Security.Cryptography;
using Avalonia.Headless.XUnit;
using Bevel.App;
using Bevel.App.ShellCore;
using Bevel.App.Supervision;
using Bevel.App.Uninstall;
using Bevel.App.Updates;
using Bevel.Core;
using Bevel.ShellCore.Ipc;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>Starting, updating, quitting and removing Bevel, decided with fakes and temp folders only.</summary>
public sealed class LifecycleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bevel-life-{Guid.NewGuid():N}"[..20]);
    private static CancellationToken Ct => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    public LifecycleTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    // ── Runtime state ──

    [Fact]
    public void Tests_do_not_share_state_with_a_running_shell()
    {
        Assert.NotEqual(BevelRuntimeDir.Root, QuitRequest.Dir);
        Assert.NotEqual(BevelRuntimeDir.HealthDir, RoleHeartbeatStore.Dir);
        Assert.StartsWith(RoleHeartbeatStore.Dir, ShellHealthAlert.StatusPath);
    }

    // ── Start and update ──

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)] // another shell is running, or the lock is unavailable
    [InlineData(true, true, false)]   // would open an administrator prompt at sign-in
    public void A_pending_update_is_applied_at_start_only_when_it_disturbs_nobody(bool lockHeld, bool admin, bool expected)
        => Assert.Equal(expected, InstallRoot.MayApplyAtStart(lockHeld, admin));

    [Fact]
    public void Only_a_windows_install_that_refuses_writes_needs_an_administrator()
    {
        var current = Directory.CreateDirectory(Path.Combine(_root, "current")).FullName + Path.DirectorySeparatorChar;
        Assert.Null(InstallRoot.Find(current, windows: true)); // portable or dev copy
        File.WriteAllText(Path.Combine(_root, "Update.exe"), "");
        Assert.Equal(_root, InstallRoot.Find(current, windows: true));
        Assert.Null(InstallRoot.Find(current, windows: false));

        Assert.False(InstallRoot.NeedsAdministrator(current, windows: true));
        Assert.Equal(2, Directory.GetFileSystemEntries(_root).Length); // the probe leaves nothing behind

        // A folder where the probe file should go is refused the same way a protected folder is.
        Directory.CreateDirectory(Path.Combine(_root, $".bevel-write-test-{Environment.ProcessId}"));
        Assert.True(InstallRoot.NeedsAdministrator(current, windows: true));
    }

    [Theory]
    [InlineData(new[] { "--veloapp-uninstall", "1.0.0" }, true)]
    [InlineData(new[] { "--squirrel-obsolete", "1.0.0" }, true)]
    [InlineData(new[] { "--pal=fake" }, false)]
    [InlineData(new string[0], false)]
    public void Installer_hooks_are_not_shell_launches(string[] args, bool expected)
        => Assert.Equal(expected, Program.IsInstallerHook(args));

    [Theory]
    [InlineData("1.2.0", "1.1.0", "1.2.0")]
    [InlineData("1.2.0", "1.2.0", null)]
    [InlineData("1.2.0", "1.3.0", null)]
    [InlineData("rubbish", "1.1.0", null)]
    public void An_update_that_did_not_take_is_reported_once(string target, string running, string? expected)
    {
        var attempt = new UpdateAttempt(_root);
        Assert.Null(attempt.TakeFailure(running));
        attempt.Record(target);
        Assert.Equal(expected, attempt.TakeFailure(running));
        Assert.Null(attempt.TakeFailure(running));
    }

    [Fact]
    public void A_failed_update_names_the_newest_updater_log()
    {
        Assert.Equal("fallback", UpdateAttempt.LogPath(Path.Combine(_root, "none"), "fallback"));
        Assert.Equal("fallback", UpdateAttempt.LogPath(_root, "fallback"));
        var old = Path.Combine(_root, "velopack.log");
        var recent = Path.Combine(_root, "velopack_BevelDesktop.log");
        File.WriteAllText(old, ""); File.WriteAllText(recent, "");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-1));
        Assert.Equal(recent, UpdateAttempt.LogPath(_root, "fallback"));
    }

    [AvaloniaFact]
    public void A_problem_report_is_shown_in_Activity()
    {
        using var center = new ActivityCenter([]);
        center.Report("The update couldn’t start.", problem: true);
        var notice = Assert.Single(center.History);
        Assert.True(notice.Problem);
        Assert.Equal(1, center.Unread);
        center.MarkRead();
    }

    // ── Health dialog ──

    [Theory]
    [InlineData(6, HealthAlertChoice.Restart)]
    [InlineData(7, HealthAlertChoice.Quit)]
    [InlineData(2, null)] // Cancel, Esc and the close button
    [InlineData(0, null)]
    public void Dismissing_the_windows_dialog_changes_nothing(int button, object? expected)
        => Assert.Equal((HealthAlertChoice?)expected, ShellHealthAlert.ChoiceFromMessageBox(button));

    [Fact]
    public void The_windows_dialog_says_what_each_button_does()
    {
        var text = ShellHealthAlert.WindowsChoiceText("Broken.");
        Assert.StartsWith("Broken.", text);
        Assert.Contains("Yes: restart Bevel", text);
        Assert.Contains("No: quit Bevel", text);
        Assert.Contains("Cancel: keep Bevel running", text);
    }

    [Theory]
    [InlineData("button returned:Restart Bevel\n", HealthAlertChoice.Restart)]
    [InlineData("button returned:Quit Bevel\n", HealthAlertChoice.Quit)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_mac_dialog_answer_is_read_back(string? output, object? expected)
        => Assert.Equal((HealthAlertChoice?)expected, ShellHealthAlert.ChoiceFromAppleScript(output));

    [Fact]
    public void A_linux_notice_passes_its_text_as_plain_arguments()
        => Assert.Equal(new[] { "--urgency=critical", "--", "Bevel", "-x \"quoted\"" },
            ShellHealthAlert.NotifySend("Bevel", "-x \"quoted\"").ArgumentList);

    [Fact]
    public void The_recovery_advice_fits_the_system()
    {
        Assert.Contains("bevel-recover.sh", IncumbentProbe.RecoveryStep(mac: true, windows: false, _root, 42));
        Assert.Contains("Task Manager", IncumbentProbe.RecoveryStep(mac: false, windows: true, _root, 42));
        Assert.Contains("kill 42", IncumbentProbe.RecoveryStep(mac: false, windows: false, _root, 42));
        var unknown = IncumbentProbe.RecoveryStep(mac: false, windows: false, _root, 0);
        Assert.DoesNotContain("kill", unknown);
        Assert.DoesNotContain(".sh", unknown);
    }

    // ── Uninstall ──

    private UninstallEnvironment Env(UninstallOs os) => new()
    {
        Os = os,
        ConfigDir = Path.Combine(_root, "config"),
        DockMarkerFile = Path.Combine(_root, "run", "claimed.json"),
        RuntimeRoot = Path.Combine(_root, "run"),
        LogDir = Path.Combine(_root, "temp"),
        AppBundlePath = "",
    };

    [Theory]
    [InlineData(UninstallOs.Windows)]
    [InlineData(UninstallOs.Linux)]
    internal void Only_a_mac_gets_mac_steps(UninstallOs os)
    {
        var env = Env(os);
        Directory.CreateDirectory(env.RuntimeRoot);
        File.WriteAllText(env.DockMarkerFile, "{}");
        var plan = UninstallPlan.Build(env);

        Assert.DoesNotContain(plan, a => a.Kind is UninstallActionKind.ResetTcc or UninstallActionKind.UnregisterBundle);
        Assert.DoesNotContain(plan, a => (a.Description + a.Target).Contains("Bevel.app", StringComparison.Ordinal)
            || a.Description.Contains("SIGTERM", StringComparison.Ordinal));
        Assert.Equal(os == UninstallOs.Windows, plan.Any(a => a.Kind == UninstallActionKind.RestoreDock));
        Assert.Equal(os == UninstallOs.Windows, plan.Any(a => a.Kind == UninstallActionKind.DisableLoginItem));
        Assert.Contains(plan, a => a.Target == (os == UninstallOs.Linux ? env.LogDir : Path.Combine(env.LogDir, "bevel-restart.log")));
        Assert.Equal(os == UninstallOs.Windows, plan[^1].Description.Contains("Settings > Apps", StringComparison.Ordinal));
        // On Windows the marker sits in the runtime root, which is not Bevel's to delete whole.
        Assert.Equal(os == UninstallOs.Linux, plan.Any(a => a.Kind == UninstallActionKind.DeletePath && a.Target == env.RuntimeRoot));
    }

    [Fact]
    public async Task A_shell_that_will_not_stop_keeps_its_settings()
    {
        var plan = UninstallPlan.Build(Env(UninstallOs.Windows));
        var ran = new List<UninstallActionKind>();
        Assert.False(await Uninstaller.RunAsync(plan, dryRun: false, execute: a =>
        {
            ran.Add(a.Kind);
            throw new TimeoutException("still here");
        }));
        Assert.Equal(new[] { UninstallActionKind.StopShell }, ran);
    }

    [Fact]
    public async Task Any_other_failed_step_does_not_stop_the_rest()
    {
        var plan = UninstallPlan.Build(Env(UninstallOs.Windows));
        var ran = 0;
        Assert.False(await Uninstaller.RunAsync(plan, dryRun: false, execute: a =>
        {
            ran++;
            return a.Kind == UninstallActionKind.DisableLoginItem ? throw new IOException("no") : Task.CompletedTask;
        }));
        Assert.Equal(plan.Count, ran);
    }

    [Fact]
    public async Task Stopping_asks_only_a_running_shell_and_waits_for_it()
    {
        var asked = 0;
        await Uninstaller.StopShellAsync(() => false, () => { asked++; return Task.CompletedTask; }, TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(0, asked);

        var left = 3;
        await Uninstaller.StopShellAsync(() => left-- > 0, () => { asked++; return Task.CompletedTask; }, TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(1, asked);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            Uninstaller.StopShellAsync(() => true, () => Task.CompletedTask, TimeSpan.Zero, Ct));
    }

    [Fact]
    public void The_lock_tells_whether_a_shell_runs()
    {
        var path = Path.Combine(_root, "shell.lock");
        Assert.False(ShellInstanceLock.IsHeld(path));
        using (Program.TryTakeInstanceLock(out _, out _, path, TimeSpan.Zero))
        {
            Assert.True(ShellInstanceLock.IsHeld(path));
            Assert.Equal(Environment.ProcessId, ShellInstanceLock.ReadIncumbentPid(path));
        }
        Assert.False(ShellInstanceLock.IsHeld(path)); // the file may remain; nobody holds it
    }

    [Fact]
    public void Lsregister_is_called_by_its_full_path()
        => Assert.Equal("/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister",
            Uninstaller.LsRegister);

    // ── --restore-shell ──

    [Theory]
    [InlineData(false, true, false, 1, 0)]  // shortcut, desktop is there: one message
    [InlineData(false, false, true, 1, 1)]  // broken session, user accepts: Explorer starts
    [InlineData(false, false, false, 1, 0)] // broken session, user declines
    [InlineData(true, false, true, 0, 0)]   // a script reads the output: no dialog, nothing started
    public void Restoring_the_shell_shows_its_result(bool hasOutput, bool explorer, bool yes, int dialogs, int starts)
    {
        int cleared = 0, shown = 0, started = 0;
        var printed = new List<string>();
        var code = RestoreShell.Run(() => cleared++, hasOutput, () => explorer,
            (text, _) => { shown++; Assert.Contains("no longer starts when you sign in", text); return yes; },
            () => started++, printed.Add);
        Assert.Equal((0, 1, dialogs, starts), (code, cleared, shown, started));
        Assert.Equal(hasOutput ? 1 : 0, printed.Count);
    }

    [Fact]
    public void A_failed_restore_is_shown_and_starts_nothing()
    {
        var shown = new List<string>();
        var code = RestoreShell.Run(() => throw new UnauthorizedAccessException("denied"), false, () => false,
            (text, _) => { shown.Add(text); return true; }, () => Assert.Fail("must not start Explorer"), _ => { });
        Assert.Equal(1, code);
        Assert.Contains("denied", Assert.Single(shown));
    }

    // ── Core link ──

    /// <summary>The core dies between answering the handshake and the client marking the link up.</summary>
    [Fact]
    public async Task A_link_dropped_while_connecting_is_dialled_again()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bvllnk-{Guid.NewGuid():N}"[..14] + ".sock");
        var nonce = RandomNumberGenerator.GetBytes(32);
        UdsMessageServer Serve()
        {
            var s = new UdsMessageServer(path, nonce, (_, _, _) => ValueTask.FromResult(CoreProtocol.Serialize(CoreResponse.Success())));
            s.Start();
            return s;
        }

        var first = Serve();
        UdsMessageServer? second = null;
        await using var core = new ShellCoreClient(path, nonce);
        var states = new List<bool>();
        core.ConnectionChanged += (_, up) => { lock (states) states.Add(up); };
        core.AfterDialForTest = async () =>
        {
            core.AfterDialForTest = null;
            await first.DisposeAsync();
            await core.TransportDropForTest.WaitAsync(Ct);
            second = Serve();
        };
        try
        {
            await Assert.ThrowsAsync<IOException>(() => core.EnsureConnectedAsync(Ct));
            await Bevel.TestSupport.Settle.UntilAsync(() => core.IsConnected, "the supervisor should dial again", TimeSpan.FromSeconds(10));
            Assert.True((await core.SendLiveAsync(new CoreCommand(CoreCommandKind.Hello), Ct)).Ok);
            lock (states) Assert.Equal(new[] { true }, states);
        }
        finally { if (second is not null) await second.DisposeAsync(); }
    }
}
