using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// The taskbar overflow chevrons (bevel-m2.10.2): when the wrapped button rows are taller than the
/// bar, up/down arrows appear and scroll the strip a row at a time. Fixed-width mode with many
/// windows forces the overflow (buttons don't shrink), so the rows exceed a single-row bar.
/// </summary>
public class OverflowChevronTests
{
    [AvaloniaTheory]
    [InlineData(TaskbarEdge.Bottom)]
    [InlineData(TaskbarEdge.Right)]
    public void Navigation_is_focusable_without_covering_the_last_task_and_leaves_when_items_fit(TaskbarEdge edge)
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var wm = new StubWm();
        var view = new TaskbarView { DataContext = vm };
        view.Initialize(TestSettings.NoStacks(new BevelSettings
        {
            TaskbarButtonWidth = 140, TaskbarButtonWidthMode = TaskbarButtonWidthMode.Fixed,
            TaskbarEdge = edge, TaskbarAlignment = TaskbarAlignment.Center, TaskbarShowOverview = true
        }));
        var display = new TaskbarDisplay(new(0, 0, 792, 500), new(0, 0, 792, 500), 1);
        var host = new TaskbarWindow(secondary: display) { Content = view };
        for (int i = 0; i < 32; i++)
            model.Windows.Add(new TaskItemViewModel(new ForeignWindow(new("w" + i), "Window " + i,
                "App", false, false, default), wm) { Width = 140, Opacity = 1 });
        host.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var scroller = view.FindControl<ScrollViewer>("WindowButtonScroller")!;
            var list = view.FindControl<Button>("OverflowList")!;
            Assert.True(list.IsVisible);
            if (edge == TaskbarEdge.Bottom)
                Assert.True(scroller.Bounds.Right <= list.Bounds.X);
            else Assert.True(scroller.Bounds.Bottom <= list.Bounds.Y);
            view.BeginKeyboard();
            view.RaiseEvent(new KeyEventArgs { Key = Key.Tab, RoutedEvent = InputElement.KeyDownEvent });
            Assert.True(list.IsFocused);
            list.RaiseEvent(new KeyEventArgs { Key = Key.Tab, RoutedEvent = InputElement.KeyDownEvent });
            Assert.True(view.FindControl<Button>("WindowOverviewButton")!.IsFocused);
            view.EndKeyboard();
            view.BeginKeyboard(true);
            Assert.True(view.FindControl<StackPanel>("TrayContents")!.IsKeyboardFocusWithin);
            view.EndKeyboard();
            while (model.Windows.Count > 1) model.Windows.RemoveAt(model.Windows.Count - 1);
            Dispatcher.UIThread.RunJobs();
            Assert.False(list.IsVisible);
            Assert.Equal(default, scroller.Margin);
        }
        finally { host.Close(); view.Release(); }
    }

    [AvaloniaFact]
    public void Chevrons_appear_on_overflow_and_scroll_the_rows()
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var wm = new StubWm();

        var view = new TaskbarView { DataContext = vm };
        view.Initialize(TestSettings.NoStacks(new BevelSettings { TaskbarButtonWidth = 150, TaskbarButtonWidthMode = TaskbarButtonWidthMode.Fixed }));
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // Enough fixed-width buttons to wrap well past a single row at any sane bar width.
        for (var i = 0; i < 40; i++)
        {
            var fw = new ForeignWindow(new ForeignWindowId($"w{i}"), $"Window {i + 1}", "App", false, false, default);
            model.Windows.Add(new TaskItemViewModel(fw, wm) { Width = 150, Opacity = 1 });
        }
        Dispatcher.UIThread.RunJobs();

        var chevrons = view.FindControl<StackPanel>("OverflowChevrons");
        var up = view.FindControl<RepeatButton>("ScrollUpBtn");
        var down = view.FindControl<RepeatButton>("ScrollDownBtn");
        var scroller = view.FindControl<ScrollViewer>("WindowButtonScroller");
        Assert.NotNull(chevrons);
        Assert.NotNull(up);
        Assert.NotNull(down);
        Assert.NotNull(scroller);

        // Rows overflow the 1-row bar → chevrons show; at the top, up is disabled, down enabled.
        Assert.True(chevrons!.IsVisible, "chevrons should be visible when rows overflow the bar");
        Assert.True(scroller!.Extent.Height - scroller.Viewport.Height > 0.5, "content must actually overflow");
        Assert.False(up!.IsEnabled);
        Assert.True(down!.IsEnabled);

        // Scroll down one row: offset advances and the up arrow becomes usable.
        var before = scroller.Offset.Y;
        down.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.True(scroller.Offset.Y > before, "scrolling down should advance the offset");
        Assert.True(up.IsEnabled, "after scrolling down, up should be enabled");
    }

    [AvaloniaFact]
    public void Chevrons_hidden_when_everything_fits()
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var wm = new StubWm();

        var view = new TaskbarView { DataContext = vm };
        view.Initialize(TestSettings.NoStacks(new BevelSettings { TaskbarButtonWidth = 150, TaskbarButtonWidthMode = TaskbarButtonWidthMode.ShrinkToFit }));
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // A couple of shrink-to-fit buttons always fit a single row → no chevrons.
        for (var i = 0; i < 3; i++)
        {
            var fw = new ForeignWindow(new ForeignWindowId($"w{i}"), $"W{i}", "App", false, false, default);
            model.Windows.Add(new TaskItemViewModel(fw, wm) { Width = 150, Opacity = 1 });
        }
        Dispatcher.UIThread.RunJobs();

        var chevrons = view.FindControl<StackPanel>("OverflowChevrons");
        Assert.NotNull(chevrons);
        Assert.False(chevrons!.IsVisible, "chevrons should stay hidden when the buttons fit");
    }

    private sealed class StubWm : TestWindowManager
    {
        public StubWm() => Capabilities = RepositionCapable;
    }
}
