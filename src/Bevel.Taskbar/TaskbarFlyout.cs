using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Bevel.Taskbar;

/// <summary>All interactive taskbar flyouts borrow key focus for their actual lifetime.</summary>
internal sealed class TaskbarFlyout
{
    private readonly Flyout _flyout;
    private Control? _anchor;
    private TaskbarView? _bar;
    private bool _keyboard;
    public bool IsOpen => _flyout.IsOpen;
    public event Action? Closed;

    internal static Border Surface(Control content)
    {
        var face = new Border { Child = content, Padding = new Thickness(6) };
        face[!Border.BackgroundProperty] = new DynamicResourceExtension("Bevel.Brush.ButtonFace");
        face[!Avalonia.Controls.Documents.TextElement.ForegroundProperty] =
            new DynamicResourceExtension("Bevel.Brush.WindowText");
        return face;
    }

    public TaskbarFlyout(Control content, Action focus)
    {
        _flyout = new Flyout { Content = Surface(content) };
        content.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape || e.Handled) return;
            Hide();
            e.Handled = true;
        }, RoutingStrategies.Bubble);
        _flyout.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (IsOpen) focus();
        }, DispatcherPriority.Input);
        _flyout.Closed += (_, _) => Release();
    }

    public void Show(Control anchor, bool keyboard = false)
    {
        if (_anchor != null || TopLevel.GetTopLevel(anchor) is null) return;
        _anchor = anchor;
        _keyboard = keyboard;
        _bar = anchor.FindAncestorOfType<TaskbarView>();
        _flyout.Placement = _bar?.PopupDirection ?? PlacementMode.Top;
        _bar?.EnterMenuScope();
        anchor.DetachedFromVisualTree += OnDetached;
        try { _flyout.ShowAt(anchor); }
        finally { if (!IsOpen) Release(); }
    }

    private void OnDetached(object? sender, Avalonia.VisualTreeAttachmentEventArgs e) => Hide();

    public void Hide() => _flyout.Hide();

    private void Release()
    {
        if (_anchor is not { } anchor) return;
        _anchor = null;
        anchor.DetachedFromVisualTree -= OnDetached;
        if (_keyboard && anchor.IsEffectivelyVisible && TopLevel.GetTopLevel(anchor) != null)
            anchor.Focus(NavigationMethod.Tab);
        _bar?.ExitMenuScope();
        _bar = null;
        Closed?.Invoke();
    }
}
