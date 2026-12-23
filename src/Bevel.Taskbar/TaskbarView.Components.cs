using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.Layout;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;

namespace Bevel.Taskbar;

public partial class TaskbarView
{
    private void InitComponentRegion(BevelSettings settings)
    {
        InitComponentHost();
        var host = _layoutHost = new TaskbarLayoutHost(new ComponentHealth());
        // Keep the compiled XAML templates, automation names, bindings and context menus. Reparent
        // each singleton once. A settings change only reconciles the ordered live slot list.
        TrayContents.Children.Remove(Clock);
        TrayContents.Children.Remove(ShowDesktopButton);
        host.RegisterLocal(TaskbarComponentTypes.Clock, _ => Clock);
        host.RegisterLocal(TaskbarComponentTypes.ShowDesktop, _ => ShowDesktopButton);
        host.RegisterLocal(TaskbarComponentTypes.Stack, MountStack);
        host.RegisterLocal(TaskbarComponentTypes.Spacer, _ => new Border { Width = 12, Height = 12 });
        RegisterTools(host);
        ComponentRegionHost.Content = host.Tools;
        NotificationRegion.Content = host.Notifications;
        ToolScroller.ScrollChanged += (_, _) => UpdateToolOverflow();
        MoreTools.Click += (_, _) => PageTools();
        SizeChanged += (_, _) => SetToolLimit();
        ApplyComponentRegion(settings);
    }

    /// <summary>The contract side of the region. Stacks take the same path a third-party component
    /// would (spec §2.1); only their place in the bar comes from the layout host.</summary>
    private void InitComponentHost()
    {
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        registry.Register(StackComponentManifest.Create(), spec => new StackComponent(
            spec, _appEnv, _iconProvider, _thumbnailProvider,
            _openFolder is { } open ? path => open(new Bevel.Core.Vfs.VfsPath("file", path)) : null));
        var host = _componentHost = new ComponentBarHost(registry, new ComponentHealth(), () => Metrics);
        // Without a reader nothing a component publishes is ever painted. It reads the host's own
        // region cache because the bar is what names each region.
        host.FrameReader = new SurfaceFrameReader(host.Regions.Find);
        host.Arrange = ArrangeComponents;
        ApplyScale(_window?.RenderScaling ?? 1);
    }

    /// <summary>Pushes the composite scale and repaints every live component at it. Used at first
    /// paint and by the window's ScalingChanged, so both take one path.</summary>
    internal void ApplyScale(double scale)
    {
        if (_componentHost is not { } host) return;
        host.Scale = scale;
        host.OnThemeChanged();
    }

    // Instance id → its place in the toolbar. The layout host orders mounts synchronously; a
    // component connects off the UI thread and fills its mount when it is ready.
    private readonly Dictionary<string, ContentControl> _mounts = new(StringComparer.Ordinal);

    private Control MountStack(ComponentInstance spec)
    {
        if (!_mounts.TryGetValue(spec.InstanceId, out var mount))
            _mounts[spec.InstanceId] = mount = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        // The bar's own menu, from the instance's own setting: the component has no say in it.
        var folder = spec.Settings.GetValueOrDefault(StackComponentManifest.FolderSetting, "");
        var browse = new MenuItem { Header = "_Browse folders and files", IsEnabled = folder.Length != 0 };
        browse.Click += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (mount.GetLogicalDescendants().OfType<Button>().FirstOrDefault() is { } anchor)
                BrowseFolder(anchor, folder);
        });
        mount.ContextFlyout = new MenuFlyout { ItemsSource = new[] { browse } };
        WireFlyoutScope(mount.ContextFlyout);
        return mount;
    }

    private void ArrangeComponents(IReadOnlyList<ComponentSlot> slots)
    {
        foreach (var (id, mount) in _mounts)
        {
            var content = slots.FirstOrDefault(s => s.InstanceId == id)?.Content;
            if (!ReferenceEquals(mount.Content, content)) mount.Content = content;
            if (content is null) continue;
            // Walk the LOGICAL tree: a fresh slot may not have been laid out yet.
            foreach (var button in content.GetSelfAndLogicalDescendants().OfType<Button>())
            {
                if (button.Flyout is Flyout flyout) flyout.Placement = PopupDirection;
                WireFlyoutScope(button.Flyout);
            }
        }
    }

    partial void RegisterTools(TaskbarLayoutHost host);

    internal void ApplyComponentRegion(BevelSettings settings)
    {
        if (_layoutHost is not { } layout) return;
        var slots = TaskbarLayout.Visible(settings);
        layout.ApplyLocal(slots, TaskbarPlacement.Vertical(settings.TaskbarEdge));
        foreach (var gone in _mounts.Keys.Except(slots.Select(s => s.InstanceId)).ToArray()) _mounts.Remove(gone);
        NotificationRegion.IsVisible = layout.Notifications.Children.Count != 0;
        ToolScroller.IsVisible = layout.Tools.Children.Count != 0;
        SetToolLimit();

        if (_componentHost is not { } host) return;
        var components = slots.Where(s => s.TypeId == TaskbarComponentTypes.Stack).ToArray();
        // Off the UI thread: ConnectAsync may touch IPC. The host marshals its own control changes back.
        _ = Task.Run(async () =>
        {
            try { await host.ApplyAsync(components, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { TaskbarLog.InfoOffThread($"component region apply failed: {ex}"); }
        });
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
