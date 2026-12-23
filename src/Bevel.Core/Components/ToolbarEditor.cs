using static Bevel.Core.Components.TaskbarComponentTypes;

namespace Bevel.Core.Components;

/// <summary>Edits are addressed by instance, so stale positions cannot remove a different item.</summary>
public static class ToolbarEditor
{
    public static bool Editable(string type) =>
        TaskbarLayout.Tool(type) || type is Activity or Status;

    public static ComponentInstance[] Entries(BevelSettings settings) =>
        TaskbarLayout.Visible(settings).Where(i => Editable(i.TypeId))
            .OrderBy(i => TaskbarLayout.Notification(i.TypeId)).ToArray();

    public static bool CanEdit(BevelSettings s) => !s.TaskbarLocked && s.TaskbarComponentsVersion <= TaskbarLayout.Version;

    public static bool Add(BevelSettings s, string type, string target = "")
    {
        if (!CanEdit(s) || !Editable(type) || type == Stack) return false;
        TaskbarLayout.Upgrade(s);
        if (Entries(s).Length >= TaskbarLayout.MaxTools) return false;
        if (type is Status or Activity && s.TaskbarComponents.Any(i => i.TypeId == type && i.Visible)) return false;
        if (type == QuickLaunch && !TaskbarLaunchKeys.IsCatalog(target)) return false;
        if (type == Folder && !FolderPath(target)) return false;
        if (type == WebLink && WebAddress(target) == null) return false;
        var list = s.TaskbarComponents.ToList();
        string before = TaskbarLayout.Notification(type) ? Clock : Tray;
        int insertion = list.FindIndex(i => i.TypeId == before);
        var settings = new Dictionary<string, string>();
        if (type is WebLink or Folder or QuickLaunch) settings["target"] = target;
        list.Insert(insertion >= 0 ? insertion : list.Count, new ComponentInstance(
            ComponentInstance.NewId(), type, settings, true));
        s.TaskbarComponents = list.ToArray();
        return true;
    }

    public static void Move(BevelSettings s, string id, int direction)
    {
        if (!CanEdit(s) || direction is not (1 or -1)) return;
        var list = s.TaskbarComponents;
        int from = Array.FindIndex(list, i => i.InstanceId == id);
        if (from < 0 || !Editable(list[from].TypeId)) return;
        bool notification = TaskbarLayout.Notification(list[from].TypeId);
        for (int to = from + direction; to >= 0 && to < list.Length; to += direction)
        {
            if (!Editable(list[to].TypeId) || !list[to].Visible || TaskbarLayout.Notification(list[to].TypeId) != notification)
                continue;
            (list[from], list[to]) = (list[to], list[from]);
            TaskbarLayout.Upgrade(s);
            return;
        }
    }

    public static void Remove(BevelSettings s, string id)
    {
        if (!CanEdit(s)) return;
        s.TaskbarComponents = s.TaskbarComponents.Where(i => !Editable(i.TypeId) || i.InstanceId != id).ToArray();
        TaskbarLayout.Upgrade(s);
    }

    public static void Reset(BevelSettings s)
    {
        if (!CanEdit(s)) return;
        var others = s.TaskbarComponents.Where(i => !Editable(i.TypeId) &&
            i.TypeId is not (Start or WindowStrip or Tray or Clock or ShowDesktop));
        s.TaskbarComponents = TaskbarComponentsMigration.BuildDefaultList(s).Concat(others).ToArray();
        s.TaskbarComponentsVersion = TaskbarLayout.Version;
    }

    public static Uri? WebAddress(string value) =>
        value.Length is > 0 and <= 4096 && !value.Any(char.IsControl) &&
        Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" &&
        url.Host.Length != 0 && url.UserInfo.Length == 0 ? url : null;

    /// <summary>A folder the user picked. Unlike a typed address it may be a network share, but not a
    /// Windows device path.</summary>
    public static bool FolderPath(string value) => LocalPath(value) ||
        value.Length is > 2 and <= 4096 && !value.Any(char.IsControl) && Path.IsPathFullyQualified(value) &&
        value.StartsWith(@"\\", StringComparison.Ordinal) && value[2] is not ('?' or '.' or '\\' or '/');

    public static bool LocalPath(string value) =>
        value.Length is > 0 and <= 4096 && !value.Any(char.IsControl) && Path.IsPathFullyQualified(value) &&
        !value.StartsWith("//", StringComparison.Ordinal) && !value.StartsWith(@"\\", StringComparison.Ordinal);
}
