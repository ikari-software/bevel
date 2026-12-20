using static Bevel.Core.Components.TaskbarComponentTypes;

namespace Bevel.Core.Components;

/// <summary>Version 1 was a one-time seed. Its scalar values could lag behind the real controls.
/// From v2 the ordered component list owns stacks. Project a compatibility list for older peers.
/// Clock and desktop keep their existing scalar editors, including writes from a previous build.</summary>
public static class TaskbarLayout
{
    public const int Version = 2;
    public const int MaxTools = 24;
    public static bool Tool(string type) => type is Stack or QuickLaunch or WebLink or Location or Folder or Spacer;
    public static bool Notification(string type) => type is Clock or ShowDesktop or Status or Activity;

    public static void Upgrade(BevelSettings s, bool oldPeerStacks = false)
    {
        if (s.TaskbarComponentsVersion > Version) return;
        if (s.TaskbarComponentsVersion <= 0)
        {
            s.TaskbarComponents = TaskbarComponentsMigration.BuildDefaultList(s);
            s.TaskbarComponentsVersion = Version;
            return;
        }
        if (s.TaskbarComponentsVersion == 1)
        {
            // Preserve explicit positions, unknown future entries and per-instance settings.
            var defaults = TaskbarComponentsMigration.BuildDefaultList(s).Where(i => i.TypeId != Stack)
                .ToDictionary(i => i.TypeId);
            var upgraded = new List<ComponentInstance>();
            foreach (var previous in s.TaskbarComponents)
            {
                if (defaults.Remove(previous.TypeId, out var current))
                {
                    var merged = previous.DeepClone() with { Visible = current.Visible };
                    foreach (var pair in current.Settings) merged.Settings[pair.Key] = pair.Value;
                    upgraded.Add(merged);
                }
                else upgraded.Add(previous);
            }
            upgraded.AddRange(defaults.Values);
            s.TaskbarComponents = upgraded.ToArray();
            s.TaskbarComponentsVersion = Version;
            oldPeerStacks = true;
        }
        if (oldPeerStacks) SetStacks(s, s.TaskbarStacks);
        else ProjectStacks(s);
        SyncClock(s);
    }

    private static string Identity(string path) => Path.TrimEndingDirectorySeparator(path.Trim());
    public static string[] Folders(BevelSettings s) => s.TaskbarComponentsVersion != Version
        ? s.TaskbarStacks : s.TaskbarComponents.Where(i => i.TypeId == Stack && i.Visible)
            .Select(i => i.Settings.GetValueOrDefault("folder", "")).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();

    private static void ProjectStacks(BevelSettings s) => s.TaskbarStacks = Folders(s);

    public static void SetStacks(BevelSettings s, string[] paths)
    {
        if (s.TaskbarComponentsVersion > Version) return;
        if (s.TaskbarComponentsVersion == 0)
            s.TaskbarComponents = TaskbarComponentsMigration.BuildDefaultList(s);
        var previous = s.TaskbarComponents;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var byFolder = previous.Where(i => i.TypeId == Stack)
            .GroupBy(i => Identity(i.Settings.GetValueOrDefault("folder") ?? ""), comparer)
            .ToDictionary(group => group.Key, group => new Queue<ComponentInstance>(group), comparer);
        var ids = previous.Select(i => i.InstanceId).ToHashSet(StringComparer.Ordinal);
        var pending = new Queue<ComponentInstance>();
        int ordinal = 0;
        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            string key = Identity(path);
            ComponentInstance instance;
            if (byFolder.TryGetValue(key, out var old) && old.TryDequeue(out var match))
                instance = match.DeepClone() with { Visible = true };
            else
            {
                string id;
                do id = TaskbarComponentsMigration.DeterministicId(Stack + "/" + key, ordinal++);
                while (!ids.Add(id));
                instance = new(id, Stack, new(), true);
            }
            instance.Settings["folder"] = path;
            pending.Enqueue(instance);
        }
        var result = new List<ComponentInstance>();
        foreach (var component in previous)
        {
            if (component.TypeId != Stack) result.Add(component);
            else if (pending.TryDequeue(out var next)) result.Add(next);
        }
        int tray = result.FindIndex(i => i.TypeId == Tray);
        result.InsertRange(tray >= 0 ? tray : result.Count, pending);
        s.TaskbarComponentsVersion = Version;
        s.TaskbarComponents = result.ToArray();
        ProjectStacks(s);
    }

    public static void SyncClock(BevelSettings s)
    {
        if (s.TaskbarComponentsVersion != Version) return;
        foreach (var (component, index) in s.TaskbarComponents.Select((c, i) => (c, i)))
        {
            if (component.TypeId is not (Clock or ShowDesktop)) continue;
            bool clock = component.TypeId == Clock;
            bool visible = clock ? s.TaskbarShowClock : s.TaskbarShowDesktopButton;
            var next = component with { Visible = visible };
            if (clock)
            {
                next.Settings["showSeconds"] = s.TaskbarClockShowSeconds ? "true" : "false";
                next.Settings["showDate"] = s.TaskbarClockShowDate ? "true" : "false";
                next.Settings["use24Hour"] = s.TaskbarClock24Hour ? "true" : "false";
            }
            s.TaskbarComponents[index] = next;
        }
    }

    // A runtime fallback never rewrites another build's entries. Unknown types consume no room.
    public static ComponentInstance[] Visible(BevelSettings settings)
    {
        var list = settings.TaskbarComponents;
        if (settings.TaskbarComponentsVersion != Version || list.Length > 256 ||
            list.Any(i => i == null || string.IsNullOrWhiteSpace(i.TypeId) || string.IsNullOrWhiteSpace(i.InstanceId)) ||
            list.Select(i => i.InstanceId).Distinct().Count() != list.Length ||
            !list.Any(i => i.TypeId == Clock) || !list.Any(i => i.TypeId == WindowStrip))
            list = TaskbarComponentsMigration.BuildDefaultList(settings);
        var singletons = new HashSet<string>();
        var result = new List<ComponentInstance>();
        foreach (var i in list)
        {
            if (Tool(i.TypeId))
            {
                if (i.Visible) result.Add(i);
                continue;
            }
            if (!Notification(i.TypeId) || !singletons.Add(i.TypeId)) continue;
            bool enabled = i.TypeId switch
            {
                Clock => settings.TaskbarShowClock,
                ShowDesktop => settings.TaskbarShowDesktopButton,
                _ => i.Visible
            };
            if (enabled) result.Add(i with { Visible = true });
        }
        return result.ToArray();
    }
}
