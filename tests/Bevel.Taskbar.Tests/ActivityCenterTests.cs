using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Taskbar.Tests;

[Collection("TaskbarTheme")]
public sealed class ActivityCenterTests
{
    private static FileActivity Op(int id, FileActivityState state) =>
        new(new(Guid.Empty, id), 921, 22, FileActivityKind.Move, state);

    [AvaloniaFact]
    public void Bursts_are_bounded_and_clear_or_dismiss_survives_resync()
    {
        using var center = new ActivityCenter([]);
        var now = DateTimeOffset.UtcNow;
        center.Now = () => now;
        var snapshot = Enumerable.Range(1, 64).Select(id =>
            Op(id, id == 55 ? FileActivityState.Partial : FileActivityState.Completed)).ToArray();
        center.Apply([]);
        center.Apply(snapshot);
        center.Apply(snapshot);
        Assert.Equal(ActivityCenter.HistoryLimit, center.History.Count);
        Assert.Equal(ActivityCenter.HistoryLimit, center.Unread);
        Assert.True(center.Preview!.Problem);
        var failure = Assert.Single(center.History, n => n.Problem);
        center.Dismiss(failure.Id);
        center.Disconnected();
        center.Apply(snapshot);
        Assert.DoesNotContain(center.History, n => n.Problem);
        Assert.Equal(ActivityCenter.HistoryLimit - 1, center.Unread);
        center.UpdateReady("0.4.3");
        center.UpdateReady(null);
        center.UpdateReady("0.4.3");
        Assert.Single(center.History, n => n.Update);
        Assert.NotNull(center.Preview);
        Assert.InRange(center.Waiting, 0, 5);
        center.MarkRead();
        center.RepairRequested(true);
        now = now.AddSeconds(11);
        center.Tick(null, EventArgs.Empty);
        Assert.Null(center.Preview);
        Assert.Equal(ActivityCenter.HistoryLimit, center.History.Count);
        center.Dismiss();
        center.Apply(snapshot);
        center.UpdateReady("0.4.3");
        Assert.Empty(center.History);
        Assert.Equal(0, center.Unread);
    }

    [AvaloniaFact]
    public void Results_from_before_the_taskbar_started_are_not_announced_again()
    {
        using var center = new ActivityCenter([]);
        center.Disconnected();   // the link can drop before the first snapshot
        center.Apply([Op(1, FileActivityState.Failed), Op(2, FileActivityState.Running)]);
        Assert.Empty(center.History);
        Assert.Equal(0, center.Unread);
        center.Apply([Op(1, FileActivityState.Failed), Op(2, FileActivityState.Completed)]);
        Assert.Contains("completed", Assert.Single(center.History).Message);
    }

    [AvaloniaFact]
    public void Preview_queue_prioritizes_errors_and_ends_on_time_and_when_quiet_starts()
    {
        using var center = new ActivityCenter([]);
        var now = DateTimeOffset.UtcNow;
        center.Now = () => now;
        for (int i = 0; i < 15; i++) center.UpdateReady("1.2." + i);
        Assert.Equal(5, center.Waiting);
        center.RepairRequested(false);
        Assert.True(center.Preview!.Problem);
        now = now.AddSeconds(9);
        center.Tick(null, EventArgs.Empty);
        Assert.True(center.Preview!.Problem);
        now = now.AddSeconds(1);
        center.Tick(null, EventArgs.Empty);
        Assert.True(center.Preview!.Update);
        Assert.Equal(4, center.Waiting);
        center.SetQuiet(true);
        Assert.Null(center.Preview);
        Assert.Equal(0, center.Waiting);
        Assert.Equal(16, center.History.Count);
    }

    [AvaloniaFact]
    public async Task Focus_and_quiet_suppress_motion_and_previews_but_keep_problems_discoverable()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var bar = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var center = model.Activity;
        var now = DateTimeOffset.UtcNow;
        center.Now = () => now;
        center.SetFocus(TimeSpan.FromMinutes(25));
        var window = new ForeignWindow(new("22"), "Filer", "Bevel", false, false, new(1, 2, 300, 400), Pid: 921);
        var task = new TaskItemViewModel(window, new StubWindowManager(), attention: new TaskAttentionPolicy());
        model.Windows.Add(task);
        task.Update(window with { AttentionAt = 123 });
        Assert.Equal(TaskAttentionVisual.Tint, task.AttentionVisual);
        center.Apply([]);
        center.Apply([Op(1, FileActivityState.Failed)]);
        Assert.Null(center.Preview);
        Assert.True(Assert.Single(center.History).Problem);
        Assert.True(await bar.SetQuietAsync(true));
        now = now.AddMinutes(26);
        center.Tick(null, EventArgs.Empty);
        Assert.Null(center.FocusUntil);
        Assert.True(center.Suppress);
        Assert.True(await bar.SetQuietAsync(false));
        Assert.False(center.Suppress);
        Assert.Null(center.Preview);
        Assert.Equal(TaskAttentionVisual.Tint, task.AttentionVisual);
        center.Apply([Op(2, FileActivityState.Failed)]);
        Assert.NotNull(center.Preview);
        center.MarkRead();
        Assert.Null(center.Preview);
        Assert.Equal(0, center.Unread);
        Assert.Equal(2, center.History.Count);
    }

    [AvaloniaFact]
    public void Activity_list_retains_its_keyboard_target_across_progress_updates_and_loses_stale_actions()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var bar = new TaskbarViewModel(model, new StartMenuViewModel(model));
        using var panel = new ActivityView(bar);
        var host = new Window { Content = panel, Width = 390, Height = 470 };
        host.Show();
        try
        {
            model.Activity.Apply([Op(1, FileActivityState.Running), Op(2, FileActivityState.Running)]);
            Dispatcher.UIThread.RunJobs();
            var list = panel.GetVisualDescendants().OfType<ListBox>().Single();
            list.SelectedIndex = 1;
            var target = Assert.IsType<ListBoxItem>(list.SelectedItem);
            Assert.True(target.Focus(NavigationMethod.Tab));
            Assert.True(list.IsKeyboardFocusWithin);
            model.Activity.Apply([Op(1, FileActivityState.Running), Op(2, FileActivityState.Running) with { Done = 1, Total = 2 }]);
            Assert.Same(target, list.SelectedItem);
            Assert.Contains("50%", ((TextBlock)target.Content!).Text);
            model.Activity.Apply([Op(2, FileActivityState.Failed)]);
            Dispatcher.UIThread.RunJobs();
            Assert.True(list.IsKeyboardFocusWithin);
            Assert.False(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Show operation").IsVisible);
        }
        finally { host.Close(); }
    }
}
