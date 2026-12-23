using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace Bevel.Taskbar;

/// <summary>
/// A task-strip button whose pressed (sunken) state is a pure projection of the shell's exclusive
/// focus — <c>IsChecked</c> is bound OneWay to <see cref="TaskItemViewModel.IsFocused"/> /
/// <see cref="TaskGroupViewModel.IsFocused"/> and nothing else may write it (bevel-zk4a).
/// </summary>
/// <remarks>
/// A stock <see cref="ToggleButton"/> flips <c>IsChecked</c> itself on every click. The old code-behind
/// "snapped it back" to <c>IsFocused</c> afterwards, but that snap was a LOCAL value write, which in
/// Avalonia disposes the local-priority binding it overrides — so the first click on any button severed
/// it from focus for good, and the bar stopped showing which window was active. Refusing to self-toggle
/// removes the divergence at the source: a click activates/minimizes through the command, and the pressed
/// state then follows the focus events the shell reports. The style key stays <c>ToggleButton</c> so the
/// live-themable <c>Bevel.Theme.ToggleButton</c> contract (App.axaml) still templates it per skin.
/// </remarks>
public sealed class TaskButton : ToggleButton
{
    // Width and label density belong to this button. Multiple displays can present the same
    // window, icon or shortcut while using different capacities and independent transitions.
    public static readonly StyledProperty<bool> RunningPinProperty =
        AvaloniaProperty.Register<TaskButton, bool>(nameof(RunningPin));
    public bool RunningPin { get => GetValue(RunningPinProperty); internal set => SetValue(RunningPinProperty, value); }

    public static readonly StyledProperty<string?> SlotNumberProperty =
        AvaloniaProperty.Register<TaskButton, string?>(nameof(SlotNumber));
    public string? SlotNumber { get => GetValue(SlotNumberProperty); internal set => SetValue(SlotNumberProperty, value); }

    public static readonly StyledProperty<bool> ClosingProperty =
        AvaloniaProperty.Register<TaskButton, bool>(nameof(Closing));
    public static readonly StyledProperty<bool> ShowLabelProperty =
        AvaloniaProperty.Register<TaskButton, bool>(nameof(ShowLabel), true);
    public static readonly StyledProperty<Thickness> IconMarginProperty =
        AvaloniaProperty.Register<TaskButton, Thickness>(nameof(IconMargin), new Thickness(0, 0, 4, 0));
    public static readonly StyledProperty<HorizontalAlignment> ContentAlignmentProperty =
        AvaloniaProperty.Register<TaskButton, HorizontalAlignment>(nameof(ContentAlignment), HorizontalAlignment.Left);
    public bool Closing { get => GetValue(ClosingProperty); set => SetValue(ClosingProperty, value); }
    public bool ShowLabel => GetValue(ShowLabelProperty);
    public Thickness IconMargin => GetValue(IconMarginProperty);
    public HorizontalAlignment ContentAlignment => GetValue(ContentAlignmentProperty);

    private double _extent;
    internal void Present(double width, bool label, bool immediate = false)
    {
        // A pre-sized item (restored presentation) should paint at its final size on frame one.
        immediate |= _extent == 0 && DataContext is ITaskbarItem { Width: > 0 };
        _extent = width;
        SetValue(ShowLabelProperty, label);
        SetValue(IconMarginProperty, label ? new Thickness(0, 0, 4, 0) : default);
        SetValue(ContentAlignmentProperty, label ? HorizontalAlignment.Left : HorizontalAlignment.Center);
        ApplyExtent(immediate);
    }

    private void ApplyExtent(bool immediate = false)
    {
        var transitions = immediate || TaskAttentionPolicy.Shared.ReduceMotion ? Transitions : null;
        if (transitions != null) Transitions = null;
        Width = Closing ? 0 : _extent;
        Opacity = Closing || _extent <= 0 ? 0 : 1;
        if (transitions != null) Transitions = transitions;
    }

    protected override Type StyleKeyOverride => typeof(ToggleButton);

    /// <summary>Never self-toggle: pressed means focused, and only the shell decides focus.</summary>
    protected override void Toggle() { }

    /// <summary>Debug probe (bevel-zk4a live hunt): every IsChecked flip of every strip button, so
    /// a live "model focused but button unchecked" splits cleanly into feed vs binding vs render.</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ClosingProperty) ApplyExtent();
        if (change.Property == ToggleButton.IsCheckedProperty)
        {
            var face = this.GetVisualDescendants().OfType<Avalonia.Controls.Border>()
                .FirstOrDefault(b => b.Name == "Face");
            var faceBg = face?.Background?.ToString() ?? "(no template part)";
            TaskbarLog.Debug($"BUTTON '{Avalonia.Automation.AutomationProperties.GetName(this)}' IsChecked -> {change.NewValue} " +
                $"pseudo:checked={Classes.Contains(":checked")} Face.Bg={faceBg} Border={face?.BorderBrush}");
        }
    }
}
