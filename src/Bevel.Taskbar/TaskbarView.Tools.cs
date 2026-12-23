using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bevel.Core.Components;
using Bevel.Core.Vfs;
using Bevel.Taskbar.Components;

namespace Bevel.Taskbar;

public partial class TaskbarView
{
    partial void RegisterTools(TaskbarLayoutHost host)
    {
        host.RegisterLocal(TaskbarComponentTypes.QuickLaunch, spec => Shortcut(spec.Settings.GetValueOrDefault("target", "")));
        host.RegisterLocal(TaskbarComponentTypes.Folder, FolderTool);
        host.RegisterLocal(TaskbarComponentTypes.WebLink, spec =>
        {
            if (ToolbarEditor.WebAddress(spec.Settings.GetValueOrDefault("target", "")) is not { } address)
                throw new ArgumentException("Invalid web address");
            var link = ToolButton(address.Host, address.AbsoluteUri);
            link.Click += async (_, _) => await OpenLocationAsync(address.AbsoluteUri);
            return link;
        });
        host.RegisterLocal(TaskbarComponentTypes.Location, _ => AddressTool());
        RegisterSystemTools(host);
    }

    partial void RegisterSystemTools(TaskbarLayoutHost host);

    private static Button ToolButton(object content, string label)
    {
        var b = new Button
        {
            Content = content, Padding = new Thickness(4, 1), Focusable = true,
            MaxWidth = 115, VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(b, label);
        AutomationProperties.SetName(b, label);
        return b;
    }

    private Button Shortcut(string key)
    {
        if (!Bevel.Core.TaskbarLaunchKeys.IsCatalog(key)) throw new ArgumentException("Unknown shortcut");
        var button = ToolButton("?", "App unavailable");
        void Refresh()
        {
            var app = _vm?.Model.ResolveCatalog(key);
            string label = app?.DisplayName ?? "App unavailable · edit Toolbars";
            AutomationProperties.SetName(button, "Quick Launch · " + label);
            ToolTip.SetTip(button, label);
            if (app == null) { button.Content = "?"; return; }
            app.EnsureIcon();
            var icon = new Image { Width = 17, Height = 17 };
            icon.Bind(Image.SourceProperty, new Binding(nameof(ProgramItemViewModel.IconSource)) { Source = app });
            var monogram = new TextBlock { Text = label.Length > 0 ? label[..1] : "•",
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            icon.PropertyChanged += (_, e) =>
            {
                if (e.Property == Image.SourceProperty) monogram.IsVisible = icon.Source == null;
            };
            monogram.IsVisible = icon.Source == null;
            button.Content = new Grid { Children = { monogram, icon } };
        }
        button.AttachedToVisualTree += (_, _) =>
        {
            if (_vm != null) _vm.Model.CatalogChanged += Refresh;
            Refresh();
        };
        button.DetachedFromVisualTree += (_, _) => { if (_vm != null) _vm.Model.CatalogChanged -= Refresh; };
        button.Click += (_, _) =>
        {
            var target = _vm?.Model.ResolveCatalog(key);
            if (target == null) { _openSettings?.Invoke(); return; }
            OnPickerActivating();
            target.LaunchCommand.Execute(null);
        };
        return button;
    }

    private Button FolderTool(ComponentInstance spec)
    {
        string path = spec.Settings.GetValueOrDefault("target", "");
        if (!ToolbarEditor.FolderPath(path)) throw new ArgumentException("Invalid toolbar folder");
        string title = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        var button = ToolButton(new TextBlock { Text = (title.Length > 0 ? title : path) + " ▾",
            TextTrimming = TextTrimming.CharacterEllipsis }, path);
        button.Click += (_, _) => BrowseFolder(button, path);
        return button;
    }

    private void BrowseFolder(Button anchor, string folder)
    {
        if (!anchor.IsAttachedToVisualTree()) return;
        var title = new TextBlock { Text = folder, TextTrimming = TextTrimming.CharacterEllipsis };
        var list = new StackPanel { Spacing = 2 };
        var open = new Button { Content = "Open folder in Filer", HorizontalAlignment = HorizontalAlignment.Stretch };
        var back = new Button { Content = "Back", IsVisible = false };
        var panel = new StackPanel { Width = 285, Spacing = 5, Margin = new Thickness(4),
            Children = { title, back, open, new ScrollViewer { MaxHeight = 340, Content = list } } };
        var history = new Stack<string>();
        var flyout = new TaskbarFlyout(panel, () => open.Focus());
        string current = folder;
        CancellationTokenSource? enumeration = null;
        async void Browse(string path)
        {
            enumeration?.Cancel();
            enumeration?.Dispose();
            enumeration = new CancellationTokenSource();
            var token = enumeration.Token;
            current = title.Text = path;
            back.IsVisible = history.Count != 0;
            list.Children.Clear();
            list.Children.Add(new TextBlock { Text = "Loading…" });
            var listing = await ToolbarTarget.ListAsync(path, token);
            if (token.IsCancellationRequested) return;
            list.Children.Clear();
            open.IsEnabled = listing != null;
            if (listing is not var (entries, more))
            {
                var repair = new Button { Content = "Folder unavailable · edit Toolbars" };
                repair.Click += (_, _) => { flyout.Hide(); _openSettings?.Invoke(); };
                list.Children.Add(repair);
                return;
            }
            if (entries.Length == 0) list.Children.Add(new TextBlock { Text = "This folder is empty" });
            foreach (var entry in entries)
            {
                string name = Path.GetFileName(entry.Path);
                var row = new Button
                {
                    Content = new TextBlock { Text = entry.Folder ? name + "  ›" : name,
                        TextTrimming = TextTrimming.CharacterEllipsis },
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(5, 2)
                };
                AutomationProperties.SetName(row, (entry.Folder ? "Browse " : "Open ") + name);
                row.Click += async (_, _) =>
                {
                    if (entry.Folder) { history.Push(current); Browse(entry.Path); back.Focus(); }
                    else if (await OpenLocationAsync(entry.Path, token, listed: true)) flyout.Hide();
                };
                list.Children.Add(row);
            }
            if (!more) return;
            var rest = new Button { Content = "More in Filer…", HorizontalAlignment = HorizontalAlignment.Stretch };
            rest.Click += async (_, _) => await OpenFolder();
            list.Children.Add(rest);
        }
        async Task OpenFolder()
        {
            if (await OpenLocationAsync(current, enumeration?.Token ?? default, directoryOnly: true, listed: true)) flyout.Hide();
        }
        back.Click += (_, _) => { if (history.TryPop(out var previous)) { Browse(previous); open.Focus(); } };
        open.Click += async (_, _) => await OpenFolder();
        flyout.Closed += () => { enumeration?.Cancel(); enumeration?.Dispose(); };
        flyout.Show(anchor);
        Browse(folder);
    }

    private Button AddressTool()
    {
        var button = ToolButton("Address…", "Open a folder, a document, or a web address");
        button.Click += (_, _) => ShowAddress(button, "");
        DragDrop.SetAllowDrop(button, true);
        button.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (!e.DataTransfer.Contains(DataFormat.File)) return;
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        });
        button.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            // Only stage a single local location. A drop cannot open a file or move the source.
            try
            {
                if (e.DataTransfer.TryGetFiles() is [{ Path: { IsAbsoluteUri: true, IsFile: true } file }] &&
                    string.IsNullOrEmpty(file.Host) && ToolbarEditor.LocalPath(file.LocalPath))
                    ShowAddress(button, file.LocalPath);
            }
            catch (Exception ex) { TaskbarLog.Swallowed("Read dropped address", ex); }
        });
        return button;
    }

    private void ShowAddress(Button anchor, string initial)
    {
        var field = new TextBox { Text = initial, Watermark = "Folder, document or https://…" };
        AutomationProperties.SetName(field, "Location");
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11 };
        var go = new Button { Content = "Open" };
        var choose = new Button { Content = "Open with…", IsVisible = _vm?.Files != null };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { go, choose } };
        var choices = new StackPanel { Spacing = 2 };
        var scroll = new ScrollViewer { MaxHeight = 210, Content = choices, IsVisible = false };
        var panel = new StackPanel { Width = 310, Margin = new Thickness(5), Spacing = 6,
            Children = { field, hint, actions, scroll } };
        var flyout = new TaskbarFlyout(panel, () => { field.Focus(); field.SelectAll(); });
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        flyout.Closed += () => { cancel.Cancel(); cancel.Dispose(); };
        field.TextChanged += (_, _) =>
        {
            hint.Text = "";
            scroll.IsVisible = false;
            choices.Children.Clear();
        };

        async Task Open(bool with)
        {
            if (!panel.IsEnabled || token.IsCancellationRequested) return;
            field.IsReadOnly = true;
            actions.IsEnabled = false;
            scroll.IsVisible = false;
            choices.Children.Clear();
            hint.Text = "";
            try
            {
                if (!with)
                {
                    if (await OpenLocationAsync(field.Text, token)) flyout.Hide();
                    else hint.Text = "Use an existing local folder, a supported document, or an HTTP or HTTPS address.";
                    return;
                }
                if (_vm?.Files is not { } files || await ToolbarTarget.ResolveAsync(field.Text, token) is not
                    { Kind: ToolbarTargetKind.Document } doc)
                {
                    hint.Text = "Choose a supported local document first.";
                    return;
                }
                var handlers = await doc.HandlersAsync(files, token);
                if (token.IsCancellationRequested) return;
                if (handlers.Length == 0) { hint.Text = "No compatible apps found. Try Open."; return; }
                foreach (var app in handlers)
                {
                    string label = app.AppName + (app.IsDefault ? " (default)" : "");
                    var row = new Button { Content = new TextBlock { Text = label,
                        TextTrimming = TextTrimming.CharacterEllipsis }, HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(5, 2) };
                    ToolTip.SetTip(row, app.AppPath);
                    AutomationProperties.SetName(row, "Open with " + label);
                    row.Click += async (_, _) =>
                    {
                        if (field.IsReadOnly || token.IsCancellationRequested || !choices.Children.Contains(row)) return;
                        field.IsReadOnly = true;
                        actions.IsEnabled = choices.IsEnabled = false;
                        if (await doc.OpenWithAsync(files, app, OnPickerActivating, token)) flyout.Hide();
                        else hint.Text = "Could not open this document. Check the file and choose an app again.";
                        field.IsReadOnly = false;
                        actions.IsEnabled = choices.IsEnabled = true;
                    };
                    choices.Children.Add(row);
                }
                scroll.IsVisible = true;
                choices.Children[0].Focus();
            }
            finally
            {
                field.IsReadOnly = false;
                actions.IsEnabled = true;
            }
        }
        field.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (actions.IsEnabled) await Open(false);
        };
        go.Click += async (_, _) => await Open(false);
        choose.Click += async (_, _) => await Open(true);
        flyout.Show(anchor);
    }

    private async Task<bool> OpenLocationAsync(string? value, CancellationToken ct = default, bool directoryOnly = false,
        bool listed = false)
    {
        try
        {
            var target = await (listed ? ToolbarTarget.ResolveListedAsync(value!, ct) : ToolbarTarget.ResolveAsync(value, ct));
            if (target == null || _released || ct.IsCancellationRequested ||
                (directoryOnly && target.Kind != ToolbarTargetKind.Directory)) return false;
            switch (target.Kind)
            {
                case ToolbarTargetKind.Directory when _openFolder != null:
                    OnPickerActivating();
                    _openFolder(new VfsPath("file", target.Value));
                    return true;
                case ToolbarTargetKind.Document when _vm?.Files is { } files:
                    OnPickerActivating();
                    await Task.Run(() => files.OpenPathAsync(target.Value, ct), ct);
                    return true;
                case ToolbarTargetKind.Web when TopLevel.GetTopLevel(this) is { } top:
                    OnPickerActivating();
                    return await top.Launcher.LaunchUriAsync(new Uri(target.Value));
                default: return false;
            }
        }
        catch (Exception ex) { TaskbarLog.Swallowed("Open location", ex); return false; }
    }
}
