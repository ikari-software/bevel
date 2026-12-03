using System.Reflection;
using Avalonia.Controls;

namespace Bevel.Taskbar;

/// <summary>
/// bevel-n41t: force Avalonia to re-read live screen geometry before bar-anchored popups
/// (Start menu, taskbar tooltips/previews, clock tip) are laid out.
///
/// <para>On macOS, <c>Avalonia.Native</c>'s <c>ScreensBase</c> caches the screens list and
/// <c>WorkingArea</c> and only re-queries natively on <c>CGDisplayReconfiguration</c>
/// notifications. Hiding the macOS Dock (what <c>MacOSDockController</c> does at startup, and on
/// every re-claim) changes <c>NSScreen.visibleFrame</c> WITHOUT any such notification, so a cache
/// captured while the Dock was visible stays stale. A stale <c>WorkingArea</c> whose bottom edge
/// sits below the bar pushes a bar-anchored <c>Popup</c> off it: Avalonia's
/// <c>SlideY</c> constraint adjustment slides the popup up by (Dock height − bar height), producing
/// the visible gap above the taskbar. Re-reading geometry before every popup opens closes it.</para>
///
/// <para>There is no public invalidation API on <see cref="Screens"/>. Avalonia's
/// <c>ScreensBase&lt;,&gt;.OnChanged()</c> would invalidate + re-query but also raise
/// <c>Screens.Changed</c>, which re-enters our own re-anchor handler; instead we reflectively clear
/// the two cached fields (<c>_allScreens</c> / <c>_screenCount</c>) on the private
/// <c>Screens._iScreenImpl</c>. The next <c>Primary</c>/<c>All</c>/<c>ScreenFrom*</c> read then
/// re-queries natively (reusing the existing <c>Screen</c> instances) with no event. Defensive:
/// any reflection failure is swallowed — worst case is the pre-existing stale read, never a crash.
/// Must be called on the UI thread.</para>
/// </summary>
internal static class ScreenRefresh
{
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    /// <summary>Drops the cached screens list + count so the next read re-scans native geometry.
    /// Takes <c>object?</c> (a <see cref="Screens"/> in production) so it can be driven against any
    /// object exposing the same private field names; null/unknown shapes are a silent no-op.</summary>
    public static void Invalidate(object? screens)
    {
        if (screens is null) return;
        try
        {
            var impl = FindField(screens.GetType(), "_iScreenImpl")?.GetValue(screens);
            if (impl is null) return;
            var type = impl.GetType();
            FindField(type, "_allScreens")?.SetValue(impl, null);
            FindField(type, "_screenCount")?.SetValue(impl, null);
        }
        catch { /* defensive: never break popup placement over a reflection miss */ }
    }

    private static FieldInfo? FindField(Type type, string name)
    {
        for (var t = type; t is not null; t = t.BaseType)
            if (t.GetField(name, Instance) is { } f) return f;
        return null;
    }
}
