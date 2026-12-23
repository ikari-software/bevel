namespace Bevel.Pal.Abstractions;

/// <summary>
/// The user-facing macOS privacy settings that moved in macOS 27.3.
///
/// macOS 27.3 split the old accessibility-style grant in two: window managers and other apps that
/// control the system belong under <b>System &amp; App Protection Override</b>, while the narrower
/// <b>Accessibility</b> list is for designated assistive technologies. Bevel belongs in the former.
/// The underlying TCC service is unchanged, and the same System Settings anchor opens the legacy
/// Accessibility pane on earlier macOS releases, so callers must vary their guidance, not their grant
/// check.
/// </summary>
public sealed class MacOSPermissionGuidance
{
    public MacOSPermissionGuidance(bool usesSplitAccessControl)
    {
        UsesSplitAccessControl = usesSplitAccessControl;
    }

    /// <summary>The active macOS release's guidance (the split starts at 27.3).</summary>
    public static MacOSPermissionGuidance Current { get; } = new(
        OperatingSystem.IsMacOSVersionAtLeast(27, 3));

    public bool UsesSplitAccessControl { get; }

    /// <summary>The System Settings row where Bevel's window-management grant lives.</summary>
    public string AccessibilitySettingsName => UsesSplitAccessControl
        ? "System & App Protection Override"
        : "Accessibility";

    /// <summary>
    /// The URL anchor works on both sides of the split: on 27.3 it opens System &amp; App Protection
    /// Override; on earlier releases it opens Accessibility.
    /// </summary>
    public string AccessibilityPaneAnchor => "Privacy_Accessibility";

    /// <summary>Onboarding copy for a missing window-management grant.</summary>
    public string AccessibilityDeniedHint => UsesSplitAccessControl
        ? "Grant Bevel in System Settings > Privacy & Security > System & App Protection Override " +
          "to enable window management. BevelHelper is covered by Bevel's grant. No restart required."
        : "Grant Accessibility (to BevelHelper) in System Settings to enable window management. " +
          "No restart required.";
}