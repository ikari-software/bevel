using System.Runtime.InteropServices;
using Bevel.Core.Components;

namespace Bevel.Core;

/// <summary>Where this user's downloads really go. Windows lets them move the folder, and a localized
/// Linux desktop names it in its own language, so <c>~/Downloads</c> is only the usual place.</summary>
internal static class DownloadsFolder
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string Usual = System.IO.Path.Combine(Home, "Downloads");

    public static string Path { get; } = Find() ?? Usual;

    private static readonly bool UsualIsStale =
        !string.Equals(Path, Usual, StringComparison.Ordinal) && !Directory.Exists(Usual) && Directory.Exists(Path);

    /// <summary>Points a stack that an earlier Bevel created for a missing <c>~/Downloads</c> at the real folder.</summary>
    public static void RepairStacks(BevelSettings s)
    {
        if (UsualIsStale) RepairStacks(s, Usual, Path);
    }

    internal static void RepairStacks(BevelSettings s, string stale, string real)
    {
        if (s.TaskbarStacks.Contains(stale))
            s.TaskbarStacks = s.TaskbarStacks.Select(p => p == stale ? real : p).ToArray();
        foreach (var c in s.TaskbarComponents)
            if (c.TypeId == TaskbarComponentTypes.Stack && c.Settings.GetValueOrDefault("folder") == stale)
                c.Settings["folder"] = real;
    }

    private static string? Find()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                const uint dontVerify = 0x4000;
                var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
                var result = SHGetKnownFolderPath(downloads, dontVerify, 0, out var text);
                try { return result == 0 ? Marshal.PtrToStringUni(text) : null; }
                finally { Marshal.FreeCoTaskMem(text); }
            }
            if (!OperatingSystem.IsLinux()) return null;
            var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (!System.IO.Path.IsPathRooted(config)) config = System.IO.Path.Combine(Home, ".config");
            return FromUserDirs(File.ReadAllText(System.IO.Path.Combine(config, "user-dirs.dirs")), Home);
        }
        catch (Exception) { return null; }   // the usual place is a fair guess
    }

    /// <summary>The download folder in a <c>user-dirs.dirs</c> file. The home folder itself means "none".</summary>
    internal static string? FromUserDirs(string text, string home)
    {
        const string key = "XDG_DOWNLOAD_DIR=";
        var line = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith(key, StringComparison.Ordinal));
        var value = line?[key.Length..].Trim('"').TrimEnd('/');
        if (value is null || value == "$HOME") return null;
        if (value.StartsWith("$HOME/", StringComparison.Ordinal)) return home + value["$HOME".Length..];
        return value.StartsWith('/') ? value : null;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
}
