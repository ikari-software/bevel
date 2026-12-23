using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Pal.Windows.Tests;

/// <summary>
/// U6 (bevel-ncfp.6): the real Win32 <see cref="WindowsAppEnvironment"/>. Split into portable
/// contracts (run on every CI OS — off Windows the native paths are guarded to empty/no-op) and
/// Windows-gated runtime behaviors (<c>if (!OperatingSystem.IsWindows()) return;</c>), so nothing
/// touches COM / P/Invoke on the macOS/Linux runners.
/// </summary>
public class WindowsAppEnvironmentTests
{
    // Mirrors WindowsAppsFolder.ParsingPrefix. Kept as a literal so these cross-platform test methods
    // need no platform-guard pragma around a constant read.
    private const string AppsFolderPrefix = "shell:AppsFolder\\";

    // ── Portable: off Windows everything is an empty/no-op, never a throw ─────

    [Fact]
    public async Task GetRunningApps_never_throws_and_is_empty_off_windows()
    {
        using var env = new WindowsAppEnvironment();
        var running = await env.GetRunningAppsAsync();
        Assert.NotNull(running);
        if (!OperatingSystem.IsWindows())
            Assert.Empty(running);
    }

    [Fact]
    public async Task EnumerateInstalledApps_never_throws_and_is_empty_off_windows()
    {
        using var env = new WindowsAppEnvironment();
        var installed = await env.EnumerateInstalledAppsAsync();
        Assert.NotNull(installed);
        if (!OperatingSystem.IsWindows())
            Assert.Empty(installed);
    }

    [Fact]
    public async Task EnumerateInstalledApps_is_empty_off_windows_even_with_real_lnk_files()
    {
        // Even when the (test) Start-menu root exists and holds .lnk files, the OS guard keeps the
        // whole native path dormant off Windows — no COM, no throw.
        var dir = Directory.CreateTempSubdirectory("bevel-appenv-portable");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "Thing.lnk"), "not-a-real-shortcut");
            using var env = new WindowsAppEnvironment(new[] { dir.FullName });
            var installed = await env.EnumerateInstalledAppsAsync();
            if (!OperatingSystem.IsWindows())
                Assert.Empty(installed);
        }
        finally { TryDelete(dir.FullName); }
    }

    [Fact]
    public async Task Launch_off_windows_is_a_silent_no_op()
    {
        if (OperatingSystem.IsWindows())
            return; // the launch path is exercised only where it can actually spawn a process
        using var env = new WindowsAppEnvironment();
        await env.LaunchAsync("C:\\Windows\\System32\\notepad.exe"); // guarded → CompletedTask, no throw
    }

    [Fact]
    public async Task Launch_rejects_an_empty_id()
    {
        if (!OperatingSystem.IsWindows())
            return; // the argument guard sits past the OS guard, so it only runs on Windows
        using var env = new WindowsAppEnvironment();
        await Assert.ThrowsAsync<ArgumentException>(() => env.LaunchAsync("   "));
    }

    [Fact]
    public void Construction_and_dispose_touch_no_native_resources()
    {
        // Constructing + disposing must be inert on any OS (no watcher/COM/P-Invoke in the ctor).
        var env = new WindowsAppEnvironment();
        env.Dispose();
        env.Dispose(); // idempotent
    }

    [Fact]
    public void MergePackagedApps_adds_shell_entries_and_skips_shortcut_name_collisions()
    {
        // A .lnk and a packaged entry can describe the same app name. The shortcut must win: its AppId
        // is the launchable file and it carries the shortcut's arguments/working directory.
        var resolved = new List<InstalledApp>
        {
            new(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Terminal.lnk", "Terminal", null),
        };

        WindowsAppEnvironment.MergePackagedApps(resolved, new[]
        {
            new InstalledApp("Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", "Terminal",
                @"shell:AppsFolder\Microsoft.WindowsTerminal_8wekyb3d8bbwe!App"),
            new InstalledApp("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", "Calculator",
                @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"),
        });

        Assert.Equal(2, resolved.Count);
        var terminal = Assert.Single(resolved, a => a.DisplayName == "Terminal");
        Assert.EndsWith(".lnk", terminal.AppId, StringComparison.OrdinalIgnoreCase);
        var calculator = Assert.Single(resolved, a => a.DisplayName == "Calculator");
        Assert.Equal("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", calculator.AppId);
        Assert.StartsWith(AppsFolderPrefix, calculator.IconPath);
    }

    [Fact]
    public void MergePackagedApps_is_a_no_op_when_the_shell_yielded_nothing()
    {
        var resolved = new List<InstalledApp> { new("a", "Alpha", null) };
        WindowsAppEnvironment.MergePackagedApps(resolved, Array.Empty<InstalledApp>());
        Assert.Single(resolved);
    }

    [Fact]
    public void MergePackagedApps_skips_a_blank_display_name_without_taking_its_slot()
    {
        var resolved = new List<InstalledApp>();
        WindowsAppEnvironment.MergePackagedApps(resolved, new[]
        {
            new InstalledApp("Blank_8wekyb3d8bbwe!App", "   ", @"shell:AppsFolder\Blank_8wekyb3d8bbwe!App"),
            new InstalledApp("Real_8wekyb3d8bbwe!App", "Real", @"shell:AppsFolder\Real_8wekyb3d8bbwe!App"),
        });

        var app = Assert.Single(resolved);
        Assert.Equal("Real", app.DisplayName);
    }

    [Fact]
    public void MergePackagedApps_appends_only_the_first_entry_for_a_duplicate_app_id()
    {
        var resolved = new List<InstalledApp>();
        WindowsAppEnvironment.MergePackagedApps(resolved, new[]
        {
            new InstalledApp("Same_8wekyb3d8bbwe!App", "First", null),
            new InstalledApp("Same_8wekyb3d8bbwe!App", "Second", null),
        });

        var app = Assert.Single(resolved);
        Assert.Equal("First", app.DisplayName);
    }

    // ── Portable: packaged-id filter, projection, and the poll's stamp decision ─
    // Pure string/sequence logic (no COM, no P/Invoke), so it must run on every CI OS. The CA1416
    // pragmas exist because the owning type is annotated for its Windows-only members, not because
    // these helpers touch anything native.
#pragma warning disable CA1416

    [Theory]
    [InlineData("Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", true)]
    [InlineData("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", true)]
    [InlineData(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Terminal.lnk", false)]
    [InlineData("a_b!c\\d", false)]
    [InlineData("a_b!c/d", false)]
    [InlineData("app!App", false)]      // no publisher underscore
    [InlineData("pub!name_app", false)] // bang before the underscore
    [InlineData("", false)]
    public void TryCreatePackagedApp_accepts_only_aumid_shaped_parsing_names(string parsingName, bool expected)
    {
        Assert.Equal(expected, WindowsAppsFolder.TryCreatePackagedApp(parsingName, "Display", out _));
    }

    [Fact]
    public void TryCreatePackagedApp_projects_the_row_and_falls_back_to_the_parsing_name()
    {
        const string aumid = "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App";

        Assert.True(WindowsAppsFolder.TryCreatePackagedApp(aumid, "  ", out var app));
        Assert.Equal(aumid, app.AppId);
        Assert.Equal(aumid, app.DisplayName);
        Assert.Equal(AppsFolderPrefix + aumid, app.IconPath);
    }

    [Fact]
    public void PackagedStamp_is_order_independent()
    {
        var a = new InstalledApp("A_8wekyb3d8bbwe!App", "Alpha", null);
        var b = new InstalledApp("B_8wekyb3d8bbwe!App", "Beta", null);

        Assert.Equal(
            WindowsAppEnvironment.PackagedStamp(new[] { a, b }),
            WindowsAppEnvironment.PackagedStamp(new[] { b, a }));
        Assert.False(WindowsAppEnvironment.PackagedSetChanged(
            WindowsAppEnvironment.PackagedStamp(new[] { a, b }), new[] { b, a }));
    }

    [Fact]
    public void PackagedSetChanged_detects_membership_changes_and_a_null_baseline()
    {
        var a = new InstalledApp("A_8wekyb3d8bbwe!App", "Alpha", null);
        var b = new InstalledApp("B_8wekyb3d8bbwe!App", "Beta", null);
        var stampA = WindowsAppEnvironment.PackagedStamp(new[] { a });

        Assert.True(WindowsAppEnvironment.PackagedSetChanged(null, new[] { a }));
        Assert.True(WindowsAppEnvironment.PackagedSetChanged(stampA, new[] { a, b }));
        Assert.True(WindowsAppEnvironment.PackagedSetChanged(
            WindowsAppEnvironment.PackagedStamp(new[] { a, b }), new[] { a }));
        Assert.True(WindowsAppEnvironment.PackagedSetChanged(stampA, new[] { a with { DisplayName = "Alpha (renamed)" } }));
        Assert.False(WindowsAppEnvironment.PackagedSetChanged(stampA,
            new[] { new InstalledApp("A_8wekyb3d8bbwe!App", "Alpha", null) }));
    }

#pragma warning restore CA1416

    // ── Windows-gated runtime behaviors ──────────────────────────────────────

    [Fact]
    public async Task RunningApps_entries_are_well_formed_on_windows()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var env = new WindowsAppEnvironment();
        var running = await env.GetRunningAppsAsync();
        // The test host may be headless (no visible top-level windows), so an empty list is legal.
        // Whatever IS returned must be well-formed and PID-deduped.
        var pids = new HashSet<int>();
        foreach (var app in running)
        {
            Assert.False(string.IsNullOrWhiteSpace(app.AppId));
            Assert.False(string.IsNullOrWhiteSpace(app.DisplayName));
            Assert.True(app.ProcessId >= 0);
            Assert.True(pids.Add(app.ProcessId), "running apps must be deduped by PID");
        }
    }

    [Fact]
    public async Task InstalledApps_enumerates_lnk_files_and_falls_back_to_the_lnk_path_on_windows()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var dir = Directory.CreateTempSubdirectory("bevel-appenv-win");
        try
        {
            // A bogus .lnk can't be COM-resolved → AppId falls back to the .lnk path, DisplayName = stem.
            var lnk = Path.Combine(dir.FullName, "My App.lnk");
            File.WriteAllText(lnk, "not-a-real-shortcut");

            using var env = new WindowsAppEnvironment(new[] { dir.FullName });
            var installed = await env.EnumerateInstalledAppsAsync();

            var hit = Assert.Single(installed, a => a.DisplayName == "My App");
            Assert.Equal(lnk, hit.AppId);
        }
        finally { TryDelete(dir.FullName); }
    }

    [Fact]
    public async Task Resolved_shortcut_keeps_the_lnk_as_AppId_on_windows()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var dir = Directory.CreateTempSubdirectory("bevel-appenv-reallnk");
        var lnk = Path.Combine(dir.FullName, "Notepad with args.lnk");
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            var shortcut = shell.CreateShortcut(lnk);
            shortcut.TargetPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
            shortcut.Arguments = "/a";
            shortcut.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            shortcut.Save();

            using var env = new WindowsAppEnvironment(new[] { dir.FullName });
            var installed = await env.EnumerateInstalledAppsAsync();
            var hit = Assert.Single(installed, a => a.DisplayName == "Notepad with args");
            Assert.Equal(lnk, hit.AppId);
            Assert.False(hit.AppId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase),
                "resolving to the .exe would drop Arguments/WorkingDirectory (PR #1 #11)");
        }
        finally { TryDelete(dir.FullName); }
    }

    [Fact]
    public async Task Shortcut_icon_paths_are_expanded_on_windows()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var dir = Directory.CreateTempSubdirectory("bevel-appenv-icon");
        try
        {
            ShellLinkInterop.Create(Path.Combine(dir.FullName, "Map.lnk"),
                Path.Combine(Environment.SystemDirectory, "charmap.exe"), "", "", @"%windir%\system32\charmap.exe");
            using var env = new WindowsAppEnvironment(new[] { dir.FullName });
            var hit = Assert.Single(await env.EnumerateInstalledAppsAsync(), a => a.DisplayName == "Map");
            Assert.Equal(Path.Combine(Environment.SystemDirectory, "charmap.exe"), hit.IconPath, ignoreCase: true);
        }
        finally { TryDelete(dir.FullName); }
    }

    [Fact]
    public async Task Web_and_ClickOnce_shortcuts_are_listed_with_their_icon_on_windows()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var dir = Directory.CreateTempSubdirectory("bevel-appenv-url");
        try
        {
            var game = Path.Combine(dir.FullName, "Game.url");
            File.WriteAllText(game, "[InternetShortcut]\r\nURL=steam://rungameid/1\r\nIconIndex=0\r\nIconFile=%windir%\\notepad.exe\r\n");
            var bare = Path.Combine(dir.FullName, "Bare.url");
            File.WriteAllText(bare, "[InternetShortcut]\r\nURL=steam://rungameid/2\r\nIconFile=C:\\gone.ico\r\n");
            File.WriteAllText(Path.Combine(dir.FullName, "Office Tool.appref-ms"), "x");
            File.WriteAllText(Path.Combine(dir.FullName, "desktop.ini"), "x");

            using var env = new WindowsAppEnvironment(new[] { dir.FullName });
            var installed = (await env.EnumerateInstalledAppsAsync()).Where(a => a.AppId.StartsWith(dir.FullName)).ToList();
            Assert.Equal(new[] { "Bare", "Game", "Office Tool" }, installed.Select(a => a.DisplayName));
            Assert.Equal((bare, bare), (installed[0].AppId, installed[0].IconPath));
            Assert.Equal(game, installed[1].AppId);
            Assert.Equal(Environment.ExpandEnvironmentVariables(@"%windir%\notepad.exe"), installed[1].IconPath);
        }
        finally { TryDelete(dir.FullName); }
    }

    [Fact]
    public void Restore_shortcut_is_repaired_but_never_made_by_a_portable_copy_on_windows()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var dir = Directory.CreateTempSubdirectory("bevel-restore");
        try
        {
            string Copy(string name, bool portable)
            {
                var root = Path.Combine(dir.FullName, name);
                Directory.CreateDirectory(Path.Combine(root, "current"));
                File.WriteAllText(Path.Combine(root, "Update.exe"), "");
                if (portable) File.WriteAllText(Path.Combine(root, ".portable"), "");
                return Path.Combine(root, "current") + Path.DirectorySeparatorChar;
            }
            var menu = Path.Combine(dir.FullName, "menu");
            var lnk = Path.Combine(menu, "Restore Windows Explorer shell.lnk");
            var portable = Copy("portable", true);
            var installed = Copy("installed", false);
            var exe = Path.Combine(installed, "Bevel.App.exe");

            WindowsRestoreShortcut.Ensure(portable, Path.Combine(portable, "Bevel.App.exe"), menu);
            Assert.False(File.Exists(lnk));

            Directory.CreateDirectory(menu);
            ShellLinkInterop.Create(lnk, Path.Combine(dir.FullName, "deleted", "Bevel.App.exe"), "--restore-shell", "", "");
            WindowsRestoreShortcut.Ensure(installed, exe, menu);
            Assert.Equal((exe, "--restore-shell"), ShellLinkInterop.Read(lnk), StringTupleComparer);

            ShellLinkInterop.Create(lnk, Path.Combine(Environment.SystemDirectory, "notepad.exe"), "", "", "");
            WindowsRestoreShortcut.Ensure(installed, exe, menu);   // the user's own change stays
            Assert.EndsWith("notepad.exe", ShellLinkInterop.Read(lnk).Target, StringComparison.OrdinalIgnoreCase);
        }
        finally { TryDelete(dir.FullName); }
    }

    private static readonly IEqualityComparer<(string, string)> StringTupleComparer =
        EqualityComparer<(string, string)>.Create((a, b) =>
            string.Equals(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase) && a.Item2 == b.Item2);

    [Theory]
    [InlineData("New App.lnk")]
    [InlineData("New App.url")]
    public async Task Adding_a_shortcut_raises_InstalledAppsChanged_on_windows(string file)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var dir = Directory.CreateTempSubdirectory("bevel-appenv-watch");
        try
        {
            using var env = new WindowsAppEnvironment(new[] { dir.FullName });
            // Arm the lazy watcher via the first enumeration.
            await env.EnumerateInstalledAppsAsync();

            var fired = new TaskCompletionSource<IReadOnlyList<InstalledApp>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            env.InstalledAppsChanged += (_, apps) => fired.TrySetResult(apps);

            File.WriteAllText(Path.Combine(dir.FullName, file), "x");

            var done = await Task.WhenAny(fired.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(done == fired.Task, "InstalledAppsChanged should fire after a .lnk is added");
            Assert.Contains(fired.Task.Result, a => a.DisplayName == "New App");
        }
        finally { TryDelete(dir.FullName); }
    }

    [Fact]
    public async Task InstalledApps_includes_packaged_apps_from_the_shell_namespace_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Empty Start-menu roots: anything returned can only have come from the AppsFolder merge.
        using var env = new WindowsAppEnvironment(Array.Empty<string>());
        var installed = await env.EnumerateInstalledAppsAsync();
        var packaged = installed.Where(a => a.AppId.Contains('!')).ToList();
        if (packaged.Count == 0)
            return; // a runner with no packaged apps — nothing to assert on this machine

        Assert.All(packaged, a =>
        {
            Assert.False(string.IsNullOrWhiteSpace(a.DisplayName));
            Assert.StartsWith(AppsFolderPrefix, a.IconPath);
        });
    }

    [Fact]
    public async Task Packaged_app_icons_render_through_the_shell_image_factory_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var env = new WindowsAppEnvironment(Array.Empty<string>());
        var installed = await env.EnumerateInstalledAppsAsync();
        var candidates = installed
            .Where(a => a.IconPath?.StartsWith(AppsFolderPrefix) == true)
            .Take(5)
            .ToList();
        if (candidates.Count == 0)
            return; // no packaged apps on this runner

        var rendered = 0;
        foreach (var app in candidates)
        {
            // Call the packaged decoder DIRECTLY. The provider falls through to SHGetFileInfo on any
            // failure, and SHGetFileInfo resolves the literal "shell:AppsFolder\..." string to a
            // generic per-type icon — so a provider round-trip passes even when the real path broke.
            if (!WindowsAppsFolder.TryLoadIcon(app.IconPath!, 64, out var image))
                continue;

            Assert.True(image.Width > 1 && image.Height > 1,
                $"TryLoadIcon yielded the blank sentinel for {app.AppId}");
            // Dimensions alone also accept a solid or all-transparent render; require the alpha shape
            // a real package logo has (transparent surround, opaque artwork), as the HICON test does.
            if (HasTransparentAndOpaquePixels(image.Bgra))
                rendered++;
        }

        Assert.True(rendered > 0, "no packaged app produced package artwork with real alpha");
    }

    private static bool HasTransparentAndOpaquePixels(byte[] bgra)
    {
        bool transparent = false, opaque = false;
        for (var i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] == 0) transparent = true;
            else if (bgra[i] == 255) opaque = true;
            if (transparent && opaque) return true;
        }
        return false;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best-effort cleanup */ }
    }
}
