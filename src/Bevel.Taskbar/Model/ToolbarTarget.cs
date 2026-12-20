using Bevel.Pal.Abstractions;
using Bevel.Core.Components;

namespace Bevel.Taskbar;

internal enum ToolbarTargetKind { Directory, Document, Web }

/// <summary>Address entries are locations. Never interpret command lines, environment expansions,
/// custom URI schemes or shell shortcuts. Quick Launch applications use installed catalog IDs.</summary>
internal sealed record ToolbarTarget(ToolbarTargetKind Kind, string Value)
{
    internal static bool Document(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".pdf" or ".txt" or ".md" or ".rtf" or ".csv" or ".odt" or ".ods" or ".docx" or ".xlsx" or ".pptx" or
        ".png" or ".jpg" or ".jpeg" or ".tiff" or ".webp" or ".gif" or ".wav" or ".mp3" or ".mp4" or ".mov";

    internal static async Task<ToolbarTarget?> ResolveAsync(string? input, CancellationToken ct = default)
    {
        string value = input?.Trim() ?? "";
        if (ToolbarEditor.WebAddress(value) is { } web) return new(ToolbarTargetKind.Web, web.AbsoluteUri);
        if (value == "~" || value.StartsWith("~/", StringComparison.Ordinal))
            value = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + value[1..];
        if (!ToolbarEditor.LocalPath(value)) return null;
        try
        {
            return await Task.Run<ToolbarTarget?>(() =>
            {
                string path = Path.GetFullPath(value);
                if (Directory.Exists(path)) return new(ToolbarTargetKind.Directory, path);
                if (!Document(path) || !File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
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
                        !h.AppName.Any(char.IsControl) && ToolbarEditor.LocalPath(h.AppPath))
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

    internal static async Task<(string Path, bool Folder)[]?> ListAsync(string directory, CancellationToken ct)
    {
        if (!ToolbarEditor.LocalPath(directory)) return null;
        try
        {
            return await Task.Run(() =>
            {
                var entries = new List<(string Path, bool Folder)>();
                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = false, RecurseSubdirectories = false,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
                };
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options).Take(256))
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry is DirectoryInfo || Document(entry.Name)) entries.Add((entry.FullName, entry is DirectoryInfo));
                }
                return entries.OrderByDescending(e => e.Folder).ThenBy(e => e.Path, StringComparer.CurrentCultureIgnoreCase)
                    .Take(40).ToArray();
            }, ct).WaitAsync(TimeSpan.FromSeconds(3), ct);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or
            UnauthorizedAccessException or TimeoutException or OperationCanceledException) { return null; }
    }
}
