using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

public sealed class FileDragRevealTests
{
    [Fact]
    public async Task A_fast_disconnect_and_reconnect_during_dwell_cannot_reveal_on_the_new_link()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int link = 4, calls = 0;
        var timer = new FileDragReveal((_, _) => gate.Task);
        var pending = timer.ArmAsync(_ => { calls++; return Task.CompletedTask; }, () => link);
        link += 2;
        gate.SetResult();
        await pending;
        Assert.Equal(0, calls);
        timer.Cancel();
    }

    [Fact]
    public async Task Leave_or_escape_cancels_the_old_target_and_repeated_over_only_activates_once()
    {
        var delays = new Queue<TaskCompletionSource>();
        var timer = new FileDragReveal((delay, _) =>
        {
            Assert.Equal(TimeSpan.FromMilliseconds(500), delay);
            var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            delays.Enqueue(t);
            return t.Task;
        });
        var calls = new List<string>();
        Task Arm(string id) => timer.ArmAsync(_ => { calls.Add(id); return Task.CompletedTask; });
        var departed = Arm("old");
        await Arm("duplicate");
        timer.Cancel();
        var target = Arm("target");
        delays.Dequeue().SetResult();
        await departed;
        Assert.Empty(calls);
        delays.Dequeue().SetResult();
        await target;
        await Arm("still over target");
        Assert.Equal(["target"], calls);
        Assert.Empty(delays);
        timer.Cancel();
    }

    // Any file access here would turn a reveal gesture into processing the payload.
    public class UnreadableFile : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == "Dispose" ? null : throw new InvalidOperationException(targetMethod.Name);
    }

    private sealed class DragWindows : TestWindowManager
    {
        public TaskCompletionSource<ForeignWindowId> Selected { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task ActivateAsync(ForeignWindowId id, CancellationToken ct = default)
        {
            Selected.TrySetResult(id);
            return base.ActivateAsync(id, ct);
        }
    }

    [AvaloniaFact]
    public async Task Routed_file_drag_reveals_bar_then_group_and_only_the_chosen_live_window()
    {
        var wm = new DragWindows();
        using var model = new ShellModel(wm, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        view.Initialize(TestSettings.NoStacks(new BevelSettings
        {
            TaskbarGrouping = TaskbarGroupingMode.Always, TaskbarAutoHide = true
        }));
        var display = new TaskbarDisplay(new(0, 0, 930, 640), new(0, 0, 930, 640), 1);
        var host = new TaskbarWindow(secondary: display) { Content = view };
        foreach (var id in new[] { "one", "two", "other" })
        {
            var app = id == "other" ? "org.other" : "org.editor";
            model.Windows.Add(new TaskItemViewModel(new ForeignWindow(new(id), id, app,
                id == "two", false, default, BundleId: app, Pid: 42), wm) { Width = 130, Opacity = 1 });
        }

        using var data = new DataTransfer();
        var file = new DataTransferItem();
        file.SetFile(DispatchProxy.Create<IStorageFile, UnreadableFile>());
        data.Add(file);
        void Drag(Control target, RoutedEvent<DragEventArgs> type)
        {
            var args = new DragEventArgs(type, data, target, new Point(2, 2), KeyModifiers.None)
                { DragEffects = DragDropEffects.Copy | DragDropEffects.Move };
            target.RaiseEvent(args);
            Assert.True(args.Handled);
            Assert.Equal(DragDropEffects.None, args.DragEffects);
        }

        host.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            host.SetConcealed(true);
            Assert.True(host.IsConcealed);
            var strip = view.FindControl<Border>("RevealStrip")!;
            strip.RaiseEvent(new DragEventArgs(DragDrop.DragOverEvent, data, strip, new Point(2, 2), KeyModifiers.None));
            Dispatcher.UIThread.RunJobs();
            Assert.False(host.IsConcealed);
            var buttons = view.GetVisualDescendants().OfType<TaskButton>().ToArray();
            var other = Assert.Single(buttons, b => b.DataContext is TaskItemViewModel);
            Drag(other, DragDrop.DragOverEvent);
            Drag(other, DragDrop.DropEvent);
            var group = Assert.Single(buttons, b => b.DataContext is TaskGroupViewModel);
            var popup = Assert.IsType<Flyout>(group.Flyout);
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            popup.Opened += (_, _) => opened.TrySetResult();
            Drag(group, DragDrop.DragOverEvent);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(wm.Activated);
            var picker = Assert.IsType<WindowPicker>(popup.Content);
            Assert.Equal(2, picker.Count);
            var target = Assert.Single(picker.GetVisualDescendants().OfType<Button>(),
                b => b.DataContext is TaskItemViewModel { Title: "two" } && DragDrop.GetAllowDrop(b));
            Drag(target, DragDrop.DragOverEvent);
            Drag(target, DragDrop.DragOverEvent);
            Assert.Equal(new ForeignWindowId("two"), await wm.Selected.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([new ForeignWindowId("two")], wm.Restored);
            Assert.Equal(wm.Restored, wm.Activated);
            Assert.False(popup.IsOpen);
        }
        finally { host.Close(); view.Release(); }
    }
}
