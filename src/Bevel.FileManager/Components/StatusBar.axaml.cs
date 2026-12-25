using Avalonia.Controls;

namespace Bevel.FileManager.Components;

public partial class StatusBar : UserControl
{
    public StatusBar() => InitializeComponent();

    public void UpdateObjectCount(int count)
    {
        ObjectCountText.Text = count == 1
            ? "1 object"
            : $"{count} object(s)";
    }

    /// <summary>Show the current selection (Win2000 shows "N object(s) selected" + size).</summary>
    public void UpdateSelection(int count, long bytes)
    {
        ObjectCountText.Text = count == 1 ? "1 object selected" : $"{count} object(s) selected";
        TotalSizeText.Text = FormatSize(bytes);
    }

    public void UpdateTotalSize(long bytes)
    {
        TotalSizeText.Text = FormatSize(bytes);
    }

    public void UpdateNamespaceZone(string zone)
    {
        NamespaceZoneText.Text = zone;
    }

    /// <summary>Show a message (e.g. an enumeration error) in the primary panel, replacing the object
    /// count until the next successful listing/selection update overwrites it.</summary>
    public void ShowMessage(string message)
    {
        ObjectCountText.Text = message;
        TotalSizeText.Text = string.Empty;
    }

    private static string FormatSize(long bytes) => bytes == 0 ? string.Empty : FileSize.Format(bytes);
}
