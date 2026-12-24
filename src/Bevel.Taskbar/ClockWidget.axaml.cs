using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Automation;
using Avalonia.VisualTree;

namespace Bevel.Taskbar;

/// <summary>
/// Taskbar clock widget. Displays current time in HH:mm format (12/24h per OS locale),
/// with a long-date tooltip on hover. Updates on minute boundaries per R-CL-1's
/// ≤1 wake/min budget. Click opens the calendar. The context menu opens date/time settings.
/// </summary>
public partial class ClockWidget : UserControl
{
    private DispatcherTimer? _timer;

    // Display settings (bevel-cust.clock). Defaults mirror the original hardcoded "HH:mm" behaviour,
    // so an un-Configure'd widget (XAML previewer, tests) renders exactly as before.
    private bool _h24 = true;
    private bool _seconds;
    private bool _showDate;

    /// <summary>Test-only seam: counts Configure calls for LiveApplyDiffTests (bevel-5dn).</summary>
    public int ConfigureCount { get; private set; }

    public ClockWidget()
    {
        InitializeComponent();

        // Anchor the tooltip ABOVE the clock, not at the pointer (Avalonia's default). The taskbar
        // sits at the screen bottom, so a pointer-placed tooltip lands under the cursor — moving onto
        // it fires PointerExited on the clock, which hides the tooltip, which puts the cursor back on
        // the clock, which reshows it: a flicker loop. Top placement keeps it clear of the cursor,
        // matching the task-button tooltips' Placement=Top (bevel-nji follow-up).
        ToolTip.SetPlacement(TimeDisplay, PlacementMode.Top);
        ToolTip.SetVerticalOffset(TimeDisplay, -2);

        if (SystemOpen.For(SystemOpen.Place.DateTime) is null) ContextFlyout = null;   // its only item

        UpdateTime();

        Focusable = true;
        AutomationProperties.SetName(this, "Clock and calendar");
        Tapped += (_, e) => { ToggleCalendar(); e.Handled = true; };
        KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Space)) return;
            ToggleCalendar(true);
            e.Handled = true;
        };
    }

    private TaskbarFlyout? _calendar;
    private ClockCalendar? _grid;
    private TimeZoneInfo[] _zones = [];
    private int _zoneVersion;
    internal async void ConfigureZones(string[] ids)
    {
        int generation = ++_zoneVersion;
        var resolved = ids.Length == 0 ? [] : await Task.Run(() =>
        {
            var zones = new List<TimeZoneInfo>();
            foreach (var id in ids.Distinct().Take(2))
            {
                try { zones.Add(TimeZoneInfo.FindSystemTimeZoneById(id)); }
                catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException
                    or ArgumentException or System.Security.SecurityException) { }
            }
            return zones.ToArray();
        });
        if (_zoneVersion != generation) return;
        _zones = resolved;
        UpdateTime();
    }
    internal bool CalendarOpen => _calendar?.IsOpen == true;

    internal void ToggleCalendar(bool keyboard = false)
    {
        if (_calendar != null) { _calendar.Hide(); return; }
        if (TopLevel.GetTopLevel(this) == null) return;
        var calendar = new ClockCalendar(() => Time.GetLocalNow().DateTime,
            SystemOpen.For(SystemOpen.Place.DateTime) is null ? null : () =>
            {
                _calendar?.Hide();
                OpenDateTimeSettings();
            });
        _grid = calendar;
        UpdateTime();
        _calendar = new TaskbarFlyout(calendar, calendar.FocusDay);
        _calendar.Closed += () => { _calendar = null; _grid = null; };
        _calendar.Show(this, keyboard);
    }

    private void OnAdjustDateTime(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => OpenDateTimeSettings();

    private static async void OpenDateTimeSettings()
    {
        if (SystemOpen.For(SystemOpen.Place.DateTime) is { } what &&
            await SystemOpen.StartAsync(what, "Date and time") is { } problem) TaskbarLog.Info(problem);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        StartTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopTimer();
    }

    /// <summary>Apply clock display settings (bevel-cust.clock). Rebuilds the format and, when seconds
    /// are shown, switches the tick cadence from minute- to second-boundary. Safe to call live — the
    /// running taskbar's clock reformats immediately.</summary>
    public void Configure(bool show, bool h24, bool seconds, bool showDate)
    {
        _h24 = h24;
        _seconds = seconds;
        _showDate = showDate;
        if (!show) _calendar?.Hide();
        IsVisible = show;
        UpdateTime();
        if (_timer is not null) StartTimer();   // re-arm at the new cadence if already running
        ConfigureCount++;   // bevel-5dn: test-only counter
    }

    private void StartTimer()
    {
        StopTimer();
        UpdateTime();   // catch the initial render
        _timer = new DispatcherTimer(DispatcherPriority.Background);
        _timer.Tick += OnTimerTick;
        ArmToNextBoundary();
    }

    /// <summary>bevel-dfv7: a fixed 1-minute interval ticks at whatever second the timer happened to
    /// start, so the clock showed the previous minute for up to ~59s. Instead re-arm a one-shot to the
    /// next whole minute (or second, when seconds are shown) EVERY tick. Re-deriving from the clock each
    /// time also self-heals drift and a sleep/wake or clock change — the next tick lands on the next
    /// real boundary, never on a stale cadence. Still one wake per minute (R-CL-1).</summary>
    private void ArmToNextBoundary()
    {
        if (_timer is null) return;
        _timer.Stop();
        _timer.Interval = DelayToNextBoundary(Time.GetLocalNow(), _seconds);
        _timer.Start();
    }

    /// <summary>Time from <paramref name="now"/> to the next whole minute (or second), plus a small
    /// margin so the tick lands just AFTER the boundary — a timer firing a hair early would otherwise
    /// render the old minute and wait a full period again. Pure — unit-tested.</summary>
    internal static TimeSpan DelayToNextBoundary(DateTimeOffset now, bool seconds)
    {
        var period = seconds ? TimeSpan.TicksPerSecond : TimeSpan.TicksPerMinute;
        var intoPeriod = now.Ticks % period;
        return TimeSpan.FromTicks(period - intoPeriod) + BoundaryMargin;
    }

    internal static readonly TimeSpan BoundaryMargin = TimeSpan.FromMilliseconds(20);

    /// <summary>The .NET format string for the given 12/24h + seconds settings (pure — unit-tested).</summary>
    internal static string TimeFormat(bool h24, bool seconds)
    {
        var t = h24 ? "HH:mm" : "h:mm";
        if (seconds) t += ":ss";
        if (!h24) t += " tt";
        return t;
    }

    private void StopTimer()
    {
        _timer?.Stop();
        _timer = null;
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        UpdateTime();
        ArmToNextBoundary();
        if (_zoneCheckedAt == _shownMinute) return;   // once a minute, also when seconds are shown
        _zoneCheckedAt = _shownMinute;
        _ = RefreshZoneAsync();
    }

    private long _shownMinute, _zoneCheckedAt;

    /// <summary>.NET keeps the time zone it first saw until told to forget it, so a changed system zone
    /// would never show. Reading it touches files or the registry, hence off the UI thread.</summary>
    internal async Task RefreshZoneAsync()
    {
        await Task.Run(() =>
        {
            TimeZoneInfo.ClearCachedData();
            _ = TimeZoneInfo.Local;
        });
        UpdateTime();
    }

    /// <summary>Repaints a clock whose own timer is late: some timers stand still while the computer
    /// sleeps. The bar calls this every two seconds.</summary>
    internal void CatchUp()
    {
        if (_timer is not null && MinuteOf(Time.GetLocalNow()) != _shownMinute) OnTimerTick(null, EventArgs.Empty);
    }

    private static long MinuteOf(DateTimeOffset now) => now.Ticks / TimeSpan.TicksPerMinute;

    /// <summary>
    /// Where the clock reads the time. Defaults to the system clock; the landing-page render pins it so
    /// a harvested screenshot does not change every minute — a live clock makes the shot's bytes differ
    /// on every run, which would fail the site's drift check on every run and train everyone to ignore it.
    /// </summary>
    public TimeProvider Time
    {
        get => _time;
        set { _time = value; UpdateTime(); }   // repaint on assignment, or the display keeps the old source's reading
    }

    private TimeProvider _time = TimeProvider.System;

    private int _rows = 1;

    /// <summary>Track the taskbar row count. On a multi-row bar the date moves under the time; on a single
    /// row it stays inline. Called from the taskbar's ApplyRowLayout.</summary>
    public void SetRows(int rows)
    {
        rows = Math.Max(1, rows);
        if (_rows == rows) return;
        _rows = rows;
        UpdateTime();
    }

    /// <summary>Follows the bar's Font size setting. The date line stays a little smaller.</summary>
    internal void SetFontSize(double size)
    {
        TimeDisplay.FontSize = size;
        DateDisplay.FontSize = size - 2;
    }

    private void UpdateTime()
    {
        var instant = Time.GetLocalNow();
        _shownMinute = MinuteOf(instant);
        var now = instant.DateTime;
        var time = now.ToString(TimeFormat(_h24, _seconds));
        var date = now.ToString("ddd d MMM");
        var stacked = _showDate && _rows > 1;                 // second line only when there's vertical room
        TimeDisplay.Text = _showDate && !stacked ? $"{time}   {date}" : time;
        DateDisplay.Text = date;
        DateDisplay.IsVisible = stacked;
        var extra = _zones.Length == 0 ? "" : ClockCalendar.ZoneText(instant, _zones, _h24,
            System.Globalization.CultureInfo.CurrentCulture);
        _grid?.Refresh(extra);
        ToolTip.SetTip(TimeDisplay, now.ToLongDateString() + (extra.Length == 0 ? "" : Environment.NewLine + extra));
    }
}