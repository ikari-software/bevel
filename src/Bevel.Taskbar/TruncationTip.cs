using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Bevel.Taskbar;

/// <summary>
/// Shows a row's full text in a tooltip when the row is hovered OR keyboard-highlighted and some of its
/// text does not fit — ellipsis-trimmed, or running past a clipping ancestor (the Luna rows are horizontal
/// StackPanels, so a long label is cut off rather than trimmed). The motivating case: "Restart to update
/// (v0.4.2)" lost its version number to the Start menu's fixed column width.
///
/// <para>Attach once to a container (<c>tb:TruncationTip.IsEnabled="True"</c>); every row under it is
/// covered, including rows in nested popups (the Programs cascade) because routed events bubble from a
/// PopupRoot to its Popup. A row is the nearest <see cref="MenuItem"/>, <see cref="ListBoxItem"/> or
/// <see cref="Button"/> around the event source. Rows that fit get no tooltip, and a tip the row already
/// owns (e.g. the Luna footer's "Log Off") is never replaced.</para>
///
/// <para>Keyboard highlight matters as much as hover: Windows' in-place infotips appear for the focused
/// item too, and a keyboard user otherwise has no way at all to read the cut-off text.</para>
/// </summary>
public static class TruncationTip
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsEnabled", typeof(TruncationTip));

    /// <summary>Marks a tooltip this behaviour set, so it is only ever cleared/replaced by us.</summary>
    private static readonly AttachedProperty<bool> OwnsTipProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("OwnsTip", typeof(TruncationTip));

    /// <summary>Delay before the tip opens; matches the default hover delay. Zero in tests opens synchronously.</summary>
    internal static TimeSpan OpenDelay { get; set; } = TimeSpan.FromMilliseconds(400);

    public static bool GetIsEnabled(Control c) => c.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(Control c, bool value) => c.SetValue(IsEnabledProperty, value);

    static TruncationTip() => IsEnabledProperty.Changed.AddClassHandler<Control>(OnIsEnabledChanged);

    private sealed class State
    {
        public Control? Hovered;
        public Control? Focused;
        public Control? Shown;
        public DispatcherTimer? Timer;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, State> States = new();

    private static void OnIsEnabledChanged(Control host, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            States.GetOrCreateValue(host);
            host.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
            host.AddHandler(InputElement.PointerExitedEvent, OnPointerExited, RoutingStrategies.Bubble | RoutingStrategies.Direct, handledEventsToo: true);
            host.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            host.AddHandler(InputElement.GotFocusEvent, OnGotFocus, RoutingStrategies.Bubble, handledEventsToo: true);
            host.AddHandler(InputElement.LostFocusEvent, OnLostFocus, RoutingStrategies.Bubble, handledEventsToo: true);
        }
        else
        {
            host.RemoveHandler(InputElement.PointerMovedEvent, OnPointerMoved);
            host.RemoveHandler(InputElement.PointerExitedEvent, OnPointerExited);
            host.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
            host.RemoveHandler(InputElement.GotFocusEvent, OnGotFocus);
            host.RemoveHandler(InputElement.LostFocusEvent, OnLostFocus);
            if (States.TryGetValue(host, out var s)) { Hide(s); States.Remove(host); }
        }
    }

    private static void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not Control host || !States.TryGetValue(host, out var s)) return;
        var row = RowOf(e.Source as Visual);
        if (ReferenceEquals(row, s.Hovered)) return;
        s.Hovered = row;
        Update(s);
    }

    private static void OnPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is not Control host || !States.TryGetValue(host, out var s)) return;
        // Bubbled exits come from every child; only leaving the hovered row itself (or the host) counts.
        if (!ReferenceEquals(e.Source, s.Hovered) && !ReferenceEquals(e.Source, host)) return;
        s.Hovered = null;
        Update(s);
    }

    private static void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control host && States.TryGetValue(host, out var s)) Hide(s);
    }

    private static void OnGotFocus(object? sender, GotFocusEventArgs e)
    {
        if (sender is not Control host || !States.TryGetValue(host, out var s)) return;
        s.Focused = RowOf(e.Source as Visual);
        Update(s);
    }

    private static void OnLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control host || !States.TryGetValue(host, out var s)) return;
        if (!ReferenceEquals(RowOf(e.Source as Visual), s.Focused)) return;
        s.Focused = null;
        Update(s);
    }

    /// <summary>The row to explain: keyboard highlight wins over the pointer (the user is reading what
    /// they arrowed to), else the hovered row.</summary>
    private static void Update(State s)
    {
        var target = s.Focused ?? s.Hovered;
        if (ReferenceEquals(target, s.Shown) && s.Timer is null) return;
        Hide(s);
        if (target is null) return;
        if (OpenDelay <= TimeSpan.Zero) { Show(s, target); return; }
        s.Timer = new DispatcherTimer { Interval = OpenDelay };
        s.Timer.Tick += (_, _) =>
        {
            s.Timer?.Stop();
            s.Timer = null;
            if (ReferenceEquals(s.Focused ?? s.Hovered, target)) Show(s, target);
        };
        s.Timer.Start();
    }

    private static void Show(State s, Control row)
    {
        if (!row.IsEffectivelyVisible || row.GetVisualRoot() is null) return;
        var full = FullTextIfTruncated(row);
        if (full is null) return;
        // Never clobber a tip the row declared itself.
        if (ToolTip.GetTip(row) is not null && !row.GetValue(OwnsTipProperty)) return;

        row.SetValue(OwnsTipProperty, true);
        ToolTip.SetTip(row, full);
        // Under the row, left-aligned: an in-place infotip. Pointer placement would put a keyboard-opened
        // tip wherever the mouse happens to be parked.
        ToolTip.SetPlacement(row, PlacementMode.BottomEdgeAlignedLeft);
        ToolTip.SetIsOpen(row, true);
        s.Shown = row;
    }

    private static void Hide(State s)
    {
        s.Timer?.Stop();
        s.Timer = null;
        if (s.Shown is { } row && row.GetValue(OwnsTipProperty))
        {
            ToolTip.SetIsOpen(row, false);
            row.ClearValue(ToolTip.TipProperty);
            row.ClearValue(ToolTip.PlacementProperty);
            row.ClearValue(OwnsTipProperty);
        }
        s.Shown = null;
    }

    private static Control? RowOf(Visual? v)
    {
        for (; v is not null; v = v.GetVisualParent())
            if (v is MenuItem or ListBoxItem or Button) return (Control)v;
        return null;
    }

    /// <summary>The row's visible text, one line per text block, when at least one of them does not fully
    /// show; null when everything fits.</summary>
    internal static string? FullTextIfTruncated(Control row)
    {
        var lines = new List<string>();
        var truncated = false;
        foreach (var tb in row.GetVisualDescendants().OfType<TextBlock>())
        {
            if (!tb.IsEffectivelyVisible || string.IsNullOrWhiteSpace(tb.Text)) continue;
            var text = tb is AccessText ? StripAccessKey(tb.Text) : tb.Text;
            lines.Add(text);
            truncated |= IsTruncated(tb);
        }
        return truncated && lines.Count > 0 ? string.Join(Environment.NewLine, lines) : null;
    }

    /// <summary>True when <paramref name="tb"/> shows less than its whole text: trimmed with an ellipsis,
    /// or laid out wider than what its clipping ancestors leave visible.</summary>
    internal static bool IsTruncated(TextBlock tb)
    {
        var layout = tb.TextLayout;
        if (layout.TextLines.Any(l => l.HasCollapsed)) return true;

        // The text's own extent, in its coordinates (alignment within the block is ignored — the rows are
        // left-aligned, and an overrun is measured from the right edge).
        var extent = new Rect(0, 0, layout.WidthIncludingTrailingWhitespace, tb.Bounds.Height);
        if (extent.Width > tb.Bounds.Width + 0.5) return true;

        for (var v = tb.GetVisualParent(); v is not null; v = v.GetVisualParent())
        {
            if (!v.ClipToBounds) continue;
            if (v.TransformToVisual(tb) is not { } m) continue;
            var clip = new Rect(v.Bounds.Size).TransformToAABB(m);
            if (extent.Right > clip.Right + 0.5 || extent.X < clip.X - 0.5) return true;
        }
        return false;
    }

    private static string StripAccessKey(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new System.Text.StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '_' && i + 1 < s.Length) { if (s[i + 1] == '_') { sb.Append('_'); i++; } continue; }
            sb.Append(s[i]);
        }
        return sb.ToString();
    }
}
