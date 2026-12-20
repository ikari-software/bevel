using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

[Collection("TaskbarTheme")]
public sealed class WindowPickerTests
{
    private sealed class PreviewWindows : TestWindowManager, IWindowManager
    {
        public bool ReturnImage { get; init; }
        public List<(int Number, CancellationToken Token)> Requests { get; } = [];

        public async Task<byte[]?> CaptureWindowAsync(ForeignWindowId id, int maxWidth, int maxHeight,
            CancellationToken ct = default)
        {
            Requests.Add((int.Parse(id.Value), ct));
            if (ReturnImage)
                return Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC");
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }
    }

    [AvaloniaFact]
    public void Scrolling_discards_decoded_previews_and_recaptures_on_return()
    {
        var manager = new PreviewWindows { ReturnImage = true };
        using var model = new ShellModel(manager, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        for (int i = 1; i <= 50; i++)
            model.Windows.Add(new TaskItemViewModel(new(new(i.ToString()), $"Document {i}", "Editor",
                false, false, default), manager));
        var picker = new WindowPicker();
        var window = new Window { Width = 400, Height = 560, Content = picker };
        try
        {
            window.Show();
            picker.Start(vm, null, () => { }, () => { }, _ => { });
            Dispatcher.UIThread.RunJobs();
            var scroll = picker.Children.OfType<ScrollViewer>().Single();
            var images = scroll.GetVisualDescendants().OfType<Image>().ToArray();
            Assert.Equal(50, images.Length);
            Settle.Until(() => images[0].Source != null, "preview for first row");
            var first = images[0].Source;
            scroll.Offset = new Vector(0, scroll.Extent.Height - scroll.Viewport.Height);
            Settle.Until(() => images[^1].Source != null, "preview for final row");
            Assert.Null(images[0].Source);
            Assert.InRange(images.Count(i => i.Source != null), 1, 9);
            scroll.Offset = default;
            Settle.Until(() => images[0].Source != null, "refreshed preview for first row");
            Assert.NotSame(first, images[0].Source);
            Assert.Null(images[^1].Source);
            picker.Stop();
            Assert.All(images, i => Assert.Null(i.Source));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Scrolling_cancels_offscreen_work_before_the_queue_drains_and_close_releases_the_rest()
    {
        var manager = new PreviewWindows();
        using var model = new ShellModel(manager, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        vm.OnDisplay([new(0, 0, 1200, 900), new(-800, 0, 800, 600)], 0, TaskbarDisplayMode.All);
        for (int i = 1; i <= 50; i++)
            model.Windows.Add(new TaskItemViewModel(new(new(i.ToString()), $"Document {i}", "Editor",
                false, false, new(i % 2 == 0 ? -600 : 20, 10, 300, 240)), manager));
        var picker = new WindowPicker();
        var window = new Window { Width = 400, Height = 560, Content = picker };
        try
        {
            window.Show();
            picker.Start(vm, null, () => { }, () => { }, _ => { });
            Settle.Until(() => manager.Requests.Count >= 2, "initial two visible captures");
            Assert.Equal(50, picker.Count);
            Assert.Equal(2, manager.Requests.Count);
            var labels = picker.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Assert.Contains("Editor · Display 1", labels);
            Assert.Contains("Editor · Display 2", labels);
            var scroll = picker.Children.OfType<ScrollViewer>().Single();
            Assert.True(scroll.Extent.Height > 5 * scroll.Viewport.Height);
            scroll.Offset = new Vector(0, scroll.Extent.Height - scroll.Viewport.Height);
            Settle.Until(() => manager.Requests.Count >= 4, "new viewport captures");
            Assert.All(manager.Requests.Take(2), r => Assert.True(r.Token.IsCancellationRequested));
            Assert.All(manager.Requests.Skip(2), r => Assert.InRange(r.Number, 40, 50));
            Assert.Equal(2, manager.Requests.Count(r => !r.Token.IsCancellationRequested));
            picker.Stop();
            Dispatcher.UIThread.RunJobs();
            Assert.All(manager.Requests, r => Assert.True(r.Token.IsCancellationRequested));
        }
        finally { window.Close(); }
    }
}
