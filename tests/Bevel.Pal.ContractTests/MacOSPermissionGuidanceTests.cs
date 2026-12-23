using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Pal.ContractTests;

/// <summary>
/// macOS 27.3 split the old Device Control and Data Access grant into System &amp; App Protection
/// Override and Accessibility. These pin BOTH user-facing paths, which matters because the TCC
/// service and deep-link anchor stay the same while the name and the app the user must grant change.
/// </summary>
public class MacOSPermissionGuidanceTests
{
    [Fact]
    public void Pre27_3_keeps_the_legacy_accessibility_wording()
    {
        var guidance = new MacOSPermissionGuidance(usesSplitAccessControl: false);

        Assert.False(guidance.UsesSplitAccessControl);
        Assert.Equal("Accessibility", guidance.AccessibilitySettingsName);
        Assert.Equal("Privacy_Accessibility", guidance.AccessibilityPaneAnchor);
        Assert.Contains("Grant Accessibility", guidance.AccessibilityDeniedHint);
        Assert.DoesNotContain("System & App Protection Override", guidance.AccessibilityDeniedHint);
    }

    [Fact]
    public void Split_guidance_names_the_override_pane_and_the_bevel_app()
    {
        var guidance = new MacOSPermissionGuidance(usesSplitAccessControl: true);

        Assert.True(guidance.UsesSplitAccessControl);
        Assert.Equal("System & App Protection Override", guidance.AccessibilitySettingsName);
        Assert.Equal("Privacy_Accessibility", guidance.AccessibilityPaneAnchor);
        Assert.Contains("Grant Bevel in System Settings", guidance.AccessibilityDeniedHint);
        Assert.Contains("System & App Protection Override", guidance.AccessibilityDeniedHint);
        Assert.Contains("BevelHelper is covered by Bevel's grant", guidance.AccessibilityDeniedHint);
        Assert.DoesNotContain("Grant Accessibility", guidance.AccessibilityDeniedHint);
    }

    [Fact]
    public void The_deep_link_anchor_is_unchanged_across_the_split()
    {
        // 27.3 resolves this anchor to the override list; older releases resolve it to Accessibility.
        Assert.Equal(
            new MacOSPermissionGuidance(false).AccessibilityPaneAnchor,
            new MacOSPermissionGuidance(true).AccessibilityPaneAnchor);
    }

    [Fact]
    public void Current_matches_the_running_os_version()
    {
        Assert.Equal(
            OperatingSystem.IsMacOSVersionAtLeast(27, 3),
            MacOSPermissionGuidance.Current.UsesSplitAccessControl);
    }
}