using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Pal.Windows.Tests;

/// <summary>
/// U5 (bevel-ncfp.5): the real Win32 <see cref="WindowsShellSession"/>. Two tiers:
/// <list type="bullet">
/// <item><b>Portable</b> facts assert the off-Windows contract (CI runs on macOS/Linux): reads are false,
/// actions are guarded no-ops that never throw and never touch the registry.</item>
/// <item><b>Windows-gated</b> tests (early-return off Windows) exercise read-only probes and the
/// shutdown-privilege helper in isolation. They deliberately NEVER write the registry and NEVER call <see cref="WindowsShellSession.LogOutAsync"/> — those have machine-wide effects.</item>
/// </list>
/// </summary>
public class WindowsShellSessionTests
{
    // ── Portable contract (runs on every OS) ─────────────────────────────────────────────────────

    [Fact]
    public void Capabilities_available_on_windows_only()
    {
        var caps = new WindowsShellSession().Capabilities;
        Assert.Equal(OperatingSystem.IsWindows(), caps.Available);
    }

    [Fact]
    public async Task Off_windows_reads_are_false()
    {
        if (OperatingSystem.IsWindows())
            return; // this fact pins the non-Windows behavior only

        var s = new WindowsShellSession();
        Assert.False(await s.IsRegisteredAsShellAsync());
        Assert.False(await s.IsRunAtLoginEnabledAsync());
    }

    [Fact]
    public async Task Off_windows_actions_are_no_throw_no_ops()
    {
        if (OperatingSystem.IsWindows())
            return;

        var s = new WindowsShellSession();
        // None of these may touch the registry or throw off Windows.
        await s.RegisterAsShellAsync();
        await s.UnregisterAsync();
        await s.SetRunAtLoginAsync(true);
        await s.SetRunAtLoginAsync(false);
        await s.LogOutAsync(LogoutKind.LogOut);
        await s.LogOutAsync(LogoutKind.Lock);
    }

    [Fact]
    public async Task Unregister_is_idempotent()
    {
        if (OperatingSystem.IsWindows())
            return; // it would clear the developer's own shell registration

        var s = new WindowsShellSession();

        await s.UnregisterAsync();
        await s.UnregisterAsync();
    }

    // ── Windows-gated runtime behavior ───────────────────────────────────────────────────────────

    // No round trip through the real Run key: it would replace the developer's own login entry.
    [Theory]
    [InlineData(@"C:\Bevel\current\Bevel.App.exe", null, true)]
    [InlineData(@"""c:\bevel\current\bevel.app.exe""", null, true)]
    [InlineData(@"C:\Bevel\current\Bevel.App.exe", (byte)2, true)]     // Task Manager: enabled
    [InlineData(@"C:\Bevel\current\Bevel.App.exe", (byte)3, false)]    // Task Manager: disabled
    [InlineData(@"C:\Downloads\Bevel-portable\current\Bevel.App.exe", null, false)]
    [InlineData(null, null, false)]
    public void Run_at_login_is_on_only_when_this_copy_will_start(string? runValue, byte? mark, bool expected) =>
        Assert.Equal(expected, WindowsShellSession.StartsAtLogin(runValue,
            mark is { } m ? new byte[] { m, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 } : null, @"C:\Bevel\current\Bevel.App.exe"));

    [Fact]
    public void Shut_down_also_powers_off()
    {
        Assert.Equal(0x8u, WindowsShellSession.ExitFlags(LogoutKind.Shutdown));
        Assert.Equal(0x2u, WindowsShellSession.ExitFlags(LogoutKind.Restart));
        Assert.Equal(0x0u, WindowsShellSession.ExitFlags(LogoutKind.LogOut));
    }

    [Fact]
    public void EnableShutdownPrivilege_succeeds_for_an_interactive_user()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // SE_SHUTDOWN_NAME is present (disabled) in a normal interactive token, so enabling it must succeed.
        // Isolated from any real ExitWindowsEx call — enabling a privilege has no side effect on its own.
        Assert.True(WindowsShellSession.EnableShutdownPrivilege());
    }

    [Fact]
    public void MachinePolicyShellOverride_probe_does_not_throw()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Reading the HKLM policy value is safe (read-only, no admin needed); on an unmanaged box it is absent.
        _ = WindowsShellSession.HasMachinePolicyShellOverride();
    }
}
