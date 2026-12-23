using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Bevel.FileManager.FileOperations;
using Bevel.UI;

namespace Bevel.FileManager.Components;

/// <summary>"Confirm File Replace": shows both files and asks which should stay. Closing it any other way
/// means Cancel. No is the default button, because a replaced file can't be brought back.</summary>
public sealed class ReplaceDialog : BevelWindow
{
    public ConflictResolution Choice { get; private set; } = ConflictResolution.Cancel;

    public ReplaceDialog(FileConflict conflict)
    {
        Title = "Confirm File Replace";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var body = new StackPanel { Spacing = 8, Margin = new Thickness(16, 16, 16, 8) };
        body.Children.Add(Line($"This folder already contains a file named '{conflict.Destination.FileName}'."));
        body.Children.Add(Line("Would you like to replace the existing file"));
        body.Children.Add(Details(conflict.DestSize, conflict.DestModified));
        body.Children.Add(Line("with this one?"));
        body.Children.Add(Details(conflict.SourceSize, conflict.SourceModified));

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(16, 4, 16, 12),
        };
        buttons.Children.Add(Choose("_Yes", ConflictResolution.Yes));
        buttons.Children.Add(Choose("Yes to _All", ConflictResolution.YesToAll));
        var no = Choose("_No", ConflictResolution.No);
        no.IsDefault = true;
        buttons.Children.Add(no);
        buttons.Children.Add(Choose("No _to All", ConflictResolution.NoToAll));
        var cancel = Choose("Cancel", ConflictResolution.Cancel);
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Bottom);

        Content = new DockPanel { Children = { buttons, body } };
        Opened += (_, _) => no.Focus();
    }

    private static TextBlock Line(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static TextBlock Details(long? size, DateTimeOffset? modified)
    {
        var parts = new List<string>();
        if (size is { } s) parts.Add($"{s:N0} bytes");
        if (modified is { } m) parts.Add($"modified {m.ToLocalTime():f}");
        var line = Line(parts.Count > 0 ? string.Join(", ", parts) : "size and date unknown");
        line.Margin = new Thickness(24, 0, 0, 0);
        return line;
    }

    private Button Choose(string label, ConflictResolution choice)
    {
        var button = new Button { Content = label, MinWidth = 72 };
        button.Click += (_, _) => { Choice = choice; Close(); };
        return button;
    }
}
