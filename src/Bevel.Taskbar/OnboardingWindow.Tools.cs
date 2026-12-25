using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Components;
using static Bevel.Core.Components.TaskbarComponentTypes;

namespace Bevel.Taskbar;

public partial class OnboardingWindow
{
    private ShellModel? _catalog;
    private ComponentInstance[] _tools = [];
    private ProgramItemViewModel[] _programs = [];

    public void SetToolbarPrograms(ShellModel catalog, TaskbarViewModel? taskbar = null)
    {
        _catalog = catalog;
        _pinBar = taskbar;
        PinSection.IsVisible = taskbar != null;
        catalog.CatalogChanged += RefreshPrograms;
        Closed += (_, _) => catalog.CatalogChanged -= RefreshPrograms;
        RefreshPrograms();
    }

    internal void RefreshPrograms()
    {
        string? tool = _programs.ElementAtOrDefault(ToolPrograms.SelectedIndex)?.CatalogKey;
        string? pin = _programs.ElementAtOrDefault(PinPrograms.SelectedIndex)?.CatalogKey;
        _programs = _catalog?.Programs.OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray() ?? [];
        var labels = _programs.Select(AppTitle).ToArray();
        ToolPrograms.ItemsSource = labels;
        PinPrograms.ItemsSource = labels;
        // Never swap a chosen app that has gone for another one.
        int Find(string? key) => key != null ? Array.FindIndex(_programs, p => p.CatalogKey == key) : labels.Length == 0 ? -1 : 0;
        PinPrograms.SelectedIndex = Find(pin);
        RefreshPinList();
        ToolPrograms.SelectedIndex = Find(tool);
        RefreshTools();
    }

    private void WireTools()
    {
        WirePinEditor();
        ToolKind.SelectionChanged += (_, _) => UpdateToolButtons();
        ToolPrograms.SelectionChanged += (_, _) => UpdateToolButtons();
        ToolsList.SelectionChanged += (_, _) => UpdateToolButtons();
        MoveWithKeys(ToolsList, MoveTool);
        ToolUrl.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;   // Enter adds the link instead of closing the dialog
            if (ToolAdd.IsEnabled) await AddTool();
        };
        ToolEarlier.Click += async (_, _) => await MoveTool(-1);
        ToolLater.Click += async (_, _) => await MoveTool(1);
        ToolAdd.Click += async (_, _) => await AddTool();
        ToolRemove.Click += async (_, _) =>
        {
            if (_tools.ElementAtOrDefault(ToolsList.SelectedIndex) is not { } entry) return;
            await PersistAndApply(s => ToolbarEditor.Remove(s, entry.InstanceId));
            RefreshStacksList();
        };
        ToolReset.Click += async (_, _) =>
        {
            await PersistAndApply(ToolbarEditor.Reset);
            RefreshStacksList();
        };
    }

    private async Task MoveTool(int delta)
    {
        if (_tools.ElementAtOrDefault(ToolsList.SelectedIndex) is not { } entry) return;
        await PersistAndApply(s => ToolbarEditor.Move(s, entry.InstanceId, delta));
        RefreshStacksList();
        ToolsList.SelectedIndex = Array.FindIndex(_tools, i => i.InstanceId == entry.InstanceId);
    }

    private async Task AddTool()
    {
        string[] types = [QuickLaunch, Folder, Folder, WebLink, TaskbarComponentTypes.Location, Spacer, Status, Activity];
        int choice = ToolKind.SelectedIndex;
        if (choice < 0 || !ToolbarEditor.CanEdit(_settings.Current)) return;
        var target = "";
        if (choice == 0) target = _programs.ElementAtOrDefault(ToolPrograms.SelectedIndex)?.CatalogKey ?? "";
        if (choice == 1)
        {
            var folder = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                { Title = "Add folder toolbar", AllowMultiple = false });
            if (folder.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
            target = path;
        }
        if (choice == 2) target = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolderOption.DoNotVerify);
        if (choice == 3)
        {
            if (ToolbarEditor.WebAddress(ToolUrl.Text?.Trim() ?? "") is not { } address)
            {
                ToolMessage.Text = "Enter a complete HTTP or HTTPS address without credentials.";
                return;
            }
            target = address.AbsoluteUri;
        }
        bool added = false;
        await PersistAndApply(s => added = ToolbarEditor.Add(s, types[choice], target));
        RefreshStacksList();
        if (!added) ToolMessage.Text = "Check that the item is available, the taskbar is unlocked and there’s room.";
    }

    private void RefreshTools()
    {
        var settings = _settings.Current;
        string? selected = _tools.ElementAtOrDefault(ToolsList.SelectedIndex)?.InstanceId;
        _tools = ToolbarEditor.Entries(settings);
        ToolsList.ItemsSource = _tools.Select(i =>
        {
            string target = i.Settings.GetValueOrDefault("target", "");
            return i.TypeId switch
            {
                QuickLaunch => "Quick Launch · " + (_catalog?.ResolveCatalog(target)?.DisplayName ?? "App unavailable"),
                Folder => "Folder · " + target,
                Stack => "Stack · " + i.Settings.GetValueOrDefault("folder"),
                WebLink => "Link · " + target,
                TaskbarComponentTypes.Location => "Address field",
                Status => "Quick settings",
                Activity => "Activity and quiet mode",
                _ => "Spacer"
            };
        }).ToArray();
        if (selected != null) ToolsList.SelectedIndex = Array.FindIndex(_tools, t => t.InstanceId == selected);
        ToolMessage.Text = settings.TaskbarLocked ? "Unlock the taskbar to edit toolbars." : "";
        UpdateToolButtons();
    }

    private void UpdateToolButtons()
    {
        int index = ToolsList.SelectedIndex;
        bool editable = ToolbarEditor.CanEdit(_settings.Current);
        var selected = _tools.ElementAtOrDefault(index);
        bool Neighbor(int delta) => selected != null && _tools.ElementAtOrDefault(index + delta) is { } next &&
            TaskbarLayout.Notification(next.TypeId) == TaskbarLayout.Notification(selected.TypeId);
        ToolPrograms.IsVisible = ToolKind.SelectedIndex == 0;
        ToolUrl.IsVisible = ToolKind.SelectedIndex == 3;
        ToolAdd.IsEnabled = editable && _tools.Length < TaskbarLayout.MaxTools &&
            (!ToolPrograms.IsVisible || ToolPrograms.SelectedIndex >= 0);
        ToolReset.IsEnabled = editable;
        ToolRemove.IsEnabled = editable && selected != null;
        ToolEarlier.IsEnabled = editable && Neighbor(-1);
        ToolLater.IsEnabled = editable && Neighbor(1);
    }
}
