using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;

namespace Bevel.Taskbar;

public partial class TaskbarView
{
    private TaskbarEdge _edge;
    private TaskbarAlignment _alignment;
    private bool _startBeside;
    private bool IsVertical => TaskbarPlacement.Vertical(_edge);
    private readonly DispatcherTimer _concealTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };

    private void ApplyPlacement(BevelSettings settings)
    {
        _edge = settings.TaskbarEdge;
        _alignment = settings.TaskbarAlignment;
        _startBeside = settings.TaskbarStartBesideButtons;
        _window?.SetPlacement(_edge, settings.TaskbarAutoHide, settings.TaskbarReplaceExplorer);
        bool side = IsVertical;
        RootGrid.ColumnDefinitions = new ColumnDefinitions(side ? "*" : "Auto,*,Auto");
        RootGrid.RowDefinitions = new RowDefinitions(side ? "Auto,*,Auto" : "*");
        Grid.SetRow(TaskStrip, side ? 1 : 0);
        Grid.SetColumn(TaskStrip, side ? 0 : 1);
        Grid.SetRow(TrayArea, side ? 2 : 0);
        Grid.SetColumn(TrayArea, side ? 0 : 2);
        foreach (var element in new[] { TaskbarBg, ResizeGrip, TopLine })
        {
            Grid.SetColumnSpan(element, side ? 1 : 3);
            Grid.SetRowSpan(element, side ? 3 : 1);
        }
        StartButton.HorizontalAlignment = side ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        StartButton.Height = side ? Math.Max(34, Metrics.ButtonHeight) : double.NaN;
        PlaceStartCaption(side);
        PlaceStart();
        TrayDivider.IsVisible = !side;
        TrayArea.Orientation = TrayContents.Orientation = side ? Orientation.Vertical : Orientation.Horizontal;
        TrayArea.HorizontalAlignment = side ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        TrayArea.Margin = side ? new Thickness(0, 3) : new Thickness(7, 1, 2, 1);   // 7 clears the divider
        ShowDesktopButton.Width = side ? 60 : 10;
        ShowDesktopButton.Height = side ? Metrics.ButtonHeight : double.NaN;
        ShowDesktopSideLabel.IsVisible = side;
        ShowDesktopButton.Margin = side ? new Thickness(0, 1) : new Thickness(4, 1, 0, 1);
        _vm?.Tray.Configure(side ? 1 : _trayOverflowCap, _trayIconSize);
        ResizeGrip.Width = side ? 4 : double.NaN;
        ResizeGrip.Height = side ? double.NaN : 4;
        ResizeGrip.Cursor = new Cursor(side ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth);
        ResizeGrip.VerticalAlignment = side ? VerticalAlignment.Stretch :
            _edge == TaskbarEdge.Top ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        ResizeGrip.HorizontalAlignment = !side ? HorizontalAlignment.Stretch :
            _edge == TaskbarEdge.Left ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        if (TrayOverflowButton.Flyout is Flyout tray) tray.Placement = PopupDirection;
        OverflowChevrons.Orientation = side ? Orientation.Horizontal : Orientation.Vertical;
        OverflowChevrons.Width = side ? 40 : 16;
        OverflowChevrons.Height = side ? 26 : double.NaN;
        OverflowChevrons.VerticalAlignment = side ? VerticalAlignment.Bottom : VerticalAlignment.Stretch;
        ScrollUpBtn.Width = ScrollDownBtn.Width = side ? 20 : double.NaN;
        ScrollUpBtn.Height = ScrollDownBtn.Height = side ? 24 : 14;
        OverflowList.VerticalAlignment = side ? VerticalAlignment.Bottom : VerticalAlignment.Center;
        OverflowList.Margin = side ? new Thickness(0, 0, 43, 2) : new Thickness(0, 0, 20, 0);
        WindowButtonScroller.Offset = default;
        SetToolLimit();
        ApplyRowLayout();
        QueueLayout();
        ArmConceal();
    }

    private void LayoutVertical(double width)
    {
        if (_vm == null || width < 4 || TaskStrip.Bounds.Height <= 0) return;
        // A live edge switch still reports the previous horizontal viewport until arrange.
        // Never start a side-button transition at that full display width.
        if (_window is { } bar && width > bar.ThicknessDip) return;
        var height = TaskStrip.Bounds.Height;
        double row = RowSlot;
        int perPage = Math.Max(1, (int)Math.Floor(height / row));
        _vm.SetCapacity(perPage);
        var count = _vm.Items.Count(w => !w.IsClosing);
        double used = count * row;
        height -= ReserveOverflow(used > height + FitSlack);
        AlignStrip(width, used < height ? used : null);
        SetStripFull(used >= height);
        bool label = _buttonLabels == TaskbarButtonLabels.Always ||
            (_buttonLabels != TaskbarButtonLabels.IconOnly && width >= 110);
        foreach (var button in PinButtons()) button.Present(Math.Floor(width - 1), label, immediate: true);
    }

    /// <summary>Only floating-point noise. A real shortfall can be as small as one device pixel.</summary>
    private const double FitSlack = .01;

    /// <summary>What a window button takes up along the bar, as layout rounds it: its size up to whole
    /// device pixels, and its margin to the nearest one. At 150% a 40px button and its 1px margin take 41.33px.</summary>
    private double ButtonSlot(double width)
    {
        double scale = LayoutHelper.GetLayoutScale(this);
        return LayoutHelper.RoundLayoutSizeUp(new Size(width, 0), scale, scale).Width +
            LayoutHelper.RoundLayoutThickness(new Thickness(1, 0, 0, 0), scale, scale).Left;
    }

    /// <summary><see cref="ButtonSlot"/> for the height of a row, with its 2px margins.</summary>
    private double RowSlot
    {
        get
        {
            double scale = LayoutHelper.GetLayoutScale(this);
            var margin = LayoutHelper.RoundLayoutThickness(new Thickness(0, 2), scale, scale);
            return LayoutHelper.RoundLayoutSizeUp(new Size(0, Metrics.ButtonHeight), scale, scale).Height + margin.Top + margin.Bottom;
        }
    }

    private double ReserveOverflow(bool needed)
    {
        double extent = !needed ? 0 : IsVertical ? 28 : 42;
        WindowButtonScroller.Margin = IsVertical ? new Thickness(0, 0, 0, extent) : new Thickness(0, 0, extent, 0);
        return extent;
    }

    private void AlignStrip(double width, double? height)
    {
        bool align = _alignment != TaskbarAlignment.Leading;
        WindowButtonArea.Width = !IsVertical && align ? Math.Ceiling(width) : double.NaN;
        WindowButtonArea.Height = IsVertical && align && height != null ? height.Value : double.NaN;
        WindowButtonArea.HorizontalAlignment = IsVertical || !align ? HorizontalAlignment.Stretch :
            _alignment == TaskbarAlignment.Center ? HorizontalAlignment.Center : HorizontalAlignment.Right;
        WindowButtonArea.VerticalAlignment = !IsVertical || !align ? VerticalAlignment.Top :
            _alignment == TaskbarAlignment.Center ? VerticalAlignment.Center : VerticalAlignment.Bottom;
    }

    /// <summary>
    /// Moves Start next to centered or end-aligned window buttons. Start keeps its own space at the
    /// leading edge and is only drawn further in: giving that space to the strip would change the width
    /// the buttons are laid out against, and so move them again. The buttons start as far into the strip
    /// as Start has to move, which also centers the two together. A full strip has no room to share, only
    /// what rounding leaves over, so Start stays in the corner.
    /// </summary>
    private void PlaceStart()
    {
        const double gap = 4;
        double offset = 0;
        if (_startBeside && !_stripFull && _alignment != TaskbarAlignment.Leading && StartButton.IsVisible &&
            WindowButtonArea.TranslatePoint(default, TaskStrip) is { } first)
            offset = Math.Max(0, Math.Floor((IsVertical ? first.Y : first.X) - gap));
        StartButton.RenderTransform = offset == 0 ? null
            : IsVertical ? new TranslateTransform(0, offset) : new TranslateTransform(offset, 0);
        StartButton.ZIndex = offset > 0 ? 1 : 0;   // the strip it now overlaps would take its clicks
        StartButton.Classes.Set("floating", offset > 0);   // a theme may shape Start for the screen's corner
        SyncStartDivider();
    }

    private bool _stripFull;

    /// <summary>Buttons overflow the strip, or had to shrink to share it.</summary>
    private void SetStripFull(bool full)
    {
        if (_stripFull == full) return;
        _stripFull = full;
        PlaceStart();
    }

    private void WireReveal()
    {
        _concealTimer.Tick += (_, _) => { _concealTimer.Stop(); ConcealIfIdle(); };
        PointerEntered += (_, _) => Reveal();
        PointerExited += (_, _) => ArmConceal();
        DragDrop.SetAllowDrop(this, true);
        // Avalonia drag events bubble. Keep listening when a task button rejects the drop.
        AddHandler(DragDrop.DragOverEvent, (_, e) => { Reveal(); RefuseDrop(e); }, RoutingStrategies.Bubble, true);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => ArmConceal(), RoutingStrategies.Bubble, true);
        AddHandler(DragDrop.DropEvent, (_, e) => { ArmConceal(); RefuseDrop(e); }, RoutingStrategies.Bubble, true);
        WireFlyoutScope(RootGrid.ContextFlyout);
        WireFlyoutScope(StartButton.ContextFlyout);
        WireFlyoutScope(Clock.ContextFlyout);
        WireFlyoutScope(FlyoutBase.GetAttachedFlyout(DisconnectedIndicator));
    }

    /// <summary>DragEffects starts as everything the source offers, so a drop nobody took must say None,
    /// or the source believes a move succeeded.</summary>
    private static void RefuseDrop(DragEventArgs e)
    {
        if (e.Handled) return;
        e.DragEffects = DragDropEffects.None;
        e.Handled = true;
    }

    internal void Reveal()
    {
        _concealTimer.Stop();
        _window?.SetConcealed(false);
    }

    private void ArmConceal()
    {
        _concealTimer.Stop();
        if (_window?.AutoHide == true && this.IsAttachedToVisualTree()) _concealTimer.Start();
    }

    internal void ConcealIfIdle()
    {
        if (_window?.AutoHide != true || IsPointerOver || _pointerOverPreview || _keyboardActive || _menuScopeDepth != 0 ||
            _pinDrag != null || _resizing || _startMenu?.IsOpen == true) return;
        HideTaskbarTooltip();
        _window.SetConcealed(true);
    }

    internal void ShowRevealStrip(bool collapsed)
    {
        RootGrid.IsVisible = !collapsed;
        RevealStrip.IsVisible = collapsed;
        if (!collapsed) QueueLayout();
    }
}
