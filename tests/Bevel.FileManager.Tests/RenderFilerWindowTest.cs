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

/// <summary>
/// The full Filer window for the landing page (bevel-c11a): the address bar in breadcrumb mode,
/// the Folders bar, and a real folder of icons. The shot exists so the address bar change is
/// visible on the site, not just in unit tests. Everything comes from the shipping window driven
/// by a real temp folder; the only test double is the palette's deterministic glyph path.
///
/// Output: <c>BEVEL_FILER_WINDOW_OUT</c>, or <c>$TMPDIR/bevel-filer-window.png</c>.
/// </summary>
[Collection("TaskbarTheme")]
public sealed class RenderFilerWindowTest : IDisposable
{
    private readonly string _dir = ShotFolder();
    private readonly string _cfg = Path.Combine(Path.GetTempPath(), $"bevel-filer-cfg-{Guid.NewGuid():N}");

    /// <summary>The window shows its path, so the website's picture gets a tidy one, unless that folder exists.</summary>
    private static string ShotFolder()
    {
        const string tidy = "/Users/Shared/Projects";
        return OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("BEVEL_FILER_WINDOW_OUT") is not null && !Directory.Exists(tidy)
            ? tidy : Path.Combine(Path.GetTempPath(), $"bevel-filer-shot-{Guid.NewGuid():N}");
    }

    public RenderFilerWindowTest()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Documents"));
        Directory.CreateDirectory(Path.Combine(_dir, "Pictures"));
        Directory.CreateDirectory(Path.Combine(_dir, "Music"));
        File.WriteAllText(Path.Combine(_dir, "readme.txt"), "Welcome to Bevel.");
        File.WriteAllText(Path.Combine(_dir, "notes.md"), "# Notes");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
        try { Directory.Delete(_cfg, true); } catch { }
    }

    [AvaloniaFact]
    public async Task Render_filer_window_to_png()
    {
        Bevel.UI.ThemeService.Apply(ThemeIds.Industrial1999);
        var settings = new SettingsService(_cfg);
        await settings.LoadAsync();
        await settings.UpdateAsync(s =>
        {
            s.DefaultViewMode = "LargeIcons";
            s.FilerBar = "Folders";
            s.FilerLeftPaneWidth = 210;
            s.InfoPaneStyle = InfoPaneStyle.WebView1999;
        });

        var vfs = new VfsRoot();
        vfs.Register(new LocalFsProvider());
        var controller = new FileManagerController(vfs, new FileOperationService(vfs, new DefaultConflictHandler()));
        var win = new FileManagerWindow { Width = 940, Height = 600 };
        win.SetVfsRoot(vfs);
        win.SetSettingsService(settings);
        win.SetSearchService(new SearchService(vfs));
        win.SetController(controller, new VfsPath("file", _dir));
        win.Show();

        var itemView = (ItemView)typeof(FileManagerWindow)
            .GetField("ItemView", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(win)!;
        DispatcherPump.PumpUntil(() =>
            (itemView.ItemsControl.ItemsSource as IEnumerable)?.Cast<object>().Any() == true);
        Dispatcher.UIThread.RunJobs();

        var outPath = Environment.GetEnvironmentVariable("BEVEL_FILER_WINDOW_OUT")
                      ?? Path.Combine(Path.GetTempPath(), "bevel-filer-window.png");
        Bevel.TestSupport.SiteShot.Save(win, outPath);
        Assert.True(new FileInfo(outPath).Length > 0);
        win.Close();
    }
}
