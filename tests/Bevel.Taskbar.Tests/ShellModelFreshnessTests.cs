using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>The taskbar's list keeps up with what windows and installed apps really are now.</summary>
public sealed class ShellModelFreshnessTests
{
    private static ForeignWindow Win(string id, bool focused = false, bool minimized = false, byte[]? icon = null,
        string app = "App", PalRect bounds = default) =>
        new(new(id), id, app, minimized, focused, bounds, icon);

    private static byte[] Icon(int size)
    {
        using var bitmap = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var png = new MemoryStream();
        bitmap.Save(png);
        return png.ToArray();
    }

    private static ShellModel Model(IWindowManager? windows, IAppEnvironment? apps = null) =>
        new(windows, apps, null, usage: TestUsage.Scratch());

    [AvaloniaFact]
    public void Going_to_the_desktop_releases_the_pressed_button()
    {
        var windows = new Windows();
        using var model = Model(windows);
        model.Start();
        windows.Open(Win("a", focused: true));
        windows.Front(Win("a", focused: true));
        Dispatcher.UIThread.RunJobs();
        Assert.True(Assert.Single(model.Windows).IsFocused);

        windows.Front(ForeignWindow.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(Assert.Single(model.Windows).IsFocused);
    }

    [AvaloniaFact]
    public void A_poll_that_began_before_an_event_cannot_undo_it()
    {
        var windows = new Windows { Gate = new() };
        using var model = Model(windows);
        model.Start();
        Settle.Until(() => windows.Polls == 1, "the first poll to begin");
        windows.Open(Win("a"));
        windows.Open(Win("b"));
        windows.Front(Win("b", focused: true));
        Dispatcher.UIThread.RunJobs();

        var gate = windows.Gate;
        windows.Gate = null;
        windows.Live = [Win("b")];
        gate.SetResult([Win("a", focused: true)]);   // from before b opened and took the focus
        Settle.Until(() => windows.Polls >= 2 && model.Windows.All(w => w.Id.Value != "a" || w.IsClosing), "a newer poll to win");
        var b = model.Windows.Single(w => w.Id.Value == "b");
        Assert.False(b.IsClosing);
        Assert.True(b.IsFocused);
    }

    [AvaloniaFact]
    public void A_changed_icon_replaces_the_one_shown()
    {
        var windows = new Windows();
        using var model = Model(windows);
        model.Start();
        windows.Open(Win("a", icon: Icon(4)));
        Settle.Until(() => model.Windows.Any(w => w.IconSource != null), "the first icon");
        var item = Assert.Single(model.Windows);
        var first = item.IconSource;
        windows.Change(Win("a", icon: Icon(8)));
        Settle.Until(() => item.IconSource != first, "the new icon");
        Assert.Equal(8, ((Bitmap)item.IconSource!).PixelSize.Width);
    }

    [AvaloniaFact]
    public void A_minimized_window_keeps_the_place_it_was_minimized_from()
    {
        var item = new TaskItemViewModel(Win("a", bounds: new(2000, 10, 800, 600)), new Windows());
        item.Update(Win("a", minimized: true, bounds: new(-32000, -32000, 160, 28)));
        Assert.Equal(new PalRect(2000, 10, 800, 600), item.Bounds);
        item.Update(Win("a", bounds: new(5, 5, 800, 600)));
        Assert.Equal(new PalRect(5, 5, 800, 600), item.Bounds);
    }

    [AvaloniaFact]
    public void An_updated_app_is_replaced_and_an_empty_report_is_ignored()
    {
        var apps = new StubAppEnvironment(new InstalledApp("a", "Old name", null));
        using var model = Model(null, apps);
        model.Start();
        model.StartProgramsAsync();
        Settle.Until(() => model.Programs.Count == 1, "programs");
        apps.RaiseInstalledAppsChanged([new("a", "New name", null)]);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("New name", Assert.Single(model.Programs).DisplayName);
        Assert.All(model.FrequentPrograms, p => Assert.Same(model.Programs[0], p));
        apps.RaiseInstalledAppsChanged([]);
        Dispatcher.UIThread.RunJobs();
        Assert.Single(model.Programs);
    }

    [AvaloniaFact]
    public void Buttons_are_named_after_the_installed_app()
    {
        var windows = new Windows();
        var apps = new StubAppEnvironment(new InstalledApp("shortcut", "Microsoft Edge", null, WindowAppId: "msedge.exe"));
        using var model = Model(windows, apps);
        model.Start();
        windows.Open(Win("a", app: "msedge") with { BundleId = "msedge.exe" });
        Dispatcher.UIThread.RunJobs();
        var item = Assert.Single(model.Windows);
        Assert.Equal("Msedge", item.AppName);

        var group = new TaskGroupViewModel("msedge");
        group.SyncChildren([item]);
        var renamed = false;
        group.PropertyChanged += (_, e) => renamed |= e.PropertyName == nameof(TaskGroupViewModel.DisplayName);
        model.StartProgramsAsync();
        Settle.Until(() => item.AppName == "Microsoft Edge", "the installed app's name");
        Assert.True(renamed);
        Assert.Equal("Microsoft Edge", group.DisplayName);
        Assert.DoesNotContain(model.FrequentPrograms, p => p.AppId == "shortcut");   // it is already open
    }

    [AvaloniaFact]
    public void Activate_in_the_menu_never_minimizes_the_active_window()
    {
        var windows = new Windows();
        var item = new TaskItemViewModel(Win("a", focused: true), windows);
        var menu = TaskButtonMenu.Build(item, tabs: null, tabProvider: null)!;
        var windowRow = (MenuItem)Row(((System.Collections.IEnumerable)menu.ItemsSource!).OfType<MenuItem>(), "_Windows").Items[0]!;
        Row(windowRow.Items.OfType<MenuItem>(), "_Activate").Command!.Execute(null);
        Settle.Until(() => windows.Calls.Count > 0, "the click to reach the window");
        Assert.DoesNotContain("minimize", windows.Calls);

        static MenuItem Row(IEnumerable<MenuItem> rows, string header) => rows.Single(r => r.Header as string == header);
    }

    private sealed class Windows : IWindowManager
    {
        public IReadOnlyList<ForeignWindow> Live = [];
        public TaskCompletionSource<IReadOnlyList<ForeignWindow>>? Gate;
        public int Polls;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Calls = new();
        public Capabilities Capabilities { get; } = new(true, TrayCapability.Mirrored, []);
        public ValueTask<IReadOnlyList<ForeignWindow>> EnumerateAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref Polls);
            return Gate is { } gate ? new(gate.Task) : new(Live);
        }
        public Task ActivateAsync(ForeignWindowId id, CancellationToken ct = default) { Calls.Enqueue("activate"); return Task.CompletedTask; }
        public Task MinimizeAsync(ForeignWindowId id, CancellationToken ct = default) { Calls.Enqueue("minimize"); return Task.CompletedTask; }
        public Task RestoreAsync(ForeignWindowId id, CancellationToken ct = default) => Task.CompletedTask;
        public Task CloseAsync(ForeignWindowId id, CancellationToken ct = default) => Task.CompletedTask;
        public Task RepositionAsync(ForeignWindowId id, PalRect bounds, PalRect? expected = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task<byte[]?> CaptureWindowAsync(ForeignWindowId id, int maxWidth, int maxHeight, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public event EventHandler<ForeignWindow>? WindowOpened;
        public event EventHandler<ForeignWindow>? WindowChanged;
        public event EventHandler<ForeignWindow>? ForegroundChanged;
        public event EventHandler<ForeignWindow>? WindowClosed { add { } remove { } }
        public void Open(ForeignWindow w) { Live = [.. Live, w]; WindowOpened?.Invoke(this, w); }
        public void Change(ForeignWindow w) { Live = [w]; WindowChanged?.Invoke(this, w); }
        public void Front(ForeignWindow w) => ForegroundChanged?.Invoke(this, w);
    }
}
