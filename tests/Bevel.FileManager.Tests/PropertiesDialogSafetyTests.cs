using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>Properties of a drive, failed changes, hidden contents, and the Enter and Esc keys.</summary>
public sealed class PropertiesDialogSafetyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bevel-props-{Guid.NewGuid():N}");
    private readonly VfsRoot _root = new();

    public PropertiesDialogSafetyTests()
    {
        Directory.CreateDirectory(_dir);
        _root.Register(new LocalFsProvider());
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private IVfsNode Node(string name)
        => _root.GetProvider(new VfsPath("file", _dir)).ResolveAsync(new VfsPath("file", Path.Combine(_dir, name)), default).AsTask().GetAwaiter().GetResult();

    private static VirtualNode Drive(long total, long free, string mount = "/") => new()
    {
        Path = VfsPath.Combine(VfsPath.Root("computer"), "x"), DisplayName = "Disk (X:)", Kind = VfsNodeKind.Volume,
        TypeDescription = "Local Disk", Volume = new VolumeInfo(mount, total, free, "NTFS"),
    };

    [AvaloniaFact]
    public void A_drive_shows_its_space_and_cannot_be_edited()
    {
        var dialog = new PropertiesDialog(_root, Drive(4096, 1024));
        Assert.Equal("NTFS", dialog.LocationValue.Text);
        Assert.StartsWith(FileSize.Format(3072), dialog.SizeValue.Text);
        Assert.StartsWith(FileSize.Format(1024), dialog.SizeOnDiskValue.Text);
        Assert.StartsWith(FileSize.Format(4096), dialog.ContainsValue.Text);
        Assert.True(dialog.NameField.IsReadOnly);
        Assert.False(dialog.HiddenCheck.IsEnabled);
        Assert.Null(dialog.ContainsScanTask);   // the whole disk isn't walked
    }

    [AvaloniaFact]
    public void A_drive_that_was_not_asked_yet_is_asked_now()
    {
        var dialog = new PropertiesDialog(_root, Drive(0, 0, Path.GetPathRoot(_dir)!));
        Assert.Equal("-", dialog.ContainsValue.Text);
        DispatcherPump.PumpUntil(dialog.ContainsScanTask!);
        Assert.NotEqual("-", dialog.ContainsValue.Text);
    }

    [AvaloniaTheory]
    [InlineData("b.txt")]
    [InlineData("sub/a.txt")]
    [InlineData("  ")]
    public void A_name_that_cannot_be_used_is_explained_and_changes_nothing(string name)
    {
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "A");
        File.WriteAllText(Path.Combine(_dir, "b.txt"), "B");
        var dialog = new PropertiesDialog(_root, Node("a.txt"));
        dialog.NameField.Text = name;
        DispatcherPump.PumpUntil(dialog.ApplyAsync());

        Assert.False(string.IsNullOrEmpty(dialog.CommitError));
        Assert.False(dialog.CommittedChange);
        Assert.Equal("A", File.ReadAllText(Path.Combine(_dir, "a.txt")));
        Assert.Equal("B", File.ReadAllText(Path.Combine(_dir, "b.txt")));

        dialog.NameField.Text = " c.txt ";   // and the user can try again
        DispatcherPump.PumpUntil(dialog.ApplyAsync());
        Assert.Null(dialog.CommitError);
        Assert.Equal("A", File.ReadAllText(Path.Combine(_dir, "c.txt")));
    }

    [AvaloniaFact]
    public void Hidden_files_count()
    {
        var hidden = Path.Combine(_dir, ".hidden");
        File.WriteAllText(hidden, "12345");
        if (OperatingSystem.IsWindows()) File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);
        var dialog = new PropertiesDialog(_root, Node(""));
        DispatcherPump.PumpUntil(dialog.ContainsScanTask!);
        Assert.Equal("1 Files, 0 Folders", dialog.ContainsValue.Text);
        Assert.StartsWith("5 bytes", dialog.SizeValue.Text);
    }

    [AvaloniaTheory]
    [InlineData(PhysicalKey.Enter, true)]
    [InlineData(PhysicalKey.Escape, false)]
    public void Enter_and_Esc_answer_the_folder_picker(PhysicalKey key, bool picked)
    {
        var owner = new Window();
        owner.Show();
        var dialog = new FolderPickerDialog(_root, new VfsPath("file", _dir));
        var answer = dialog.PickAsync(owner);
        Dispatcher.UIThread.RunJobs();
        var node = (TreeViewItem)dialog.Tree.Items.Single()!;
        dialog.Tree.SelectedItem = node;
        node.Focus();
        Dispatcher.UIThread.RunJobs();
        dialog.KeyPressQwerty(key, RawInputModifiers.None);
        DispatcherPump.PumpUntil(answer);
        Assert.Equal(picked, answer.Result is not null);
        owner.Close();
    }

    [AvaloniaFact]
    public void Esc_closes_properties()
    {
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "A");
        var dialog = new PropertiesDialog(_root, Node("a.txt"));
        dialog.Show();
        Dispatcher.UIThread.RunJobs();
        dialog.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(dialog.IsVisible);
    }
}
