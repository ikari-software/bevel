using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Bevel.Core.Vfs;
using Bevel.FileManager;
using Bevel.FileManager.Components;
using Bevel.FileManager.FileOperations;
using Xunit;

namespace Bevel.FileManager.Tests;

/// <summary>bevel-c11a: the address bar's MRU dropdown, path completion and breadcrumb segments.</summary>
public sealed class AddressBarTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bevel-addr-{Guid.NewGuid():N}");

    public AddressBarTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Alpha"));
        Directory.CreateDirectory(Path.Combine(_dir, "Alps"));
        Directory.CreateDirectory(Path.Combine(_dir, "beta"));
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "x");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static VfsRoot Root()
    {
        var root = new VfsRoot();
        root.Register(new LocalFsProvider());
        return root;
    }

    // VfsPath.Value is canonical ('/') on every OS; Path.Combine is native ('\\' on Windows).
    private static string Canonical(string native) => new VfsPath("file", native).Value;

    [AvaloniaFact]
    public async Task SuggestAsync_returns_matching_child_folders_only()
    {
        var matches = await AddressCompletion.SuggestAsync(Root(), Path.Combine(_dir, "al"));

        Assert.Equal(new[] { Canonical(Path.Combine(_dir, "Alpha")), Canonical(Path.Combine(_dir, "Alps")) }, matches);
    }

    [AvaloniaFact]
    public void Typing_opens_the_popup_and_enter_accepts_the_selected_suggestion()
    {
        var bar = new AddressBar();
        bar.SetVfsRoot(Root());
        var window = new Window { Content = bar, Width = 600, Height = 60 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        bar.BeginEdit();
        Dispatcher.UIThread.RunJobs();
        Assert.True(bar.AddressBox.IsKeyboardFocusWithin, "address box did not keep keyboard focus");

        bar.AddressBox.Text = Path.Combine(_dir, "al");
        DispatcherPump.PumpUntil(() => bar.SuggestionsPopup.IsOpen);

        var suggestions = bar.Suggestions.Items.Cast<string>().ToList();
        Assert.Equal(new[] { Canonical(Path.Combine(_dir, "Alpha")), Canonical(Path.Combine(_dir, "Alps")) }, suggestions);
        Assert.Equal(0, bar.Suggestions.SelectedIndex);

        bar.AddressBox.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Enter,
        });
        Assert.Equal(Canonical(Path.Combine(_dir, "Alpha")), bar.AddressBox.Text);
        Assert.False(bar.SuggestionsPopup.IsOpen);
        window.Close();
    }

    [AvaloniaFact]
    public void Recent_dropdown_lists_history_newest_first_without_duplicates()
    {
        var bar = new AddressBar();
        bar.RecentProvider = () => new[] { "/beta", "/alpha", "/beta", "/gamma" };
        var window = new Window { Content = bar, Width = 600, Height = 60 };
        window.Show();

        var items = bar.BuildRecentMenu().Items.Cast<MenuItem>().ToList();

        Assert.Equal(new[] { "/beta", "/alpha", "/gamma" }, items.Select(i => (string)i.Header!));
        Assert.All(items, i => Assert.True(i.IsEnabled));
        window.Close();
    }

    [AvaloniaFact]
    public void Empty_recent_dropdown_is_disabled_rather_than_dead()
    {
        var bar = new AddressBar();
        var window = new Window { Content = bar, Width = 600, Height = 60 };
        window.Show();

        var item = Assert.Single(bar.BuildRecentMenu().Items.Cast<MenuItem>());
        Assert.False(item.IsEnabled);
        window.Close();
    }

    [AvaloniaFact]
    public void Typing_after_a_suppressed_SetAddress_does_not_throw_from_a_disposed_source()
    {
        // SetAddress changes AddressBox.Text with completion suppressed; that path used to dispose
        // the debounce CTS and leave the disposed instance in the field, so the next keystroke's
        // Cancel() threw ObjectDisposedException.
        var bar = new AddressBar();
        var window = new Window { Content = bar, Width = 600, Height = 60 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        bar.BeginEdit();
        bar.SetAddress(Path.Combine(_dir, "Alpha"));
        bar.AddressBox.Text = Path.Combine(_dir, "Alp");
        Dispatcher.UIThread.RunJobs();

        window.Close();
    }

    [AvaloniaFact]
    public void Drive_root_paths_split_into_a_root_parent()
    {
        Assert.Equal(("C:/", ""), AddressCompletion.Split("C:\\"));
        Assert.Equal(("C:/", "Users"), AddressCompletion.Split("C:\\Users"));
    }

    [AvaloniaFact]
    public void Segments_split_posix_paths_into_clickable_ancestors()
    {
        Assert.Equal(
            new[] { ("/", "/"), ("tmp", "/tmp"), ("alpha", "/tmp/alpha"), ("beta", "/tmp/alpha/beta") },
            AddressBar.SegmentsFor("/tmp/alpha/beta"));

        Assert.Equal(
            new[] { ("C:/", "C:/"), ("Users", "C:/Users") },
            AddressBar.SegmentsFor("C:\\Users"));
    }

    [AvaloniaFact]
    public void Breadcrumb_click_raises_AddressNavigated_with_the_ancestor_path()
    {
        var bar = new AddressBar();
        var window = new Window { Content = bar, Width = 600, Height = 60 };
        window.Show();
        var navigated = new List<string>();
        bar.AddressNavigated += (_, path) => navigated.Add(path);
        bar.SetAddress("/tmp/alpha/beta");
        Dispatcher.UIThread.RunJobs();

        var alpha = bar.Crumbs.Children.OfType<Button>().Single(b => (string?)b.Content == "alpha");
        alpha.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

        Assert.Equal(new[] { "/tmp/alpha" }, navigated);
        window.Close();
    }

    [AvaloniaFact]
    public void BeginEdit_switches_the_strip_to_the_text_box()
    {
        var bar = new AddressBar();
        var window = new Window { Content = bar, Width = 600, Height = 60 };
        window.Show();
        bar.SetAddress("/tmp/alpha");
        Dispatcher.UIThread.RunJobs();
        Assert.True(bar.CrumbsHost.IsVisible);
        Assert.False(bar.EditHost.IsVisible);

        bar.BeginEdit();
        Dispatcher.UIThread.RunJobs();

        Assert.False(bar.CrumbsHost.IsVisible);
        Assert.True(bar.EditHost.IsVisible);
        Assert.Equal("/tmp/alpha", bar.AddressBox.Text);
        Assert.Equal("/tmp/alpha", bar.AddressBox.SelectedText);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(Key.L, KeyModifiers.Control)]
    [InlineData(Key.F4, KeyModifiers.None)]
    public void Window_shortcuts_switch_the_address_bar_to_edit_mode(Key key, KeyModifiers modifiers)
    {
        var vfs = Root();
        var controller = new FileManagerController(vfs, new FileOperationService(vfs, new DefaultConflictHandler()));
        var win = new FileManagerWindow();
        win.SetVfsRoot(vfs);
        win.SetController(controller, new VfsPath("file", _dir));
        win.Show();
        Dispatcher.UIThread.RunJobs();
        var bar = (AddressBar)typeof(FileManagerWindow)
            .GetField("AddressBar", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(win)!;
        Assert.True(bar.CrumbsHost.IsVisible);

        win.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = modifiers,
            Source = win,
        });
        Dispatcher.UIThread.RunJobs();

        Assert.True(bar.EditHost.IsVisible);
        win.Close();
    }
}
