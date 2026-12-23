using Bevel.Pal.Abstractions;
using Bevel.Core.Components;

namespace Bevel.Taskbar;

internal enum ToolbarTargetKind { Directory, Document, Web }

/// <summary>Address entries are locations. Never interpret command lines, environment expansions,
/// custom URI schemes or shell shortcuts. Quick Launch applications use installed catalog IDs.
/// A row the user clicks in a folder listing is different: that opens whatever the file is.</summary>
internal sealed record ToolbarTarget(ToolbarTargetKind Kind, string Value)
{
    internal static bool Document(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".pdf" or ".txt" or ".md" or ".rtf" or ".csv" or ".odt" or ".ods" or ".docx" or ".xlsx" or ".pptx" or
        ".png" or ".jpg" or ".jpeg" or ".tiff" or ".webp" or ".gif" or ".wav" or ".mp3" or ".mp4" or ".mov";

    internal static Task<ToolbarTarget?> ResolveAsync(string? input, CancellationToken ct = default)
    {
        string value = input?.Trim() ?? "";
        if (ToolbarEditor.WebAddress(value) is { } web)
            return Task.FromResult<ToolbarTarget?>(new(ToolbarTargetKind.Web, web.AbsoluteUri));
        if (value == "~" || value.StartsWith("~/", StringComparison.Ordinal))
            value = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + value[1..];
        return ToolbarEditor.LocalPath(value) ? ProbeAsync(value, Document, ct) : Task.FromResult<ToolbarTarget?>(null);
    }

    /// <summary>Resolves a path that <see cref="ListAsync"/> listed. Shortcuts, programs and network folders
    /// are fine here, because the user picked the folder and clicked the row.</summary>
    internal static Task<ToolbarTarget?> ResolveListedAsync(string path, CancellationToken ct = default) =>
        ToolbarEditor.FolderPath(path) ? ProbeAsync(path, _ => true, ct) : Task.FromResult<ToolbarTarget?>(null);

    private static async Task<ToolbarTarget?> ProbeAsync(string value, Func<string, bool> allowed, CancellationToken ct)
    {
        try
        {
            return await Task.Run<ToolbarTarget?>(() =>
            {
                string path = Path.GetFullPath(value);
                if (Directory.Exists(path)) return new(ToolbarTargetKind.Directory, path);
                if (!allowed(path) || !File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    return null;
                return new(ToolbarTargetKind.Document, path);
            }, ct).WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or
            UnauthorizedAccessException or TimeoutException or OperationCanceledException) { return null; }
    }

    internal async Task<OpenWithHandler[]> HandlersAsync(IFileOpener files, CancellationToken ct)
    {
        if (Kind != ToolbarTargetKind.Document || ct.IsCancellationRequested) return [];
        try
        {
            // LaunchServices can enumerate synchronously. Keep it off the dispatcher, even when
            // the platform adapter returns an already-completed ValueTask.
            return await Task.Run(async () =>
            {
                var handlers = await files.GetHandlersAsync(Value, ct);
                return handlers.Where(h => !string.IsNullOrWhiteSpace(h.AppName) &&
                        !h.AppName.Any(char.IsControl) && (h.BundleId != null || ToolbarEditor.LocalPath(h.AppPath)))
                    .DistinctBy(h => h.AppPath).OrderByDescending(h => h.IsDefault).Take(24).ToArray();
            }, ct).WaitAsync(TimeSpan.FromSeconds(3), ct);
        }
        catch (Exception ex) { TaskbarLog.Swallowed("Find compatible applications", ex); return []; }
    }

    internal async Task<bool> OpenWithAsync(IFileOpener files, OpenWithHandler choice,
        Action activating, CancellationToken ct)
    {
        // The document or the association can disappear while the app list is open.
        if (Kind != ToolbarTargetKind.Document || await ResolveAsync(Value, ct) != this) return false;
        var current = await HandlersAsync(files, ct);
        var app = current.FirstOrDefault(h => h.AppPath == choice.AppPath && h.BundleId == choice.BundleId);
        if (app == null || ct.IsCancellationRequested) return false;
        try
        {
            activating();
            await Task.Run(() => files.OpenWithAsync(Value, app.AppPath, ct), ct);
            return true;
        }
        catch (Exception ex) { TaskbarLog.Swallowed("Open document with selected application", ex); return false; }
    }

    internal const int RowLimit = 100;
    private const int ScanLimit = 5000;

    /// <summary>The folder's visible items, folders first. <c>More</c> is set when some are left out. Null when
    /// the folder cannot be read.</summary>
    internal static async Task<((string Path, bool Folder)[] Items, bool More)?> ListAsync(string directory, CancellationToken ct)
    {
        if (!ToolbarEditor.FolderPath(directory)) return null;
        try
        {
            return await Task.Run<((string, bool)[], bool)?>(() =>
            {
                var entries = new List<(string Path, bool Folder)>();
                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = false, RecurseSubdirectories = false,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
                };
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options).Take(ScanLimit + 1))
                {
                    ct.ThrowIfCancellationRequested();
                    entries.Add((entry.FullName, entry is DirectoryInfo));
                }
                var rows = entries.OrderByDescending(e => e.Folder).ThenBy(e => e.Path, StringComparer.CurrentCultureIgnoreCase)
                    .Take(RowLimit).ToArray();
                return (rows, entries.Count > rows.Length);
            }, ct).WaitAsync(TimeSpan.FromSeconds(3), ct);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or
            UnauthorizedAccessException or TimeoutException or OperationCanceledException) { return null; }
    }
}
