using System.Reflection;
using Bevel.Core;
using Bevel.Core.Components;

namespace Bevel.Taskbar;

/// <summary>Properties saves previews immediately. Cancel should undo only values this sheet
/// still owns. A Filer, another Properties window or a peer can save between any two edits.</summary>
internal sealed class PropertySheetEdits
{
    // Match BevelSettings.CopyFrom. Keep the compatibility projection together with its source.
    private static readonly PropertyInfo[][] Fields = typeof(BevelSettings)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
        .GroupBy(p => p.Name switch
        {
            nameof(BevelSettings.TaskbarPinnedApps) => nameof(BevelSettings.TaskbarLaunchSlots),
            nameof(BevelSettings.TaskbarStacks) or nameof(BevelSettings.TaskbarComponentsVersion) =>
                nameof(BevelSettings.TaskbarComponents),
            _ => p.Name
        }).Select(g => g.ToArray()).ToArray();

    private readonly Dictionary<PropertyInfo[], (BevelSettings Original, BevelSettings Preview)> _changes = [];
    internal bool IsDirty => _changes.Count != 0;
    private readonly SemaphoreSlim _writer = new(1, 1);

    private static bool Same(object? x, object? y) => (x, y) switch
    {
        (string[] a, string[] b) => a.SequenceEqual(b),
        (ComponentInstance[] a, ComponentInstance[] b) => a.Length == b.Length && a.Zip(b).All(pair =>
            pair.First.InstanceId == pair.Second.InstanceId && pair.First.TypeId == pair.Second.TypeId &&
            pair.First.Visible == pair.Second.Visible && pair.First.Settings.Count == pair.Second.Settings.Count &&
            pair.First.Settings.All(kv => pair.Second.Settings.TryGetValue(kv.Key, out var value) && value == kv.Value)),
        _ => Equals(x, y)
    };

    private static bool Matches(PropertyInfo[] group, BevelSettings a, BevelSettings b) =>
        group.All(p => Same(p.GetValue(a), p.GetValue(b)));

    public async Task EditAsync(ISettingsService settings, Action<BevelSettings> change)
    {
        await _writer.WaitAsync();
        try
        {
            BevelSettings? before = null, after = null;
            await settings.UpdateAsync(s =>
            {
                before = s.Clone();
                change(s);
                after = s.Clone();
                TaskbarLayout.Upgrade(after);
            });
            if (before == null || after == null) return;
            foreach (var group in Fields)
            {
                if (Matches(group, before, after)) continue;
                // A later edit to a peer-modified value starts a fresh undo baseline.
                var original = _changes.TryGetValue(group, out var prior) && Matches(group, prior.Preview, before)
                    ? prior.Original : before;
                if (Matches(group, original, after)) _changes.Remove(group);
                else _changes[group] = (original, after);
            }
        }
        finally { _writer.Release(); }
    }

    public async Task FinishAsync(ISettingsService settings, bool cancel)
    {
        await _writer.WaitAsync();
        try
        {
            if (cancel && _changes.Count != 0)
                await settings.UpdateAsync(current =>
                {
                    foreach (var (group, edit) in _changes)
                    {
                        if (!Matches(group, current, edit.Preview)) continue;
                        foreach (var field in group)
                            field.SetValue(current, field.GetValue(edit.Original));
                    }
                });
            _changes.Clear();
        }
        finally { _writer.Release(); }
    }
}
