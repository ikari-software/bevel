using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>bevel-x6pv: the Run dialog resolves its input to /usr/bin/open arguments — a URL opens
/// verbatim, an existing path opens directly, anything else is an app name. Pure logic, no launching.</summary>
public class RunResolverTests
{
    [Fact]
    public void Empty_or_whitespace_input_resolves_to_null()
    {
        Assert.Null(RunResolver.Resolve(null));
        Assert.Null(RunResolver.Resolve("   "));
    }

    [Fact]
    public void A_url_opens_verbatim()
    {
        Assert.Equal(new[] { "https://example.com" }, RunResolver.Resolve("https://example.com"));
        Assert.Equal(new[] { "x-apple.systempreferences:com.apple.Network-Settings.extension" },
            RunResolver.Resolve("x-apple.systempreferences:com.apple.Network-Settings.extension"));
    }

    [Fact]
    public void A_scheme_without_slashes_is_treated_as_a_url_not_an_app()
    {
        Assert.Equal(new[] { "mailto:hi@bevel.test" }, RunResolver.Resolve("mailto:hi@bevel.test"));
    }

    [Fact]
    public void An_existing_path_opens_directly()
    {
        // "/" always exists; it must open as a path, not be treated as an app name.
        Assert.Equal(new[] { "/" }, RunResolver.Resolve("/"));
    }

    [Fact]
    public void A_leading_tilde_expands_to_home()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(new[] { home }, RunResolver.Resolve("~"));
    }

    // ── Windows and Linux: what to open, and what follows it ──

    [Theory]
    [InlineData("notepad", "notepad", "", true)]
    [InlineData("notepad notes.txt", "notepad", "notes.txt", true)]
    [InlineData("\"my tool\" /x  /y", "my tool", "/x  /y", true)]
    [InlineData("https://example.com/a b", "https://example.com/a b", "", false)]
    [InlineData("mailto:hi@bevel.test", "mailto:hi@bevel.test", "", false)]
    [InlineData("ms-settings:printers", "ms-settings:printers", "", false)]
    public void A_line_splits_into_target_and_arguments(string line, string target, string arguments, bool program)
    {
        Assert.Equal(new RunResolver.Line(target, arguments, program), RunResolver.Split(line, windows: true));
        Assert.Equal(new RunResolver.Line(target, arguments, program), RunResolver.Split(line, windows: false));
    }

    [Fact]
    public void A_drive_letter_is_a_folder_not_a_url_scheme()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(new RunResolver.Line("C:\\", "", false), RunResolver.Split("C:", windows: true));
        Assert.Equal(new RunResolver.Line(Environment.GetEnvironmentVariable("SystemRoot")!, "", false),
            RunResolver.Split("%SystemRoot%", windows: true));
    }

    [Fact]
    public void An_existing_path_with_spaces_needs_no_quotes()
    {
        var dir = Directory.CreateTempSubdirectory("bevel run ").FullName;
        try
        {
            var file = Path.Combine(dir, "read me.txt");
            File.WriteAllText(file, "");
            var windows = OperatingSystem.IsWindows();
            Assert.Equal(new RunResolver.Line(file, "", false), RunResolver.Split(file, windows));
            Assert.Equal(new RunResolver.Line(file, "/x", false), RunResolver.Split(file + " /x", windows));
            Assert.Equal(new RunResolver.Line(file, "/x", false), RunResolver.Split($"\"{file}\" /x", windows));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Run_stays_open_and_says_so_when_nothing_was_found()
    {
        if (OperatingSystem.IsMacOS()) return;   // `open` would ask the real system
        var dialog = new RunDialog();
        dialog.Show();
        var input = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(dialog).OfType<Avalonia.Controls.TextBox>().Single();
        input.Text = "bevel-no-such-program-7f3a";
        await dialog.LaunchAsync();
        Assert.True(dialog.IsVisible);
        var problem = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(dialog)
            .OfType<Avalonia.Controls.TextBlock>().Single(t => t.Name == "RunProblem");
        Assert.True(problem.IsVisible);
        Assert.Contains("bevel-no-such-program-7f3a", problem.Text);
        dialog.Close();
    }

    [Fact]
    public void An_unknown_bare_name_is_launched_as_an_app()
    {
        Assert.Equal(new[] { "-a", "Calculator" }, RunResolver.Resolve("Calculator"));
    }
}
