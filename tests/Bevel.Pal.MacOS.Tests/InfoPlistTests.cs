using System.Text;
using Bevel.Pal.MacOS;
using Xunit;

namespace Bevel.Pal.MacOS.Tests;

public class InfoPlistTests
{
    [Fact]
    public void Reads_the_bundle_id_from_xml() => Assert.Equal("com.apple.Safari", InfoPlist.BundleIdentifier(
        Encoding.UTF8.GetBytes("""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>CFBundleName</key><string>Safari</string>
              <key>CFBundleIdentifier</key>
              <string>com.apple.Safari</string>
            </dict></plist>
            """)));

    // Laid out by hand from the format: { CFBundleName: Safari, CFBundleIdentifier: com.apple.Safari }.
    // The id is 16 characters and its key 18, so both use the long count form.
    private static byte[] Binary()
    {
        byte[][] objects =
        [
            [0xD2, 1, 2, 3, 4],
            [0x5C, .. "CFBundleName"u8],
            [0x5F, 0x10, 18, .. "CFBundleIdentifier"u8],
            [0x56, .. "Safari"u8],
            [0x5F, 0x10, 16, .. "com.apple.Safari"u8],
        ];
        var data = new List<byte>("bplist00"u8.ToArray());
        var offsets = new List<byte>();
        foreach (var o in objects) { offsets.Add((byte)data.Count); data.AddRange(o); }
        var table = (byte)data.Count;
        data.AddRange(offsets);
        data.AddRange([0, 0, 0, 0, 0, 0, 1, 1]);
        data.AddRange([0, 0, 0, 0, 0, 0, 0, 5]);
        data.AddRange([0, 0, 0, 0, 0, 0, 0, 0]);
        data.AddRange([0, 0, 0, 0, 0, 0, 0, table]);
        return [.. data];
    }

    [Fact]
    public void Reads_the_bundle_id_from_binary() =>
        Assert.Equal("com.apple.Safari", InfoPlist.BundleIdentifier(Binary()));

    [Fact]
    public void A_missing_or_damaged_file_has_no_bundle_id()
    {
        Assert.Null(InfoPlist.BundleIdentifier([]));
        Assert.Null(InfoPlist.BundleIdentifier("bplist00"u8.ToArray()));
        var good = Binary();
        for (var i = 8; i < good.Length; i++)
        {
            var bad = (byte[])good.Clone();
            bad[i] = 0xFF;
            InfoPlist.BundleIdentifier(bad);   // any answer, no exception
            InfoPlist.BundleIdentifier(good[..i]);
        }
    }
}
