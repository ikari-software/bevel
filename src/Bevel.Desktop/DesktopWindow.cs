using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Bevel.UI;
using Bevel.UI.Native;

namespace Bevel.Desktop;

/// <summary>
/// A borderless, full-screen window positioned at the desktop level
/// (kCGDesktopWindowLevel + 1 on macOS). Hosts the wallpaper and icon grid.
/// Per 02-macos-platform.md §3: uses safe in-process AppKit calls for
/// window level and collection behaviors — no helper dependency.
/// </summary>
public sealed class DesktopWindow : BevelWindow
{
    public DesktopWindow()
    {
        Title = "Bevel Desktop";
        WindowState = WindowState.Normal;
        SystemDecorations = SystemDecorations.None;
        ShowInTaskbar = false;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ApplyDesktopBehaviors();
    }

    private const int CGDesktopWindowLevel = -1000; // kCGDesktopWindowLevel

    /// <summary>
    /// Positions the window at desktop level on macOS. No-op on other platforms.
    /// </summary>
    private void ApplyDesktopBehaviors()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return;

        var handle = TryGetNativeHandle();
        if (handle == IntPtr.Zero) return;

        MacObjC.SetWindowLevel(handle, CGDesktopWindowLevel + 1);
        MacObjC.SetCollectionBehavior(handle,
            MacObjC.NSWindowCollectionBehaviorCanJoinAllSpaces |
            MacObjC.NSWindowCollectionBehaviorStationary |
            MacObjC.NSWindowCollectionBehaviorIgnoresCycle);
    }

    private IntPtr TryGetNativeHandle()
    {
        var handle = ((TopLevel)this).TryGetPlatformHandle();
        if (handle is INativePlatformHandleSurface surface)
            // Avalonia hands back the content NSView on macOS; setLevel:/setCollectionBehavior: are
            // NSWindow methods, so resolve the owning NSWindow first — else they were silent no-ops
            // and the desktop stayed at window level 0 instead of behind everything (bevel-rj8).
            return MacObjC.ResolveWindow(surface.Handle);
        return IntPtr.Zero;
    }
}
