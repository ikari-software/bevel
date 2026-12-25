using System.Collections.ObjectModel;
using Bevel.Core;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// The XP-style window grouping model (bevel-m2.10.3): the pure <see cref="TaskbarGrouping.Plan"/>
/// policy and the live <see cref="TaskbarItemsProjector"/> that turns the flat window collection into
/// the grouped strip. No visual tree — this is the model layer.
/// </summary>
public class TaskbarGroupingTests
{
    private static readonly IWindowManager Wm = new GroupStubWm();

    private static TaskItemViewModel Win(string id, string? appId, bool focused = false)
        => new(new ForeignWindow(new ForeignWindowId(id), id, appId, false, focused, default), Wm);

    // ── DisplayName ──
    [Theory]
    [InlineData("com.google.Chrome", "Chrome")]
    [InlineData("com.apple.finder", "Finder")]
    [InlineData("Slack", "Slack")]
    [InlineData("msedge", "Msedge")]
    [InlineData("Paint.NET", "Paint.NET")]
    [InlineData("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", "WindowsCalculator")]
    [InlineData(null, "App")]
    [InlineData("", "App")]
    public void DisplayName_takes_the_last_dot_segment_of_an_id_and_keeps_a_name(string? appId, string expected)
        => Assert.Equal(expected, TaskbarGrouping.DisplayName(appId));

    // ── Plan ──
    [Fact]
    public void Plan_off_passes_every_window_through_in_order()
    {
        var windows = new[] { Win("a", "com.x"), Win("b", "com.x"), Win("c", "com.y") };
        var plan = TaskbarGrouping.Plan(windows, grouping: false);

        Assert.Equal(3, plan.Count);
        Assert.All(plan, e => Assert.False(e.IsGroup));
        Assert.Equal(new[] { "w:a", "w:b", "w:c" }, plan.Select(e => e.Key));
    }

    [Fact]
    public void Plan_on_collapses_an_app_with_two_or_more_windows_into_one_group_at_first_position()
    {
        var windows = new[] { Win("a1", "com.x"), Win("b", "com.y"), Win("a2", "com.x"), Win("a3", "com.x") };
        var plan = TaskbarGrouping.Plan(windows, grouping: true);

        // com.x collapses at a1's slot; com.y (single) stays a normal button.
        Assert.Equal(new[] { "g:com.x", "w:b" }, plan.Select(e => e.Key));
        var group = plan[0];
        Assert.True(group.IsGroup);
        Assert.Equal(3, group.Windows.Count);
        Assert.Equal(new[] { "a1", "a2", "a3" }, group.Windows.Select(w => w.Id.Value));
    }

    [Fact]
    public void Plan_on_leaves_single_window_apps_and_null_app_windows_ungrouped()
    {
        var windows = new[] { Win("a", "com.x"), Win("n1", null), Win("n2", null) };
        var plan = TaskbarGrouping.Plan(windows, grouping: true);
        // Single com.x → button; the two null-app windows never group with each other.
        Assert.All(plan, e => Assert.False(e.IsGroup));
        Assert.Equal(3, plan.Count);
    }

    // ── Projector ──
    [Fact]
    public void Projector_off_mirrors_the_source_one_to_one()
    {
        var src = new ObservableCollection<TaskItemViewModel> { Win("a", "com.x"), Win("b", "com.x") };
        using var proj = new TaskbarItemsProjector(src, mode: TaskbarGroupingMode.Never);

        Assert.Equal(2, proj.Items.Count);
        Assert.Same(src[0], proj.Items[0]);
        Assert.Same(src[1], proj.Items[1]);
    }

    [Fact]
    public void Projector_on_collapses_and_reacts_to_source_changes()
    {
        var src = new ObservableCollection<TaskItemViewModel>
        {
            Win("c1", "com.chrome"), Win("c2", "com.chrome"), Win("f", "com.finder"),
        };
        using var proj = new TaskbarItemsProjector(src, mode: TaskbarGroupingMode.Always);

        // [ChromeGroup(2), Finder]
        Assert.Equal(2, proj.Items.Count);
        var group = Assert.IsType<TaskGroupViewModel>(proj.Items[0]);
        Assert.Equal(2, group.Count);
        Assert.IsType<TaskItemViewModel>(proj.Items[1]);

        // A second Finder window arrives → Finder now collapses into a group too.
        src.Add(Win("f2", "com.finder"));
        Assert.Equal(2, proj.Items.Count);
        Assert.All(proj.Items, i => Assert.IsType<TaskGroupViewModel>(i));

        // A Chrome window closes down to one → the Chrome group dissolves back to a single button.
        src.Remove(src.First(w => w.Id.Value == "c2"));
        var chrome = proj.Items.OfType<TaskGroupViewModel>().FirstOrDefault(g => g.AppId == "com.chrome");
        Assert.Null(chrome);   // no longer a group
        Assert.Contains(proj.Items, i => i is TaskItemViewModel t && t.Id.Value == "c1");
    }

    [Fact]
    public void Projector_whenfull_uses_the_measured_capacity_and_expands_again()
    {
        // With space for eight windows, the ninth folds. More space releases it.
        var src = new ObservableCollection<TaskItemViewModel>();
        for (var i = 0; i < 8; i++) src.Add(Win($"c{i}", "com.chrome"));
        using var proj = new TaskbarItemsProjector(src, mode: TaskbarGroupingMode.WhenFull);
        proj.SetCapacity(8);
        Assert.Equal(8, proj.Items.Count);
        Assert.All(proj.Items, i => Assert.IsType<TaskItemViewModel>(i));

        // A 9th window tips it past the threshold → the app collapses into a single group.
        src.Add(Win("c8", "com.chrome"));
        var group = Assert.IsType<TaskGroupViewModel>(Assert.Single(proj.Items));
        Assert.Equal(9, group.Count);
        proj.SetCapacity(TaskbarView.ButtonCapacity(TaskbarButtonWidthMode.ShrinkToFit, 1600, 1, 160, 80, TaskbarButtonLabels.Always));
        Assert.Equal(9, proj.Items.Count);
    }

    [Fact]
    public void Measured_grouping_filters_spaces_accounts_for_pins_and_folds_only_the_largest_group()
    {
        var src = new ObservableCollection<TaskItemViewModel> { Win("1", "A"), Win("2", "A"),
            Win("3", "B"), Win("4", "B"), Win("5", "B") };
        using var projector = new TaskbarItemsProjector(src, TaskbarGroupingMode.WhenFull);
        projector.SetShowOtherSpaces(false);
        for (int i = 0; i < 5; i++)
            src.Add(new TaskItemViewModel(new ForeignWindow(new("hidden" + i), "other", "A",
                false, false, default, IsOnOtherSpace: true), Wm));
        projector.SetCapacity(5);
        Assert.Equal(5, projector.Items.Count);
        projector.SetPinnedApps(["com.closed"], id => Win(id, id));
        Assert.Equal("B", Assert.Single(projector.Items.OfType<TaskGroupViewModel>()).AppId);
        Assert.Equal(4, projector.Items.Count);
        var narrow = TaskbarView.ButtonCapacity(TaskbarButtonWidthMode.ShrinkToFit, 260, 1, 160, 80, TaskbarButtonLabels.Always);
        Assert.Equal(3, narrow);
        projector.SetCapacity(narrow);
        Assert.Equal(2, projector.Items.OfType<TaskGroupViewModel>().Count());
        projector.SetCapacity(TaskbarView.ButtonCapacity(TaskbarButtonWidthMode.ShrinkToFit, 260, 2, 160, 80, TaskbarButtonLabels.Always));
        Assert.Equal(6, projector.Items.Count);
        Assert.Equal(1, TaskbarView.ButtonCapacity(TaskbarButtonWidthMode.Fixed, 260, 1, 160, 80, TaskbarButtonLabels.Auto));
        Assert.True(TaskbarView.ButtonCapacity(TaskbarButtonWidthMode.ShrinkToFit, 260, 1, 160, 80, TaskbarButtonLabels.IconOnly) > narrow);
    }

    [Fact]
    public void Projector_reuses_the_same_group_instance_across_replans()
    {
        var src = new ObservableCollection<TaskItemViewModel> { Win("c1", "com.chrome"), Win("c2", "com.chrome") };
        using var proj = new TaskbarItemsProjector(src, mode: TaskbarGroupingMode.Always);
        var groupBefore = proj.Items.OfType<TaskGroupViewModel>().Single();

        src.Add(Win("c3", "com.chrome"));   // membership change → replan
        var groupAfter = proj.Items.OfType<TaskGroupViewModel>().Single();

        Assert.Same(groupBefore, groupAfter);   // identity preserved (width/anim/subscriptions survive)
        Assert.Equal(3, groupAfter.Count);
    }

    // ── Grouped-button context-menu verbs (app-scoped Close/Minimize/Restore all) ──
    private static TaskItemViewModel FinderWin(string id, IWindowManager wm)
        => new(new ForeignWindow(new ForeignWindowId(id), id, "com.apple.finder", false, false, default), wm);

    [Fact]
    public void CloseAllCommand_closes_every_window_of_the_grouped_app()
    {
        var rec = new RecordingWm();
        var group = new TaskGroupViewModel("com.apple.finder");
        group.SyncChildren(new[] { FinderWin("f1", rec), FinderWin("f2", rec), FinderWin("f3", rec) });

        group.CloseAllCommand.Execute(null);

        Assert.Equal(new[] { "f1", "f2", "f3" }, rec.Closed);
    }

    [Fact]
    public void MinimizeAll_acts_on_all_windows_and_RestoreAll_only_on_minimized_ones()
    {
        var rec = new RecordingWm();
        var group = new TaskGroupViewModel("com.apple.finder");
        var hidden = FinderWin("f2", rec);
        hidden.Update(new ForeignWindow(new("f2"), "f2", "com.apple.finder", true, false, default));
        group.SyncChildren(new[] { FinderWin("f1", rec), hidden });

        group.MinimizeAllCommand.Execute(null);
        group.RestoreAllCommand.Execute(null);

        Assert.Equal(new[] { "f1", "f2" }, rec.Minimized);
        Assert.Equal(new[] { "f2" }, rec.Restored);
    }

    private sealed class RecordingWm : IWindowManager
    {
        public System.Collections.Generic.List<string> Closed { get; } = new();
        public System.Collections.Generic.List<string> Minimized { get; } = new();
        public System.Collections.Generic.List<string> Restored { get; } = new();
        /// <summary>bevel-w3jp: hook fired from CloseAsync, so a test can model the shell removing the window from the group mid-loop.</summary>
        public Action<string>? OnClose { get; set; }
        public Capabilities Capabilities { get; } =
            new(Available: true, TrayMode: TrayCapability.Mirrored, Notes: Array.Empty<string>(), SupportsReposition: true);
        public ValueTask<IReadOnlyList<ForeignWindow>> EnumerateAsync(CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<ForeignWindow>>(Array.Empty<ForeignWindow>());
        public Task ActivateAsync(ForeignWindowId id, CancellationToken ct = default) => Task.CompletedTask;
        public Task MinimizeAsync(ForeignWindowId id, CancellationToken ct = default) { Minimized.Add(id.Value); return Task.CompletedTask; }
        public Task RestoreAsync(ForeignWindowId id, CancellationToken ct = default) { Restored.Add(id.Value); return Task.CompletedTask; }
        public Task CloseAsync(ForeignWindowId id, CancellationToken ct = default)
        {
            Closed.Add(id.Value);
            OnClose?.Invoke(id.Value);
            return Task.CompletedTask;
        }
        public Task RepositionAsync(ForeignWindowId id, PalRect bounds, PalRect? expected = null, CancellationToken ct = default) => Task.CompletedTask;
        public event EventHandler<ForeignWindow>? WindowOpened { add { } remove { } }
        public event EventHandler<ForeignWindow>? WindowClosed { add { } remove { } }
        public event EventHandler<ForeignWindow>? WindowChanged { add { } remove { } }
        public event EventHandler<ForeignWindow>? ForegroundChanged { add { } remove { } }
    }

    // bevel-w3jp: RunOnAll snapshots the group before iterating — the shell removing windows from the
    // group mid-loop (the reaction to each op) must skip nothing.
    [Fact]
    public void CloseAll_survives_membership_mutation_during_the_loop()
    {
        var rec = new RecordingWm();
        var group = new TaskGroupViewModel("com.apple.finder");
        var f1 = FinderWin("f1", rec); var f2 = FinderWin("f2", rec); var f3 = FinderWin("f3", rec);
        group.SyncChildren(new[] { f1, f2, f3 });

        // Model the shell reacting to each close by dropping the window from the group.
        rec.OnClose = id => group.Windows.Remove(group.Windows.First(w => w.Id.Value == id));

        group.CloseAllCommand.Execute(null);

        Assert.Equal(new[] { "f1", "f2", "f3" }, rec.Closed);
        Assert.Empty(group.Windows);   // every member was visited despite the mutation
    }

    private sealed class GroupStubWm : TestWindowManager
    {
        public GroupStubWm() => Capabilities = RepositionCapable;
    }
}
