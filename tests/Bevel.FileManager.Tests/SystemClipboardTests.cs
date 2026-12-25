using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Bevel.Core.Vfs;
using Bevel.FileManager.FileOperations;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>Cut and Copy through the clipboard. The headless one, so the developer's stays untouched.</summary>
public sealed class SystemClipboardTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bevel-clip-").FullName;
    private readonly Window _window = new();

    public SystemClipboardTests()
    {
        File.WriteAllText(Path.Combine(_dir, "a b.txt"), "");
        Directory.CreateDirectory(Path.Combine(_dir, "folder"));
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private SystemFileClipboard NewFiler() => new(_window.Clipboard!, _window.StorageProvider);
    private VfsPath P(string name) => new("file", Path.Combine(_dir, name));

    [AvaloniaTheory, InlineData(true), InlineData(false)]
    public async Task Another_filer_finds_the_files_and_whether_they_were_cut(bool cut)
    {
        await NewFiler().SetAsync(new([P("a b.txt"), P("folder")], cut));

        var other = NewFiler();
        Assert.False(other.HasFiles);
        await other.RefreshAsync();
        Assert.True(other.HasFiles);
        var clip = await other.GetAsync();
        Assert.Equal([P("a b.txt"), P("folder")], clip!.Paths);
        Assert.Equal(cut, clip.IsCut);

        await other.ClearAsync();
        Assert.Null(await NewFiler().GetAsync());
    }

    [AvaloniaFact]
    public async Task Deleted_items_travel_between_filers_but_not_to_other_programs()
    {
        var item = new VfsPath("trash", "C$RAB12CD.txt/100% real.txt");
        await NewFiler().SetAsync(new([item], true));
        Assert.Equal([item], (await NewFiler().GetAsync())!.Paths);
        Assert.DoesNotContain(DataFormat.File, await _window.Clipboard!.GetDataFormatsAsync());
    }

    [AvaloniaFact]
    public async Task Text_is_nothing_to_paste()
    {
        await _window.Clipboard!.SetTextAsync("hello");
        var filer = NewFiler();
        await filer.RefreshAsync();
        Assert.False(filer.HasFiles);
        Assert.Null(await filer.GetAsync());
    }

    [AvaloniaTheory, InlineData(2, true), InlineData(5, false)]
    public async Task Files_from_another_program_can_be_pasted(byte effect, bool cut)
    {
        if (!OperatingSystem.IsWindows()) return;   // the marker is Explorer's
        var file = await _window.StorageProvider.TryGetFileFromPathAsync(FileUri.FromPath(P("a b.txt").Value));
        if (file is null) return;                   // the headless platform may offer no files
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateFile(file));
        data.Add(DataTransferItem.Create(SystemFileClipboard.DropEffect, new byte[] { effect, 0, 0, 0 }));
        await _window.Clipboard!.SetDataAsync(data);
        var clip = await NewFiler().GetAsync();
        Assert.Equal([P("a b.txt")], clip!.Paths);
        Assert.Equal(cut, clip.IsCut);
    }
}
