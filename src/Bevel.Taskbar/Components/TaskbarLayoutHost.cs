using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Bevel.Core.Components;

namespace Bevel.Taskbar.Components;

/// <summary>Owns the ORDER of the toolbar and notification regions, and the bar's own native controls
/// in them (clock, shortcuts, spacers). Keeps an existing control, focus and open flyout through
/// changes to unrelated instances. A contract component is placed here too, but only as a mount: its
/// content is composed by <see cref="ComponentBarHost"/> and arrives later, off a channel.</summary>
internal sealed class TaskbarLayoutHost(ComponentHealth health)
{
    private readonly List<ComponentSlot> _slots = new();
    internal IReadOnlyList<ComponentSlot> Slots => _slots;
    internal StackPanel Tools { get; } = new() { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
    internal StackPanel Notifications { get; } = new() { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
    private readonly Dictionary<string, Func<ComponentInstance, Control?>> _renderers = new();
    private readonly Dictionary<string, (ComponentInstance Spec, ComponentSlot Slot)> _locals = new();

    internal void RegisterLocal(string type, Func<ComponentInstance, Control?> render) =>
        _renderers.Add(type, render);

    internal void ApplyLocal(IEnumerable<ComponentInstance> layout, bool vertical)
    {
        Dispatcher.UIThread.VerifyAccess();
        Tools.Orientation = Notifications.Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
        var seen = new HashSet<string>();
        var next = new List<ComponentSlot>();
        foreach (var spec in layout)
        {
            if (!spec.Visible || !_renderers.TryGetValue(spec.TypeId, out var render) || !seen.Add(spec.InstanceId)) continue;
            if (_locals.TryGetValue(spec.InstanceId, out var existing) && !existing.Slot.IsInert &&
                existing.Spec.TypeId == spec.TypeId && existing.Spec.Settings.Count == spec.Settings.Count &&
                spec.Settings.All(kv => existing.Spec.Settings.GetValueOrDefault(kv.Key) == kv.Value))
            {
                next.Add(existing.Slot);
                continue;
            }
            try
            {
                var control = render(spec);
                if (control == null) { seen.Remove(spec.InstanceId); continue; }
                next.Add(ComponentSlot.Local(spec, control));
            }
            catch (Exception ex)
            {
                health.RecordCrash(spec.InstanceId);
                TaskbarLog.Swallowed("Build taskbar control", ex);
                next.Add(ComponentSlot.Inert(spec, "This control is unavailable. Edit it in Taskbar Properties."));
            }
            _locals[spec.InstanceId] = (spec.DeepClone(), next[^1]);
        }
        foreach (string key in _locals.Keys.Except(seen).ToArray()) _locals.Remove(key);
        foreach (var old in _slots.Where(s => !next.Any(n => n.Content == s.Content)))
        {
            if (old.Content is Button b) b.Flyout?.Hide();
            if (old.Content is IDisposable disposable) disposable.Dispose();
        }
        _slots.Clear();
        _slots.AddRange(next);
        Sync(Tools, next.Where(s => TaskbarLayout.Tool(s.TypeId)).Select(s => s.Content).ToArray());
        Sync(Notifications, next.Where(s => TaskbarLayout.Notification(s.TypeId)).Select(s => s.Content).ToArray());
    }

    private static void Sync(StackPanel panel, Control[] children)
    {
        for (int i = panel.Children.Count - 1; i >= 0; --i)
            if (!children.Contains(panel.Children[i])) panel.Children.RemoveAt(i);
        for (int i = 0; i < children.Length; ++i)
        {
            int from = panel.Children.IndexOf(children[i]);
            if (from < 0) panel.Children.Insert(i, children[i]);
            else if (from != i) panel.Children.Move(from, i);
        }
        panel.IsVisible = children.Length != 0;
    }
}
