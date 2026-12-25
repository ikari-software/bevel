using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Xunit;
using static Bevel.FileManager.Tests.ItemViewLayoutTests;

namespace Bevel.FileManager.Tests;

/// <summary>Where the keyboard is in the file list, and what follows it: scrolling, focus, menus and the band.</summary>
public sealed class ItemViewCursorTests
{
    static void Press(Window w, PhysicalKey key, RawInputModifiers mods = RawInputModifiers.None)
    {
        w.KeyPressQwerty(key, mods);
        Dispatcher.UIThread.RunJobs();
    }

    static (ItemView View, Window Window) Focused(ViewMode mode, IVfsNode[] items, int w = 600, int h = 300)
    {
        var (view, window) = Show(mode, w, h, items: items);
        view.Focus();
        Dispatcher.UIThread.RunJobs();
        return (view, window);
    }

    static string[] Selected(ItemView view) => view.SelectedItems.Select(i => i.DisplayName).ToArray();

    static bool InView(ItemView view, int index)
        => view.ItemsControl.ContainerFromIndex(index) is { } c
           && InScroller(view, c) is var r && r.Top >= -1 && r.Bottom <= view.ItemsScroller.Viewport.Height + 1;

    // ── Cursor ──

    [AvaloniaTheory]
    [InlineData(PhysicalKey.ArrowDown)]
    [InlineData(PhysicalKey.ArrowRight)]
    public void The_first_arrow_selects_the_first_item(PhysicalKey key)
    {
        var (view, w) = Focused(ViewMode.LargeIcons, Nodes(30));
        Press(w, key);
        Assert.Equal(["f00.txt"], Selected(view));
    }

    [AvaloniaFact]
    public void After_a_delete_the_keyboard_goes_on_from_the_same_place()
    {
        var nodes = Nodes(10);
        var (view, w) = Focused(ViewMode.Details, nodes);
        view.SelectPath(nodes[4].Path);
        Dispatcher.UIThread.RunJobs();
        var raised = 0;
        view.SelectionChanged += () => raised++;

        view.ReconcileItems(nodes.Where((_, i) => i != 4).ToArray());
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(view.SelectedItems);   // so a second Delete can't take a file nobody chose
        Assert.Null(view.SelectedItem);
        Assert.Equal(1, raised);

        Press(w, PhysicalKey.ArrowDown);
        Assert.Equal(["f05.txt"], Selected(view));
        Press(w, PhysicalKey.ArrowDown);
        Assert.Equal(["f06.txt"], Selected(view));
    }

    [AvaloniaFact]
    public void Deleting_the_last_items_leaves_the_keyboard_on_the_new_last_one()
    {
        var nodes = Nodes(10);
        var (view, w) = Focused(ViewMode.Details, nodes);
        view.SelectPaths([nodes[8].Path, nodes[9].Path]);
        view.ReconcileItems(nodes[..8]);
        Dispatcher.UIThread.RunJobs();
        Press(w, PhysicalKey.ArrowDown);
        Assert.Equal(["f07.txt"], Selected(view));
    }

    [AvaloniaFact]
    public void An_item_selected_by_the_program_is_scrolled_to_and_the_arrows_start_there()
    {
        var nodes = Nodes(90);
        var (view, w) = Focused(ViewMode.Details, nodes);
        view.SelectPath(nodes[70].Path);
        Dispatcher.UIThread.RunJobs();
        Assert.True(InView(view, 70));
        Press(w, PhysicalKey.ArrowDown);
        Assert.Equal(["f71.txt"], Selected(view));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Another_view_keeps_the_place(bool selected)
    {
        var nodes = Nodes(90);
        var (view, _) = Show(ViewMode.Details, 600, 300, items: nodes);
        if (selected) view.SelectPath(nodes[60].Path);
        else view.ScrollToIndex(60);
        Dispatcher.UIThread.RunJobs();
        int place = selected ? 60 : Enumerable.Range(0, 90).First(i => InView(view, i));
        Assert.True(place > 20);

        view.ViewMode = ViewMode.LargeIcons;
        Dispatcher.UIThread.RunJobs();
        Assert.True(InView(view, place));
    }

    // ── Space ──

    [AvaloniaFact]
    public void Space_previews_only_where_there_is_quick_look()
    {
        var (view, w) = Focused(ViewMode.Details, Nodes(5));
        var previews = 0;
        view.PreviewRequested += (_, _) => previews++;

        view.SpacePreviews = false;
        Press(w, PhysicalKey.Space);
        Assert.Equal((0, "f00.txt"), (previews, Assert.Single(Selected(view))));
        Press(w, PhysicalKey.Space, RawInputModifiers.Control);
        Assert.Empty(view.SelectedItems);
        Press(w, PhysicalKey.Space, RawInputModifiers.Control);
        Assert.Equal(["f00.txt"], Selected(view));

        view.SpacePreviews = true;
        Press(w, PhysicalKey.Space);
        Assert.Equal(1, previews);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_space_inside_a_typed_name_finds_the_file(bool previews)
    {
        var (view, w) = Focused(ViewMode.Details, [Node("new.txt"), Node("new folder"), Node("other")]);
        view.SpacePreviews = previews;
        view.PreviewRequested += (_, _) => Assert.Fail("previewed");
        foreach (var c in "new f")
        {
            if (c == ' ') Press(w, PhysicalKey.Space);
            w.KeyTextInput(c.ToString());
            Dispatcher.UIThread.RunJobs();
        }
        Assert.Equal(["new folder"], Selected(view));
    }

    // ── Focus and screen readers ──

    [AvaloniaFact]
    public void The_focus_follows_the_cursor_and_survives_scrolling_and_reloading()
    {
        var nodes = Nodes(90);
        var (view, w) = Focused(ViewMode.Details, nodes);
        Press(w, PhysicalKey.End);
        var focused = Assert.IsType<ItemRow>(w.FocusManager!.GetFocusedElement());
        Assert.Equal("f89.txt", AutomationProperties.GetName(focused));

        view.ItemsScroller.Offset = default;
        Dispatcher.UIThread.RunJobs();
        Assert.True(view.IsKeyboardFocusWithin);
        view.Items = Nodes(20, "g");
        Dispatcher.UIThread.RunJobs();
        Assert.True(view.IsKeyboardFocusWithin);
        Press(w, PhysicalKey.ArrowDown);
        Assert.Equal(["g00.txt"], Selected(view));
    }

    [AvaloniaFact]
    public void A_screen_reader_hears_of_a_selection()
    {
        var (view, _) = Focused(ViewMode.Details, Nodes(3));
        var peer = ControlAutomationPeer.CreatePeerForElement(Container(view, 1).FindDescendantOfType<ItemRow>()!);
        var heard = new List<object?>();
        peer.PropertyChanged += (_, e) => { if (e.Property == SelectionItemPatternIdentifiers.IsSelectedProperty) heard.Add(e.NewValue); };
        view.SelectPath(new VfsPath("test", "f01.txt"));
        Assert.Contains(true, heard);
    }

    // ── Menu key ──

    [AvaloniaFact]
    public void The_menu_key_opens_the_menu_of_the_selected_item_beside_it()
    {
        var nodes = Nodes(90);
        var (view, _) = Focused(ViewMode.Details, nodes);
        view.SelectPath(nodes[50].Path);
        Dispatcher.UIThread.RunJobs();
        view.ItemsScroller.Offset = default;
        Dispatcher.UIThread.RunJobs();

        FileContextRequestedEventArgs? asked = null;
        view.ItemContextRequested += (_, e) => asked = e;
        view.RaiseEvent(new ContextRequestedEventArgs());

        Assert.Equal("f50.txt", asked!.Item!.DisplayName);
        Assert.False(asked.AtPointer);
        var row = Container(view, 50);
        Assert.Equal(row.TranslatePoint(new Point(0, row.Bounds.Height), view)!.Value.Y, asked.Position.Y);
        Assert.InRange(asked.Position.Y, 1, view.Bounds.Height);
    }

    // ── Band ──

    /// <summary>Items fill their cells, so a band can only start where no other cell fits. Resizes the window until
    /// half a cell is left over.</summary>
    static void LeaveGap(ItemView view, Window w)
    {
        var (layout, port) = (view.CurrentLayout(), view.ItemsScroller.Viewport);
        if (layout.Horizontal) w.Width += layout.ItemWidth / 2 - (port.Width - layout.Extent.Width);
        else w.Height += layout.ItemHeight / 2 - (port.Height - layout.Extent.Height);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task The_band_scrolls_the_list_and_keeps_what_it_has_passed()
    {
        var (view, w) = Show(ViewMode.LargeIcons, 600, 300, items: Nodes(90));
        LeaveGap(view, w);
        // Start in the gap at the right of the first row.
        var start = view.ItemsPresenter.TranslatePoint(new Point(view.CurrentLayout().Extent.Width + 3, 2), w)!.Value;
        w.MouseDown(start, MouseButton.Left);
        w.MouseMove(new Point(5, 400));
        // Timers only tick while the test gives the dispatcher back.
        for (int i = 0; i < 200 && !(view.ItemsScroller.Offset.Y > view.ItemsScroller.Viewport.Height * 2); i++) await Task.Delay(20);
        Assert.True(view.ItemsScroller.Offset.Y > view.ItemsScroller.Viewport.Height * 2);
        w.MouseUp(new Point(5, 400), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        var selected = Selected(view);
        Assert.Contains("f00.txt", selected);   // scrolled out of view long ago
        Assert.True(selected.Length > 30, $"{selected.Length} selected");
        var end = view.ItemsScroller.Offset;
        await Task.Delay(100);
        Assert.Equal(end, view.ItemsScroller.Offset);   // released, so it stands still
    }

    [AvaloniaTheory]
    [InlineData(FlowDirection.LeftToRight)]
    [InlineData(FlowDirection.RightToLeft)]
    public void The_band_selects_what_it_covers_in_a_scrolled_list_view(FlowDirection flow)
    {
        var (view, w) = Show(ViewMode.List, 600, 220, flow, Nodes(90));
        LeaveGap(view, w);
        view.ScrollToIndex(60);
        Dispatcher.UIThread.RunJobs();
        var target = Container(view, 60);
        // From below the columns up over the target.
        var from = new Point(target.TranslatePoint(new Point(4, 0), w)!.Value.X,
            view.ItemsScroller.TranslatePoint(new Point(0, view.CurrentLayout().Extent.Height + 3), w)!.Value.Y);
        w.MouseDown(from, MouseButton.Left);
        w.MouseMove(target.TranslatePoint(new Point(10, 4), w)!.Value);
        Dispatcher.UIThread.RunJobs();
        var covered = view.ItemsControl.GetRealizedContainers()
            .Where(c => c.Bounds.Intersects(new Rect(
                view.TranslatePoint(new Point(Canvas.GetLeft(view.MarqueeRect), Canvas.GetTop(view.MarqueeRect)), view.ItemsPresenter)!.Value, view.MarqueeRect.Bounds.Size)))
            .Select(c => ((ItemViewModel)c.DataContext!).DisplayName).Order().ToArray();
        Assert.Contains("f60.txt", covered);
        Assert.Equal(covered, Selected(view).Order());
        w.MouseUp(from, MouseButton.Left);
    }

    // ── Long names ──

    [AvaloniaFact]
    public void The_end_of_a_long_name_on_the_last_row_can_be_scrolled_to()
    {
        var (view, w) = Focused(ViewMode.LargeIcons, [.. Nodes(40), Node("z" + string.Concat(Enumerable.Repeat(" long name", 14)))]);
        double before = view.ItemsScroller.Extent.Height;
        Press(w, PhysicalKey.End);
        Dispatcher.UIThread.RunJobs();
        Assert.True(view.ItemsScroller.Extent.Height > before);
        Press(w, PhysicalKey.Home);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(before, view.ItemsScroller.Extent.Height);
    }
}
