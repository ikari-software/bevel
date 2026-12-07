using Avalonia;
using Avalonia.Headless;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;

namespace Bevel.Benchmarks;

internal static class Program
{
    public static void Main(string[] args)
    {
        // Theme-apply measurement is NOT a BDN benchmark: constructing brushes VerifyAccess()es the
        // UI thread and BDN's engine thread isn't it. This mode brings the headless app up on this
        // (main = UI) thread and times the colourway switch directly — see ThemeSwitchBenchmarks.
        if (args.Length > 0 && args[0] == "--measure-theme-switch")
        {
            AvaloniaHarness.Ensure();
            ThemeSwitchBenchmarks.Run();
            return;
        }

        // Filer 100k end-to-end probe (bevel-b8t): a real temporary folder, the actual Filer window,
        // forced layout and frame captures on this (UI) thread. Not a BDN benchmark: the whole
        // point is the live dispatcher/enumeration pipeline and rendered frames.
        if (args.Length > 0 && args[0] == "--measure-filer-100k")
        {
            AvaloniaHarness.Ensure();
            FilerWindowPerfProbe.Run();
            return;
        }

        // Bring up the headless Skia platform ONCE for this process. Several hot paths decode or
        // rasterize an Avalonia Bitmap (TrayIconTint, the vector glyphs), and BenchConfig pins an
        // in-process toolchain so every benchmark runs in this same, already-initialized process
        // (an out-of-process toolchain would re-enter Main per benchmark and re-run this).
        AvaloniaHarness.Ensure();

        var config = DefaultConfig.Instance
            .AddJob(Job.ShortRun.WithToolchain(InProcessEmitToolchain.Instance))
            .AddDiagnoser(MemoryDiagnoser.Default);

        // No args → run everything non-interactively (CI/one-shot); otherwise honour BDN's filters.
        if (args.Length == 0)
            args = new[] { "--filter", "*" };

        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
    }
}

/// <summary>One-time headless-Avalonia + Skia bootstrap, safe to call more than once per process.</summary>
internal static class AvaloniaHarness
{
    private static readonly object Gate = new();
    private static bool _ready;

    public static void Ensure()
    {
        if (_ready) return;
        lock (Gate)
        {
            if (_ready) return;
            AppBuilder.Configure<Bevel.App.App>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .SetupWithoutStarting();
            _ready = true;
        }
    }
}
