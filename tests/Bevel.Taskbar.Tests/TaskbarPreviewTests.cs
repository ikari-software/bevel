using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// bevel-14yw: (1) hover-preview size is a taskbar setting, live-applied; (2) clicking the preview
/// activates its window (the click path shares the taskbar button's <c>ActivateCommand</c>).
/// </summary>
[Collection("TaskbarTheme")]
public sealed class TaskbarPreviewTests
{
    [AvaloniaFact]
    public void Preview_size_is_applied_on_first_load_without_a_settings_change()
    {
        // A warm peer cache matching the core snapshot never raises Changed.
        var settings = SettingsService.ProjectBlob(
            """{"taskbarPreviewWidth":320,"taskbarPreviewHeight":200,"taskbarStacks":[]}""").Settings;
        var view = new TaskbarView();
        view.Initialize(TestSettings.NoStacks(settings));
        var window = new TaskbarWindow(null, rows: 1) { Content = view, Width = 900 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var image = view.FindControl<Image>("PreviewImage")!;
            Assert.Equal(320, image.MaxWidth);
            Assert.Equal(200, image.MaxHeight);
            Assert.True(view.FindControl<Border>("TooltipCard")!.MaxWidth >= 320);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Preview_size_is_live_applied_from_settings()
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows: 1) { Content = view, Width = 900 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var image = view.FindControl<Image>("PreviewImage")!;
        var before = (image.MaxWidth, image.MaxHeight);

        view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings { TaskbarPreviewWidth = 320, TaskbarPreviewHeight = 200 }));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(320, image.MaxWidth);
        Assert.Equal(200, image.MaxHeight);
        // the outer tooltip card must widen too, or a larger preview is clipped (review finding)
        var card = view.FindControl<Avalonia.Controls.Border>("TooltipCard")!;
        Assert.True(card.MaxWidth >= 320, $"TooltipCard.MaxWidth={card.MaxWidth} must fit the preview");
        Assert.NotEqual(before, (image.MaxWidth, image.MaxHeight));
    }

    /// The setting is clamped to 32..1024 so a hand-edited settings.db can't make a giant or invisible
    /// card, and a non-positive value keeps the previous size instead of collapsing the preview.
    [AvaloniaFact]
    public void Preview_size_is_clamped_and_non_positive_keeps_previous()
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows: 1) { Content = view, Width = 900 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var image = view.FindControl<Image>("PreviewImage")!;
        var card = view.FindControl<Avalonia.Controls.Border>("TooltipCard")!;

        view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings { TaskbarPreviewWidth = 5000, TaskbarPreviewHeight = 1 }));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1024, image.MaxWidth);
        Assert.Equal(32, image.MaxHeight);
        Assert.Equal(1024 + 32, card.MaxWidth);

        view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings { TaskbarPreviewWidth = 0, TaskbarPreviewHeight = -5 }));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1024, image.MaxWidth);
        Assert.Equal(32, image.MaxHeight);
    }

    [Fact]
    public void Preview_size_defaults_match_classic_preview()
    {
        var s = new BevelSettings();
        Assert.Equal(248, s.TaskbarPreviewWidth);
        Assert.Equal(168, s.TaskbarPreviewHeight);
    }


    [AvaloniaFact]
    public void Clicking_the_preview_activates_its_window_and_dismisses()
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows: 1) { Content = view, Width = 900 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // app-presence taskbar button so activation is observable via IWindowManager.ActivateAsync
        var wm = new RecordingWm();
        var item = new TaskItemViewModel(
            new ForeignWindow(
                new ForeignWindowId("app:com.example.X"),
                Title: "X", AppId: "X", IsMinimized: false, IsFocused: false,
                Bounds: new PalRect(0, 0, 100, 100), IsAppPresence: true),
            wm);
        var button = new Avalonia.Controls.Primitives.ToggleButton { DataContext = item };
        view.RootGrid.Children.Add(button);

        var previewFrame = view.FindControl<Avalonia.Controls.Border>("PreviewFrame")!;
        var popup = view.FindControl<Avalonia.Controls.Primitives.Popup>("TooltipPopup")!;

        // simulate: tooltip shown for this button + preview visible + pointer over preview
        SetField(view, "_tooltipAnchor", button);
        previewFrame.IsVisible = true;
        popup.IsOpen = true;
        SetField(view, "_pointerOverPreview", true);

        var pointer = new Avalonia.Input.Pointer(0, Avalonia.Input.PointerType.Mouse, true);
        var props = new Avalonia.Input.PointerPointProperties(Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PointerUpdateKind.LeftButtonPressed);
        var args = new Avalonia.Input.PointerPressedEventArgs(previewFrame, pointer, previewFrame, new Avalonia.Point(1, 1), 0UL, props, Avalonia.Input.KeyModifiers.None);
        previewFrame.RaiseEvent(args);
        Dispatcher.UIThread.RunJobs();

        Assert.True(args.Handled);
        Assert.Contains("app:com.example.X", wm.Activated);   // same activation as clicking the taskbar button
        Assert.False(popup.IsOpen);          // tooltip dismissed
        Assert.False((bool)GetField(view, "_pointerOverPreview")!);
        Assert.Null(GetField(view, "_tooltipAnchor"));
    }

    [AvaloniaFact]
    public void Pointer_entering_preview_cancels_hide_and_leaving_reschedules()
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows: 1) { Content = view, Width = 900 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var previewFrame = view.FindControl<Avalonia.Controls.Border>("PreviewFrame")!;
        var popup = view.FindControl<Avalonia.Controls.Primitives.Popup>("TooltipPopup")!;
        var button = new Avalonia.Controls.Primitives.ToggleButton();
        view.WindowButtonArea.ItemsSource = null;
        view.WindowButtonArea.Items.Add(button);   // so WindowButtonArea's PointerExited routing sees it
        SetField(view, "_tooltipAnchor", button);
        popup.IsOpen = true;

        var pointer = new Avalonia.Input.Pointer(0, Avalonia.Input.PointerType.Mouse, true);
        Avalonia.Input.PointerEventArgs Mk(Avalonia.Interactivity.RoutedEvent ev, Avalonia.Visual src) =>
            new Avalonia.Input.PointerEventArgs(ev, src, pointer, src, new Avalonia.Point(0, 0), 0UL,
                new Avalonia.Input.PointerPointProperties(Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PointerUpdateKind.LeftButtonPressed),
                Avalonia.Input.KeyModifiers.None);

        // leave the button -> hide is DEFERRED (not immediate); _tooltipAnchor retained
        button.RaiseEvent(Mk(Avalonia.Input.InputElement.PointerExitedEvent, button));
        Assert.True(popup.IsOpen);
        Assert.NotNull(GetField(view, "_hideTooltipTimer"));
        Assert.False((bool)GetField(view, "_pointerOverPreview")!);

        // enter the preview -> pending hide cancelled, kept open
        previewFrame.RaiseEvent(Mk(Avalonia.Input.InputElement.PointerEnteredEvent, previewFrame));
        Assert.True((bool)GetField(view, "_pointerOverPreview")!);
        Assert.True(popup.IsOpen);

        // leave the preview -> reschedule hide
        previewFrame.RaiseEvent(Mk(Avalonia.Input.InputElement.PointerExitedEvent, previewFrame));
        Assert.False((bool)GetField(view, "_pointerOverPreview")!);
    }

    private static void SetField(object o, string name, object? value) =>
        typeof(TaskbarView).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(o, value);

    private static object? GetField(object o, string name) =>
        typeof(TaskbarView).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(o);

    private sealed class RecordingWm : IWindowManager
    {
        public System.Collections.Generic.List<string> Activated { get; } = new();
        public Capabilities Capabilities { get; } = new(true, TrayCapability.Mirrored, []);
        public System.Threading.Tasks.ValueTask<System.Collections.Generic.IReadOnlyList<ForeignWindow>> EnumerateAsync(System.Threading.CancellationToken ct = default) => System.Threading.Tasks.ValueTask.FromResult<System.Collections.Generic.IReadOnlyList<ForeignWindow>>([]);
        public System.Threading.Tasks.Task ActivateAsync(ForeignWindowId id, System.Threading.CancellationToken ct = default) { Activated.Add(id.Value); return System.Threading.Tasks.Task.CompletedTask; }
        public System.Threading.Tasks.Task MinimizeAsync(ForeignWindowId id, System.Threading.CancellationToken ct = default) => System.Threading.Tasks.Task.CompletedTask;
        public System.Threading.Tasks.Task TerminateAppAsync(string bundleId, bool force, System.Threading.CancellationToken ct = default) => System.Threading.Tasks.Task.CompletedTask;
        public System.Threading.Tasks.Task HideAppAsync(string bundleId, System.Threading.CancellationToken ct = default) => System.Threading.Tasks.Task.CompletedTask;
        public System.Threading.Tasks.Task RestoreAsync(ForeignWindowId id, System.Threading.CancellationToken ct = default) => System.Threading.Tasks.Task.CompletedTask;
        public System.Threading.Tasks.Task RestoreAndActivateAsync(ForeignWindowId id, System.Threading.CancellationToken ct = default) => System.Threading.Tasks.Task.CompletedTask;
        public System.Threading.Tasks.Task CloseAsync(ForeignWindowId id, System.Threading.CancellationToken ct = default) => System.Threading.Tasks.Task.CompletedTask;
        public System.Threading.Tasks.Task RepositionAsync(ForeignWindowId id, PalRect bounds, PalRect? expected = null, System.Threading.CancellationToken ct = default) => System.Threading.Tasks.Task.CompletedTask;
        public event System.EventHandler<ForeignWindow>? WindowOpened { add { } remove { } }
        public event System.EventHandler<ForeignWindow>? WindowClosed { add { } remove { } }
        public event System.EventHandler<ForeignWindow>? WindowChanged { add { } remove { } }
        public event System.EventHandler<ForeignWindow>? ForegroundChanged { add { } remove { } }
    }
}
