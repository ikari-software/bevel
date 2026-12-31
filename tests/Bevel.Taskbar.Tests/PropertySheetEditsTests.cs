using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

[Collection("TaskbarTheme")]
public class PropertySheetEditsTests
{
    [Fact]
    public async Task Cancel_preserves_newer_pin_and_toolbar_order_and_independent_changes()
    {
        using var root = new Scratch();
        using var settings = new SettingsService(root.Path);
        await settings.LoadAsync();
        var edits = new PropertySheetEdits();
        string slot = TaskbarLaunchKeys.Catalog(@"C:\Apps\Word.lnk");
        await settings.UpdateAsync(s =>
        {
            s.TaskbarRows = 1;
            TaskbarLayout.SetStacks(s, []);
            ToolbarEditor.Add(s, TaskbarComponentTypes.Location);
        });
        await edits.EditAsync(settings, s =>
        {
            s.TaskbarRows = 3;
            s.TaskbarAutoHide = true;
            TaskbarLaunchKeys.Write(s, [slot, "org.example.editor"]);
            ToolbarEditor.Add(s, TaskbarComponentTypes.Spacer);
        });
        await settings.UpdateAsync(s =>
        {
            s.TaskbarRows = 2;
            s.FilerHistory = [Path.Join(root.Path, "Files")];
            TaskbarLaunchKeys.Write(s, ["org.example.editor", slot]);
            var spacer = ToolbarEditor.Entries(s).Single(i => i.TypeId == TaskbarComponentTypes.Spacer);
            ToolbarEditor.Move(s, spacer.InstanceId, -1);
        });
        // Taking over a peer value and editing it twice should return to that peer value.
        await edits.EditAsync(settings, s => s.TaskbarRows = 4);
        await edits.EditAsync(settings, s => s.TaskbarRows = 3);
        await edits.FinishAsync(settings, cancel: true);
        Assert.Equal(2, settings.Current.TaskbarRows);
        Assert.False(settings.Current.TaskbarAutoHide);
        Assert.Equal([Path.Join(root.Path, "Files")], settings.Current.FilerHistory);
        Assert.Equal(["org.example.editor", slot], TaskbarLaunchKeys.Read(settings.Current));
        Assert.Equal([TaskbarComponentTypes.Spacer, TaskbarComponentTypes.Location],
            ToolbarEditor.Entries(settings.Current).Select(t => t.TypeId));
        await edits.EditAsync(settings, s => s.TaskbarRows = 1);
        await edits.FinishAsync(settings, cancel: false);
        await edits.EditAsync(settings, s => s.TaskbarRows = 4);
        await edits.FinishAsync(settings, cancel: true);
        Assert.Equal(1, settings.Current.TaskbarRows);
    }

    [AvaloniaFact]
    public async Task Settings_can_pin_a_catalog_app_move_it_and_remove_an_uninstalled_pin()
    {
        using var root = new Scratch();
        using var settings = new SettingsService(root.Path);
        await settings.LoadAsync();
        string stale = TaskbarLaunchKeys.Catalog("Missing");
        string added = TaskbarLaunchKeys.Catalog("org.example.editor");
        await settings.UpdateAsync(s => TaskbarLaunchKeys.Write(s, [stale]));
        using var model = new ShellModel(null, new StubAppEnvironment(
            new InstalledApp("org.example.editor", "Editor", null)), null, usage: TestUsage.Scratch());
        model.StartProgramsAsync();
        Settle.Until(() => model.Programs.Count == 1, "installed apps");
        using var bar = new TaskbarViewModel(model, new StartMenuViewModel(model), settings: settings);
        var win = new OnboardingWindow(settings) { Width = 470, Height = 500 };
        win.SetToolbarPrograms(model, bar);
        win.Show();
        try
        {
            var tabs = win.GetVisualDescendants().OfType<TabControl>().First();
            tabs.SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            var pins = win.FindControl<ListBox>("PinsList")!;
            Button Control(string name) => win.FindControl<Button>(name)!;
            void Click(string name)
            {
                var button = Control(name);
                Assert.True(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, name);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }

            Assert.Contains("unavailable", pins.Items[0]!.ToString());
            Click("AddPin");
            Settle.Until(() => pins.SelectedIndex == 1 && Control("PinEarlier").IsEnabled, "new pin");
            Assert.Equal([stale, added], bar.PinnedApps);
            Click("PinEarlier");
            Settle.Until(() => pins.SelectedIndex == 0 && Control("PinLater").IsEnabled, "pin order");
            Assert.Equal([added, stale], bar.PinnedApps);
            Assert.True(settings.Current.TaskbarAnchorPins);
            Click("ApplyBtn");
            pins.SelectedIndex = 1;
            Click("Unpin");
            Settle.Until(() => pins.Items.Count == 1 && bar.PinnedApps.Count == 1, "remove unavailable app");
            Assert.Equal([added], bar.PinnedApps);
            Click("CancelBtn");
            Settle.Until(() => !win.IsVisible && bar.PinnedApps.Count == 2, "cancel pending edits");
            Assert.Equal([added, stale], bar.PinnedApps);
        }
        finally { if (win.IsVisible) win.Close(); }
    }

    [AvaloniaFact]
    public async Task Trying_the_2020_arrangement_updates_the_sheet_and_undo_restores_a_custom_caption()
    {
        using var root = new Scratch();
        using var settings = new SettingsService(root.Path);
        await settings.LoadAsync();
        await settings.UpdateAsync(s => { s.TaskbarStartLabel = "Go"; s.TaskbarButtonSize = TaskbarButtonSize.Small; });
        var win = new OnboardingWindow(settings) { Width = 470, Height = 500 };
        win.Show();
        try
        {
            win.GetVisualDescendants().OfType<TabControl>().First().SelectedItem =
                win.GetLogicalDescendants().OfType<TabItem>().Single(t => Equals(t.Header, "Behavior"));
            Dispatcher.UIThread.RunJobs();
            T Control<T>(string name) where T : Control => win.FindControl<T>(name)!;
            void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Control<ComboBox>("ArrangementCombo").SelectedItem = "2020";
            Click("TryArrangement");
            Settle.Until(() => Control<Button>("UndoArrangement").IsEnabled, "arrangement applied");
            Assert.Equal(TaskbarButtonSize.Big, settings.Current.TaskbarButtonSize);
            Assert.Equal("", settings.Current.TaskbarStartLabel);
            Assert.Equal((int)TaskbarButtonSize.Big, Control<ComboBox>("ButtonSizeCombo").SelectedIndex);
            Assert.Equal("", Control<TextBox>("StartLabelBox").Text ?? "");
            Assert.True(Control<CheckBox>("StartBesideCheck") is { IsChecked: true, IsEnabled: true });

            Click("UndoArrangement");
            Settle.Until(() => settings.Current.TaskbarStartLabel == "Go" &&
                Control<TextBox>("StartLabelBox").Text == "Go", "arrangement undone");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(TaskbarButtonSize.Small, settings.Current.TaskbarButtonSize);
            Assert.Equal(TaskbarButtonLabels.Auto, settings.Current.TaskbarButtonLabels);
            Assert.False(Control<Button>("UndoArrangement").IsEnabled);
            Assert.True(Control<CheckBox>("StartBesideCheck") is { IsChecked: false, IsEnabled: false });
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Undoing_presets_keeps_what_the_user_changed_between_them()
    {
        using var root = new Scratch();
        using var settings = new SettingsService(root.Path);
        await settings.LoadAsync();
        await settings.UpdateAsync(s => { s.TaskbarStartLabel = ""; s.TaskbarButtonSize = TaskbarButtonSize.Small; });
        var win = new OnboardingWindow(settings) { Width = 470, Height = 500 };
        win.Show();
        try
        {
            win.GetVisualDescendants().OfType<TabControl>().First().SelectedItem =
                win.GetLogicalDescendants().OfType<TabItem>().Single(t => Equals(t.Header, "Behavior"));
            Dispatcher.UIThread.RunJobs();
            T Control<T>(string name) where T : Control => win.FindControl<T>(name)!;
            void Try(string? preset)
            {
                if (preset != null) Control<ComboBox>("ArrangementCombo").SelectedItem = preset;
                Control<Button>(preset != null ? "TryArrangement" : "UndoArrangement").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Settle.Until(() => Control<Button>("TryArrangement").IsEnabled &&
                    Control<Button>("UndoArrangement").IsEnabled == (preset != null), preset ?? "undo");
            }

            Try("Classic");
            Assert.Equal(BevelSettings.DefaultStartLabel, settings.Current.TaskbarStartLabel);
            Try(null);
            Assert.Equal("", settings.Current.TaskbarStartLabel);   // the logo-only Start comes back

            Try("Classic");
            Control<TextBox>("StartLabelBox").Text = "Go";
            Control<Slider>("RowsSlider").Value = 2;
            Settle.Until(() => settings.Current is { TaskbarStartLabel: "Go", TaskbarRows: 2 }, "edits between presets");
            Try("Grouped");
            Assert.Equal(1, settings.Current.TaskbarRows);
            Try(null);
            Assert.Equal("Go", settings.Current.TaskbarStartLabel);
            Assert.Equal(2, settings.Current.TaskbarRows);
            Assert.Equal(TaskbarButtonSize.Small, settings.Current.TaskbarButtonSize);
        }
        finally { win.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(TaskbarAlignment.Leading, false)]
    [InlineData(TaskbarAlignment.Center, true)]
    [InlineData(TaskbarAlignment.Trailing, true)]
    public async Task Start_beside_the_buttons_is_offered_only_where_it_does_something(TaskbarAlignment alignment, bool offered)
    {
        using var root = new Scratch();
        using var settings = new SettingsService(root.Path);
        await settings.LoadAsync();
        await settings.UpdateAsync(s => s.TaskbarAlignment = alignment);
        var win = new OnboardingWindow(settings) { Width = 470, Height = 500 };
        win.Show();
        try
        {
            var check = win.FindControl<CheckBox>("StartBesideCheck")!;
            Assert.Equal(offered, check.IsEnabled);
            check.IsChecked = true;
            Settle.Until(() => settings.Current.TaskbarStartBesideButtons, "saved");
            win.FindControl<Button>("CancelBtn")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle.Until(() => !win.IsVisible && !settings.Current.TaskbarStartBesideButtons, "cancelled");
        }
        finally { if (win.IsVisible) win.Close(); }
    }

    [AvaloniaFact]
    public async Task Removing_a_stack_after_a_peer_edit_rechecks_identity_and_lock()
    {
        using var root = new Scratch();
        using var settings = new SettingsService(root.Path);
        await settings.LoadAsync();
        string a = Path.Join(root.Path, "A"), b = Path.Join(root.Path, "B"), c = Path.Join(root.Path, "C");
        await settings.UpdateAsync(s => TaskbarLayout.SetStacks(s, [a, b]));
        var win = new OnboardingWindow(settings);
        win.Show();
        try
        {
            win.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 6;
            Dispatcher.UIThread.RunJobs();
            var list = win.FindControl<ListBox>("StacksList")!;
            var remove = win.FindControl<Button>("StackRemoveButton")!;
            list.SelectedIndex = 1;
            // Deliberately keep the local UI stale. The last row now sits at a new index.
            await settings.UpdateAsync(s => TaskbarLayout.SetStacks(s, [c, a, b]));
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle.Until(() => list.Items.Count == 2 && list.Items[0] as string == c, "remove the selected stack");
            Assert.Equal([c, a], settings.Current.TaskbarStacks);
            list.SelectedIndex = 0;
            await settings.UpdateAsync(s => s.TaskbarLocked = true);
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle.Until(() => !remove.IsEnabled, "lock refreshed");
            Assert.Equal([c, a], settings.Current.TaskbarStacks);
        }
        finally { win.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Opening_Appearance_and_editing_only_opacity_keep_the_theme_font_default(bool editOpacity)
    {
        using var root = new Scratch();
        using var settings = new SettingsService(root.Path);
        await settings.LoadAsync();
        int version = settings.Version;
        Assert.Equal(0, settings.Current.TaskbarFontSize);
        var win = new OnboardingWindow(settings) { Width = 470, Height = 500 };
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            var tabs = win.GetVisualDescendants().OfType<TabControl>().First();
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => t.Header as string == "Appearance");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(11, win.FontSizeSlider.Value);
            if (editOpacity) win.OpacitySlider.Value = 75;
            win.OkBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle.Until(() => !win.IsVisible, "flush the property sheet");
            Assert.Equal(0, settings.Current.TaskbarFontSize);
            Assert.Equal(editOpacity ? 75 : 100, settings.Current.TaskbarOpacity);
            if (!editOpacity) Assert.Equal(version, settings.Version);
            Assert.True(string.IsNullOrEmpty(win.SaveStatus.Text), win.SaveStatus.Text);
        }
        finally { if (win.IsVisible) win.Close(); }
    }

    [AvaloniaFact]
    public async Task Appearance_and_Start_text_edits_do_not_overwrite_newer_values_of_adjacent_settings()
    {
        using var root = new Scratch();
        using var settings = new SettingsService(root.Path);
        await settings.LoadAsync();
        var win = new OnboardingWindow(settings) { Width = 470, Height = 500 };
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            await settings.UpdateAsync(s => { s.TaskbarOpacity = 72; s.TaskbarShowStart = false; });
            win.StartLabelBox.Text = "Launch";
            win.BgColorBox.Text = "#243356";
            win.FontSizeSlider.Value = 13;
            win.OkBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle.Until(() => !win.IsVisible, "finish queued settings edits");
            Assert.Equal(13, settings.Current.TaskbarFontSize);
            Assert.Equal(72, settings.Current.TaskbarOpacity);
            Assert.Equal("#243356", settings.Current.TaskbarBackgroundColor);
            Assert.False(settings.Current.TaskbarShowStart);
            Assert.Equal("Launch", settings.Current.TaskbarStartLabel);
        }
        finally { if (win.IsVisible) win.Close(); }
    }

    private sealed class Scratch : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("bevel-properties-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
