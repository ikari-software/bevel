using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;

namespace Bevel.Taskbar;

public partial class TaskbarView
{
    private void InitComponentRegion(BevelSettings settings)
    {
        var host = _componentHost = new ComponentBarHost(new ComponentRegistry(new HashSet<string>()),
            new ComponentHealth(), () => Metrics);
        // Keep the compiled XAML templates, automation names, bindings and context menus. Reparent
        // each singleton once. A settings change only reconciles the ordered live slot list.
        TrayContents.Children.Remove(Clock);
        TrayContents.Children.Remove(ShowDesktopButton);
        host.RegisterLocal(TaskbarComponentTypes.Clock, _ => Clock);
        host.RegisterLocal(TaskbarComponentTypes.ShowDesktop, _ => ShowDesktopButton);
        host.RegisterLocal(TaskbarComponentTypes.Stack, BuildStackButton);
        host.RegisterLocal(TaskbarComponentTypes.Spacer, _ => new Border { Width = 12, Height = 12 });
        RegisterTools(host);
        ComponentRegionHost.Content = host.Tools;
        NotificationRegion.Content = host.Notifications;
        ToolScroller.ScrollChanged += (_, _) => UpdateToolOverflow();
        MoreTools.Click += (_, _) => PageTools();
        SizeChanged += (_, _) => SetToolLimit();
        ApplyComponentRegion(settings);
    }

    partial void RegisterTools(ComponentBarHost host);

    private Control? BuildStackButton(ComponentInstance spec)
    {
        var path = spec.Settings.GetValueOrDefault("folder");
        var stack = _vm?.Stacks.Stacks.FirstOrDefault(x => x.FolderPath == path);
        if (stack == null) return null;
        var template = (IDataTemplate)Resources["StackButtonTemplate"]!;
        if (template.Build(stack) is not Button button) return null;
        button.DataContext = stack;
        var browse = new MenuItem { Header = "_Browse folders and files" };
        browse.Click += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => BrowseFolder(button, stack.FolderPath));
        button.ContextFlyout = new MenuFlyout { ItemsSource = new[] { browse } };
        WireFlyoutScope(button.ContextFlyout);
        if (button.Flyout is Flyout flyout)
        {
            flyout.Opening += (_, _) => flyout.Placement = PopupDirection;
            WireFlyoutScope(flyout);
        }
        return button;
    }

    internal void ApplyComponentRegion(BevelSettings settings)
    {
        if (_componentHost is not { } host) return;
        var slots = TaskbarLayout.Visible(settings);
        host.ApplyLocal(slots, TaskbarPlacement.Vertical(settings.TaskbarEdge));
        NotificationRegion.IsVisible = host.Notifications.Children.Count != 0;
        ToolScroller.IsVisible = host.Tools.Children.Count != 0;
        SetToolLimit();
    }

    private void SetToolLimit()
    {
        ToolScroller.MaxWidth = IsVertical ? Math.Max(72, (_window?.ThicknessDip ?? 88) - 6)
            : Math.Clamp(Bounds.Width * .32, 54, 600);
        ToolScroller.MaxHeight = IsVertical ? Math.Clamp(Bounds.Height * .28, 26, 350) : double.PositiveInfinity;
        ToolScroller.HorizontalScrollBarVisibility = IsVertical ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden;
        ToolScroller.VerticalScrollBarVisibility = IsVertical ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Disabled;
        UpdateToolOverflow();
    }

    private void UpdateToolOverflow()
    {
        MoreTools.IsVisible = ToolScroller.IsVisible && (IsVertical
            ? ToolScroller.Extent.Height > ToolScroller.Viewport.Height + 1
            : ToolScroller.Extent.Width > ToolScroller.Viewport.Width + 1);
    }

    private void PageTools()
    {
        static double Next(double current, double page, double full) =>
            current + page >= full - 1 ? 0 : Math.Min(full - page, current + Math.Max(1, page - 18));
        var s = ToolScroller;
        s.Offset = IsVertical ? new Vector(0, Next(s.Offset.Y, s.Viewport.Height, s.Extent.Height))
            : new Vector(Next(s.Offset.X, s.Viewport.Width, s.Extent.Width), 0);
    }
}
