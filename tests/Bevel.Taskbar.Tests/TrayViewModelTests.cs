using Avalonia.Headless.XUnit;
using Bevel.Core;
using Avalonia.Threading;
using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// The notification-area tray view-model (bevel-m3.1): pulls the initial item set from
/// <see cref="ISystemTrayHost"/> and reconciles the add/remove/update events in place (keyed by id),
/// marshalling each onto the UI thread.
///
/// Icon sizing reads the shared <see cref="TaskbarTheme"/> metrics (the row-height cap, bevel-xpfl),
/// hence the serial theme collection.
/// </summary>
[Collection("TaskbarTheme")]
public class TrayViewModelTests
{
    private static TrayItem Item(string id, string tooltip) => new(new TrayItemId(id), tooltip);

    [AvaloniaFact]
    public void Pulls_initial_snapshot_and_reconciles_events_in_place()
    {
        var alpha = Item("1:10", "Alpha");
        var beta = Item("2:20", "Beta");
        var host = new StubTray(alpha, beta);
        var vm = new TrayViewModel(host);

        vm.Start();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, vm.Items.Count);

        // A new item arrives → appended.
        host.RaiseAdded(Item("3:30", "Gamma"));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, vm.Items.Count);

        // Update to an existing id → no duplicate, tooltip refreshed.
        host.RaiseUpdated(Item("1:10", "Alpha!"));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, vm.Items.Count);
        Assert.Contains(vm.Items, i => i.Tooltip == "Alpha!");

        // Remove → gone.
        host.RaiseRemoved(alpha);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, vm.Items.Count);
        Assert.DoesNotContain(vm.Items, i => i.Id.Value == "1:10");
    }

    // bevel-ujx8(1): a stream event that lands while the initial pull is in flight must replay
    // AFTER the (possibly stale) snapshot — otherwise an item removed in between is resurrected.
    [AvaloniaFact]
    public void An_item_removed_during_the_initial_pull_is_not_resurrected()
    {
        var alpha = Item("1:10", "Alpha");
        var beta = Item("2:20", "Beta");
        var host = new StubTray(alpha, beta)
        {
            PullGate = new TaskCompletionSource<IReadOnlyList<TrayItem>>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var vm = new TrayViewModel(host);

        vm.Start();
        host.RaiseRemoved(alpha);   // removed on the host while the pull is still in flight
        host.PullGate!.SetResult(new[] { alpha, beta });   // stale snapshot still lists alpha
        Dispatcher.UIThread.RunJobs();

        Assert.DoesNotContain(vm.Items, i => i.Id.Value == "1:10");
        Assert.Contains(vm.Items, i => i.Id.Value == "2:20");
    }

    [AvaloniaFact]
    public void Null_host_yields_an_empty_tray_without_faulting()
    {
        var vm = new TrayViewModel(null);
        vm.Start();
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(vm.Items);
    }

    [AvaloniaFact]
    public async Task Forward_passes_the_item_button_and_modifiers_to_the_host()
    {
        var host = new StubTray(Item("9:90", "Clock"));
        var vm = new TrayViewModel(host);

        var ok = await vm.Forward(new TrayItemId("9:90"), TrayButton.Right,
            TrayModifiers.Option | TrayModifiers.Command);

        Assert.True(ok);
        Assert.Equal("9:90", host.LastForward?.Id.Value);
        Assert.Equal(TrayButton.Right, host.LastForward?.Button);
        Assert.Equal(TrayModifiers.Option | TrayModifiers.Command, host.LastForward?.Modifiers);
    }

    [AvaloniaFact]
    public async Task Forward_with_null_host_is_a_safe_false()
        => Assert.False(await new TrayViewModel(null).Forward(new TrayItemId("x"), TrayButton.Left, TrayModifiers.None));

    [AvaloniaFact]
    public async Task Forward_while_consolidated_requests_single_item_reveal()
    {
        // Consolidation on → the item is hidden off-screen; the forward must ask the host to PARK this
        // one item (Ice's self-addressed move) rather than click its (off-screen) position.
        var host = new StubTray(Item("9:90", "Clock"));
        var vm = new TrayViewModel(host);
        vm.SetConsolidated(true);
        Assert.Contains(true, host.HiddenCalls);

        var ok = await vm.Forward(new TrayItemId("9:90"), TrayButton.Left, TrayModifiers.None);

        Assert.True(ok);
        Assert.True(host.Parked);
        Assert.Equal("9:90", host.LastForward?.Id.Value);
    }

    [AvaloniaFact]
    public async Task Forward_while_consolidated_ignores_a_click_while_one_reveal_is_in_flight()
    {
        // The reveal is a slow round-trip (self-addressed move + press); a rapid second click must not
        // race the first. The busy guard returns false without forwarding.
        var host = new StubTray(Item("9:90", "Clock")) { ForwardGate = new TaskCompletionSource<bool>() };
        var vm = new TrayViewModel(host);
        vm.SetConsolidated(true);

        var first = vm.Forward(new TrayItemId("9:90"), TrayButton.Left, TrayModifiers.None);
        Assert.False(await vm.Forward(new TrayItemId("9:90"), TrayButton.Left, TrayModifiers.None));
        Assert.True(host.Parked);
        host.ForwardGate.SetResult(true);
        Assert.True(await first);
    }

    [AvaloniaFact]
    public void Overflow_caps_the_visible_strip_and_the_flyout_holds_the_rest()
    {
        var host = new StubTray(Enumerable.Range(0, 10).Select(i => Item($"{i}:{i}0", $"T{i}")).ToArray());
        var vm = new TrayViewModel(host);
        vm.Start();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(10, vm.Items.Count);
        Assert.Equal(TrayViewModel.DefaultVisibleCap, vm.VisibleItems.Count);
        Assert.Equal(10 - TrayViewModel.DefaultVisibleCap, vm.OverflowItems.Count);
        Assert.True(vm.HasOverflow);
    }

    [AvaloniaFact]
    public async Task Using_an_overflowed_item_promotes_it_into_the_visible_set()
    {
        var host = new StubTray(Enumerable.Range(0, 10).Select(i => Item($"{i}:{i}0", $"T{i}")).ToArray());
        var vm = new TrayViewModel(host);
        vm.Start();
        Dispatcher.UIThread.RunJobs();

        var overflowId = vm.OverflowItems.Last().Id;
        Assert.DoesNotContain(vm.VisibleItems, i => i.Id.Equals(overflowId));

        await vm.Forward(overflowId, TrayButton.Left, TrayModifiers.None);
        Dispatcher.UIThread.RunJobs();

        Assert.Contains(vm.VisibleItems, i => i.Id.Equals(overflowId));      // promoted in
        Assert.Equal(TrayViewModel.DefaultVisibleCap, vm.VisibleItems.Count);       // still capped
    }

    [AvaloniaFact]
    public void Configure_changes_the_overflow_cap_and_icon_size_live()
    {
        var host = new StubTray(Enumerable.Range(0, 10).Select(i => Item($"{i}:{i}0", $"T{i}")).ToArray());
        var vm = new TrayViewModel(host);
        vm.Start();
        Dispatcher.UIThread.RunJobs();

        vm.Configure(overflowCap: 3, iconSize: 24);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(3, vm.VisibleItems.Count);
        Assert.Equal(7, vm.OverflowItems.Count);
        // Icon size is a uniform scale of the NATIVE size (16 == native): iconSize 24 → 1.5× → a bounds-less
        // test item (native 24×22pt) wants 36×33pt. Uniform, so no per-item drift — but bounded by the row
        // height, so on the default single-row bar it lands at the 24pt cap, aspect intact (bevel-xpfl).
        Assert.All(vm.VisibleItems, i => Assert.Equal(TrayViewModel.MaxIconHeight(1), i.IconH, 3));
        Assert.All(vm.VisibleItems, i => Assert.Equal(24.0 / 22.0, i.IconW / i.IconH, 3));
    }

    // ── Icon-or-placeholder (bevel-yduf) ─────────────────────────────────

    /// <summary>The icon decode + tint runs off the UI thread and Posts back; pump until it lands.</summary>
    private static async Task PumpUntil(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task An_item_without_icon_bytes_is_a_placeholder_slot_not_a_blank()
    {
        // The helper's limited mode sends NO bytes for a status item whose owner has no bundle id; the
        // slot used to be a blank cell at native width — indistinguishable from "nothing mirrored".
        var vm = new TrayViewModel(new StubTray(new TrayItem(new TrayItemId("1:10"), "Item-0", IconPng: null)));
        vm.Start();
        await PumpUntil(() => vm.Items.Count == 1);
        var item = vm.Items.Single();

        Assert.Null(item.IconSource);
        Assert.False(item.HasIcon);   // → the view draws the placeholder
        Assert.False(item.IsLive);
    }

    [AvaloniaFact]
    public async Task An_item_with_a_decodable_icon_shows_it_and_reports_live()
    {
        var png = TestPng.Solid(16, 200, 40, 40);
        var vm = new TrayViewModel(new StubTray(new TrayItem(new TrayItemId("2:20"), "Live", IconPng: png, IsLive: true)));
        vm.Start();
        await PumpUntil(() => vm.Items.Count == 1 && vm.Items[0].HasIcon);
        var item = vm.Items.Single();

        Assert.NotNull(item.IconSource);
        Assert.True(item.HasIcon);
        Assert.True(item.IsLive);
    }

    [AvaloniaFact]
    public async Task Undecodable_icon_bytes_fall_back_to_the_placeholder()
    {
        // Bytes arrived but they are not a PNG (or a corrupt one): still a visible placeholder, never a
        // silent empty cell. (The why is logged once per payload — see TrayItemViewModel.Apply.)
        var garbage = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var host = new StubTray(new TrayItem(new TrayItemId("3:30"), "Broken", IconPng: garbage));
        var vm = new TrayViewModel(host);
        vm.Start();
        await PumpUntil(() => vm.Items.Count == 1);
        await PumpUntil(() => false);   // let the off-thread decode attempt settle
        var item = vm.Items.Single();

        Assert.Null(item.IconSource);
        Assert.False(item.HasIcon);

        // A later update that DOES decode replaces the placeholder in place.
        host.RaiseUpdated(new TrayItem(new TrayItemId("3:30"), "Broken", IconPng: TestPng.Solid(16, 0, 0, 200)));
        await PumpUntil(() => item.HasIcon);
        Assert.True(item.HasIcon);
        Assert.NotNull(item.IconSource);
    }

    [AvaloniaFact]
    public async Task Limited_to_live_transition_upgrades_the_icon_to_its_full_native_resolution()
    {
        // Reproduces the TRANSITION bevel-qcd9 is about: the helper starts in LIMITED mode (no Screen
        // Recording grant) sending the owning app's small 16x16 fallback icon, then the grant arrives
        // mid-session and the SAME item is re-delivered as a live capture at full native/Retina
        // resolution for its real on-screen bounds (a 22pt item needs 44px at 2x scale).
        //
        // This passes unmodified: TrayItemViewModel.Update always reassigns `_png` and re-decodes via
        // Retint -> TrayIconTint.Process on every call (no cache keyed by item id / bundle id skips a
        // later decode), so the C#/Avalonia layer is NOT where the reported softness lives — it always
        // shows the full resolution of whatever bytes it was last given. That is a real, useful
        // finding (it rules this layer OUT), but per the investigation notes it is not itself "the
        // fix" — the fix landed on the Swift self-test gate (see bevel-qcd9). Kept as a permanent
        // regression guard against this exact shape of bug ever being introduced in this layer.
        var limited = TestPng.Solid(16, 200, 40, 40);   // limited-mode app icon: fixed 16x16
        var live = TestPng.Solid(44, 200, 40, 40);      // live capture: 44x44 = a 22pt item at 2x Retina

        var host = new StubTray(new TrayItem(new TrayItemId("5:50"), "Battery", IconPng: limited,
            IsLive: false, Bounds: new PalRect(0, 0, 22, 22)));
        var vm = new TrayViewModel(host);
        vm.Start();
        await PumpUntil(() => vm.Items.Count == 1 && vm.Items[0].HasIcon);
        var item = vm.Items.Single();
        Assert.False(item.IsLive);
        Assert.Equal(new Avalonia.PixelSize(16, 16), item.IconSource!.PixelSize);

        // The grant arrives mid-session: the SAME item is re-delivered live, at full native resolution.
        host.RaiseUpdated(new TrayItem(new TrayItemId("5:50"), "Battery", IconPng: live, IsLive: true,
            Bounds: new PalRect(0, 0, 22, 22)));
        // IsLive flips before the replacement PNG is decoded on a loaded CI runner; wait for the
        // full-resolution bitmap too, or the assertion races the decode and reads the old 16x16.
        await PumpUntil(() => item.IsLive && item.IconSource?.PixelSize == new Avalonia.PixelSize(44, 44));

        Assert.True(item.IsLive);
        Assert.Equal(new Avalonia.PixelSize(44, 44), item.IconSource!.PixelSize);   // not stuck at 16x16
    }

    [Fact]
    public void Icon_state_summary_names_the_missing_grant_when_nothing_is_live()
    {
        // The one log line that separates "mirroring works" from "the helper has no Screen Recording
        // grant" — both look like app icons (or nothing) in the bar.
        Assert.Null(TrayViewModel.DescribeIconState(total: 0, live: 0, appIcons: 0, placeholders: 0));

        var allLive = TrayViewModel.DescribeIconState(total: 3, live: 3, appIcons: 0, placeholders: 0)!;
        Assert.Contains("3 live capture", allLive);
        Assert.DoesNotContain("Screen Recording", allLive);

        var noneLive = TrayViewModel.DescribeIconState(total: 4, live: 0, appIcons: 3, placeholders: 1)!;
        Assert.Contains("0 live capture", noneLive);
        Assert.Contains("3 app-icon fallback", noneLive);
        Assert.Contains("1 placeholder", noneLive);
        Assert.Contains("Screen Recording grant", noneLive);
        Assert.Contains("dev-sign.sh", noneLive);
    }

    [AvaloniaFact]
    public void SetConsolidated_dedups_unchanged_values()
    {
        // The dedup lives in SetConsolidated itself so BOTH callers (settings poll + live settings)
        // benefit — an unchanged value must not re-fire the native hide (ce-review: maintainability).
        var host = new StubTray();
        var vm = new TrayViewModel(host);

        vm.SetConsolidated(true);
        vm.SetConsolidated(true);    // unchanged — no second native call
        vm.SetConsolidated(false);
        vm.SetConsolidated(false);   // unchanged
        vm.SetConsolidated(true);

        Assert.Equal(new[] { true, false, true }, host.HiddenCalls);
    }

    // bevel-w3jp: the consolidation reflow repoke — adding/removing a real status item shifts its
    // neighbours, so while consolidated the hide must be re-applied (the host recomputes the cover
    // frame from fresh bounds); while not consolidated the reflow must NOT touch the native tray.
    [AvaloniaFact]
    public void Consolidation_is_repoked_when_the_menu_bar_reflows()
    {
        var host = new StubTray(Item("1:10", "Alpha"));
        var vm = new TrayViewModel(host);
        vm.Start();
        Dispatcher.UIThread.RunJobs();

        host.RaiseAdded(Item("2:20", "Beta"));
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(host.HiddenCalls);   // not consolidated → no repoke

        vm.SetConsolidated(true);
        Assert.Equal(new[] { true }, host.HiddenCalls);

        host.RaiseAdded(Item("3:30", "Gamma"));   // reflow while consolidated → repoke the hide
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, host.HiddenCalls.Count);
        Assert.All(host.HiddenCalls, h => Assert.True(h));

        host.RaiseRemoved(Item("3:30", "Gamma"));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, host.HiddenCalls.Count);
    }

    [AvaloniaFact]
    public void Mirrored_bars_share_one_feed_but_have_independent_overflow_and_lifetime()
    {
        var host = new StubTray(Item("1:10", "A"), Item("2:20", "B"));
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var a = new TaskbarViewModel(model, new StartMenuViewModel(model), tray: host);
        using var b = new TaskbarViewModel(model, new StartMenuViewModel(model), tray: host);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, host.Seeds);
        a.Tray.Configure(1, 16);
        b.Tray.Configure(3, 24);
        Assert.Single(a.Tray.OverflowItems);
        Assert.Empty(b.Tray.OverflowItems);
        a.Tray.SetConsolidated(true);
        b.Tray.SetConsolidated(true);
        Assert.Single(host.HiddenCalls);
        a.Dispose();
        host.RaiseAdded(Item("3:30", "C"));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, a.Tray.Items.Count);
        Assert.Equal(3, b.Tray.Items.Count);
        Assert.Equal(2, host.HiddenCalls.Count);
        b.Dispose();
        Assert.Equal(0, host.Subscribers);
    }

    [AvaloniaFact]
    public async Task Stable_policies_survive_new_window_numbers_and_temporary_hiding_expires_across_bars()
    {
        var one = Item("10:7", "Auto");
        var two = Item("11:1", "Priority") with { OwnerBundleId = "org.Example.Status" };
        var three = Item("11:2", "Overflow") with { OwnerBundleId = "org.example.extra" };
        var host = new StubTray(one, two, three);
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var bar = new TaskbarViewModel(model, new StartMenuViewModel(model), tray: host);
        using var second = new TaskbarViewModel(model, new StartMenuViewModel(model), tray: host);
        Dispatcher.UIThread.RunJobs();
        var tray = bar.Tray;
        tray.Configure(1, 16);
        Assert.Equal(one.Id, Assert.Single(tray.VisibleItems).Id);
        Assert.True(await bar.SetTrayModeAsync(null, "org.example.status", TrayVisibility.Priority));
        Assert.Equal(two.Id, Assert.Single(tray.VisibleItems).Id);
        Assert.True(await bar.SetTrayModeAsync(null, "org.example.extra", TrayVisibility.Overflow));
        tray.Configure(8, 16);
        Assert.Equal(three.Id, Assert.Single(tray.OverflowItems).Id);
        var transient = tray.Items.Single(i => i.Id == one.Id);
        Assert.True(await bar.SetTrayModeAsync(transient, null, TrayVisibility.Hidden));
        Assert.DoesNotContain(second.Tray.VisibleItems, i => i.Id == one.Id);
        host.RaiseRemoved(one);
        host.RaiseAdded(one);
        host.RaiseRemoved(two);
        host.RaiseAdded(two with { Id = new("89:6"), Tooltip = "New" });
        Dispatcher.UIThread.RunJobs();
        Assert.False(await bar.SetTrayModeAsync(transient, null, TrayVisibility.Hidden));
        Assert.Equal(["New", "Auto"], tray.VisibleItems.Select(i => i.Tooltip));
        Assert.Contains(second.Tray.VisibleItems, i => i.Id == one.Id);
        Assert.Equal(["org.example.extra=Overflow", "org.example.status=Priority"],
            TrayPolicy.Sanitize(["11:1=Hidden", "org.example.status=2", "org.example.extra=Overflow",
                "com.invalid=automatic", "org.Example.Status=Priority"]));
    }

    [Fact]
    public void Exclusions_support_partial_names_bundle_ids_and_a_bounded_helper_environment()
    {
        Assert.Equal(["Text Editor", "org.example.App", "Graph"],
            TrayPolicy.Exclusions([" Text Editor ", "org.example.App,Graph", "text editor", "", "Nul\0"]));
        Assert.Equal(64, TrayPolicy.Exclusions(Enumerable.Range(0, 100).Select(i => "app" + i).ToArray()).Length);
    }

    private sealed class StubTray : ISystemTrayHost
    {
        private readonly List<TrayItem> _items;
        public StubTray(params TrayItem[] items) => _items = items.ToList();

        public (TrayItemId Id, TrayButton Button, TrayModifiers Modifiers)? LastForward { get; private set; }

        /// <summary>True when the last forward requested single-item reveal (bevel-6fin).</summary>
        public bool Parked { get; private set; }

        public List<bool> HiddenCalls { get; } = new();

        public Capabilities Capabilities => Capabilities.None;
        /// <summary>When set, the initial pull completes only when the gate is set — lets a test fire
        /// stream events while the pull is in flight (bevel-ujx8).</summary>
        public TaskCompletionSource<IReadOnlyList<TrayItem>>? PullGate { get; set; }

        public async ValueTask<IReadOnlyList<TrayItem>> GetItemsAsync(CancellationToken ct = default)
        {
            Seeds++;
            if (PullGate is { } gate) return await gate.Task;
            return _items.ToArray();
        }
        public Task SetNativeTrayHiddenAsync(bool hidden, CancellationToken ct = default)
        {
            HiddenCalls.Add(hidden);
            return Task.CompletedTask;
        }
        /// <summary>When set, forwards await this instead of returning instantly, so tests can hold a
        /// forward in flight (the reveal busy-guard, bevel-6fin).</summary>
        public TaskCompletionSource<bool>? ForwardGate { get; set; }

        public async Task<bool> ForwardClickAsync(TrayItemId id, TrayButton button, TrayModifiers modifiers, bool park = false, CancellationToken ct = default)
        {
            LastForward = (id, button, modifiers);
            Parked = park;
            if (ForwardGate is { } gate) return await gate.Task;
            return true;
        }

        public int Seeds { get; private set; }
        public int Subscribers => ItemAdded?.GetInvocationList().Length ?? 0;
        public event EventHandler<TrayItem>? ItemAdded;
        public event EventHandler<TrayItem>? ItemRemoved;
        public event EventHandler<TrayItem>? ItemUpdated;

        public void RaiseAdded(TrayItem i) => ItemAdded?.Invoke(this, i);
        public void RaiseRemoved(TrayItem i) => ItemRemoved?.Invoke(this, i);
        public void RaiseUpdated(TrayItem i) => ItemUpdated?.Invoke(this, i);
    }
}
