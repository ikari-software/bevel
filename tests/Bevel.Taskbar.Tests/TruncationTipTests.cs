using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>A Start-menu row whose text does not fit explains itself in a tooltip — on hover AND on
/// keyboard highlight ("Restart to update (v…)" lost its version to the fixed column width).</summary>
public class TruncationTipTests : IDisposable
{
    private readonly TimeSpan _savedDelay = TruncationTip.OpenDelay;
    public TruncationTipTests() => TruncationTip.OpenDelay = TimeSpan.Zero;
    public void Dispose() => TruncationTip.OpenDelay = _savedDelay;

    private const string Long = "Restart to update (v0.4.2) — and a lot more text than fits";

    /// <summary>The Luna row shape: a horizontal StackPanel inside a clipping button, so a long label is
    /// cut off at the edge rather than ellipsis-trimmed.</summary>
    private static Button LunaRow(string text) => new()
    {
        ClipToBounds = true,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { new Border { Width = 24, Height = 24 }, new TextBlock { Text = text } },
        },
    };

    private static (Window Host, StackPanel Column) Host(params Control[] rows)
    {
        var column = new StackPanel { Width = 140 };
        foreach (var r in rows) column.Children.Add(r);
        TruncationTip.SetIsEnabled(column, true);
        var host = new Window { Width = 300, Height = 200, Content = column };
        host.Show();
        Dispatcher.UIThread.RunJobs();
        return (host, column);
    }

    [AvaloniaFact]
    public void Keyboard_highlight_on_a_cut_off_row_opens_its_full_text()
    {
        var row = LunaRow(Long);
        var (host, _) = Host(row);

        row.Focus(NavigationMethod.Tab);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(Long, ToolTip.GetTip(row));
        Assert.True(ToolTip.GetIsOpen(row));

        host.FocusManager!.ClearFocus();
        Dispatcher.UIThread.RunJobs();
        Assert.False(ToolTip.GetIsOpen(row));
        Assert.Null(ToolTip.GetTip(row));
        host.Close();
    }

    [AvaloniaFact]
    public void Hovering_a_cut_off_row_opens_its_full_text_and_leaving_closes_it()
    {
        var row = LunaRow(Long);
        var (host, _) = Host(row);

        var centre = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), host)!.Value;
        host.MouseMove(centre);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(Long, ToolTip.GetTip(row));
        Assert.True(ToolTip.GetIsOpen(row));

        host.MouseMove(new Point(290, 190));
        Dispatcher.UIThread.RunJobs();
        Assert.False(ToolTip.GetIsOpen(row));
        host.Close();
    }

    [AvaloniaFact]
    public void A_row_that_fits_gets_no_tip()
    {
        var row = LunaRow("Quit");
        var (host, _) = Host(row);

        row.Focus(NavigationMethod.Tab);
        Dispatcher.UIThread.RunJobs();

        Assert.Null(ToolTip.GetTip(row));
        host.Close();
    }

    [AvaloniaFact]
    public void An_ellipsis_trimmed_text_counts_as_cut_off()
    {
        var row = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new TextBlock { Text = Long, TextTrimming = TextTrimming.CharacterEllipsis },
        };
        var (host, _) = Host(row);

        row.Focus(NavigationMethod.Tab);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(Long, ToolTip.GetTip(row));
        host.Close();
    }

    [AvaloniaFact]
    public void A_tip_the_row_declares_itself_is_never_replaced()
    {
        var row = LunaRow(Long);
        ToolTip.SetTip(row, "Log Off");
        var (host, _) = Host(row);

        row.Focus(NavigationMethod.Tab);
        Dispatcher.UIThread.RunJobs();
        host.FocusManager!.ClearFocus();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("Log Off", ToolTip.GetTip(row));
        host.Close();
    }

    [AvaloniaFact]
    public void Menu_access_keys_are_not_shown_in_the_tip()
    {
        var row = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ClipToBounds = true,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { new AccessText { Text = "Restart to _update (v9.9.9) and then some more" } } },
        };
        var (host, _) = Host(row);

        Assert.Equal("Restart to update (v9.9.9) and then some more", TruncationTip.FullTextIfTruncated(row));
        host.Close();
    }
}

/// <summary>Even when the whole version fits, pointer and keyboard users get the version change.</summary>
[Collection("TaskbarTheme")]
public class StartMenuTruncationTipTests
{
    [AvaloniaTheory]
    [InlineData(Bevel.Core.ThemeIds.Industrial1999)]
    [InlineData(Bevel.Core.ThemeIds.Blue2001)]
    [InlineData(Bevel.Core.ThemeIds.Flat)]
    [InlineData(Bevel.Core.ThemeIds.Pastel)]
    public async Task Restart_shows_a_complete_version_and_a_tooltip_on_hover_and_keyboard(string theme)
    {
        var originalTheme = Bevel.UI.ThemeService.Current;
        var button = new Button { Content = "Start" };
        var host = new Window { Content = button };
        var window = new Window { SystemDecorations = SystemDecorations.None, SizeToContent = SizeToContent.WidthAndHeight };
        try
        {
            Bevel.UI.ThemeService.Apply(theme);
            bool ready = true;
            var menu = new StartMenu(
                queryUpdate: () => Task.FromResult((true, (string?)"10.20.30", ready)));
            host.Show();
            Dispatcher.UIThread.RunJobs();
            await menu.OpenAsync(button);
            Dispatcher.UIThread.RunJobs();
            menu.Close();

            // Popups do not lay out headless. Keep the real popup content and its styles.
            var content = (Control)menu.MenuPopupControl.Child!;
            menu.MenuPopupControl.Child = null;
            window.Content = content;
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var classic = theme == Bevel.Core.ThemeIds.Industrial1999;
            var row = content.GetVisualDescendants().OfType<Control>()
                .Single(c => c.Name == (classic ? "RestartItem" : "Blue2001RestartButton"));
            Assert.True(row.IsEffectivelyVisible);
            Assert.Null(TruncationTip.FullTextIfTruncated(row));
            var label = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text?.Contains("10.20.30") == true);
            Assert.Single(label.TextLayout.TextLines);
            var expected = $"Restart to update Bevel from v{BevelVersion.Display} to v10.20.30";
            Assert.Equal(expected, ToolTip.GetTip(row));
            Assert.Equal(expected, Avalonia.Automation.AutomationProperties.GetHelpText(row));

            var columns = menu.FindControl<Grid>("Blue2001Columns")!;
            double left = columns.ColumnDefinitions[0].ActualWidth;
            if (!classic)
            {
                Assert.True(columns.ColumnDefinitions[1].ActualWidth > 158);
                Assert.True(menu.Blue2001UpdateBadgeVisible);
            }

            ToolTip.SetShowDelay(row, 0);
            window.MouseMove(row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ToolTip.GetIsOpen(row), $"Hover failed on {theme}");
            window.MouseMove(new Point(2, 2));
            Dispatcher.UIThread.RunJobs();
            Assert.False(ToolTip.GetIsOpen(row));

            row.Focus(NavigationMethod.Directional);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ToolTip.GetIsOpen(row), $"Keyboard failed on {theme}");

            ready = false;
            await menu.RefreshUpdateBadgeAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(ToolTip.GetTip(row));
            Assert.False(ToolTip.GetIsOpen(row));
            if (!classic)
            {
                Assert.Equal(158, columns.ColumnDefinitions[1].ActualWidth);
                Assert.Equal(left, columns.ColumnDefinitions[0].ActualWidth);

                // On a narrow display only grow to the available width, then wrap the label.
                var normalWidth = window.Bounds.Width;
                menu.MenuPopupControl.MaxWidth = normalWidth + 20;
                ready = true;
                await menu.RefreshUpdateBadgeAsync();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(normalWidth + 20, window.Bounds.Width);
                Assert.Equal(left, columns.ColumnDefinitions[0].ActualWidth);
                Assert.True(label.TextLayout.TextLines.Count > 1);
                Assert.False(TruncationTip.IsTruncated(label));
            }
        }
        finally
        {
            window.Close();
            host.Close();
            Bevel.UI.ThemeService.Apply(originalTheme);
        }
    }
}
