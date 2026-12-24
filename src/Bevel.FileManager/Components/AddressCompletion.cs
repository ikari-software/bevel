using Bevel.Core.Vfs;

namespace Bevel.FileManager.Components;

/// <summary>
/// Folder-path completion for the address bar (bevel-c11a), split from the UI so the matching rules
/// are pure and testable. The field shows a <see cref="VfsPath.Value"/>, so suggestions are absolute
/// native paths under the file scheme; the enumeration is wrapped in <c>Task.Run</c> because a
/// provider may be synchronous and must never block the UI thread for a keystroke.
/// </summary>
public static class AddressCompletion
{
    public const int DefaultLimit = 20;

    /// <summary>Child folders of the typed path's parent whose names start with its final segment,
    /// case-insensitively. Returns the child's full native path (what accepting a suggestion puts in
    /// the box), ordered by name. Empty for a relative path with no parent or when the parent cannot
    /// be read; cancellation yields an empty result rather than throwing.</summary>
    public static async Task<IReadOnlyList<string>> SuggestAsync(VfsRoot vfs, string typed,
        int limit = DefaultLimit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        if (limit <= 0 || string.IsNullOrWhiteSpace(typed)) return Array.Empty<string>();

        var (parentValue, prefix) = Split(typed);
        if (string.IsNullOrEmpty(parentValue)) return Array.Empty<string>();

        var parent = new VfsPath("file", parentValue);
        var matches = new List<string>();
        try
        {
            await Task.Run(async () =>
            {
                await foreach (var node in vfs.EnumerateAsync(parent,
                    new EnumerateOptions { IncludeHidden = true }, ct).ConfigureAwait(false))
                {
                    if (ct.IsCancellationRequested) return;
                    if (node.Kind is not (VfsNodeKind.Folder or VfsNodeKind.Volume or VfsNodeKind.VirtualRoot))
                        continue;
                    if (!node.DisplayName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    matches.Add(Navigation.FilerPaths.Native(node.Path.Value));
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Array.Empty<string>();
        }
        catch
        {
            // Autocomplete is best-effort: a vanished/denied parent just means no suggestions.
            return Array.Empty<string>();
        }

        matches.Sort((a, b) => string.Compare(
            Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase));
        return matches.Count <= limit ? matches : matches.GetRange(0, limit);
    }

    /// <summary>Split a typed path into the directory to enumerate and the final-segment prefix.
    /// Accepts both '/' and the platform separator; a relative value has no parent (empty) because
    /// there is no meaningful root for it here.</summary>
    internal static (string Parent, string Prefix) Split(string typed)
    {
        var p = typed.Replace('\\', '/');
        if (p.Length == 0) return ("", "");

        if (p[^1] == '/')
        {
            var root = p.TrimEnd('/');
            if (root.Length == 0) return ("/", "");          // "/"
            if (root.Length == 2 && root[1] == ':') root += "/"; // "C:/"
            return (root, "");
        }

        var slash = p.LastIndexOf('/');
        if (slash < 0) return ("", p);                       // relative: no parent to read
        var parent = slash == 0 ? "/" : p[..slash];
        if (p.StartsWith("//", StringComparison.Ordinal) && parent.LastIndexOf('/') < 2) return ("", p);   // a server's shares cannot be listed
        if (parent.Length == 2 && parent[1] == ':') parent += "/"; // "C:\Users" → "C:/"
        return (parent, p[(slash + 1)..]);
    }
}
