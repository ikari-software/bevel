using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Bevel.Pal.Abstractions;

namespace Bevel.Pal.Windows;

/// <summary>Read the foreground input language, power and default multimedia render endpoint
/// locally. All COM activation, polling and writes run away from the dispatcher.</summary>
public sealed class WindowsSystemControls : ISystemControls
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Power
    {
        public byte Ac, Flags, Percent, Saver;
        public uint Left, Full;
    }

    [DllImport("kernel32")]
    private static extern bool GetSystemPowerStatus(out Power status);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, nint pid);
    [DllImport("user32")] private static extern nint GetKeyboardLayout(uint threadId);

    public Task<SystemStatus> ReadAsync(CancellationToken ct) => Task.Run(() =>
    {
        if (!OperatingSystem.IsWindows()) return new SystemStatus();
        AudioOutput? audio = null;
        string? power = null, input = null;
        bool? online = null;
        try { audio = Endpoint(null, null, null, ct); } catch (COMException) { }
        catch (Exception ex) when (ex is InvalidCastException or UnauthorizedAccessException or NotSupportedException) { }
        try { online = IsOnline(Connectivity(), HasGateway()); } catch (NetworkInformationException) { }
        if (GetSystemPowerStatus(out var status)) power = PowerText(status.Ac, status.Flags, status.Percent);
        try
        {
            var id = GetKeyboardLayout(GetWindowThreadProcessId(GetForegroundWindow(), 0));
            if (id != 0) input = CultureInfo.GetCultureInfo((int)(id & 0xffff)).DisplayName;
        }
        catch (CultureNotFoundException) { }
        return new SystemStatus(audio, online, power, input);
    }, ct);

    // NLM_CONNECTIVITY_IPV4_INTERNET | NLM_CONNECTIVITY_IPV6_INTERNET
    private const int Internet = 0x0040 | 0x0400;

    /// <summary>A WSL or Hyper-V switch is always up, so an adapter being up proves nothing. Online means
    /// Windows reports internet, or there is a router to talk to (a LAN with no internet).</summary>
    internal static bool IsOnline(int? connectivity, bool hasGateway) =>
        (connectivity & Internet) > 0 || connectivity != 0 && hasGateway;

    private static bool HasGateway() => NetworkInterface.GetAllNetworkInterfaces().Any(n =>
        n.OperationalStatus == OperationalStatus.Up &&
        n.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(System.Net.IPAddress.Any)));

    /// <summary>The Network List Manager's NLM_CONNECTIVITY flags (0 = disconnected), or null when it
    /// cannot be asked.</summary>
    [SupportedOSPlatform("windows")]
    internal static int? Connectivity()
    {
        object? manager = null;
        try
        {
            manager = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"))!);
            return ((INetworkListManager)manager!).GetConnectivity();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException) { return null; }
        finally { if (manager is not null) Marshal.ReleaseComObject(manager); }
    }

    internal static string? PowerText(byte ac, byte flags, byte percent)
    {
        string? source = ac switch { 0 => "On battery", 1 => "AC power", _ => null };
        if (flags == 255 || (flags & 128) != 0 || percent > 100) return source;
        return $"{percent}%" + (source == null ? "" : " · " + source);
    }

    public Task<AudioOutput?> SetOutputAsync(string expectedDevice, int? volume, bool? mute, CancellationToken ct) =>
        Task.Run(() =>
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(expectedDevice) ||
                volume is < 0 or > 100 || (volume == null) == (mute == null)) return null;
            return Endpoint(expectedDevice, volume, mute, ct);
        }, ct);

    [SupportedOSPlatform("windows")]
    private static AudioOutput? Endpoint(string? expected, int? level, bool? mute, CancellationToken token)
    {
        var clsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        var type = Type.GetTypeFromCLSID(clsid);
        if (type == null) return null;
        var devices = (IDevices)Activator.CreateInstance(type)!;
        IDevice? device = null;
        object? control = null;
        try
        {
            devices.GetDefaultAudioEndpoint(0, 1, out device); // render, multimedia
            device.GetId(out string id);
            if (expected != null && id != expected) return null;
            var iid = typeof(IEndpointVolume).GUID;
            device.Activate(ref iid, 23, 0, out control);
            var endpoint = (IEndpointVolume)control;
            token.ThrowIfCancellationRequested();
            if (level != null) endpoint.SetMasterVolumeLevelScalar(level.Value / 100f, 0);
            if (mute != null) endpoint.SetMute(mute.Value, 0);
            endpoint.GetMasterVolumeLevelScalar(out float actual);
            endpoint.GetMute(out bool muted);
            return new(id, "Default output", (int)Math.Round(actual * 100), muted, true, true);
        }
        finally
        {
            if (control != null) Marshal.ReleaseComObject(control);
            if (device != null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(devices);
        }
    }

    // Method positions follow netlistmgr.h including the unused entries.
    [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkListManager
    {
        nint GetNetworks(int flags);
        nint GetNetwork(Guid id);
        nint GetNetworkConnections();
        nint GetNetworkConnection(Guid id);
        [return: MarshalAs(UnmanagedType.VariantBool)] bool IsConnectedToInternet();
        [return: MarshalAs(UnmanagedType.VariantBool)] bool IsConnected();
        int GetConnectivity();
    }

    // Method positions follow mmdeviceapi.h and endpointvolume.h including the unused entries.
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevices
    {
        void EnumAudioEndpoints(int flow, uint mask, out nint collection);
        void GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid iid, uint clsCtx, nint activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object control);
        void OpenPropertyStore(uint access, out nint store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEndpointVolume
    {
        void RegisterControlChangeNotify(nint callback);
        void UnregisterControlChangeNotify(nint callback);
        void GetChannelCount(out uint count);
        void SetMasterVolumeLevel(float db, nint context);
        void SetMasterVolumeLevelScalar(float value, nint context);
        void GetMasterVolumeLevel(out float db);
        void GetMasterVolumeLevelScalar(out float value);
        void SetChannelVolumeLevel(uint channel, float db, nint context);
        void SetChannelVolumeLevelScalar(uint channel, float value, nint context);
        void GetChannelVolumeLevel(uint channel, out float db);
        void GetChannelVolumeLevelScalar(uint channel, out float value);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, nint context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
