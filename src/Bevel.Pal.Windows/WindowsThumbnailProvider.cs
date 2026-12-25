using Bevel.Pal.Abstractions;

namespace Bevel.Pal.Windows;

/// <summary>
/// Content previews from the shell's own thumbnail handlers, the ones File Explorer uses, on their own
/// STA thread. A file no installed handler can read (a PDF, on a PC without a PDF app that adds one)
/// returns null and keeps its type icon. No cache here: <c>PreviewLoader</c> and Windows both have one.
/// </summary>
public sealed class WindowsThumbnailProvider : IThumbnailProvider
{
    private static readonly HashSet<string> Previewable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".gif", ".bmp", ".dib", ".tif", ".tiff", ".ico", ".webp",
        ".heic", ".heif", ".avif", ".jxr", ".dng", ".cr2", ".cr3", ".nef", ".arw", ".orf", ".rw2", ".pdf",
        ".mp4", ".m4v", ".mov", ".avi", ".mkv", ".webm", ".wmv", ".mpg", ".mpeg",
    };

    public bool CanPreview(string path)
        => !string.IsNullOrEmpty(path) && Previewable.Contains(Path.GetExtension(path));

    public async ValueTask<PalImage?> GetThumbnailAsync(string path, int maxPixelSize, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows() || !CanPreview(path)) return null;
        try
        {
            return await WindowsShellStaThread.Thumbnails.Run(
                () => WindowsAppsFolder.TryLoadThumbnail(WindowsFileOpener.Native(path), maxPixelSize, out var image)
                    ? image : null, ct).ConfigureAwait(false);
        }
        catch (TimeoutException) { return null; }   // a handler hung on this file
    }
}
