using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Pal.Abstractions;
using Bevel.Taskbar.Components;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// Keyboard-accessibility coverage for the taskbar (bevel-vk4n). The taskbar was entirely
/// keyboard-unreachable: every control was <c>Focusable=False</c> and the window never became key.
/// These tests pin the fix — the key controls are focusable and carry an accessible name, the Start
/// menu takes focus into itself on open, and the window's become-key scope is false at idle and true
/// only while a menu it owns is open (the menu-scoped key-focus model).
///
/// The taskbar UI can't be driven by synthetic OS clicks, so these exercise the real visual tree under
/// the headless Skia backend and assert <see cref="AutomationProperties"/> / <see cref="InputElement.Focusable"/>
/// plus the managed become-key flag directly.
/// </summary>
[Collection("TaskbarTheme")]
public class TaskbarAccessibilityTests
{
    [Fact]
    public void Shortcuts_reject_conflicts_reserved_keys_and_corrupt_preferences()
    {
        var map = new TaskbarShortcuts();
        Assert.NotNull(map.TryAssign(BarAction.Find, Key.F6, KeyModifiers.Shift));
        Assert.NotNull(map.TryAssign(BarAction.Find, Key.F4, KeyModifiers.Alt));
        Assert.NotNull(map.TryAssign(BarAction.Find, Key.R, KeyModifiers.Meta));
        Assert.NotNull(map.TryAssign(BarAction.Find, Key.D1, KeyModifiers.None));
        Assert.NotNull(map.TryAssign(BarAction.Find, Key.C, KeyModifiers.Control));
        Assert.Empty(map.Save());
        Assert.Null(map.TryAssign(BarAction.Find, Key.F9, KeyModifiers.None));
        Assert.Null(map.TryAssign(BarAction.Windows, Key.F, KeyModifiers.Control));
        var restored = new TaskbarShortcuts(map.Save());
        Assert.Equal(BarAction.Find, restored.Match(Key.F9, KeyModifiers.None));
        Assert.Equal(BarAction.Windows, restored.Match(Key.F, KeyModifiers.Control));
        Assert.Empty(new TaskbarShortcuts(["Windows=F6=Shift"]).Save());
        Assert.Empty(new TaskbarShortcuts(["Find=F9=None", "Run=Space=None"]).Save());
    }

    [AvaloniaFact]
    public void Custom_entry_and_tab_traversal_skip_hidden_Start_and_release_the_bar()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        var settings = TestSettings.NoStacks(new BevelSettings
        {
            TaskbarShowStart = false, TaskbarShortcuts = ["Windows=F9=None"]
        });
        view.Initialize(settings);
        var host = new TaskbarWindow { Content = view };
        model.Windows.Add(new TaskItemViewModel(new ForeignWindow(new("31"), "Notes", "app", false, false,
            default), new NoopWindowManager()));
        host.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var task = view.WindowButtonAreaControl.GetVisualDescendants().OfType<TaskButton>().Single();
            void Press(Control target, Key key) =>
                target.RaiseEvent(new KeyEventArgs { Key = key, RoutedEvent = InputElement.KeyDownEvent });
            Press(view, Key.F6);
            Assert.False(host.IsKeyFocusAllowed);
            Press(view, Key.F9);
            Assert.True(task.IsFocused);
            Press(task, Key.Tab);
            Assert.True(view.FindControl<StackPanel>("TrayArea")!.IsKeyboardFocusWithin);
            Press(view, Key.Tab);
            Assert.True(task.IsFocused);
            Press(task, Key.Escape);
            Assert.False(host.IsKeyFocusAllowed);
        }
        finally { host.Close(); }
    }
    [AvaloniaFact]
    public void Keyboard_scope_reaches_last_window_and_clock_and_exits_without_reactivating_a_button()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var manager = new NoopWindowManager();
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        for (int i = 0; i < 20; i++)
            model.Windows.Add(new TaskItemViewModel(new ForeignWindow(new("w" + i), "Window " + i,
                "App", false, false, default), manager) { Width = 140, Opacity = 1 });
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsKeyFocusAllowed);
            view.BeginKeyboard();
            Assert.True(window.IsKeyFocusAllowed);
            var buttons = view.WindowButtonAreaControl.GetVisualDescendants().OfType<TaskButton>().ToArray();
            Assert.Equal(20, buttons.Length);
            Assert.True(buttons[0].IsFocused);
            void Press(Control target, Key key) =>
                target.RaiseEvent(new KeyEventArgs { Key = key, RoutedEvent = InputElement.KeyDownEvent });
            Press(buttons[0], Key.End);
            Assert.True(buttons[19].IsFocused);
            Press(buttons[19], Key.Home);
            Assert.True(buttons[0].IsFocused);
            Press(buttons[0], Key.Escape);
            Assert.False(window.IsKeyFocusAllowed);
            view.BeginKeyboard(true);
            Assert.True(window.IsKeyFocusAllowed);
            Assert.True(view.FindControl<StackPanel>("TrayArea")!.IsKeyboardFocusWithin);
            view.EndKeyboard();
            Assert.False(window.IsKeyFocusAllowed);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("MenuOverview")]
    [InlineData("MenuQuick")]
    [InlineData("MenuActivities")]
    public void A_panel_chosen_just_before_fullscreen_stays_closed_and_releases_focus(string menuItemName)
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        view.Initialize(TestSettings.NoStacks(new BevelSettings()));
        var host = new TaskbarWindow { Content = view };
        host.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var root = view.FindControl<Grid>("RootGrid")!;
            var menu = Assert.IsType<MenuFlyout>(root.ContextFlyout);
            menu.ShowAt(root);
            Assert.Single(menu.Items.OfType<MenuItem>(), i => i.Name == menuItemName)
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();

            host.SetFullscreenSuppressed(true, animate: false);
            Dispatcher.UIThread.RunJobs();
            Assert.False(host.IsVisible);
            Assert.False(host.IsKeyFocusAllowed);
        }
        finally
        {
            host.Close();
            view.Release();
        }
    }

    [AvaloniaTheory]
    [InlineData("MenuOverview")]
    [InlineData("MenuQuick")]
    [InlineData("MenuActivities")]
    public void Taskbar_context_menu_keeps_key_focus_until_the_selected_panel_closes(string menuItemName)
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        using var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        view.Initialize(TestSettings.NoStacks(new BevelSettings()));
        var host = new TaskbarWindow { Content = view };
        host.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var root = view.FindControl<Grid>("RootGrid")!;
            var menu = Assert.IsType<MenuFlyout>(root.ContextFlyout);
            menu.ShowAt(root);
            Assert.True(host.IsKeyFocusAllowed);

            var item = Assert.Single(menu.Items.OfType<MenuItem>(), i => i.Name == menuItemName);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
            Assert.True(host.IsKeyFocusAllowed);

            Dispatcher.UIThread.RunJobs();
            Assert.True(host.IsKeyFocusAllowed);
            view.DismissForFullscreen();
            Assert.False(host.IsKeyFocusAllowed);
        }
        finally
        {
            host.Close();
            view.Release();
        }
    }

    // ── (a) Key controls are focusable and named ─────────────────────────

    [AvaloniaFact]
    public void Start_button_is_focusable_with_an_accessible_name()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var start = view.StartButtonControl;
        Assert.True(start.Focusable);

        // The name must never be empty — it is all a screen reader has to announce. It tracks the
        // configured caption (WCAG 2.5.3 Label in Name: the accessible name contains the visible
        // label), and falls back to the button's FUNCTION when the caption is logo-only, which is
        // exactly when there is no visible label to borrow.
        Assert.Equal(BevelSettings.DefaultStartLabel, AutomationProperties.GetName(start));

        view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings { TaskbarStartLabel = "Go!" }));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Go!", AutomationProperties.GetName(start));

        view.ApplyLiveSettings(TestSettings.NoStacks(new BevelSettings { TaskbarStartLabel = "" }));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Start menu", AutomationProperties.GetName(start));
    }

    [AvaloniaFact]
    public void A_task_button_is_focusable_with_its_window_title_as_the_accessible_name()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var wm = new NoopWindowManager();
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var fw = new ForeignWindow(new ForeignWindowId("w0"), "My Window", "App", false, true, default);
        model.Windows.Add(new TaskItemViewModel(fw, wm) { Width = 150, Opacity = 1 });
        Dispatcher.UIThread.RunJobs();

        var button = view.WindowButtonAreaControl.GetRealizedContainers()
            .Select(c => c as ToggleButton ?? c.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault())
            .FirstOrDefault(b => b is not null);
        Assert.NotNull(button);
        Assert.True(button!.Focusable);
        Assert.Equal("My Window", AutomationProperties.GetName(button));
    }

    [AvaloniaFact]
    public void A_tray_icon_is_focusable_with_its_tooltip_as_the_accessible_name()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var host = new OneItemTray(new TrayItem(new TrayItemId("1:10"), "Wi-Fi"));
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model), tray: host);
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows: 1) { Content = view, Width = 900 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // The focusable, automation-named element is the CELL (icon-or-placeholder, bevel-yduf), not
        // the Image inside it — so an item that has no icon yet is reachable exactly like one that has.
        var cell = window.GetVisualDescendants().OfType<TrayIconCell>()
            .FirstOrDefault(c => c.DataContext is TrayItemViewModel);
        Assert.NotNull(cell);
        Assert.True(cell!.Focusable);
        Assert.Equal("Wi-Fi", AutomationProperties.GetName(cell));
    }

    // ── (b) The Start menu takes focus into itself on open ───────────────

    [AvaloniaFact]
    public async Task Opening_the_start_menu_focuses_an_element_inside_it()
    {
        var placement = new Button();
        var menu = new StartMenu();
        var panel = new StackPanel { Children = { placement, menu } };
        var window = new Window { Content = panel, Width = 500, Height = 300 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        await menu.OpenAsync(placement);
        Dispatcher.UIThread.RunJobs();

        // The Win2000 layout is active by default; its first row is the Programs cascade. OpenAsync must
        // leave focus on it so arrow keys work immediately (avalonia-popup-needs-visual-tree gotcha).
        var programs = menu.FindControl<MenuItem>("ProgramsItem");
        Assert.NotNull(programs);
        Assert.True(programs!.IsFocused, "the Start menu should focus its first item on open");
    }

    // ── (c) Become-key scope: false at idle, true only while a menu is open ─

    [AvaloniaFact]
    public void Taskbar_become_key_is_false_at_idle_and_true_only_while_a_menu_is_open()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // Idle: the taskbar must not be allowed to steal key focus.
        Assert.False(window.IsKeyFocusAllowed);

        // Open the Start menu via the real click path — the popup's Opened drives the menu scope.
        view.StartButtonControl.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.IsKeyFocusAllowed);

        // Close it again — key focus scope drops back to idle.
        view.StartButtonControl.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.False(window.IsKeyFocusAllowed);
    }


    // ── Handback is evidence-based, not call-site-opt-out (bevel-hx63) ────
    // The menu-close handback re-activates the app that was frontmost when the menu opened. It used to
    // fire unconditionally, so correctness depended on EVERY call site that activates a foreign window
    // remembering to call CancelKeyFocusHandback first. The group-flyout row did; the plain task-button
    // ActivateCommand did not — so "Start menu open → click a task button" light-dismissed Start and the
    // handback re-raised the previously-frontmost app (Terminal) back over the just-activated one (Arc),
    // with IgnoringOtherApps beating the helper's bare activate(). The decision now reads the live
    // frontmost app instead of trusting the call site.

    [Theory]
    // prior, frontmost, own, expected
    [InlineData(501, 501, 999, true)]   // prior app still frontmost → handback is a harmless no-op, keep it
    [InlineData(501, 999, 999, true)]   // only WE took front (menu became key) → restore the user's app
    [InlineData(501, 0, 999, true)]     // frontmost unknown → preserve the classic restore behaviour
    [InlineData(501, 777, 999, false)]  // a THIRD app is frontmost → we activated it; never stomp it
    [InlineData(0, 777, 999, false)]    // nothing captured / explicitly cancelled → nothing to hand back
    public void Key_focus_handback_only_runs_when_no_other_app_took_the_foreground(
        int priorAppPid, int frontmostPid, int ownPid, bool expected)
    {
        Assert.Equal(expected, TaskbarWindow.ShouldHandBackKeyFocus(priorAppPid, frontmostPid, ownPid));
    }

    // ── Every component slot is reachable by name (bevel-aqr7) ───────────

    /// <summary>
    /// bevel-aqr7: every component slot must be reachable by name, surfaces and inert placeholders
    /// included — a failed component that is invisible to a screen reader is worse than a visible gap.
    ///
    /// <para>fix-wave items 4 and 6 (whole-branch review Findings 4 and 9): this used to read
    /// <c>AutomationProperties.GetName(inert.Content)</c>, i.e. the attached property the previous
    /// line had just set — so ANY placeholder shape passed it, including the bare <c>Border</c> whose
    /// <c>NoneAutomationPeer</c> reported <c>ctrl=None isControl=False isContent=False</c> and was
    /// therefore filtered straight out of UIA's control and content views. It now asserts what a
    /// screen reader actually sees: the real peer's role, name, and membership of both views.</para>
    /// </summary>
    [AvaloniaFact]
    public void Every_component_slot_exposes_an_automation_name_and_role_through_its_peer()
    {
        var inert = ComponentSlot.Inert(
            new ComponentInstance("x", "com.example.absent", new Dictionary<string, string>(), true),
            "not installed");

        var inertPeer = ControlAutomationPeer.CreatePeerForElement(inert.Content);
        Assert.NotNull(inertPeer);
        Assert.False(string.IsNullOrWhiteSpace(inertPeer!.GetName()));
        // The three that were wrong: a placeholder nobody can discover defeats its own purpose.
        Assert.NotEqual(AutomationControlType.None, inertPeer.GetAutomationControlType());
        Assert.True(inertPeer.IsControlElement(), "filtered out of UIA's control view");
        Assert.True(inertPeer.IsContentElement(), "filtered out of UIA's content view");

        var host = new SurfaceHost(new SurfaceOwnership());
        var surface = host.CreateView(
            new SurfacePrimitive("face", 16, 16, "Clock face", "Image"), "inst-a");
        var surfacePeer = ControlAutomationPeer.CreatePeerForElement(surface);
        Assert.NotNull(surfacePeer);
        Assert.Equal("Clock face", surfacePeer!.GetName());
        Assert.Equal(AutomationControlType.Image, surfacePeer.GetAutomationControlType());
    }

    /// <summary>
    /// Whole-branch review Fix 8: when the type resolves (a failed-to-start, hung or quarantined
    /// component — as opposed to a genuinely uninstalled one), the Inert slot's automation name must
    /// announce the manifest's <c>DisplayName</c>, not the raw <c>TypeId</c>. A reverse-DNS string
    /// like <c>com.example.widget</c> is not something a screen reader should read aloud.
    /// </summary>
    [AvaloniaFact]
    public void An_inert_slot_announces_the_manifest_display_name_when_the_type_resolves()
    {
        var type = StackComponentManifest.Create();
        var inert = ComponentSlot.Inert(
            new ComponentInstance("x", type.Id, new Dictionary<string, string>(), true),
            "stopped responding", type);

        var name = AutomationProperties.GetName(inert.Content);
        Assert.Contains(type.DisplayName, name);
        Assert.DoesNotContain(type.Id, name);
    }

    // ── A component's own accessible name and tooltip (Task 2, bevel-k3pr) ──
    // ComponentSlot.Live used to set the automation name to type.DisplayName unconditionally, so
    // every stack instance announced as "Folder stack" regardless of which folder it showed — the
    // exact P0 defect bevel-k3pr named. ComponentState.AccessibleName/Tooltip are explicit optional
    // members (stacks-switchover contract decision 2), not reserved keys inside Values.

    [AvaloniaFact]
    public void A_live_slot_announces_the_components_own_published_accessible_name()
    {
        var type = StackComponentManifest.Create();
        var inst = new ComponentInstance("x", type.Id, new Dictionary<string, string>(), true);
        var state = new ComponentState(inst.InstanceId, new Dictionary<string, string>(), Inert: false,
            AccessibleName: "Downloads");

        var slot = ComponentSlot.Live(inst, type, state, ComponentSizing.Content, glyphSize: 16, _ => { });

        Assert.Equal("Downloads", AutomationProperties.GetName(slot.Content));
    }

    /// <summary>
    /// Review Focus 4: with no AccessibleName published, the slot must fall back to the manifest's
    /// DisplayName — never empty, never the raw reverse-DNS TypeId, for the identical reason
    /// <see cref="ComponentSlot.Inert"/>'s own fallback does (a screen reader should not read
    /// <c>run.bevel.stack</c> aloud). Unlike Inert's case, the manifest here is ALWAYS resolved
    /// (Live is only ever called with one), so there is no further fallback to the raw id.
    /// </summary>
    [AvaloniaFact]
    public void A_live_slot_falls_back_to_the_manifest_display_name_when_no_accessible_name_is_published()
    {
        var type = StackComponentManifest.Create();
        var inst = new ComponentInstance("x", type.Id, new Dictionary<string, string>(), true);
        var state = new ComponentState(inst.InstanceId, new Dictionary<string, string>(), Inert: false);

        var slot = ComponentSlot.Live(inst, type, state, ComponentSizing.Content, glyphSize: 16, _ => { });

        var name = AutomationProperties.GetName(slot.Content);
        Assert.False(string.IsNullOrEmpty(name));
        Assert.Equal(type.DisplayName, name);
        Assert.DoesNotContain(type.Id, name);
    }

    [AvaloniaFact]
    public void A_live_slots_tooltip_follows_the_published_tooltip_and_is_absent_when_unpublished()
    {
        var type = StackComponentManifest.Create();
        var inst = new ComponentInstance("x", type.Id, new Dictionary<string, string>(), true);

        var published = new ComponentState(inst.InstanceId, new Dictionary<string, string>(), Inert: false,
            Tooltip: "/Users/x/Downloads");
        var withTooltip = ComponentSlot.Live(inst, type, published, ComponentSizing.Content, 16, _ => { });
        Assert.Equal("/Users/x/Downloads", ToolTip.GetTip(withTooltip.Content));

        // Absent, not an empty bubble: no Tooltip property was ever set.
        var unpublished = new ComponentState(inst.InstanceId, new Dictionary<string, string>(), Inert: false);
        var withoutTooltip = ComponentSlot.Live(inst, type, unpublished, ComponentSizing.Content, 16, _ => { });
        Assert.Null(ToolTip.GetTip(withoutTooltip.Content));
    }

    /// <summary>
    /// Depends on Task 1's live-state plumbing. A LATER publish must be able to rename an
    /// already-live slot and change its tooltip — the case a folder stack actually relies on when
    /// the user renames its folder while the bar is running. Driven through
    /// <see cref="ComponentBarHost"/>'s production entry point (ApplyAsync + a real StateChanged
    /// publish from a channel double), not by calling ComponentSlot.ApplyIdentity directly — mirrors
    /// ComponentLiveStateTests' pattern for the same reason: it proves the host's routing, not just
    /// the helper method.
    /// </summary>
    [AvaloniaFact]
    public async Task A_later_publish_renames_an_already_live_slot_and_updates_its_tooltip()
    {
        var type = StackComponentManifest.Create();
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        IdentityChannel? channel = null;
        registry.Register(type, _ => channel = new IdentityChannel());
        var geometry = new BarGeometry(1);
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => geometry);
        var inst = new ComponentInstance(ComponentInstance.NewId(), type.Id, new Dictionary<string, string>(), true);

        await host.ApplyAsync(new[] { inst }, CancellationToken.None);
        var slot = host.Slots.Single();

        // THE TAB STOP, not only the host container (fix round 3). The host is deliberately not
        // focusable, so asserting on it alone measured the one element a user can never reach —
        // measured, a rename updated the host to "Archive" while the button a user actually lands on
        // still announced "Downloads". Every assertion below is made on BOTH.
        var tabStop = Assert.Single(
            slot.Content.GetSelfAndLogicalDescendants().OfType<Control>().Where(c => c.Focusable));

        Assert.Equal(type.DisplayName, AutomationProperties.GetName(slot.Content));
        Assert.Equal(type.DisplayName, AutomationProperties.GetName(tabStop));
        Assert.Null(ToolTip.GetTip(slot.Content));
        Assert.Null(ToolTip.GetTip(tabStop));

        channel!.Raise(new ComponentState(inst.InstanceId, new Dictionary<string, string>(), Inert: false,
            AccessibleName: "Downloads", Tooltip: "/Users/x/Downloads"));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("Downloads", AutomationProperties.GetName(slot.Content));
        Assert.Equal("Downloads", AutomationProperties.GetName(tabStop));
        Assert.Equal("/Users/x/Downloads", ToolTip.GetTip(slot.Content));
        Assert.Equal("/Users/x/Downloads", ToolTip.GetTip(tabStop));
        Assert.Same(slot, host.Slots.Single());   // still the same ComponentSlot — no rebuild

        // A SECOND rename: the case that actually failed. The first publish could set a name on an
        // unnamed control; renaming needs the slot to know which names are its own to overwrite.
        channel!.Raise(new ComponentState(inst.InstanceId, new Dictionary<string, string>(), Inert: false,
            AccessibleName: "Archive", Tooltip: "/Users/x/Archive"));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("Archive", AutomationProperties.GetName(slot.Content));
        Assert.Equal("Archive", AutomationProperties.GetName(tabStop));
        Assert.Equal("/Users/x/Archive", ToolTip.GetTip(tabStop));

        // A later publish that stops sending AccessibleName falls back to the manifest DisplayName
        // again, rather than freezing on whatever name was announced first.
        channel!.Raise(new ComponentState(inst.InstanceId, new Dictionary<string, string>(), Inert: false));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(type.DisplayName, AutomationProperties.GetName(slot.Content));
        Assert.Equal(type.DisplayName, AutomationProperties.GetName(tabStop));
        Assert.Null(ToolTip.GetTip(slot.Content));
        Assert.Null(ToolTip.GetTip(tabStop));

        // The cue keeps the name its OWN primitive supplied through every one of those renames —
        // the thing the "only where unnamed" rule was protecting, which the marker must preserve.
        var cue = Assert.Single(
            slot.Content.GetSelfAndLogicalDescendants().OfType<ContentControl>()
                .Where(c => AutomationProperties.GetName(c) == "New items"));
        Assert.NotNull(cue);
    }

    /// <summary>A channel whose only job is to let a test publish an arbitrary ComponentState after
    /// connect — mirrors ComponentLiveStateTests.StateChannel, kept local to this file's own test.</summary>
    private sealed class IdentityChannel : IComponentChannel
    {
        public event Action<ComponentState>? StateChanged;
#pragma warning disable CS0067 // never raised by this double
        public event Action<SurfaceFrame>? FrameReady;
#pragma warning restore CS0067
        public Task<ComponentState> ConnectAsync(ComponentInstance i, CancellationToken ct)
            => Task.FromResult(new ComponentState(i.InstanceId, new Dictionary<string, string>(), Inert: false));
        public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, double scale, CancellationToken ct)
            => Task.CompletedTask;
#pragma warning disable CS0067   // Task 6b: this double never asks the bar for anything
        public event Action<ComponentRequest>? RequestReceived;
#pragma warning restore CS0067
        public Task AssignSurfaceAsync(SurfaceAssignment assignment, CancellationToken ct)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Raise(ComponentState state) => StateChanged?.Invoke(state);
    }

    // ── Test doubles ─────────────────────────────────────────────────────

    /// <summary>Tray host exposing a single item, so the view realizes exactly one tray Image.</summary>
    private sealed class OneItemTray : ISystemTrayHost
    {
        private readonly TrayItem _item;
        public OneItemTray(TrayItem item) => _item = item;
        public Capabilities Capabilities => Capabilities.None;
        public ValueTask<IReadOnlyList<TrayItem>> GetItemsAsync(CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<TrayItem>>(new[] { _item });
        public Task SetNativeTrayHiddenAsync(bool hidden, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> ForwardClickAsync(TrayItemId id, TrayButton button, TrayModifiers modifiers, bool park = false, CancellationToken ct = default)
            => Task.FromResult(true);
        public event EventHandler<TrayItem>? ItemAdded { add { } remove { } }
        public event EventHandler<TrayItem>? ItemRemoved { add { } remove { } }
        public event EventHandler<TrayItem>? ItemUpdated { add { } remove { } }
    }

    // ── bevel-psro: type-ahead on the task-button strip ────────────────

    private static ToggleButton? FindToggle(Control c)
        => c as ToggleButton ?? c.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault();

    [AvaloniaFact]
    public void Typing_on_the_strip_in_menu_scope_focuses_the_matching_task_button()
    {
        using var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var wm = new NoopWindowManager();
        var view = new TaskbarView { DataContext = vm };
        view.Initialize(TestSettings.NoStacks(new BevelSettings
        {
            TaskbarButtonWidth = 150,
            TaskbarGrouping = TaskbarGroupingMode.Never,
        }));
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        foreach (var (id, title, app) in new[] { ("a", "Alpha", "com.a"), ("b", "Beta", "com.b"), ("c", "Calendar", "com.c") })
            model.Windows.Add(new TaskItemViewModel(
                new ForeignWindow(new ForeignWindowId(id), title, app, false, false, default), wm)
            { Width = 150, Opacity = 1 });
        Dispatcher.UIThread.RunJobs();

        List<ToggleButton> Buttons() => view.WindowButtonAreaControl.GetRealizedContainers()
            .Select(FindToggle).OfType<ToggleButton>().ToList();
        void Type(string text) => view.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = text,
            Source = view,
        });

        // At idle (no menu-scoped key focus) typing on the strip does nothing.
        Type("c");
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(Buttons(), b => b.IsFocused);

        // In menu scope with no Start menu open, typing jumps focus to the match after the current button.
        view.EnterMenuScope();
        var beta = Buttons().Single(b => (b.DataContext as TaskItemViewModel)?.Title == "Beta");
        beta.Focus();
        Dispatcher.UIThread.RunJobs();
        Assert.True(beta.IsFocused);

        Type("c");
        Dispatcher.UIThread.RunJobs();
        var focused = Buttons().Single(b => b.IsFocused);
        Assert.Equal("Calendar", (focused.DataContext as TaskItemViewModel)?.Title);
        window.Close();
    }

    private sealed class NoopWindowManager : TestWindowManager
    {
        public NoopWindowManager() => Capabilities = RepositionCapable;
    }
}
