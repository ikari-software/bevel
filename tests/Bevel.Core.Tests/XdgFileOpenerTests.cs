using Bevel.Core.Vfs;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Core.Tests;

public sealed class XdgFileOpenerTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("bevel-xdg-").FullName;

    public void Dispose() => Directory.Delete(_data, true);

    private void App(string id, string text)
    {
        Directory.CreateDirectory(Path.Combine(_data, "applications"));
        File.WriteAllText(Path.Combine(_data, "applications", id), text);
    }

    [Fact]
    public void Handlers_come_from_the_shared_list_with_the_default_first()
    {
        App("mimeinfo.cache", "[MIME Cache]\ntext/plain=b.desktop;a.desktop;gone.desktop;term.desktop;\ntext/plainer=c.desktop;\n");
        App("a.desktop", "[Desktop Entry]\nName=Alpha\nName[pl]=Alfa\nExec=alpha %f\n[Desktop Action new]\nName=New\nExec=alpha --new\n");
        App("b.desktop", "[Desktop Entry]\nName=Beta\nExec=beta\n");
        App("c.desktop", "[Desktop Entry]\nName=Other\nExec=other\n");
        App("term.desktop", "[Desktop Entry]\nName=Vim\nExec=vim %f\nTerminal=true\n");

        var handlers = new XdgFileOpener([_data]).Handlers("text/plain", "a.desktop");
        Assert.Equal([("Alpha", true), ("Beta", false)], handlers.Select(h => (h.AppName, h.IsDefault)));
    }

    [Fact]
    public async Task Installed_programs_are_the_menu_entries_and_only_they_can_be_launched_by_name()
    {
        App("b.desktop", "[Desktop Entry]\nName=Beta\nExec=bevel-no-such-program --new %u\n");
        App("a.desktop", "[Desktop Entry]\nName=Alpha\nExec=alpha\n");
        App("helper.desktop", "[Desktop Entry]\nName=Helper\nExec=helper\nNoDisplay=true\n");
        App("gone.desktop", "[Desktop Entry]\nName=Gone\nExec=gone\nHidden=true\n");
        var system = Path.Combine(_data, "system");
        Directory.CreateDirectory(Path.Combine(system, "applications"));
        File.WriteAllText(Path.Combine(system, "applications", "a.desktop"), "[Desktop Entry]\nName=System\nExec=alpha\n");

        var programs = new XdgAppEnvironment(new XdgFileOpener([_data, system, Path.Combine(_data, "missing")]));
        Assert.Equal([("a.desktop", "Alpha"), ("b.desktop", "Beta")],
            (await programs.EnumerateInstalledAppsAsync()).Select(a => (a.AppId, a.DisplayName)));
        Assert.Equal(["app", "--new"], XdgFileOpener.Command("app --new %u", null));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => programs.LaunchAsync("b.desktop"));
        Assert.Contains("bevel-no-such-program", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => programs.LaunchAsync("../b.desktop"));
    }

    [Fact]
    public async Task Session_commands_name_the_session_and_login_start_is_an_autostart_file()
    {
        Assert.Equal(["loginctl", "lock-session", "3"], LogindShellSession.Command(LogoutKind.Lock, "3"));
        Assert.Equal(["loginctl", "terminate-session", "3"], LogindShellSession.Command(LogoutKind.LogOut, "3"));
        Assert.Equal(["systemctl", "poweroff"], LogindShellSession.Command(LogoutKind.Shutdown, null));
        Assert.Throws<InvalidOperationException>(() => LogindShellSession.Command(LogoutKind.Lock, ""));

        var session = new LogindShellSession(_data);
        await session.SetRunAtLoginAsync(true);
        Assert.True(await session.IsRunAtLoginEnabledAsync());
        await session.SetRunAtLoginAsync(false);
        Assert.False(await session.IsRunAtLoginEnabledAsync());
        Assert.Contains("Exec=\"/opt/My \\\\$App/100%%.AppImage\"\n", LogindShellSession.AutostartEntry("/opt/My $App/100%.AppImage"));
    }

    [Theory]
    [InlineData("gimp %f", "gimp|/a b.png")]
    [InlineData("gimp", "gimp|/a b.png")]
    [InlineData("app %U", "app|file:///a%20b.png")]
    [InlineData("\"/opt/My App/run\" --name \"a \\\"b\\\"\" %i %c %F", "/opt/My App/run|--name|a \"b\"|/a b.png")]
    [InlineData("app --file=%f 100%%", "app|--file=/a b.png|100%")]
    public void The_file_goes_where_the_application_wants_it(string exec, string expected)
        => Assert.Equal(expected.Split('|'), XdgFileOpener.Command(exec, "/a b.png"));

    [Fact]
    public async Task A_missing_tool_is_an_error_and_not_silence()
    {
        if (OperatingSystem.IsLinux()) return;   // there the tool may exist, and would open something
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new XdgFileOpener([_data]).OpenPathAsync("/x.pdf"));
        Assert.Contains("xdg-open", error.Message);
    }

    [Theory, InlineData("Safari.app", true, true), InlineData("Safari.app", false, false), InlineData("Folder", true, false), InlineData(".app", true, false)]
    public void Only_a_mac_shows_an_app_folder_as_an_application(string name, bool mac, bool package)
        => Assert.Equal(package, LocalFsProvider.IsPackageName(name, mac));
}
