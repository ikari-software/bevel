using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>What the bar does with a component's answer to a press (bevel-aop4).</summary>
public class SurfaceGestureTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bevel-drag").FullName;
    private readonly List<string> _sent = [];
    private readonly List<string> _dragged = [];
    private SurfacePoint? _last;
    private IEnumerable<string> Buttons => _sent.Where(k => !k.StartsWith("pointer-"));
    private readonly Window _window;
    private readonly SurfaceGesture _gesture;

    public SurfaceGestureTests()
    {
        var view = new Border { Background = Brushes.White };
        _gesture = new SurfaceGesture(view, p => new SurfacePoint((int)p.X, (int)p.Y), (at, kind) => { _last = at; _sent.Add(kind); },
            (_, items) => { _dragged.AddRange(items.Select(i => i.Path.LocalPath)); return Task.CompletedTask; });
        _window = new Window { Width = 200, Height = 200, SystemDecorations = SystemDecorations.None, Content = view };
        _window.Show();
        Dispatcher.UIThread.RunJobs();
    }

    public void Dispose() { _window.Close(); Directory.Delete(_dir, true); }

    private string NewFile(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "x");
        return path;
    }

    private void Down(int x) => _window.MouseDown(new Point(x, 50), MouseButton.Left);
    private void Move(int x) => _window.MouseMove(new Point(x, 50), RawInputModifiers.LeftMouseButton);
    private void Up(int x) => _window.MouseUp(new Point(x, 50), MouseButton.Left);

    private async Task Arm(int x, params string[] paths)
    {
        _gesture.Arm(new SurfacePoint(x, 50), paths);
        await ComposedStackRig.PumpAsync(() => _gesture.IsArmed, TimeSpan.FromMilliseconds(500));
    }

    [AvaloniaFact]
    public async Task An_answer_that_arrives_after_the_pointer_moved_still_starts_the_drag()
    {
        var file = NewFile("a.txt");
        Down(50); Move(70);
        Assert.Empty(_dragged);
        await Arm(50, file);
        Move(72);
        Assert.Equal([file], _dragged);
        Move(90); Up(90);
        Assert.Single(_dragged);
        Assert.Equal(["pressed"], Buttons);
    }

    [AvaloniaFact]
    public async Task A_burst_of_moves_is_limited_but_ends_on_the_latest_position()
    {
        for (var x = 10; x <= 110; x++) _window.MouseMove(new Point(x, 50));
        await ComposedStackRig.PumpAsync(() => _last == new SurfacePoint(110, 50), TimeSpan.FromSeconds(2));
        Assert.Equal(new SurfacePoint(110, 50), _last);
        Assert.InRange(_sent.Count, 2, 50);   // 101 moves
        Assert.All(_sent, k => Assert.Equal("pointer-moved", k));
    }

    [AvaloniaFact]
    public async Task A_late_answer_to_an_earlier_press_is_ignored()
    {
        var old = NewFile("old.txt");
        Down(50); Up(50);
        Down(120);
        await Arm(50, old);
        Move(140);
        Assert.Empty(_dragged);
        Up(140);
        await Arm(120, old);   // that press is over too
        Assert.False(_gesture.IsArmed);
    }

    [AvaloniaFact]
    public async Task Folders_drag_and_missing_or_relative_paths_do_not()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "sub")).FullName;
        Down(50);
        await Arm(50, "relative.txt");
        Assert.False(_gesture.IsArmed);
        await Arm(50, Path.Combine(_dir, "gone.txt"));
        Assert.False(_gesture.IsArmed);
        await Arm(50, folder);
        Move(70);
        Assert.Equal(folder, Path.TrimEndingDirectorySeparator(Assert.Single(_dragged)));
    }

    [AvaloniaFact]
    public void A_finger_that_drifts_a_little_still_taps()
    {
        var view = (Control)_window.Content!;
        var finger = new Pointer(7, PointerType.Touch, true);
        var down = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        var up = new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased);
        view.RaiseEvent(new PointerPressedEventArgs(view, finger, _window, new Point(50, 50), 0, down, KeyModifiers.None));
        view.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, view, finger, _window, new Point(58, 50), 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
        view.RaiseEvent(new PointerReleasedEventArgs(view, finger, _window, new Point(58, 50), 0, up, KeyModifiers.None, MouseButton.Left));
        Assert.Equal(["pressed", "tapped"], Buttons);
        Down(50); Move(58); Up(58);   // the same drift with a mouse is a drag
        Assert.Equal(["pressed", "tapped", "pressed"], Buttons);
    }

    [AvaloniaFact]
    public void A_press_released_elsewhere_with_nothing_to_drag_is_not_a_tap()
    {
        Down(50); Move(120); Up(120);
        Assert.Equal(["pressed"], Buttons);
        Down(50); Up(50);
        Assert.Equal(["pressed", "pressed", "tapped"], Buttons);
    }
}
