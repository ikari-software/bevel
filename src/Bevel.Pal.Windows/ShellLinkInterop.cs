using System.Runtime.InteropServices;
using System.Text;

namespace Bevel.Pal.Windows;

/// <summary>
/// One home for the ShellLink COM declarations (CLSID_ShellLink / IShellLinkW / IPersistFile).
/// WindowsAppEnvironment reads installed-app shortcuts through these; the Velopack install path
/// creates the restore-shell shortcut through <see cref="Create"/>. Do not declare a second copy.
/// </summary>
internal static class ShellLinkInterop
{
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    internal class ShellLinkCoClass { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellLinkW
    {
        void GetPath([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch,
                     ref WIN32_FIND_DATAW pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch,
                             out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, Guid("0000010b-0000-0000-C000-000000000046"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName,
                  [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
    }

    /// <summary>What an existing .lnk starts. The target is as stored, even when it no longer exists.</summary>
    public static (string Target, string Arguments) Read(string shortcutPath)
    {
        var linkObject = new ShellLinkCoClass();
        try
        {
            ((IPersistFile)linkObject).Load(shortcutPath, 0 /* STGM_READ */);
            var link = (IShellLinkW)linkObject;
            var target = new StringBuilder(1024);
            var arguments = new StringBuilder(1024);
            var find = default(WIN32_FIND_DATAW);
            link.GetPath(target, target.Capacity, ref find, 4 /* SLGP_RAWPATH */);
            link.GetArguments(arguments, arguments.Capacity);
            return (target.ToString(), arguments.ToString());
        }
        finally { Marshal.FinalReleaseComObject(linkObject); }
    }

    /// <summary>Create a .lnk. Call on an STA thread (Program.Main is [STAThread]).</summary>
    public static void Create(string shortcutPath, string target, string arguments,
                              string description, string iconPath)
    {
        object? linkObject = null;
        try
        {
            linkObject = new ShellLinkCoClass();
            var link = (IShellLinkW)linkObject;
            link.SetPath(target);
            link.SetArguments(arguments);
            link.SetDescription(description);
            link.SetWorkingDirectory(Path.GetDirectoryName(target) ?? "");
            link.SetIconLocation(iconPath, 0);
            ((IPersistFile)linkObject).Save(shortcutPath, true);
        }
        finally
        {
            if (linkObject is not null)
            {
                try { Marshal.FinalReleaseComObject(linkObject); } catch { /* COM teardown is best-effort */ }
            }
        }
    }
}

/// <summary>
/// The per-user Start-menu "Restore Windows Explorer shell" shortcut for a Velopack install.
/// Velopack's --shortcuts cannot pass arguments, so the app creates this one itself on first launch.
/// </summary>
public static class WindowsRestoreShortcut
{
    private const string RestoreArgument = "--restore-shell";
    private const string ShortcutName = "Restore Windows Explorer shell.lnk";

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static void Ensure()
    {
        if (!OperatingSystem.IsWindows()) return;

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;

        Ensure(AppContext.BaseDirectory, exe, Path.GetDirectoryName(ShortcutPath)!);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static void Ensure(string baseDir, string exe, string menu)
    {
        if (!IsInstalled(baseDir)) return;

        var path = Path.Combine(menu, ShortcutName);
        if (File.Exists(path))
        {
            // Repair our own shortcut when it starts another, perhaps deleted, copy. Leave one the user changed.
            var (target, arguments) = ShellLinkInterop.Read(path);
            if (arguments.Trim() != RestoreArgument
                || string.Equals(target, exe, StringComparison.OrdinalIgnoreCase)) return;
        }

        Directory.CreateDirectory(menu);
        ShellLinkInterop.Create(path, exe, RestoreArgument,
            "Clear Bevel's HKCU Winlogon Shell and Run registration", exe);
    }

    /// <summary>Takes the shortcut away again when the installed copy is removed.</summary>
    internal static void Remove()
    {
        if (OperatingSystem.IsWindows() && IsInstalled(AppContext.BaseDirectory)) File.Delete(ShortcutPath);
    }

    private static string ShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft", "Windows", "Start Menu", "Programs", ShortcutName);

    // Only a Velopack tree has Update.exe one level above `current`, and the portable zip marks its own
    // with .portable. A dev build or a portable copy must not write into the user's Start menu.
    private static bool IsInstalled(string baseDir)
    {
        var root = Directory.GetParent(Path.TrimEndingDirectorySeparator(baseDir))?.FullName;
        return root is not null && File.Exists(Path.Combine(root, "Update.exe"))
            && !File.Exists(Path.Combine(root, ".portable"));
    }
}
