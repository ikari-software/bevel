using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

[Collection("TaskbarTheme")]
public sealed class ToolbarTests
{
    [Fact]
    public async Task Address_whitelists_documents_and_web_locations_but_never_commands_or_scripts()
    {
        string dir = Directory.CreateTempSubdirectory("bevel-tools").FullName;
        try
        {
            string file = Path.Combine(dir, "test file.txt");
            await File.WriteAllTextAsync(file, "sample");
            string script = Path.Combine(dir, "script.cmd");
            await File.WriteAllTextAsync(script, "sample");
            Assert.Equal(ToolbarTargetKind.Directory, (await ToolbarTarget.ResolveAsync(dir))!.Kind);
            Assert.Equal(ToolbarTargetKind.Document, (await ToolbarTarget.ResolveAsync(file))!.Kind);
            Assert.Equal(ToolbarTargetKind.Web, (await ToolbarTarget.ResolveAsync("https://example.com/abc?q=b"))!.Kind);
            foreach (var invalid in new[] { "program --args", script, "javascript:alert(1)", "file:///tmp/other",
                "https://name:password@example.com", "data:text/html,test", "custom://app", @"\\host\share\x" })
                Assert.Null(await ToolbarTarget.ResolveAsync(invalid));
            // A listing shows everything, and a click on a row opens it, whatever it is.
            Assert.Equal([script, file], (await ToolbarTarget.ListAsync(dir, default))!.Value.Items.Select(i => i.Path));
            Assert.Equal(new(ToolbarTargetKind.Document, script), await ToolbarTarget.ResolveListedAsync(script));
            Assert.Null(await ToolbarTarget.ResolveListedAsync(@"\\?\C:\Windows"));
            File.Delete(file);
            Assert.Null(await ToolbarTarget.ResolveAsync(file));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_folder_listing_says_when_it_leaves_items_out()
    {
        var dir = Directory.CreateTempSubdirectory("bevel-many-");
        try
        {
            for (int i = 0; i < ToolbarTarget.RowLimit; i++) File.WriteAllText(Path.Join(dir.FullName, i + ".dat"), "");
            Assert.False((await ToolbarTarget.ListAsync(dir.FullName, default))!.Value.More);
            dir.CreateSubdirectory("zz");
            var (items, more) = (await ToolbarTarget.ListAsync(dir.FullName, default))!.Value;
            Assert.True(more);
            Assert.Equal(ToolbarTarget.RowLimit, items.Length);
            Assert.True(items[0].Folder);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void A_picked_folder_may_be_a_network_share_on_Windows()
    {
        var settings = new BevelSettings { TaskbarLocked = false };
        Assert.Equal(OperatingSystem.IsWindows(),
            ToolbarEditor.Add(settings, TaskbarComponentTypes.Folder, @"\\nas\media"));
        foreach (var device in new[] { @"\\?\C:\x", @"\\.\pipe\x", @"\\", "relative" })
            Assert.False(ToolbarEditor.FolderPath(device));
        Assert.False(ToolbarEditor.LocalPath(@"\\nas\media"));
    }

    [Fact]
    public async Task Open_with_uses_only_current_document_handlers_and_requires_an_explicit_choice()
    {
        var dir = Directory.CreateTempSubdirectory("bevel-handlers-");
        try
        {
            string path = Path.Join(dir.FullName, "draft.txt");
            await File.WriteAllTextAsync(path, "example");
            var target = Assert.IsType<ToolbarTarget>(await ToolbarTarget.ResolveAsync(path));
            var files = new Bevel.Pal.Fake.FakeFileOpener();
            var first = new Bevel.Pal.Abstractions.OpenWithHandler("Reader", Path.Join(dir.FullName, "Reader"));
            var preferred = new Bevel.Pal.Abstractions.OpenWithHandler("Editor", Path.Join(dir.FullName, "Editor"),
                "org.editor", IsDefault: true);
            // A packaged Windows app has a name but no path, and says so with its id.
            var packaged = new Bevel.Pal.Abstractions.OpenWithHandler("Media Player", "Media Player", "Media Player");
            files.Handlers.AddRange([first, preferred, first, new("Invalid", "run-me"), packaged]);
            var handlers = await target.HandlersAsync(files, default);
            Assert.Equal([preferred, first, packaged], handlers);
            Assert.Empty(files.OpenedWith);
            int activated = 0;
            Assert.True(await target.OpenWithAsync(files, handlers[1], () => activated++, default));
            Assert.Equal((path, first.AppPath), Assert.Single(files.OpenedWith));
            files.Handlers.Remove(preferred);
            files.Handlers.Add(preferred with { BundleId = "other" });
            Assert.False(await target.OpenWithAsync(files, preferred, () => activated++, default));
            Assert.False(await target.OpenWithAsync(files, first, () => activated++, new CancellationToken(true)));
            File.Delete(path);
            Assert.False(await target.OpenWithAsync(files, first, () => activated++, default));
            Assert.Equal(1, activated);
            Assert.Single(files.OpenedWith);
            Assert.Empty(files.Opened);
        }
        finally { dir.Delete(true); }
    }

    [AvaloniaFact]
    public void Toolbars_roundtrip_and_render_reorder_lock_and_reset_even_with_an_uninstalled_app()
    {
        var settings = TestSettings.NoStacks(new BevelSettings());
        string key = TaskbarLaunchKeys.Catalog(@"C:\Apps\new.lnk");
        Assert.True(ToolbarEditor.Add(settings, TaskbarComponentTypes.QuickLaunch, key));
        Assert.False(ToolbarEditor.Add(settings, TaskbarComponentTypes.QuickLaunch, "run-me"));
        Assert.True(ToolbarEditor.Add(settings, TaskbarComponentTypes.WebLink, "https://example.com/"));
        Assert.True(ToolbarEditor.Add(settings, TaskbarComponentTypes.Location));
        Assert.True(ToolbarEditor.Add(settings, TaskbarComponentTypes.Location));
        Assert.True(ToolbarEditor.Add(settings, TaskbarComponentTypes.Folder, Path.GetTempPath()));
        settings = SettingsService.ProjectBlob(SettingsService.SerializeBlob(settings,
            new Dictionary<string, ThemeOverrides>())).Settings;
        var tools = ToolbarEditor.Entries(settings);
        Assert.Equal(5, tools.Length);
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        view.Initialize(settings);
        var bar = new TaskbarWindow { Content = view };
        bar.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var host = view.LayoutHost!;
            Assert.Equal(5, host.Tools.Children.Count);
            var app = Assert.IsType<Button>(host.Tools.Children[0]);
            Assert.Equal("?", app.Content);
            Assert.Equal(2, host.Tools.GetVisualDescendants().OfType<Button>().Count(b => b.Content is "Address…"));
            ToolbarEditor.Move(settings, tools[0].InstanceId, 1);
            view.ApplyLiveSettings(settings);
            Assert.Same(app, host.Tools.Children[1]);
            settings.TaskbarLocked = true;
            ToolbarEditor.Move(settings, tools[0].InstanceId, 1);
            ToolbarEditor.Remove(settings, tools[0].InstanceId);
            ToolbarEditor.Reset(settings);
            Assert.Equal(tools[0].InstanceId, ToolbarEditor.Entries(settings)[1].InstanceId);
            settings.TaskbarLocked = false;
            ToolbarEditor.Reset(settings);
            view.ApplyLiveSettings(settings);
            Assert.Empty(host.Tools.Children);
            Assert.Single(view.GetVisualDescendants().OfType<ClockWidget>());
        }
        finally { bar.Close(); view.Release(); }
    }
}
