using Bevel.Core.Vfs;

namespace Bevel.FileManager.Navigation;

/// <summary>
/// A single item in the navigation history, paired with a human-readable label and its absolute
/// index in <see cref="NavigationStack.Entries"/>. Pass <see cref="Index"/> to
/// <see cref="FileManagerController.JumpToHistory(int)"/> to navigate there.
/// </summary>
public sealed record HistoryEntry(int Index, VfsPath Path, string Label)
{
    /// <summary>The short name of <paramref name="path"/>: what the user calls a top-level place, else the folder name.</summary>
    public static string LabelFor(VfsPath path) => !path.IsRoot ? path.FileName : path.Scheme switch
    {
        "computer" => "My Computer",
        "trash" => TrashProvider.DisplayName,
        "net" => "Network",
        "file" => "/",
        _ => path.Scheme,
    };
}
