using System.Reflection;

namespace Bevel.Taskbar;

/// <summary>
/// The version string the taskbar shows people (About dialog, Start menu footer). Every Bevel assembly
/// is stamped with the same version by Directory.Build.props (packaging passes the tag via -p:Version;
/// a plain dev build is 0.0.0-dev), so this assembly's attribute is the product version.
/// </summary>
public static class BevelVersion
{
    /// <summary>The version without "+&lt;git-sha&gt;" build metadata, e.g. "0.3.0" or "0.0.0-dev".</summary>
    public static string Display { get; } = Compute();

    /// <summary>"Bevel 0.3.0" — the Start menu's bottom line.</summary>
    public static string Label => "Bevel " + Display;

    private static string Compute()
    {
        var asm = typeof(BevelVersion).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(info))
        {
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}
