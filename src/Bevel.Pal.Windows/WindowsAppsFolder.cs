using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Bevel.Pal.Abstractions;

namespace Bevel.Pal.Windows;

/// <summary>
/// The shell's <c>shell:AppsFolder</c> namespace: the Start menu's real source of truth, and the ONLY
/// source that includes PACKAGED (MSIX/UWP) apps. A packaged app has no <c>.lnk</c> under the Start
/// Menu Programs folders — its entry is generated from the package manifest and keyed by an AUMID
/// (<c>PackageFamilyName!AppId</c>), so a shortcut-file scan cannot see Windows Terminal, Settings,
/// Calculator, the Store, and so on.
///
/// <para>Two consumers, one interop home (the port's no-shared-junk-drawer rule still holds — this is
/// one namespace, not a grab bag): <see cref="WindowsAppEnvironment"/> enumerates packaged apps, and
/// <see cref="WindowsIconProvider"/> renders their logos through <c>IShellItemImageFactory</c>. The
/// package artwork lives in the package assets, not the exe, so the shell image factory is the correct
/// decoder (the same one Explorer uses); pointing <c>SHGetFileInfo</c> at an AUMID only yields a
/// generic blank.</para>
///
/// <para>Every COM method is called from an STA worker; COM is never touched on the caller's thread.
/// The pure helpers (<see cref="TryCreatePackagedApp"/>, the AUMID shape test) run anywhere.</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsAppsFolder
{
    /// <summary>Parsing-name prefix that makes an AppsFolder child launchable via the shell.</summary>
    internal const string ParsingPrefix = "shell:AppsFolder\\";

    private const string FolderParsingName = "shell:AppsFolder";

    // SIGDN_* display-name forms.
    private const int SigdnNormalDisplay = 0x00000000;
    private const int SigdnDesktopAbsoluteParsing = unchecked((int)0x80028000);

    // BHID_EnumItems — the shell folder's item enumerator.
    private static readonly Guid BhidEnumItems = new("94f60519-2850-4924-aa5a-d15e84868039");

    // SIIGBF_* flags: ask for icon artwork (not a thumbnail) and let it scale up if that is the
    // package's closest asset.
    private const int SiigbfBiggerSizeOk = 0x1;
    private const int SiigbfIconOnly = 0x4;
    private const int SiigbfThumbnailOnly = 0x8;

    /// <summary>
    /// Every PACKAGED app visible in the Start menu, as <see cref="InstalledApp"/>s whose AppId is the
    /// AUMID and whose IconPath is <c>shell:AppsFolder\{AUMID}</c>. Classic Win32 shortcuts found by
    /// the <c>.lnk</c> scan are deliberately NOT returned here: that scan owns them, and merging the two
    /// (rather than replacing one with the other) keeps the proven launch/args behaviour of a shortcut.
    ///
    /// <para><c>null</c> means the shell was UNREACHABLE (a failed bind or a COM exception). That is a
    /// different answer from an empty list, which means the shell answered and this machine has no
    /// packaged apps. Callers must keep their last known set on <c>null</c>: publishing an empty list
    /// would delete packaged entries from the Start menu on a transient shell failure.</para>
    /// </summary>
    internal static List<InstalledApp>? EnumeratePackagedApps()
    {
        var result = new List<InstalledApp>();
        object? folder = null;
        object? enumerator = null;
        try
        {
            var iidShellItem = typeof(IShellItem).GUID;
            var hr = SHCreateItemFromParsingName(FolderParsingName, IntPtr.Zero, ref iidShellItem, out var shellFolder);
            folder = shellFolder; // release whatever the call handed back, success or not
            if (hr != 0 || shellFolder is null)
                return null;

            var bhid = BhidEnumItems;
            var iidEnum = typeof(IEnumShellItems).GUID;
            hr = shellFolder.BindToHandler(IntPtr.Zero, ref bhid, ref iidEnum, out var rawEnum);
            enumerator = rawEnum;
            if (hr != 0 || rawEnum is not IEnumShellItems items)
                return null;

            while (items.Next(1, out var item, out var fetched) == 0 && fetched == 1)
            {
                try
                {
                    var parsingName = GetDisplayName(item, SigdnDesktopAbsoluteParsing);
                    var display = GetDisplayName(item, SigdnNormalDisplay);
                    if (TryCreatePackagedApp(parsingName, display, out var app))
                        result.Add(app);
                }
                finally
                {
                    if (item is not null)
                    {
                        try { Marshal.ReleaseComObject(item); } catch { /* best-effort */ }
                    }
                }
            }
        }
        catch { return null; /* shell namespace unavailable — unknown, never "no packaged apps" */ }
        finally
        {
            if (enumerator is not null) { try { Marshal.ReleaseComObject(enumerator); } catch { } }
            if (folder is not null) { try { Marshal.ReleaseComObject(folder); } catch { } }
        }

        result.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    /// <summary>
    /// The COM-free projection of one AppsFolder child: true when <paramref name="parsingName"/> is a
    /// packaged id and <paramref name="app"/> is the row to list. An empty display name falls back to
    /// the parsing name so a row is never blank. Split out of the COM walk so the filter and projection
    /// are exercisable off Windows.
    /// </summary>
    internal static bool TryCreatePackagedApp(string parsingName, string? displayName, out InstalledApp app)
    {
        if (!LooksLikePackagedParsingName(parsingName))
        {
            app = default!;
            return false;
        }

        var display = string.IsNullOrWhiteSpace(displayName) ? parsingName : displayName;
        app = new InstalledApp(AppId: parsingName, DisplayName: display, IconPath: ParsingPrefix + parsingName);
        return true;
    }

    /// <summary>
    /// Decodes a packaged app's logo through the shell image factory. Returns false for any failure so
    /// the caller can fall back to <see cref="WindowsIconProvider"/>'s blank rather than drawing garbage.
    /// </summary>
    internal static bool TryLoadIcon(string parsingName, int sizePx, out PalImage image) =>
        TryLoadImage(parsingName, Math.Clamp(sizePx, 16, 256), SiigbfBiggerSizeOk | SiigbfIconOnly, out image);

    /// <summary>A preview of what is in the file, fitted inside <paramref name="maxPx"/>. False when no
    /// installed thumbnail handler can read it: the shell must not hand back an icon instead.</summary>
    internal static bool TryLoadThumbnail(string path, int maxPx, out PalImage image) =>
        TryLoadImage(path, Math.Clamp(maxPx, 16, 1024), SiigbfThumbnailOnly, out image);

    private static bool TryLoadImage(string parsingName, int edge, int flags, out PalImage image)
    {
        image = default!;
        IShellItem? item = null;
        try
        {
            var iid = typeof(IShellItem).GUID;
            if (SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iid, out item) != 0 || item is null)
                return false;
            if (item is not IShellItemImageFactory factory)
                return false;

            var hr = factory.GetImage(new SIZE { cx = edge, cy = edge }, flags, out var hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero)
                return false;

            try
            {
                // The shell hands back a 32bpp DIB whose alpha is STRAIGHT (verified: pixels with a
                // colour channel greater than alpha exist), so Premultiply is the same step every other
                // PalImage icon takes on its way into the shared pool.
                if (!WindowsIconBits.TryReadBitmap(hBitmap, out var width, out var height, out var bgra))
                    return false;
                WindowsIconBits.Premultiply(bgra);
                image = new PalImage(width, height, bgra);
                return true;
            }
            finally { DeleteObject(hBitmap); }
        }
        catch { return false; }
        finally
        {
            if (item is not null)
            {
                try { Marshal.ReleaseComObject(item); } catch { /* best-effort */ }
            }
        }
    }

    /// <summary>An AUMID is <c>Name_PublisherId!AppId</c>: an underscore, then a bang, and no path
    /// separators. The shape check keeps KNOWNFOLDERID-prefixed parsing names (classic shortcuts seen
    /// through this same namespace) out of the packaged set.
    ///
    /// <para>Deliberately stricter than <c>WindowsAppEnvironment.LooksLikeAumid</c>, which answers the
    /// LAUNCH-side question ("would explorer resolve this as a shell id?") and therefore also accepts
    /// any non-rooted, non-existent string containing a bang. Keep the two questions separate: this one
    /// decides what is LISTED, that one decides where a click GOES. Tightening one without the other
    /// turns a listed app into one that will not launch; the only divergence is the underscore rule, so
    /// a malformed <c>x!y</c> still launches, it just never gets listed.</para>
    /// </summary>
    private static bool LooksLikePackagedParsingName(string parsingName)
    {
        if (string.IsNullOrEmpty(parsingName) || Path.IsPathRooted(parsingName))
            return false;
        if (parsingName.Contains('\\') || parsingName.Contains('/'))
            return false;
        var underscore = parsingName.IndexOf('_');
        var bang = parsingName.IndexOf('!');
        return underscore > 0 && bang > underscore;
    }

    private static string GetDisplayName(IShellItem item, int sigdn)
    {
        if (item.GetDisplayName(sigdn, out var ptr) != 0 || ptr == IntPtr.Zero)
            return string.Empty;
        try { return Marshal.PtrToStringUni(ptr) ?? string.Empty; }
        finally { Marshal.FreeCoTaskMem(ptr); }
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid,
                                        [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(int sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("70629033-e363-4a28-a567-0db78006e6d7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumShellItems
    {
        // celt is always 1 here; a sized array marshals to the wrong slots for this vtable.
        [PreserveSig] int Next(uint celt, out IShellItem rgelt, out uint pceltFetched);
        [PreserveSig] int Skip(uint celt);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IEnumShellItems ppenum);
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
