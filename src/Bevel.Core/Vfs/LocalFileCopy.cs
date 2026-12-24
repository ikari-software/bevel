using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Bevel.Core.Vfs;

/// <summary>
/// Copies one local file so that the destination is only ever the old file or the complete new one. The
/// data goes to a temporary sibling that is renamed at the end, so a full disk, a cancel or a killed
/// process can't leave half a file under the real name. The OS does the copying, which keeps the dates,
/// attributes, Unix mode and, on Windows, the alternate streams that mark a file as downloaded.
/// </summary>
public static class LocalFileCopy
{
    /// <summary>Blocks for the whole copy: call it off the UI thread. Overwrites <paramref name="destination"/>.
    /// A cancel stops a copy midway on Windows and takes effect after the current file elsewhere.</summary>
    public static void Copy(string source, string destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var folder = Path.GetDirectoryName(destination)
            ?? throw new IOException($"'{destination}' is not a file path.");
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $"~bevel-{Guid.NewGuid().ToString("N")[..8]}.tmp");
        try
        {
            if (OperatingSystem.IsWindows()) CopyOnWindows(source, temp, ct);
            else File.Copy(source, temp);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.SetAttributes(temp, FileAttributes.Normal);   // a read-only source makes a read-only copy
                    File.Delete(temp);
                }
            }
            catch { /* the original error matters more */ }
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CopyOnWindows(string source, string destination, CancellationToken ct)
    {
        var cancel = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(cancel, 0);
            // Disposing the registration waits for a running callback, so the flag outlives every write.
            using var _ = ct.Register(() => Marshal.WriteInt32(cancel, 1));
            if (CopyFileExW(Extended(source), Extended(destination), 0, 0, cancel, 0)) return;

            var error = Marshal.GetLastPInvokeError();
            ct.ThrowIfCancellationRequested();
            throw new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000) | error);
        }
        finally { Marshal.FreeHGlobal(cancel); }
    }

    /// <summary>The form that lifts the 260-character limit, which .NET applies to its own calls only.</summary>
    private static string Extended(string path)
    {
        path = Path.GetFullPath(path);
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
            : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileExW(
        string source, string destination, nint progress, nint data, nint cancel, uint flags);
}
