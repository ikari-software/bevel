namespace Bevel.Core;

/// <summary>Rules apply to an owner, never to its changing tooltip, PID or window number.</summary>
public enum TrayVisibility { Automatic, Priority, Overflow, Hidden }

public static class TrayPolicy
{
    public static string[] Exclusions(string[]? values) =>
        (values ?? []).OfType<string>().SelectMany(v => v.Split(',')).Select(v => v.Trim())
            .Where(s => s.Length is > 0 and <= 128 && !s.Any(char.IsControl))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(64).ToArray();

    public static string? Owner(string? owner) =>
        owner is { Length: > 2 and <= 255 } && owner.Contains('.') &&
        owner.Split('.').All(part => part.Length > 0 &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            ? owner.ToLowerInvariant() : null;

    public static Dictionary<string, TrayVisibility> Read(string[]? values)
    {
        var result = new Dictionary<string, TrayVisibility>(StringComparer.Ordinal);
        foreach (var value in values ?? [])
        {
            if (value is not { Length: > 2 and <= 270 } || result.Count >= 256) continue;
            var parts = value.Split('=');
            if (parts.Length == 2 && Owner(parts[0]) is { } key &&
                Enum.TryParse<TrayVisibility>(parts[1], out var mode) && Enum.IsDefined(mode) &&
                mode != TrayVisibility.Automatic && parts[1] == mode.ToString()) result[key] = mode;
        }
        return result;
    }

    public static string[] Write(Dictionary<string, TrayVisibility> rules) =>
        rules.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}").ToArray();

    public static string[] Sanitize(string[]? values) => Write(Read(values));
}
