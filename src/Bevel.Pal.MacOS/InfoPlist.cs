using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace Bevel.Pal.MacOS;

/// <summary>Reads the bundle id out of an Info.plist, XML or binary, without native interop.</summary>
internal static class InfoPlist
{
    private const string Key = "CFBundleIdentifier";

    public static string? BundleIdentifier(byte[] plist)
    {
        try
        {
            var id = plist.AsSpan().StartsWith("bplist00"u8) ? FromBinary(plist) : FromXml(plist);
            return string.IsNullOrWhiteSpace(id) ? null : id.Trim();
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return null;   // damaged file
        }
    }

    private static string? FromXml(byte[] plist)
    {
        var m = Regex.Match(Encoding.UTF8.GetString(plist), $@"<key>\s*{Key}\s*</key>\s*<string>([^<]*)</string>");
        return m.Success ? m.Groups[1].Value : null;
    }

    // Layout: objects, then a table with each object's offset, then a 32-byte trailer. The top object is a
    // dictionary: its count, that many key references, then as many value references.
    private static string? FromBinary(byte[] data)
    {
        var trailer = data.AsSpan(data.Length - 32);
        int offsetSize = trailer[6], refSize = trailer[7];
        var top = Number(trailer.Slice(16, 8));
        var table = Number(trailer.Slice(24, 8));

        var at = ObjectAt(top);
        if (data[at] >> 4 != 0xD) return null;
        var count = Count(ref at);
        for (var i = 0; i < count; i++)
            if (Text(Reference(at + i * refSize)) == Key)
                return Text(Reference(at + (count + i) * refSize));
        return null;

        int ObjectAt(int index) => Number(data.AsSpan(table + index * offsetSize, offsetSize));
        int Reference(int position) => Number(data.AsSpan(position, refSize));

        // Moves past the marker. A count of 15 or more follows it as an integer object.
        int Count(ref int position)
        {
            var low = data[position++] & 0xF;
            if (low != 0xF) return low;
            var size = 1 << (data[position++] & 0xF);
            position += size;
            return Number(data.AsSpan(position - size, size));
        }

        string? Text(int index)
        {
            var position = ObjectAt(index);
            var kind = data[position] >> 4;
            if (kind is not (5 or 6)) return null;
            var length = Count(ref position);
            return kind == 5
                ? Encoding.ASCII.GetString(data, position, length)
                : Encoding.BigEndianUnicode.GetString(data, position, checked(length * 2));
        }
    }

    private static int Number(ReadOnlySpan<byte> bytes)
    {
        Span<byte> wide = stackalloc byte[8];
        wide.Clear();
        bytes.CopyTo(wide[(8 - bytes.Length)..]);
        return checked((int)BinaryPrimitives.ReadInt64BigEndian(wide));
    }
}
