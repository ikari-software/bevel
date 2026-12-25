using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bevel.ComponentBus;

/// <summary>
/// Where ONE component instance learns the bus port, its own key and the socket identity it must use. Give
/// each instance its own file, and never put the bus nonce in one: whoever holds the nonce can pose as every
/// component. This file is the REPLACEMENT for socket
/// permissions: NetMQ has no ipc:// on Windows, so the bus is loopback TCP with no filesystem gate
/// of its own. Only the user can read it: 0600 in a 0700 directory on Unix, the profile's ACL on Windows.
/// </summary>
public static class ComponentBusEndpointFile
{
    /// <summary>Internal shape, public only so the source-generated context can see it.</summary>
    public sealed record Endpoint(
        [property: JsonPropertyName("port")] int Port,
        [property: JsonPropertyName("keyBase64")] string KeyBase64,
        [property: JsonPropertyName("identity")] string Identity);

    /// <summary>Writes the file for the instance that owns <paramref name="instanceKey"/>
    /// (<see cref="ComponentBusServer.InstanceKey"/>).</summary>
    public static void Write(string path, int port, byte[] instanceKey)
    {
        path = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(path)!;
        // Private from the first byte: restricting the file afterwards leaves a moment where others can open it.
        // On Windows both inherit the user profile's user-only ACL — the same "0700 equivalent"
        // BevelRuntimeDir documents for the existing sockets.
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else
        {
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var temp = path + "." + Guid.NewGuid().ToString("n") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, options))
                JsonSerializer.Serialize(file, new Endpoint(port, Convert.ToBase64String(instanceKey),
                    ComponentBusServer.PeerIdentity(instanceKey)), BusJsonContext.Default.Endpoint);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    public static (int Port, byte[] InstanceKey, string Identity) Read(string path)
    {
        var e = JsonSerializer.Deserialize(File.ReadAllText(path), BusJsonContext.Default.Endpoint)
                ?? throw new InvalidDataException($"empty component-bus endpoint file: {path}");
        return (e.Port, Convert.FromBase64String(e.KeyBase64), e.Identity);
    }
}
