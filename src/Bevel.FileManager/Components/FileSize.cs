namespace Bevel.FileManager.Components;

/// <summary>The one way the Filer writes a size, so that the list, the info pane, the status bar and
/// Properties agree.</summary>
internal static class FileSize
{
    public static string Format(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        < 1024L * 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):F2} GB",
        _ => $"{bytes / (1024.0 * 1024 * 1024 * 1024):F2} TB",
    };

    public static string WithBytes(long bytes) => $"{Format(bytes)} ({bytes:N0} bytes)";
}
