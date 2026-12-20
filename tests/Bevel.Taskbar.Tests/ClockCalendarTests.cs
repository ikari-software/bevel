using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Xunit;

namespace Bevel.Taskbar.Tests;

[Collection("TaskbarTheme")]
public sealed class ClockCalendarTests
{
    [AvaloniaFact]
    public void Leap_year_locale_and_keyboard_navigation()
    {
        var today = new DateTime(2024, 1, 31);
        var calendar = new ClockCalendar(() => today, () => { }, CultureInfo.GetCultureInfo("en-GB"));
        Assert.Equal(new DateTime(2024, 1, 29), ClockCalendar.GridStart(new DateTime(2024, 2, 1), DayOfWeek.Monday));
        Assert.Equal(new DateTime(2024, 1, 28), ClockCalendar.GridStart(new DateTime(2024, 2, 1), DayOfWeek.Sunday));
        Assert.True(calendar.Move(Key.PageDown));
        Assert.Equal(new DateTime(2024, 2, 29), calendar.Selected);
        Assert.True(calendar.Move(Key.Right));
        Assert.Equal(new DateTime(2024, 3, 1), calendar.Selected);
        Assert.True(calendar.Move(Key.Up));
        Assert.Equal(new DateTime(2024, 2, 23), calendar.Selected);
        Assert.True(calendar.Move(Key.Home));
        Assert.Equal(today, calendar.Selected);
        Assert.False(calendar.Move(Key.Tab));
    }

    [AvaloniaFact]
    public void Midnight_rolls_today_forward_but_does_not_reset_a_browsed_month()
    {
        var date = new DateTime(2026, 12, 31);
        var calendar = new ClockCalendar(() => date, () => { });
        date = date.AddDays(1);
        calendar.Refresh("UTC");
        Assert.Equal(new DateTime(2027, 1, 1), calendar.Selected);
        Assert.True(calendar.Move(Key.PageUp));
        date = date.AddDays(1);
        calendar.Refresh("");
        Assert.Equal(new DateTime(2026, 12, 1), calendar.Selected);
        calendar.Move(Key.Home);
        Assert.Equal(date, calendar.Selected);
    }

    [Fact]
    public void Secondary_clocks_convert_one_instant_at_the_DST_gap_and_date_line()
    {
        var warsaw = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var gap = new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero);
        var before = ClockCalendar.ZoneText(gap.AddMinutes(-1), [warsaw], true, CultureInfo.InvariantCulture);
        var after = ClockCalendar.ZoneText(gap, [warsaw, la], true, CultureInfo.InvariantCulture);
        Assert.Contains("01:59", before);
        Assert.Contains("Warsaw   Sun 29 Mar  03:00", after);
        Assert.Contains("Los Angeles   Sat 28 Mar  18:00", after);
        Assert.Contains("3:00 AM", ClockCalendar.ZoneText(gap, [warsaw], false, CultureInfo.InvariantCulture));
    }

    [AvaloniaFact]
    public void Open_from_clock_and_dismiss_when_hidden()
    {
        var widget = new ClockWidget();
        var host = new Window { Content = widget, Width = 350, Height = 50 };
        host.Show();
        try
        {
            widget.ToggleCalendar(true);
            Dispatcher.UIThread.RunJobs();
            Assert.True(widget.CalendarOpen);
            widget.Configure(false, true, false, false);
            Dispatcher.UIThread.RunJobs();
            Assert.False(widget.CalendarOpen);
        }
        finally { host.Close(); }
    }
}
