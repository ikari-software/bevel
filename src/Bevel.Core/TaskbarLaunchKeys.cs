using System.Security.Cryptography;
using System.Text;

namespace Bevel.Core;

/// <summary>Legacy pins stay bundle-only. A catalog reference is an opaque lookup key. Only an
/// exact match in the current installed-app list can supply a shortcut, executable or packaged ID.</summary>
public static class TaskbarLaunchKeys
{
    private const string Prefix = "catalog:";
    public static string Catalog(string installedId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installedId);
        // Keep case-sensitive macOS paths distinct. Windows shell identifiers are case insensitive.
        var key = installedId.Contains('\\') || installedId.Contains('!')
            ? "windows:" + installedId.ToUpperInvariant()
            : "app:" + installedId;
        return Prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    public static bool IsCatalog(string? key) =>
        key is { Length: 72 } && key.StartsWith(Prefix, StringComparison.Ordinal) &&
        key.AsSpan(Prefix.Length).IndexOfAnyExcept("0123456789ABCDEF".AsSpan()) < 0;

    public static bool Valid(string? key) => IsCatalog(key) || TaskbarPins.IsValidBundleId(key);
    public static string[] Sanitize(IEnumerable<string>? keys) =>
        (keys ?? []).Where(Valid).Distinct(StringComparer.Ordinal).Take(TaskbarPins.MaxCount).ToArray();

    // An older peer can still change its own list. Retain all catalog slots and apply the bundle delta.
    public static string[] Read(BevelSettings settings)
    {
        var bundles = TaskbarPins.Sanitize(settings.TaskbarPinnedApps);
        if (settings.TaskbarLaunchSlots.Length == 0) return bundles;
        return Sanitize(settings.TaskbarLaunchSlots.Where(x => IsCatalog(x) || bundles.Contains(x)).Concat(bundles));
    }

    public static void Write(BevelSettings settings, IEnumerable<string> values)
    {
        var slots = Sanitize(values);
        settings.TaskbarLaunchSlots = slots.Any(IsCatalog) ? slots : [];
        settings.TaskbarPinnedApps = TaskbarPins.Sanitize(slots);
    }
}
