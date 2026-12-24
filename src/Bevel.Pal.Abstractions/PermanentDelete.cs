namespace Bevel.Pal.Abstractions;

/// <summary>Deletes a file or a whole folder for good, read-only files included. Git marks its files
/// read-only, and on Windows that alone would stop a folder from being deleted halfway through.</summary>
public static class PermanentDelete
{
    public static void Run(string path)
    {
        if (!Directory.Exists(path) || new DirectoryInfo(path).LinkTarget is not null)
        {
            if (Directory.Exists(path)) { Directory.Delete(path, recursive: false); return; }   // the link, not its target
            Writable(new FileInfo(path));
            File.Delete(path);
            return;
        }
        if (OperatingSystem.IsWindows())
        {
            var inside = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = 0,
                IgnoreInaccessible = true,
            };
            // Never walk through a link: what it points to isn't being deleted.
            var entries = new System.IO.Enumeration.FileSystemEnumerable<string>(path, (ref e) => e.ToFullPath(), inside)
            {
                ShouldRecursePredicate = (ref e) => (e.Attributes & FileAttributes.ReparsePoint) == 0,
                ShouldIncludePredicate = (ref e) => (e.Attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == FileAttributes.ReadOnly,
            };
            foreach (var entry in entries.ToList()) Writable(new FileInfo(entry));
            Writable(new DirectoryInfo(path));
        }
        Directory.Delete(path, recursive: true);
    }

    private static void Writable(FileSystemInfo entry)
    {
        if (OperatingSystem.IsWindows() && entry.Exists && (entry.Attributes & FileAttributes.ReadOnly) != 0)
            entry.Attributes &= ~FileAttributes.ReadOnly;
    }
}
