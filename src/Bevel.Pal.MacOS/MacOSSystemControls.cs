using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Bevel.Pal.Abstractions;
using static Bevel.Pal.MacOS.CoreFoundationInterop;

namespace Bevel.Pal.MacOS;

/// <summary>Bounded, user-initiated status reads. No microphone, location or automation permission.</summary>
public sealed class MacOSSystemControls : ISystemControls
{
    private const uint Global = 0x676c6f62, Output = 0x6f757470; // glob, outp
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Address(uint Selector, uint Scope, uint Channel = 0);
    private static readonly Address DefaultDevice = new(0x644f7574, Global); // dOut
    private static readonly Address Name = new(0x6c6e616d, Global); // lnam
    private static readonly Address Level = new(0x766d7663, Output); // vmvc
    private static readonly Address Mute = new(0x6d757465, Output); // mute

    [DllImport(Frameworks.CoreAudio)]
    private static extern int AudioObjectGetPropertyData(uint id, in Address address,
        uint qualifierSize, nint qualifier, ref uint size, out uint data);
    [DllImport(Frameworks.CoreAudio, EntryPoint = "AudioObjectGetPropertyData")]
    private static extern int ReadName(uint id, in Address address,
        uint qualifierSize, nint qualifier, ref uint size, out nint data);
    [DllImport(Frameworks.AudioToolbox)]
    private static extern int AudioHardwareServiceGetPropertyData(uint id, in Address address,
        uint qualifierSize, nint qualifier, ref uint size, out uint data);
    [DllImport(Frameworks.AudioToolbox)]
    private static extern int AudioHardwareServiceIsPropertySettable(uint id, in Address address, out byte writable);
    [DllImport(Frameworks.AudioToolbox)]
    private static extern int AudioHardwareServiceSetPropertyData(uint id, in Address address,
        uint qualifierSize, nint qualifier, uint size, in uint data);

    private static uint CurrentDevice()
    {
        uint size = sizeof(uint);
        return AudioObjectGetPropertyData(1, DefaultDevice, 0, 0, ref size, out uint id) == 0 ? id : 0;
    }

    private static bool Writable(uint id, Address address) =>
        AudioHardwareServiceIsPropertySettable(id, address, out byte writable) == 0 && writable != 0;

    private static AudioOutput? ReadOutput()
    {
        uint id = CurrentDevice();
        if (id == 0) return null;
        string label = "Default output";
        uint size = (uint)IntPtr.Size;
        if (ReadName(id, Name, 0, 0, ref size, out var name) == 0 && name != 0)
        {
            try { label = CFStringToManaged(name) ?? label; }
            finally { CFRelease(name); }
        }
        size = sizeof(uint);
        int? volume = null;
        if (AudioHardwareServiceGetPropertyData(id, Level, 0, 0, ref size, out var data) == 0 &&
            BitConverter.UInt32BitsToSingle(data) is >= 0 and <= 1)
            volume = (int)Math.Round(BitConverter.UInt32BitsToSingle(data) * 100);
        size = sizeof(uint);
        bool? muted = AudioHardwareServiceGetPropertyData(id, Mute, 0, 0, ref size, out data) == 0 ? data != 0 : null;
        return new(id.ToString(CultureInfo.InvariantCulture), label, volume, muted,
            volume != null && Writable(id, Level), muted != null && Writable(id, Mute));
    }

    public Task<AudioOutput?> SetOutputAsync(string expectedDevice, int? volume, bool? mute, CancellationToken ct) =>
        Task.Run<AudioOutput?>(() =>
        {
            if (!OperatingSystem.IsMacOS() || !uint.TryParse(expectedDevice, out uint device) ||
                device == 0 || device != CurrentDevice() || volume is < 0 or > 100 || (mute == null) == (volume == null))
                return null;
            var property = volume != null ? Level : Mute;
            if (!Writable(device, property)) return null;
            uint data = volume is int level ? BitConverter.SingleToUInt32Bits(level / 100f) : mute == true ? 1u : 0u;
            ct.ThrowIfCancellationRequested();
            if (CurrentDevice() != device ||
                AudioHardwareServiceSetPropertyData(device, property, 0, 0, sizeof(uint), data) != 0) return null;
            return ReadOutput();
        }, ct);

    public Task<SystemStatus> ReadAsync(CancellationToken ct) => Task.Run(async () =>
    {
        if (!OperatingSystem.IsMacOS()) return new SystemStatus();
        AudioOutput? output = null;
        bool? network = null;
        try { output = ReadOutput(); } catch (Exception) { }
        try { network = NetworkInterface.GetIsNetworkAvailable(); } catch (Exception) { }
        var power = QueryAsync("/usr/bin/pmset", ["-g", "batt"], ct);
        var input = await QueryAsync("/usr/bin/defaults",
            ["read", "com.apple.HIToolbox", "AppleCurrentKeyboardLayoutInputSourceID"], ct);
        return new SystemStatus(output, network, PowerText(await power),
            input?.Replace("com.apple.keylayout.", "", StringComparison.Ordinal));
    }, ct);

    internal static string? PowerText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        int end = text.IndexOf('%');
        if (end < 0) return text.Contains("AC Power", StringComparison.Ordinal) ? "AC power" : null;
        int start = end;
        while (start > 0 && char.IsAsciiDigit(text[start - 1])) start--;
        if (!int.TryParse(text.AsSpan(start, end - start), out int charge) || charge is < 0 or > 100) return null;
        return $"{charge}% · " + (text.Contains("AC Power", StringComparison.Ordinal) ? "Plugged in" : "On battery");
    }

    private static async Task<string?> QueryAsync(string tool, string[] arguments, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        using var proc = new Process { StartInfo = new(tool) { UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true } };
        foreach (var arg in arguments) proc.StartInfo.ArgumentList.Add(arg);
        try
        {
            if (!proc.Start()) return null;
            var output = proc.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = proc.StandardError.ReadToEndAsync(limit.Token);
            await proc.WaitForExitAsync(limit.Token);
            await errors;
            return proc.ExitCode == 0 ? (await output).Trim() : null;
        }
        catch (Exception)
        {
            try { if (!proc.HasExited) proc.Kill(); } catch (Exception) { }
            return null;
        }
    }
}
