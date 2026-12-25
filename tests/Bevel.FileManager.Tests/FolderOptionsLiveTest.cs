using System.Collections;
using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Bevel.FileManager.FileOperations;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>End-to-end Folder Options: a real FileManagerWindow listing a real temp dir must reflect Show
/// Hidden + Hide Extensions when ApplyFolderOptions() runs (the exact call the dialog-close and cross-window
/// fan-out make). Uses an ISOLATED settings dir so it never touches the user's real settings DB.</summary>
public sealed class FolderOptionsLiveTest : IDisposable
{
    private readonly string _dir;
    private readonly string _cfg;

    public FolderOptionsLiveTest()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"bevel-fo-{Guid.NewGuid():N}");
        _cfg = Path.Combine(Path.GetTempPath(), $"bevel-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(_cfg);
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "x");
        File.WriteAllText(Path.Combine(_dir, ".secret"), "x");   // hidden by its name, except on Windows
        if (OperatingSystem.IsWindows()) File.SetAttributes(Path.Combine(_dir, ".secret"), FileAttributes.Hidden);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
        try { Directory.Delete(_cfg, true); } catch { }
    }

    // ── Mechanism-level: the provider's hidden/dotfile filter ─────────────────────────
    private async Task<List<string>> Enumerate(bool includeHidden)
    {
        var provider = new LocalFsProvider();
        var names = new List<string>();
        await foreach (var n in provider.EnumerateAsync(new VfsPath("file", _dir),
                                    new EnumerateOptions { IncludeHidden = includeHidden }, default))
            names.Add(n.DisplayName);
        return names;
    }

    [Fact]
    public async Task Show_hidden_filters_dotfiles_at_the_provider()
    {
        var off = await Enumerate(includeHidden: false);
        Assert.Contains("notes.txt", off);
        Assert.DoesNotContain(".secret", off);

        var on = await Enumerate(includeHidden: true);
        Assert.Contains(".secret", on);
    }

    [Fact]
    public async Task A_leading_dot_hides_a_file_only_outside_Windows()
    {
        File.WriteAllText(Path.Combine(_dir, ".gitignore"), "x");
        Assert.Equal(OperatingSystem.IsWindows(), (await Enumerate(includeHidden: false)).Contains(".gitignore"));
    }

    // ── End-to-end: the window applies the settings live via ApplyFolderOptions() ──────
    private static ItemView ViewOf(FileManagerWindow win) =>
        (ItemView)win.GetType().GetField("ItemView", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(win)!;

    private static IReadOnlyList<ItemViewModel> Vms(FileManagerWindow win)
    {
        var itemView = ViewOf(win);
        var list = (IEnumerable)itemView.GetType().GetField("_viewModels", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(itemView)!;
        return list.Cast<ItemViewModel>().ToList();
    }

    private static void Pump(int ms = 800)
    {
        var end = Environment.TickCount + ms;
        while (Environment.TickCount < end) { Dispatcher.UIThread.RunJobs(); System.Threading.Thread.Sleep(10); }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task Window_applies_show_hidden_and_hide_extensions_live()
    {
        ItemViewModel.HideKnownExtensions = false;
        var settings = new SettingsService(_cfg);   // isolated DB — defaults: hidden off, extensions off
        await settings.LoadAsync();

        var root = new VfsRoot();
        root.Register(new LocalFsProvider());
        var win = new FileManagerWindow();
        win.SetVfsRoot(root);
        win.SetSettingsService(settings);
        win.SetController(new FileManagerController(root, new FileOperationService(root, new DefaultConflictHandler())));
        win.Show();
        ((FileManagerController)win.ActiveController!).NavigateTo(new VfsPath("file", _dir));
        Pump();

        var n0 = Vms(win).Select(v => v.DisplayName).ToList();
        Assert.True(n0.Contains("notes.txt") && !n0.Contains(".secret"), $"initial: [{string.Join(",", n0)}]");

        await settings.UpdateAsync(c => c.ShowHiddenFiles = true);
        win.ApplyFolderOptions();
        Pump();
        var n1 = Vms(win).Select(v => v.DisplayName).ToList();
        Assert.True(n1.Contains(".secret"), $"after ShowHidden: [{string.Join(",", n1)}]");

        await settings.UpdateAsync(c => c.HideKnownExtensions = true);
        win.ApplyFolderOptions();
        Pump();
        var n2 = Vms(win).Select(v => v.DisplayName).ToList();
        Assert.True(n2.Contains("notes") && !n2.Contains("notes.txt"), $"after HideExt: [{string.Join(",", n2)}]");

        ItemViewModel.HideKnownExtensions = false;
    }

    [AvaloniaFact]
    public async Task Layout_only_setting_change_does_not_relist()
    {
        using var settings = new SettingsService(_cfg);
        await settings.LoadAsync();
        var provider = new DecoratingVfsProvider(new LocalFsProvider());
        var root = new VfsRoot();
        root.Register(provider);
        var path = new VfsPath("file", _dir);
        var win = new FileManagerWindow();
        try
        {
            win.SetVfsRoot(root);
            win.SetSettingsService(settings);
            win.SetController(new FileManagerController(root,
                new FileOperationService(root, new DefaultConflictHandler())), path);
            win.Show();
            DispatcherPump.PumpUntil(() => provider.EnumerationCountFor(path) == 1 && Vms(win).Count == 1);
            var rowsBefore = Vms(win);
            var enumerationsBefore = provider.EnumerationCountFor(path);

            await settings.UpdateAsync(c =>
            {
                c.InfoPaneStyle = Bevel.Core.InfoPaneStyle.Tasks2001;
                c.FilerBar = c.FilerBar == "Folders" ? "None" : "Folders";
            });
            win.ApplyFolderOptions();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(enumerationsBefore, provider.EnumerationCountFor(path));
            Assert.Equal(rowsBefore, Vms(win));
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Unknown_default_view_mode_falls_back_to_large_icons()
    {
        using var settings = new SettingsService(_cfg);
        await settings.LoadAsync();
        await settings.UpdateAsync(c => c.DefaultViewMode = "Bogus");
        var root = new VfsRoot();
        root.Register(new LocalFsProvider());
        var path = new VfsPath("file", _dir);
        var win = new FileManagerWindow();
        try
        {
            win.SetVfsRoot(root);
            win.SetSettingsService(settings);
            ViewOf(win).ViewMode = ViewMode.Details;
            win.SetController(new FileManagerController(root,
                new FileOperationService(root, new DefaultConflictHandler())), path);
            win.Show();
            DispatcherPump.PumpUntil(() => Vms(win).Count == 1);

            Assert.Equal(ViewMode.LargeIcons, ViewOf(win).ViewMode);
        }
        finally { win.Close(); }
    }
}
