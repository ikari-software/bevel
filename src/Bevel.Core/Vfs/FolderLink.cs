using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Bevel.Core.Vfs;

/// <summary>
/// A directory entry that points at another folder: a symlink, or on Windows a junction. File
/// operations must act on the link itself. Walking into one moves or deletes files outside the
/// selection, and never ends when the link points at its own ancestor.
/// </summary>
public static class FolderLink
{
    /// <summary>Where the link at <paramref name="path"/> points, or null when it is not a folder link.
    /// Cloud placeholders are reparse points too but have no target, so they count as real folders.</summary>
    public static string? TargetOf(string path)
    {
        var info = new DirectoryInfo(path);
        return info.Exists || info.LinkTarget is not null ? info.LinkTarget : null;
    }

    /// <summary>Creates a link at <paramref name="path"/>. On Windows a local absolute target becomes a
    /// junction, because creating a symlink there needs administrator rights or Developer Mode.</summary>
    public static void Create(string path, string target)
    {
        if (Directory.Exists(path) || File.Exists(path))
            throw new IOException($"'{Path.GetFileName(path)}' already exists.");
        if (OperatingSystem.IsWindows() && Path.IsPathFullyQualified(target)
            && !target.StartsWith(@"\\", StringComparison.Ordinal))
            CreateJunction(path, target);
        else
            Directory.CreateSymbolicLink(path, target);
    }

    [SupportedOSPlatform("windows")]
    private static void CreateJunction(string path, string target)
    {
        // REPARSE_DATA_BUFFER, mount point form: the NT path, then the path shown to people.
        var nt = Encoding.Unicode.GetBytes(@"\??\" + target);
        var shown = Encoding.Unicode.GetBytes(target);
        var data = new byte[16 + nt.Length + 2 + shown.Length + 2];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0xA0000003);                          // IO_REPARSE_TAG_MOUNT_POINT
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), (ushort)(data.Length - 8)); // length after this header
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), (ushort)nt.Length);        // NT path starts at 0
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), (ushort)(nt.Length + 2));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), (ushort)shown.Length);
        nt.CopyTo(data, 16);
        shown.CopyTo(data, 16 + nt.Length + 2);

        Directory.CreateDirectory(path);
        try
        {
            const uint genericWrite = 0x40000000, openExisting = 3, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
            using var handle = CreateFileW(path, genericWrite, 0, 0, openExisting, backupSemantics | openReparsePoint, 0);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            const uint setReparsePoint = 0x000900A4;
            if (!DeviceIoControl(handle, setReparsePoint, data, data.Length, 0, 0, out _, 0))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        catch (Win32Exception ex)
        {
            Directory.Delete(path);
            throw new IOException($"Could not create the link '{Path.GetFileName(path)}': {ex.Message}", ex);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(
        string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device, uint code, byte[] input, int inputSize, nint output, int outputSize, out int returned, nint overlapped);
}
