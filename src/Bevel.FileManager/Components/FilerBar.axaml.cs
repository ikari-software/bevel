using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Bevel.FileManager.Components;

/// <summary>Win2000 Explorer Bar panel: title bar + sunken content area.</summary>
public partial class FilerBar : UserControl
{
    /// <summary>What the bar hosts. Deliberately NOT <c>Content</c>: that is the bar's own title strip + frame
    /// (its XAML root), and AddOwner returns the same property rather than a second one, so hosting through it
    /// replaced the title strip, or put the root inside itself.</summary>
    public static readonly StyledProperty<Control?> PaneProperty =
        AvaloniaProperty.Register<FilerBar, Control?>(nameof(Pane));

    public Control? Pane { get => GetValue(PaneProperty); set => SetValue(PaneProperty, value); }

    public FilerBar() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PaneProperty) ContentHost.Content = Pane;
    }

    public string Title { get => TitleLabel.Text; set => TitleLabel.Text = value; }

    public event EventHandler<RoutedEventArgs>? CloseClicked
    {
        add => CloseButton.Click += value;
        remove => CloseButton.Click -= value;
    }
}