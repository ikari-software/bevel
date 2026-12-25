using Bevel.Core.Vfs;

namespace Bevel.FileManager.FileOperations;

/// <summary>
/// Stateless helpers shared by the file-op collaborators (scanner, conflict coordinator, undo
/// executor) and the <see cref="FileOperationService"/> facade. Extracted during the god-class
/// decomposition (bevel-p3g) so the same resolve/status/progress logic isn't duplicated per class.
/// </summary>
internal static class FileOpHelpers
{
    /// <summary>
    /// Resolves a path, returning null ONLY when it genuinely does not exist. Any other failure
    /// (permission, IO, a locked file) propagates: treating those as "absent" would skip the
    /// conflict prompt / overwrite check and silently clobber the destination (review AD-safety).
    /// </summary>
    public static async Task<IVfsNode?> TryResolveAsync(VfsRoot vfs, VfsPath path, CancellationToken ct)
    {
        try
        {
            return await vfs.GetProvider(path).ResolveAsync(path, ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>True when <paramref name="path"/> is a symlink or junction to a folder.</summary>
    public static bool IsFolderLink(VfsRoot vfs, VfsPath path)
        => vfs.GetProvider(path).ResolveEffectivePath(path) is { } native && FolderLink.TargetOf(native) is not null;

    /// <summary>What to tell the user when items were left undone, or null when there is nothing to say.
    /// A cancel the user asked for carries no per-item message, so it stays quiet.</summary>
    public static string? BuildErrorMessage(IReadOnlyList<FileItemResult> results)
    {
        const int shown = 5;
        var problems = results.Where(r => r.ErrorMessage is not null).ToList();
        if (problems.Count == 0) return null;

        var lines = problems.Take(shown).Select(r => $"{r.Source.FileName}: {r.ErrorMessage}").ToList();
        if (problems.Count > shown) lines.Add($"…and {problems.Count - shown} more.");
        var undone = results.Count(r => r.Status is FileItemResultStatus.Failed or FileItemResultStatus.Cancelled);
        return $"{undone} item{(undone == 1 ? " was" : "s were")} not completed.\n\n{string.Join("\n", lines)}";
    }

    /// <summary>Rolls per-item results up into one operation status.</summary>
    public static FileOpStatus BuildFinalStatus(IReadOnlyList<FileItemResult> results)
    {
        if (results.All(r => r.Status == FileItemResultStatus.Success))
            return FileOpStatus.Completed;
        if (results.All(r => r.Status is FileItemResultStatus.Cancelled or FileItemResultStatus.Skipped))
            return FileOpStatus.Cancelled;
        if (results.Any(r => r.Status is FileItemResultStatus.Failed or FileItemResultStatus.Cancelled))
            return FileOpStatus.PartiallyCompleted;
        return FileOpStatus.Completed;
    }

    /// <summary>Single construction point for a progress event, so the facade and the undo
    /// executor emit identically-shaped records.</summary>
    public static FileOpProgress MakeProgress(
        string opId, FileOpStatus status, int current, int total,
        long bytesTransferred, long totalBytes, string currentFile,
        string? volumeKey = null, string? message = null)
        => new()
        {
            OperationId = opId,
            Status = status,
            CurrentFileIndex = current,
            TotalFiles = total,
            BytesTransferred = bytesTransferred,
            TotalBytes = totalBytes,
            CurrentFileName = currentFile,
            VolumeKey = volumeKey,
            Message = message,
        };
}
