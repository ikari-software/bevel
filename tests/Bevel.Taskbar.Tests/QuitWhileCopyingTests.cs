using Avalonia.Headless.XUnit;
using Bevel.Core;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>Quit, restart and update close Filer, so they ask first while it is still copying.</summary>
[Collection("TaskbarTheme")]
public class QuitWhileCopyingTests
{
    [AvaloniaTheory]
    [InlineData(false, false, 0, 1)]   // nothing running: no question
    [InlineData(true, false, 1, 0)]    // running, the user says no
    [InlineData(true, true, 1, 1)]     // running, the user goes on
    public void A_running_copy_is_never_stopped_without_asking(bool copying, bool answer, int asks, int quits)
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var bar = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView();
        var window = new TaskbarWindow(null, rows: 1) { Content = view, Width = 1200, DataContext = bar };
        view.DataContext = bar;
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        if (copying)
            model.Activity.Apply([new FileActivity(new(Guid.NewGuid(), 1), 1, 1, FileActivityKind.Copy, FileActivityState.Running, 42, 100)]);

        int asked = 0, quit = 0;
        view.ConfirmStopping = (_, message) => { asked++; Assert.Contains("still running", message); return Task.FromResult(answer); };
        view.AfterCopying("Quit Bevel", () => quit++)!();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.Equal((asks, quits), (asked, quit));
        window.Close();
    }
}
