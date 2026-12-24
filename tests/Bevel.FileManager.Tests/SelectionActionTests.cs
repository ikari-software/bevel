using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>Commands must act on what is highlighted, driven through the real pointer and keyboard.</summary>
public sealed class SelectionActionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bevel-act-").FullName;
    private readonly ItemView _view = new() { ViewMode = ViewMode.Details };
    private readonly Window _window;

    public SelectionActionTests()
    {
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" }) File.WriteAllText(Path.Combine(_dir, name), "");
        _window = new Window { Content = _view, Width = 600, Height = 400 };
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private async Task ShowAsync(ViewMode mode = ViewMode.Details)
    {
        _view.ViewMode = mode;
        _window.Show();
        var nodes = new List<IVfsNode>();
        await foreach (var n in new LocalFsProvider().EnumerateAsync(new VfsPath("file", _dir), new EnumerateOptions(), default)) nodes.Add(n);
        _view.Items = nodes.OrderBy(n => n.DisplayName).ToArray();
        Dispatcher.UIThread.RunJobs();
        _window.MouseMove(new Point(1, 1));
        Dispatcher.UIThread.RunJobs();
    }

    private Control Row(string name) => _view.ItemsControl.GetRealizedContainers()
        .First(c => (c.DataContext as ItemViewModel)?.RealName == name);

    private Point At(string name) => Row(name).TranslatePoint(new Point(40, Row(name).Bounds.Height / 2), _window)!.Value;

    private void Click(string name, RawInputModifiers keys = RawInputModifiers.None, MouseButton button = MouseButton.Left)
    {
        _window.MouseDown(At(name), button, keys);
        _window.MouseUp(At(name), button, keys);
        Dispatcher.UIThread.RunJobs();
    }

    private string[] Selected => _view.SelectedItems.Select(i => i.RealName).Order().ToArray();
    private TextBox? RenameBox => _window.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.Parent is Border { Parent: AdornerLayer });

    [AvaloniaFact]
    public async Task Rename_edits_the_highlighted_item_after_another_was_deselected()
    {
        await ShowAsync();
        Click("a.txt");
        Click("b.txt", RawInputModifiers.Control);
        Click("b.txt", RawInputModifiers.Control);
        Assert.Equal(["a.txt"], Selected);
        Assert.Equal("a.txt", _view.SelectedItem?.RealName);
        _view.BeginRenameSelected();
        Assert.Equal("a.txt", RenameBox!.Text);
    }

    [AvaloniaFact]
    public async Task Right_click_in_a_selection_makes_that_item_the_one_to_open()
    {
        await ShowAsync();
        Click("a.txt");
        Click("b.txt", RawInputModifiers.Control);
        Click("a.txt", button: MouseButton.Right);
        Assert.Equal(["a.txt", "b.txt"], Selected);
        Assert.Equal("a.txt", _view.SelectedItem?.RealName);
    }

    [AvaloniaFact]
    public async Task A_click_in_a_multi_selection_narrows_to_that_item_on_release()
    {
        await ShowAsync();
        _view.SelectAll();
        _window.MouseDown(At("b.txt"), MouseButton.Left);
        Assert.Equal(3, Selected.Length);   // it may still become a drag of all three
        _window.MouseUp(At("b.txt"), MouseButton.Left);
        Assert.Equal(["b.txt"], Selected);
    }

    [AvaloniaTheory, InlineData(ViewMode.Details), InlineData(ViewMode.LargeIcons), InlineData(ViewMode.List)]
    public async Task The_rename_box_covers_the_name_and_hands_focus_back(ViewMode mode)
    {
        await ShowAsync(mode);
        Click("c.txt");
        string? renamed = null;
        _view.RenameCommitted += (_, e) => renamed = $"{e.Path.FileName} > {e.NewName}";
        _view.BeginRenameSelected();
        Dispatcher.UIThread.RunJobs();

        var box = RenameBox!;
        var name = Row("c.txt").FindDescendantOfType<NameLabel>()!;
        var from = name.TranslatePoint(default, _window)!.Value;
        var at = box.TranslatePoint(default, _window)!.Value;
        Assert.InRange(box.Bounds.Height, name.Bounds.Height, 60);
        Assert.InRange(box.Bounds.Width, 100, 420);
        if (Environment.GetEnvironmentVariable("BEVEL_LOOK") is { Length: > 0 } folder)
            { for (var i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); _window.CaptureRenderedFrame(); }
            _window.CaptureRenderedFrame()!.Save(Path.Combine(folder, $"rename-{mode}.png")); }
        Assert.InRange(from.X - at.X, 0, 8);
        Assert.InRange(from.Y - at.Y, 0, 8);

        box.Text = "d.txt";
        _window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Equal("c.txt > d.txt", renamed);
        Assert.Null(RenameBox);
        Assert.True(_view.IsKeyboardFocusWithin);
    }

    [AvaloniaFact]
    public async Task Times_are_shown_in_local_time()
    {
        await ShowAsync();
        Assert.All(_view.ItemsControl.GetRealizedContainers().Select(c => (ItemViewModel)c.DataContext!), i =>
            Assert.Equal(File.GetLastWriteTime(Path.Combine(_dir, i.RealName)).ToString("g"), i.ModifiedDisplay));
    }
}
