using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Bevel.Taskbar;

/// <summary>Row styles shared by the two-column Start menu and its All Programs flyout.</summary>
public partial class StartMenuRowStyles : Styles
{
    public StartMenuRowStyles() => AvaloniaXamlLoader.Load(this);
}
