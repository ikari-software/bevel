using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>Render the actual controls under each shipped theme. Never touch the live settings
/// store, reserve a desktop edge, capture the user's windows or change an audio device.</summary>
[Collection("TaskbarTheme")]
public sealed class RenderTaskbarFeaturesTest
{
    private static readonly DateTimeOffset Stamp = new(2026, 12, 20, 17, 15, 0, TimeSpan.Zero);

    private sealed class Status : ISystemControls
    {
        public Task<SystemStatus> ReadAsync(CancellationToken ct) =>
            Task.FromResult(new SystemStatus(new("test", "Speakers", 45, false, true, true),
                true, "82% · On battery", "US English"));
        public Task<AudioOutput?> SetOutputAsync(string expectedDevice, int? volume, bool? mute, CancellationToken ct) =>
            throw new InvalidOperationException();
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Stamp;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [AvaloniaTheory]
    [InlineData(ThemeIds.Industrial1999)]
    [InlineData(ThemeIds.Blue2001)]
    [InlineData(ThemeIds.Flat)]
    [InlineData(ThemeIds.Pastel)]
    public async Task Render_taskbar_surfaces_and_orientation_changes(string theme)
    {
        string previous = Bevel.UI.ThemeService.Current;
        var folder = Environment.GetEnvironmentVariable("BEVEL_TASKBAR_SHOTS");
        if (folder != null) Directory.CreateDirectory(folder);
        void Capture(Control view, string name)
        {
            var host = new Window
            {
                SystemDecorations = SystemDecorations.None,
                SizeToContent = SizeToContent.WidthAndHeight,
                Content = TaskbarFlyout.Surface(view)
            };
            host.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                using var frame = SiteShot.CaptureSettled(host);
                Assert.InRange(host.Bounds.Width, 250, 485);
                Assert.InRange(host.Bounds.Height, 165, 590);
                if (folder == null) return;
                var path = Path.Combine(folder, $"{theme}-{name}.png");
                // Only the site calendar needs a 2× render. Capture the actual composed frame
                // for the other previews (intermediate layers clip in RenderTargetBitmap).
                if (theme == ThemeIds.Blue2001 && name == "calendar") SiteShot.Save(host, path);
                else frame.Save(path);
            }
            finally { host.Close(); }
        }

        try
        {
            Bevel.UI.ThemeService.Apply(theme);
            var english = CultureInfo.GetCultureInfo("en-US");
            var calendar = new ClockCalendar(() => Stamp.Date, () => { }, english);
            calendar.Refresh(ClockCalendar.ZoneText(Stamp, [TimeZoneInfo.Utc,
                TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo")], true, english));
            Capture(calendar, "calendar");
            var wm = new TestWindowManager { Capabilities = TestWindowManager.RepositionCapable };
            using var model = new ShellModel(wm, null, null, usage: TestUsage.Scratch());
            using var bar = new TaskbarViewModel(model, new StartMenuViewModel(model), systemControls: new Status())
                { WorkArea = () => new PalRect(0, 0, 1280, 720) };
            int id = 0;
            foreach (var title in new[] { "Downloads", "Documents", "Meeting notes", "Photographs" })
            {
                id++;
                string app = id < 3 ? "Filer" : id == 3 ? "Notes" : "Photos";
                var w = new ForeignWindow(new(id.ToString()), title, app, false, id == 3,
                    new PalRect(24 * id, 42, 600, 450), BundleId: "org.example." + app, Pid: id);
                model.Windows.Add(new TaskItemViewModel(w, wm) { Width = 140, Opacity = 1 });
            }

            var session = Guid.NewGuid();
            model.Activity.Now = () => Stamp;
            model.Activity.Apply([]);
            model.Activity.Apply([
                new FileActivity(new(session, 1), 1, 1, FileActivityKind.Copy, FileActivityState.Running, 42, 100),
                new FileActivity(new(session, 2), 2, 2, FileActivityKind.Move, FileActivityState.Completed)
            ]);
            using var activity = new ActivityView(bar);
            Capture(activity, "activity");
            model.Activity.MarkRead();
            using var quick = new QuickSettingsView(bar);
            await quick.RefreshAsync();
            Capture(quick, "quick");
            var picker = new WindowPicker();
            picker.Start(bar, null, () => { }, () => { }, _ => { });
            Capture(picker, "picker");

            var settings = TestSettings.NoStacks(new BevelSettings
            {
                TaskbarShowDesktopButton = true, TaskbarShowOverview = true, TaskbarLocked = false,
                TaskbarAlignment = TaskbarAlignment.Center, TaskbarGrouping = TaskbarGroupingMode.WhenFull
            });
            Assert.True(ToolbarEditor.Add(settings, TaskbarComponentTypes.Status));
            Assert.True(ToolbarEditor.Add(settings, TaskbarComponentTypes.Activity));
            Assert.True(ToolbarEditor.Add(settings, TaskbarComponentTypes.Location));
            var view = new TaskbarView { DataContext = bar };
            view.Initialize(settings);
            view.ClockControl.Time = new FixedTime();
            var display = new TaskbarDisplay(new(0, 0, 920, 680), new(0, 0, 920, 680), 1);
            var taskbar = new TaskbarWindow(secondary: display) { Content = view };
            taskbar.Show();
            try
            {
                foreach (var edge in new[] { TaskbarEdge.Bottom, TaskbarEdge.Left, TaskbarEdge.Top, TaskbarEdge.Right })
                {
                    settings.TaskbarEdge = edge;
                    view.ApplyLiveSettings(settings);
                    Dispatcher.UIThread.RunJobs();
                    var overflow = view.FindControl<Button>("OverflowList")!;
                    using var frame = SiteShot.CaptureSettled(taskbar, _ => !overflow.IsVisible,
                        what: $"{theme} {edge} fitting four buttons without overflow");
                    var vertical = TaskbarPlacement.Vertical(edge);
                    Assert.Equal(vertical, taskbar.Bounds.Height > taskbar.Bounds.Width);
                    var controls = view.GetVisualDescendants().OfType<TaskButton>().ToArray();
                    Assert.NotEmpty(controls);
                    Assert.All(controls, b => Assert.InRange(b.Bounds.Width, 1, vertical ? 95 : 300));
                    Assert.True(view.ClockControl.IsEffectivelyVisible);
                    Assert.All(controls, b => Assert.Contains(b.GetVisualDescendants().OfType<TextBlock>(),
                        t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(t.Text)));
                    if (folder != null)
                        frame.Save(Path.Combine(folder, $"{theme}-{edge}.png"));
                }
            }
            finally { taskbar.Close(); view.Release(); }
        }
        finally { Bevel.UI.ThemeService.Apply(previous); }
    }
}
