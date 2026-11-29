using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core;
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

    [Fact]
    public void Preview_size_defaults_match_classic_preview()
    {
        var s = new BevelSettings();
        Assert.Equal(248, s.TaskbarPreviewWidth);
        Assert.Equal(168, s.TaskbarPreviewHeight);
    }
}
