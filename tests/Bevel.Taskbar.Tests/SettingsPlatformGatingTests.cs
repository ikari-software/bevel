using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// bevel-platsettings: the settings dialog must not offer controls the running platform cannot act on.
/// On Windows it was showing "Accessibility Permission", "Screen Recording Permission", a Work-Area
/// Strategy described as handling "the macOS Dock", and a tray page about mirroring "the macOS menu-bar
/// icons" — all inert there. An inert control is worse than a missing one: it asks for a permission that
/// does not exist and reads as broken.
///
/// Gating is on PAL CAPABILITY rather than OperatingSystem.Is*, so these tests drive it by capability
/// and run identically on every CI runner.
/// </summary>
[Collection("TaskbarTheme")]
public class SettingsPlatformGatingTests
{


    private sealed class Dock(bool available) : IDockController
    {
        public Capabilities Capabilities { get; } =
            new(Available: available, TrayMode: TrayCapability.Authoritative, Notes: Array.Empty<string>());
        public Task SetAutoHideAsync(bool enabled, CancellationToken ct = default) => Task.CompletedTask;
    }



    private static SettingsService ScratchSettings()
        => new(Directory.CreateDirectory(Path.Combine(
               Path.GetTempPath(), "bevel-tests", Guid.NewGuid().ToString("n"))).FullName);

    private static OnboardingWindow Build(PermissionState perms, bool dockAvailable, TrayCapability trayMode)
    {
        var platform = new TestPlatform
        {
            Capabilities = new(Available: true, TrayMode: trayMode, Notes: [],
                SupportsWorkspaceFilter: dockAvailable)
        };
        return new(ScratchSettings(), new TestPermissionBroker(perms), null, new Dock(dockAvailable), platform, platform);
    }

    /// The permission probe is async and fire-and-forget, so settle the dispatcher before asserting.
    private static async Task Settle()
    {
        for (var i = 0; i < 100; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task Windows_shaped_platform_hides_every_macOS_only_section()
    {
        var w = Build(PermissionState.NotApplicable, dockAvailable: false, TrayCapability.Authoritative);
        await Settle();

        Assert.False(w.PermRowAccessibility.IsVisible);
        Assert.False(w.PermRowScreenRecording.IsVisible);
        Assert.False(w.WorkAreaSection.IsVisible);   // no Dock to have a strategy about
        Assert.False(w.TrayTab.IsVisible);
        Assert.False(w.OtherSpacesCheck.IsVisible);
        Assert.False(w.TraySection.IsVisible);       // nothing to consolidate when the tray is ours
    }

    [AvaloniaFact]
    public async Task MacOS_shaped_platform_keeps_them_all()
    {
        var w = Build(PermissionState.Granted, dockAvailable: true, TrayCapability.Mirrored);
        await Settle();

        Assert.True(w.PermRowAccessibility.IsVisible);
        Assert.True(w.PermRowScreenRecording.IsVisible);
        Assert.True(w.WorkAreaSection.IsVisible);
        Assert.True(w.TraySection.IsVisible);
        Assert.True(w.TrayTab.IsVisible);
        Assert.True(w.OtherSpacesCheck.IsVisible);
    }

    [AvaloniaFact]
    public void Workspace_filter_follows_the_window_provider_independently_of_the_tray()
    {
        var tray = new TestPlatform { Capabilities = new(true, TrayCapability.Authoritative, []) };
        var windows = new TestWindowManager
        {
            Capabilities = new(true, TrayCapability.Authoritative, [], SupportsWorkspaceFilter: true)
        };
        var w = new OnboardingWindow(ScratchSettings(), tray: tray, windows: windows);
        Assert.True(w.OtherSpacesCheck.IsVisible);
        Assert.False(w.TrayTab.IsVisible);
    }

    [AvaloniaFact]
    public async Task A_denied_permission_still_shows_its_section()
    {
        // Denied is the case the section EXISTS to fix — hiding it would strand the user with a broken
        // shell and no way to grant. Only NotApplicable means "this platform has no such permission".
        var w = Build(PermissionState.Denied, dockAvailable: true, TrayCapability.Mirrored);
        await Settle();

        Assert.True(w.PermRowAccessibility.IsVisible);
        Assert.True(w.PermRowScreenRecording.IsVisible);
    }

    [AvaloniaFact]
    public async Task Permission_rows_cover_every_ShellPermission_on_macOS()
    {
        // bevel-ct7: a new ShellPermission enum value must not ship without a row — enumerate the enum
        // and require a PermissionRow for each.
        var w = Build(PermissionState.Granted, dockAvailable: true, TrayCapability.Mirrored);
        await Settle();

        // Logical (not visual) tree: the window is never shown in a headless test, so visual
        // descendants are not materialized — the logical tree is built at InitializeComponent.
        var rows = w.GetLogicalDescendants().OfType<PermissionRow>().ToDictionary(r => r.Permission);
        foreach (ShellPermission p in Enum.GetValues<ShellPermission>())
            Assert.True(rows.ContainsKey(p), $"no PermissionRow for ShellPermission.{p}");
    }
}
