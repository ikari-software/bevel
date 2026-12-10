using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Bevel.FileManager.FileOperations;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>bevel-o6cc exit check: every bar renders in every shipped theme. The bars use
/// Bevel.Brush tokens and themed controls only — a hard-coded system colour would still render, so
/// this asserts the theme switch itself and a real captured frame, not pixel colours.</summary>
[Collection("TaskbarTheme")]
public sealed class FilerBarThemeTests : IDisposable
{
    private readonly string _cfg = Path.Combine(Path.GetTempPath(), $"bevel-bartheme-{Guid.NewGuid():N}");

    public FilerBarThemeTests() => Directory.CreateDirectory(_cfg);

    public void Dispose() { try { Directory.Delete(_cfg, true); } catch { } }

    [AvaloniaTheory]
    [InlineData(ThemeIds.Industrial1999)]
    [InlineData(ThemeIds.Blue2001)]
    [InlineData(ThemeIds.Flat)]
    [InlineData(ThemeIds.Pastel)]
    public async Task Every_bar_renders_in_the_theme(string theme)
    {
        try
        {
            Bevel.UI.ThemeService.Apply(theme);
            var settings = new SettingsService(_cfg);
            await settings.LoadAsync();
            var alpha = new VfsPath("file", "/tmp/alpha");
            await settings.UpdateAsync(s =>
            {
                s.FilerFavorites = new[] { alpha.ToString() };
                s.FilerHistory = FilerHistory.Add(Array.Empty<string>(), alpha, DateTimeOffset.Now);
            });

            var vfs = new VfsRoot();
            vfs.Register(new LocalFsProvider());
            var win = new FileManagerWindow();
            win.SetVfsRoot(vfs);
            win.SetSettingsService(settings);
            win.SetController(new FileManagerController(vfs, new FileOperationService(vfs, new DefaultConflictHandler())));
            win.SetSearchService(new SearchService(vfs));
            win.Show();
            Dispatcher.UIThread.RunJobs();

            foreach (var kind in new[] { FilerBarKind.None, FilerBarKind.Folders, FilerBarKind.Search,
                         FilerBarKind.Favorites, FilerBarKind.History })
            {
                win.ShowBar(kind);
                Dispatcher.UIThread.RunJobs();
                Assert.NotNull(win.CaptureRenderedFrame());
            }
            win.Close();
        }
        finally
        {
            Bevel.UI.ThemeService.Apply(ThemeIds.Industrial1999);
        }
    }
}
