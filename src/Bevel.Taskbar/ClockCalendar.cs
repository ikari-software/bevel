using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace Bevel.Taskbar;

/// <summary>A locale-ordered month. No account access or event data required.</summary>
internal sealed class ClockCalendar : StackPanel
{
    private readonly Func<DateTime> _today;
    private readonly CultureInfo _culture;
    private readonly TextBlock _caption = new() { FontWeight = FontWeight.Bold,
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly UniformGrid _days = new() { Columns = 7 };
    private Button? _selection;
    private readonly TextBlock _zones = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 294, IsVisible = false };
    private DateTime _displayedToday;

    internal void Refresh(string extra)
    {
        _zones.Text = extra;
        _zones.IsVisible = extra.Length != 0;
        var today = _today().Date;
        if (_displayedToday == today) return;
        // Follow midnight only when the user has left today selected.
        Select(Selected == _displayedToday ? today : Selected, _days.IsKeyboardFocusWithin);
    }

    internal static string ZoneText(DateTimeOffset instant, IEnumerable<TimeZoneInfo> zones,
        bool use24Hour, CultureInfo culture) => string.Join(Environment.NewLine, zones.Select(zone =>
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return PlaceName(zone) + "   " + local.ToString("ddd d MMM  " + ClockWidget.TimeFormat(use24Hour, false), culture);
    }));

    /// <summary>"Paris" for Europe/Paris, and also for Windows' own "Romance Standard Time".</summary>
    internal static string PlaceName(TimeZoneInfo zone)
    {
        var id = zone.Id;
        if (id == TimeZoneInfo.Utc.Id) return id;
        if (!id.Contains('/') && OperatingSystem.IsWindows())
        {
            // The Etc zones carry an inverted sign, so "UTC-11" would read "GMT+11".
            if (!TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) || iana.StartsWith("Etc/"))
                return zone.DisplayName[(zone.DisplayName.IndexOf(')') + 1)..].Trim();
            id = iana;
        }
        return id.Split('/')[^1].Replace('_', ' ');
    }

    internal DateTime Selected { get; private set; }

    internal ClockCalendar(Func<DateTime> today, Action? adjust, CultureInfo? culture = null)
    {
        _today = today;
        _culture = culture ?? CultureInfo.CurrentCulture;
        Spacing = 6;
        Margin = new Thickness(4);
        var header = new DockPanel();
        var previous = ActionButton("‹", "Previous month", () => Move(Key.PageUp));
        var next = ActionButton("›", "Next month", () => Move(Key.PageDown));
        DockPanel.SetDock(previous, Dock.Left);
        DockPanel.SetDock(next, Dock.Right);
        header.Children.Add(previous);
        header.Children.Add(next);
        header.Children.Add(_caption);
        Children.Add(header);
        var week = new UniformGrid { Columns = 7 };
        for (int i = 0; i < 7; i++)
        {
            var day = (DayOfWeek)(((int)_culture.DateTimeFormat.FirstDayOfWeek + i) % 7);
            week.Children.Add(new TextBlock { Text = _culture.DateTimeFormat.GetAbbreviatedDayName(day),
                FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center });
        }
        Children.Add(week);
        Children.Add(_days);
        Children.Add(_zones);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        actions.Children.Add(ActionButton("Today", "Go to today", () => Select(_today(), true)));
        if (adjust != null) actions.Children.Add(ActionButton("Date and time…", "Adjust date and time", adjust));
        Children.Add(actions);
        AddHandler(KeyDownEvent, OnNavigate, RoutingStrategies.Tunnel);
        Select(today(), false);
    }

    private static Button ActionButton(string text, string name, Action click)
    {
        var b = new Button { Content = text, Padding = new Thickness(7, 3), MinWidth = 28,
            HorizontalContentAlignment = HorizontalAlignment.Center };
        AutomationProperties.SetName(b, name);
        b.Click += (_, _) => click();
        return b;
    }

    internal static DateTime GridStart(DateTime selected, DayOfWeek firstDay)
    {
        var first = new DateTime(selected.Year, selected.Month, 1);
        return first.AddDays(-((7 + (int)first.DayOfWeek - (int)firstDay) % 7));
    }

    private void Select(DateTime day, bool focus)
    {
        if (day.Year is < 2 or > 9998) return;
        Selected = day.Date;
        var today = _today().Date;
        _displayedToday = today;
        _caption.Text = Selected.ToString("Y", _culture);
        var start = GridStart(Selected, _culture.DateTimeFormat.FirstDayOfWeek);
        _days.Children.Clear();
        for (int i = 0; i < 42; i++)
        {
            var date = start.AddDays(i);
            var cell = ActionButton(date.Day.ToString(_culture), date.ToString("D", _culture)
                + (date == today ? ", today" : ""), () => Select(date, true));
            cell.Padding = new Thickness(4, 3);
            cell.MinWidth = 36;
            cell.MinHeight = 28;
            cell.IsTabStop = date == Selected;
            cell.HorizontalAlignment = HorizontalAlignment.Stretch;
            if (date == today) cell.FontWeight = FontWeight.Bold;
            if (date.Month != Selected.Month) cell.Opacity = 0.65;
            if (date == Selected)
            {
                _selection = cell;
                cell[!Button.BackgroundProperty] = new DynamicResourceExtension("Bevel.Brush.Highlight");
                cell[!Button.ForegroundProperty] = new DynamicResourceExtension("Bevel.Brush.HighlightText");
            }
            _days.Children.Add(cell);
        }
        if (focus) FocusDay();
    }

    internal void FocusDay() => _selection?.Focus(NavigationMethod.Tab);

    private void OnNavigate(object? sender, KeyEventArgs e)
    {
        if (e.Source != _selection && e.Key is not (Key.PageUp or Key.PageDown)) return;
        e.Handled = Move(e.Key);
    }

    internal bool Move(Key key)
    {
        int right = FlowDirection == FlowDirection.RightToLeft ? -1 : 1;
        DateTime? day = key switch
        {
            Key.Left => Selected.AddDays(-right),
            Key.Right => Selected.AddDays(right),
            Key.Up => Selected.AddDays(-7),
            Key.Down => Selected.AddDays(7),
            Key.PageUp => Selected.AddMonths(-1),
            Key.PageDown => Selected.AddMonths(1),
            Key.Home => _today(),
            _ => null
        };
        if (day is null) return false;
        Select(day.Value, true);
        return true;
    }
}
