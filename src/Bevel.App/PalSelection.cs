namespace Bevel.App;

using System.Runtime.InteropServices;

/// <summary>Which concrete PAL the composition root wires up (DI-02).</summary>
public enum PalKind
{
    /// <summary>Deterministic in-memory PAL, for the demo and UI tests.</summary>
    Fake,

    /// <summary>macOS PAL (stubs at M0; native integration lands M1+).</summary>
    MacOS,

    /// <summary>Windows PAL (bootstrap stubs at bevel-ncfp.1; Win32 integration lands per unit).</summary>
    Windows,

    /// <summary>The Linux preview: real files, programs and session; no windows or tray icons.</summary>
    Linux,
}

/// <summary>
/// Resolves the PAL from the command line. <c>--pal=fake</c> / <c>--pal=macos</c> /
/// <c>--pal=windows</c> / <c>--pal=linux</c> (aliases <c>mac</c>/<c>osx</c> and <c>win</c>).
/// Defaults to the host's own PAL (DI-02), so invented windows only appear when somebody asks for them.
/// </summary>
public static class PalSelector
{
    public static PalKind FromArgs(string[] args)
    {
        foreach (var arg in args)
        {
            var value = arg switch
            {
                _ when arg.StartsWith("--pal=", StringComparison.OrdinalIgnoreCase) => arg["--pal=".Length..],
                _ => null,
            };

            if (value is null)
            {
                continue;
            }

            return value.ToLowerInvariant() switch
            {
                "macos" or "mac" or "osx" => PalKind.MacOS,
                "windows" or "win" => PalKind.Windows,
                "linux" => PalKind.Linux,
                _ => PalKind.Fake,
            };
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return PalKind.MacOS;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return PalKind.Windows;

        return OperatingSystem.IsLinux() ? PalKind.Linux : PalKind.Fake;
    }
}
