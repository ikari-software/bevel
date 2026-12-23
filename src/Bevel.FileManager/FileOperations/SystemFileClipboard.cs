using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Bevel.Core.Vfs;

namespace Bevel.FileManager.FileOperations;

/// <summary>
/// Cut and copied files on the system clipboard (FM-151), so they paste in any Filer tab or window and in
/// other programs. Each clip is written twice: in the system's file format for everyone else, and in
/// Bevel's own, which also covers items other programs can't open by path, such as deleted ones.
/// Call it on the UI thread.
/// </summary>
internal sealed class SystemFileClipboard(IClipboard clipboard, IStorageProvider storage) : IFileClipboard
{
    /// <summary>"cut" or "copy", then one escaped path a line.</summary>
    internal static readonly DataFormat<string> Own = DataFormat.CreateStringApplicationFormat("bevel-files");
    /// <summary>What tells Explorer and Filer whether to move or copy.</summary>
    internal static readonly DataFormat<byte[]> DropEffect = DataFormat.CreateBytesPlatformFormat("Preferred DropEffect");
    /// <summary>The same for GNOME Files and its relatives: "cut" or "copy", then one URI a line.</summary>
    internal static readonly DataFormat<string> Gnome = DataFormat.CreateStringPlatformFormat("x-special/gnome-copied-files");
    private const byte Copy = 1, Move = 2, Link = 4;

    public bool HasFiles { get; private set; }

    /// <summary>Looks at what is on the clipboard now. The window calls this when it comes to the front,
    /// because only another program can have changed it meanwhile.</summary>
    public async Task RefreshAsync()
    {
        try
        {
            var formats = await clipboard.GetDataFormatsAsync();
            HasFiles = formats.Contains(Own) || formats.Contains(DataFormat.File);
        }
        catch (Exception) { /* another program holds the clipboard; keep the last answer */ }
    }

    public async Task SetAsync(FileClip clip)
    {
        var data = new DataTransfer();
        var verb = clip.IsCut ? "cut" : "copy";
        data.Add(DataTransferItem.Create(Own, string.Join('\n', clip.Paths.Select(p => Uri.EscapeDataString(p.ToString())).Prepend(verb))));
        // Only whole clips: another program must not quietly get some of the files.
        if (clip.Paths.All(p => p.Scheme == "file"))
        {
            var files = new List<IStorageItem>();
            foreach (var path in clip.Paths)
            {
                var uri = FileUri.FromPath(path.Value);
                IStorageItem? item = await storage.TryGetFolderFromPathAsync(uri);
                item ??= await storage.TryGetFileFromPathAsync(uri);
                if (item is not null) files.Add(item);
            }
            if (files.Count == clip.Paths.Count)
            {
                foreach (var file in files) data.Add(DataTransferItem.CreateFile(file));
                if (OperatingSystem.IsWindows())
                    data.Add(DataTransferItem.Create(DropEffect, [clip.IsCut ? Move : (byte)(Copy | Link), 0, 0, 0]));
                if (OperatingSystem.IsLinux())
                    data.Add(DataTransferItem.Create(Gnome, string.Join('\n', clip.Paths.Select(p => FileUri.FromPath(p.Value).AbsoluteUri).Prepend(verb))));
            }
        }
        await clipboard.SetDataAsync(data);
        HasFiles = true;
        // Each Filer window is a process of its own, and the clip has to outlive it.
        if (OperatingSystem.IsWindows()) await clipboard.FlushAsync();
    }

    public async Task<FileClip?> GetAsync()
    {
        using var data = await clipboard.TryGetDataAsync();
        var clip = data is null ? null : await ReadAsync(data);
        HasFiles = clip is not null;
        return clip;
    }

    private static async Task<FileClip?> ReadAsync(IAsyncDataTransfer data)
    {
        if (await data.TryGetValueAsync(Own) is { } own)
        {
            var lines = own.TrimEnd('\0').Split('\n');
            var paths = new List<VfsPath>();
            foreach (var line in lines.Skip(1))
                if (VfsPath.TryParse(Uri.UnescapeDataString(line), out var path)) paths.Add(path);
            if (paths.Count > 0) return new(paths, lines[0] == "cut");
        }
        var files = (await data.TryGetFilesAsync() ?? [])
            .Select(f => f.TryGetLocalPath()).OfType<string>().Select(p => new VfsPath("file", p)).ToList();
        if (files.Count == 0) return null;
        var cut = OperatingSystem.IsWindows()
            ? await data.TryGetValueAsync(DropEffect) is [var effect, ..] && (effect & (Move | Copy)) == Move
            : OperatingSystem.IsLinux() && (await data.TryGetValueAsync(Gnome))?.StartsWith("cut", StringComparison.Ordinal) == true;
        return new(files, cut);
    }

    public async Task ClearAsync()
    {
        await clipboard.ClearAsync();
        HasFiles = false;
    }
}
