using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.Pal.Fake;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// Live theme switching, cycled the way a user clicks through the Appearance tab. Three owner-reported
/// regressions: the Start badge vanished after a few switches, Filer window borders turned black
/// on Flat/Pastel once Industrial1999 had been visited, and every task button grew a "running" line and an
/// empty number hint after leaving Blue2001 or Pastel.
/// </summary>
[Collection("TaskbarTheme")]   // swaps the app-wide theme
public class ThemeSwitchRegressionTests
{
    static readonly string[] Cycle =
    {
        ThemeIds.Blue2001, ThemeIds.Flat, ThemeIds.Pastel, ThemeIds.Industrial1999,
        ThemeIds.Blue2001, ThemeIds.Flat, ThemeIds.Industrial1999, ThemeIds.Pastel,
    };

    /// <summary>What App.axaml.cs does on a settings change: the template swap, then the theme's variant.</summary>
    static void Switch(BevelSettings s, string id)
    {
        s.ThemeId = id;
        if (Bevel.UI.ThemeService.Apply(id)) Bevel.UI.ThemeVariants.Apply(s);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Every switch from one theme to another, once each, starting and ending on the default.</summary>
    static readonly string[] EveryPair =
    {
        ThemeIds.Blue2001, ThemeIds.Industrial1999, ThemeIds.Flat, ThemeIds.Industrial1999, ThemeIds.Pastel, ThemeIds.Blue2001,
        ThemeIds.Flat, ThemeIds.Blue2001, ThemeIds.Pastel, ThemeIds.Flat, ThemeIds.Pastel, ThemeIds.Industrial1999,
    };

    static void BackToDefault(BevelSettings s) => Switch(s, ThemeIds.Industrial1999);

    [AvaloniaFact]
    public void Start_badge_survives_a_cycle_of_theme_switches()
    {
        var s = new BevelSettings();
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var view = new TaskbarView { DataContext = new TaskbarViewModel(model, new StartMenuViewModel(model)) };
        view.Initialize(TestSettings.NoStacks(new BevelSettings()));
        var window = new TaskbarWindow(null, rows: 1) { Content = view, Width = 900 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var host = view.GetVisualDescendants().OfType<ContentControl>().Single(c => c.Name == "StartLogoHost");
            foreach (var id in Cycle)
            {
                Switch(s, id);
                var badge = Assert.IsAssignableFrom<Control>(host.Content);
                Assert.True(ReferenceEquals(host.Presenter?.Child, badge),
                    $"after switching to {id} the badge is not in the presenter (child = {host.Presenter?.Child?.GetType().Name ?? "null"})");
                Assert.True(badge.Bounds.Width > 0, $"after switching to {id} the badge has no size ({badge.Bounds})");
            }
        }
        finally
        {
            window.Close();
            BackToDefault(s);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Task_button_marks_and_icon_gap_still_follow_the_button_after_every_theme_switch(bool grouped)
    {
        var s = new BevelSettings();
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        view.Initialize(TestSettings.NoStacks(new BevelSettings
        {
            TaskbarGrouping = grouped ? TaskbarGroupingMode.Always : TaskbarGroupingMode.Never,
        }));
        var window = new TaskbarWindow(null, rows: 1) { Content = view, Width = 900 };
        window.Show();
        try
        {
            foreach (var id in new[] { "w1", "w2" })
                model.Windows.Add(new TaskItemViewModel(
                    new ForeignWindow(new ForeignWindowId(id), id, "com.example.app", false, false, default), new FakeWindowManager()));
            Dispatcher.UIThread.RunJobs();
            var buttons = view.WindowButtonAreaControl.GetVisualDescendants().OfType<TaskButton>().ToList();
            Assert.Equal(grouped ? 1 : 2, buttons.Count);
            Assert.All(buttons, b => Assert.Equal(grouped, b.DataContext is TaskGroupViewModel));

            foreach (var id in EveryPair)
            {
                Switch(s, id);
                foreach (var button in buttons)
                {
                    var content = Assert.IsType<Grid>(button.Content);
                    var running = content.Children.OfType<Border>().Single();
                    var number = content.Children.OfType<TextBlock>().Single();
                    var icon = content.Children.OfType<Grid>().Single().Children.OfType<Image>().Single();
                    Assert.False(running.IsVisible, $"{id}: running line on an app that is not pinned");
                    Assert.False(number.IsVisible, $"{id}: empty number hint");
                    Assert.Equal(button.IconMargin, icon.Margin);

                    button.RunningPin = true;
                    button.SlotNumber = "3";
                    Assert.True(running.IsVisible, $"{id}: running line missing on a pinned app");
                    Assert.True(number.IsVisible && number.Text == "3", $"{id}: number hint missing");
                    button.RunningPin = false;
                    button.SlotNumber = null;
                }
            }
        }
        finally
        {
            window.Close();
            BackToDefault(s);
        }
    }

    /// <summary>
    /// The cause of the bug above, for every themed control that holds other controls. A template whose
    /// presenter lacks its PART_ name is not known to the control, so throwing that template away detaches the
    /// content from the logical tree, and its $parent bindings and dynamic resources go dead.
    /// </summary>
    [AvaloniaFact]
    public void Content_stays_attached_to_its_control_through_every_theme_switch()
    {
        var s = new BevelSettings();
        var parts = new Dictionary<string, TextBlock>();
        TextBlock Part(string name) => parts[name] = new TextBlock { Text = name };
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = Part("TabItem header"), Content = Part("TabItem content") },
                new TabItem { Header = Part("second TabItem header"), Content = "x" },
            },
        };
        var window = new Window
        {
            Width = 500, Height = 500,
            Content = new StackPanel
            {
                Children =
                {
                    new Button { Content = Part("Button") },
                    new Avalonia.Controls.Primitives.ToggleButton { Content = Part("ToggleButton") },
                    new CheckBox { Content = Part("CheckBox") },
                    new RadioButton { Content = Part("RadioButton") },
                    new Avalonia.Controls.Primitives.HeaderedContentControl
                    {
                        Header = Part("group box header"), Content = Part("group box content"),
                    },
                    tabs,
                },
            },
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var lost = new List<string>();
            foreach (var id in EveryPair)
            {
                Switch(s, id);
                foreach (var (name, part) in parts)
                    if (!((ILogical)part).IsAttachedToLogicalTree || !part.IsAttachedToVisualTree())
                        lost.Add($"{name} (after switching to {id})");
            }
            Assert.Empty(lost);
        }
        finally
        {
            window.Close();
            BackToDefault(s);
        }
    }

    static Color WindowFrame() =>
        Assert.IsAssignableFrom<ISolidColorBrush>(Application.Current!.FindResource(Bevel.UI.ThemeTokens.BrushWindowFrame)).Color;

    [AvaloniaTheory]
    [InlineData(ThemeIds.Flat)]
    [InlineData(ThemeIds.Pastel)]
    public void Theme_palette_is_the_same_after_visiting_industrial1999(string theme)
    {
        var s = new BevelSettings();
        try
        {
            Switch(s, theme);
            var fresh = WindowFrame();
            Assert.NotEqual(Colors.Black, fresh);

            Switch(s, ThemeIds.Industrial1999);   // merges the colour-scheme alias layer
            Switch(s, theme);

            Assert.Equal(fresh, WindowFrame());
        }
        finally { BackToDefault(s); }
    }

    [AvaloniaFact]
    public void Window_frame_border_follows_the_theme_after_visiting_industrial1999()
    {
        var s = new BevelSettings();
        var win = new Bevel.UI.BevelWindow { Width = 300, Height = 200, Title = "Frame", Content = new TextBlock { Text = "x" } };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Switch(s, ThemeIds.Flat);
            Switch(s, ThemeIds.Industrial1999);
            Switch(s, ThemeIds.Flat);
            var framed = win.GetVisualDescendants().OfType<Border>()
                .Where(b => b.BorderThickness != default && b.BorderBrush is ISolidColorBrush)
                .Select(b => ((ISolidColorBrush)b.BorderBrush!).Color).ToList();
            Assert.NotEmpty(framed);
            Assert.DoesNotContain(Colors.Black, framed);
        }
        finally
        {
            win.Close();
            BackToDefault(s);
        }
    }
}
