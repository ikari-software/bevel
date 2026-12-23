using Bevel.Core.Vfs;

namespace Bevel.FileManager.FileOperations;

/// <summary>Files that were cut or copied.</summary>
public sealed record FileClip(IReadOnlyList<VfsPath> Paths, bool IsCut);

/// <summary>Where Cut and Copy put files and Paste finds them. The window supplies the system clipboard
/// (<see cref="SystemFileClipboard"/>); without a window, files are only remembered.</summary>
public interface IFileClipboard
{
    /// <summary>Whether Paste has anything to work with, as far as is known without asking the system.</summary>
    bool HasFiles { get; }
    Task SetAsync(FileClip clip);
    Task<FileClip?> GetAsync();
    Task ClearAsync();
}

internal sealed class MemoryFileClipboard : IFileClipboard
{
    private FileClip? _clip;
    public bool HasFiles => _clip is not null;
    public Task SetAsync(FileClip clip) { _clip = clip; return Task.CompletedTask; }
    public Task<FileClip?> GetAsync() => Task.FromResult(_clip);
    public Task ClearAsync() { _clip = null; return Task.CompletedTask; }
}
