using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// View-level coverage for XP window grouping (bevel-m2.10.3): with grouping on, the strip realizes
/// one grouped button (bound to a <see cref="TaskGroupViewModel"/>) per multi-window app plus normal
/// buttons for single windows, and the type-based template selection picks the group template. With
/// grouping off, the strip is unchanged — window buttons only.
/// </summary>
public class GroupedTaskbarViewTests
{
    private static TaskbarView BuildView(bool grouping, params ForeignWindow[] windows)
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var wm = new GroupViewStubWm();
        var view = new TaskbarView { DataContext = vm };
        view.Initialize(TestSettings.NoStacks(new BevelSettings
        {
            TaskbarButtonWidth = 150,
            TaskbarGrouping = grouping ? TaskbarGroupingMode.Always : TaskbarGroupingMode.Never,
        }));
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        foreach (var w in windows)
            model.Windows.Add(new TaskItemViewModel(w, wm) { Width = 150, Opacity = 1 });
        Dispatcher.UIThread.RunJobs();
        return view;
    }

    private static ForeignWindow W(string id, string title, string? appId, bool focused = false)
        => new(new ForeignWindowId(id), title, appId, false, focused, default);

    [AvaloniaFact]
    public void Grouping_on_collapses_an_apps_windows_into_one_group_button()
    {
        var view = BuildView(grouping: true,
            W("c1", "Gmail", "com.google.Chrome", focused: true),
            W("c2", "Docs", "com.google.Chrome"),
            W("c3", "News", "com.google.Chrome"),
            W("f1", "Downloads", "com.apple.finder"));

        var vm = (TaskbarViewModel)view.DataContext!;

        // Items: [Chrome group(3), Finder single].
        Assert.Equal(2, vm.Items.Count);
        var group = Assert.IsType<TaskGroupViewModel>(vm.Items[0]);
        Assert.Equal("Chrome (3)", group.Label);
        Assert.Equal(3, group.Count);
        Assert.True(group.IsFocused);   // a child (Gmail) is focused → group shows active
        Assert.IsType<TaskItemViewModel>(vm.Items[1]);

        // The strip realized a ToggleButton bound to the group VM (the group template was selected).
        var groupButton = view.WindowButtonAreaControl.GetRealizedContainers()
            .Select(FindToggle)
            .FirstOrDefault(b => b?.DataContext is TaskGroupViewModel);
        Assert.NotNull(groupButton);
        Assert.NotNull(groupButton!.Flyout);   // the window-list flyout is attached

        // The group template actually rendered its caption — proves content (not just the container)
        // is present. (Its on-screen width can be 0 mid-transition under the frozen headless clock,
        // so we assert the visual content, not pixels.)
        var caption = groupButton.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.Text == "Chrome (3)");
        Assert.NotNull(caption);
    }

    [AvaloniaFact]
    public void Grouping_off_shows_one_button_per_window()
    {
        var view = BuildView(grouping: false,
            W("c1", "Gmail", "com.google.Chrome"),
            W("c2", "Docs", "com.google.Chrome"));

        var vm = (TaskbarViewModel)view.DataContext!;
        Assert.Equal(2, vm.Items.Count);
        Assert.All(vm.Items, i => Assert.IsType<TaskItemViewModel>(i));

        // No group containers realized.
        var anyGroup = view.WindowButtonAreaControl.GetRealizedContainers()
            .Select(FindToggle).Any(b => b?.DataContext is TaskGroupViewModel);
        Assert.False(anyGroup);
    }

    [AvaloniaFact]
    public void Group_picker_searches_all_members_and_recovers_when_one_closes()
    {
        var view = BuildView(true, Enumerable.Range(1, 50)
            .Select(i => W("w" + i, "Document " + i, "com.editor")).ToArray());
        var vm = (TaskbarViewModel)view.DataContext!;
        var button = view.WindowButtonAreaControl.GetRealizedContainers().Select(FindToggle).OfType<TaskButton>().Single();
        var flyout = Assert.IsType<Flyout>(button.Flyout);
        try
        {
            flyout.ShowAt(button);
            Dispatcher.UIThread.RunJobs();
            var picker = Assert.IsType<WindowPicker>(flyout.Content);
            Assert.Equal(50, picker.Count);
            picker.SearchBox.Text = "document 50";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, picker.Count);
            vm.Windows.RemoveAt(49);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, picker.Count);
            picker.SearchBox.Text = "";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(49, picker.Count);
            flyout.Hide();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, picker.Count);
        }
        finally
        {
            (TopLevel.GetTopLevel(view) as Window)?.Close();
            vm.Dispose();
            vm.Model.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Start_search_uses_the_grouped_filtered_scope_and_drops_stale_activations()
    {
        var view = BuildView(true, W("1", "Notes", "Editor"), W("2", "More notes", "Editor"),
            W("3", "Hidden notes", "Other") with { IsOnOtherSpace = true });
        using var vm = (TaskbarViewModel)view.DataContext!;
        vm.SetShowOtherSpaces(false);
        var provider = new WindowsSearchProvider(vm.StartMenu);
        int activations = 0;
        vm.StartMenu.OnSelectWindow = () => activations++;
        IReadOnlyList<Bevel.Core.Search.SearchHit> hits = [];
        await provider.QueryAsync("notes", 8, found => hits = found, default);
        Assert.Equal(["Notes", "More notes"], hits.Select(h => h.Title));
        vm.Windows.RemoveAt(0);
        await hits[0].ActivateAsync();
        Assert.Equal(0, activations);
        await hits[1].ActivateAsync();
        Assert.Equal(1, activations);
        vm.SetShowOtherSpaces(true);
        await provider.QueryAsync("notes", 8, found => hits = found, default);
        Assert.Contains(hits, h => h.Title == "Hidden notes");
        (TopLevel.GetTopLevel(view) as Window)?.Close();
        vm.Model.Dispose();
    }

    private static ToggleButton? FindToggle(Control c)
        => c as ToggleButton ?? c.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault();

    private sealed class GroupViewStubWm : TestWindowManager
    {
        public GroupViewStubWm() => Capabilities = RepositionCapable;
    }
}
