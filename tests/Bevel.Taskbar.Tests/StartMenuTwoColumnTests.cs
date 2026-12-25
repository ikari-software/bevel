using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.App;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>The two-column Start menu (Blue2001, Flat, Pastel) with a keyboard and a screen reader.</summary>
[Collection("TaskbarTheme")]
public class StartMenuTwoColumnTests
{
    [AvaloniaFact]
    public async Task Arrow_keys_move_through_both_columns() => await WithMenu((menu, host, _) =>
    {
        var seen = new List<string?> { Focused(host) };
        for (int i = 0; i < 2; i++) seen.Add(Press(host, PhysicalKey.ArrowDown));
        Assert.Equal(3, seen.Distinct().Count());
        Assert.All(seen, name => Assert.StartsWith("App", name));

        Assert.StartsWith("My ", Press(host, PhysicalKey.ArrowRight));
        Assert.StartsWith("App", Press(host, PhysicalKey.ArrowLeft));

        // The bottom of each column is reachable too.
        for (int i = 0; i < 20 && Focused(host) != "All Programs"; i++) Press(host, PhysicalKey.ArrowDown);
        Assert.Equal("All Programs", Focused(host));
        Press(host, PhysicalKey.ArrowRight);
        for (int i = 0; i < 20 && Focused(host) is not ("Log Off" or "Turn Off"); i++) Press(host, PhysicalKey.ArrowDown);
        Assert.Contains(Focused(host), new[] { "Log Off", "Turn Off" });
    });

    [AvaloniaFact]
    public async Task All_programs_opens_and_launches_from_the_keyboard() => await WithMenu((menu, host, model) =>
    {
        var launched = new List<string>();
        foreach (var p in model.Programs) p.Launched += () => launched.Add(p.DisplayName);

        for (int i = 0; i < 20 && Focused(host) != "All Programs"; i++) Press(host, PhysicalKey.ArrowDown);
        Press(host, PhysicalKey.Enter);
        var rows = menu.AllProgramsList!.Children;
        Assert.True(((Button)rows[0]).IsFocused);

        Press(host, PhysicalKey.ArrowDown);
        Assert.True(((Button)rows[1]).IsFocused);
        Press(host, PhysicalKey.Enter);
        Assert.Equal([AutomationProperties.GetName(rows[1])!], launched);
        Assert.False(menu.IsOpen);
    });

    [AvaloniaFact]
    public async Task A_letter_typed_over_the_program_list_starts_a_search() => await WithMenu((menu, host, _) =>
    {
        for (int i = 0; i < 20 && Focused(host) != "All Programs"; i++) Press(host, PhysicalKey.ArrowDown);
        Press(host, PhysicalKey.Enter);
        host.KeyTextInput("a");
        Dispatcher.UIThread.RunJobs();
        host.KeyTextInput("p");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("ap", menu.SearchQuery);
        Assert.Null(menu.AllProgramsList!.GetVisualRoot());
    });

    [AvaloniaFact]
    public async Task Every_button_has_a_name() => await WithMenu((menu, host, _) =>
    {
        var buttons = menu.FindControl<Border>("Blue2001Layout")!.GetVisualDescendants().OfType<Button>()
            .Where(b => b.TemplatedParent is null).ToList();
        Assert.True(buttons.Count > 12);
        Assert.All(buttons, b => Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(b))));
    });

    [AvaloniaFact]
    public async Task My_computer_opens_the_list_of_drives()
    {
        VfsPath? opened = null;
        await WithMenu((menu, host, _) =>
        {
            for (int i = 0; i < 20 && Focused(host) != "My Computer"; i++)
                Press(host, i == 0 ? PhysicalKey.ArrowRight : PhysicalKey.ArrowDown);
            Press(host, PhysicalKey.Enter);
        }, path => opened = path);
        Assert.Equal(VfsPath.Root("computer"), opened);
    }

    [Theory]
    [InlineData("computer", "")]
    [InlineData("file", "C:/Users/me/My Music")]
    [InlineData("file", "/Users/me")]
    [InlineData("file", "//server/share")]
    public void A_location_survives_the_trip_to_the_filer_process(string scheme, string value)
    {
        var path = new VfsPath(scheme, value);
        Assert.Equal(path, Bevel.App.Program.ParseOpenPath(Bevel.App.Program.OpenPathArg(path)));
        if (scheme == "file") Assert.Equal(path.Value, Bevel.App.Program.OpenPathArg(path));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_desktop_row_shows_only_while_a_desktop_runs(bool running)
    {
        var button = new Button();
        var asked = new TaskCompletionSource();
        var menu = new StartMenu(toggleDesktop: () => { }, desktopRunning: () => { asked.TrySetResult(); return running; });
        var host = new Window { Content = new StackPanel { Children = { button, menu } } };
        host.Show();
        await menu.OpenAsync(button);
        await asked.Task;
        var item = menu.FindControl<MenuItem>("DesktopItem")!;
        if (running) Bevel.TestSupport.Settle.Until(() => item.IsVisible, "the row to show");
        else Dispatcher.UIThread.RunJobs();
        Assert.Equal(running, item.IsVisible);
        Assert.Equal(running, menu.FindControl<Button>("Blue2001DesktopButton")!.IsVisible);
        menu.Close();
        host.Close();
    }

    [AvaloniaFact]
    public void Every_two_column_theme_defines_every_brush_the_menu_uses()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Bevel.sln"))) dir = dir.Parent;
        var source = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Bevel.Taskbar", "StartMenu.axaml"));
        var keys = Regex.Matches(source, @"Bevel\.(Brush|Metric)\.StartMenu\w+").Select(m => m.Value).Distinct().ToList();
        Assert.True(keys.Count > 15);
        try
        {
            foreach (var theme in new[] { ThemeIds.Blue2001, ThemeIds.Flat, ThemeIds.Pastel })
            {
                Bevel.UI.ThemeService.Apply(theme);
                var missing = keys.Where(k => !Application.Current!.TryGetResource(k, null, out var v) || v is null);
                Assert.True(!missing.Any(), $"{theme}: {string.Join(", ", missing)}");
            }
        }
        finally { Bevel.UI.ThemeService.Apply(ThemeIds.Industrial1999); }
    }

    private static string? Focused(TopLevel host) =>
        host.FocusManager?.GetFocusedElement() is Control c ? AutomationProperties.GetName(c) : null;

    private static string? Press(Window host, PhysicalKey key)
    {
        host.KeyPressQwerty(key, RawInputModifiers.None);
        host.KeyReleaseQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        return Focused(host);
    }

    private static async Task WithMenu(Action<StartMenu, Window, ShellModel> test, Action<VfsPath>? openFolder = null)
    {
        try
        {
            Bevel.UI.ThemeService.Apply(ThemeIds.Blue2001);
            var apps = Enumerable.Range(1, 4).Select(i => new InstalledApp($"com.app{i}", $"App {i}", null)).ToArray();
            using var model = new ShellModel(null, new StubAppEnvironment(apps), null, usage: TestUsage.Scratch());
            model.Start();
            model.StartProgramsAsync();
            Bevel.TestSupport.Settle.Until(() => model.Programs.Count == 4, "the programs to load");

            var menu = new StartMenu(programs: new StartMenuViewModel(model), openFolder: openFolder,
                session: _ => Task.CompletedTask);
            var button = new Button { Content = "Start" };
            var host = new Window { Width = 900, Height = 700, Content = new StackPanel { Children = { button, menu } } };
            host.Show();
            Dispatcher.UIThread.RunJobs();
            await menu.OpenAsync(button, fromKeyboard: true);
            Dispatcher.UIThread.RunJobs();
            try { test(menu, host, model); }
            finally { menu.Close(); host.Close(); }
        }
        finally { Bevel.UI.ThemeService.Apply(ThemeIds.Industrial1999); }
    }
}
