using Bevel.Pal.Abstractions;
using Xunit;

namespace Bevel.Pal.Windows.Tests;

[Collection("WindowsShellSta")]
public class WindowsThumbnailProviderTests
{
    [Fact]
    public async Task A_picture_previews_as_itself_and_other_files_do_not()
    {
        var provider = new WindowsThumbnailProvider();
        Assert.True(provider.CanPreview("a/Photo.JPG"));
        Assert.False(provider.CanPreview("a/notes.txt"));
        Assert.False(provider.CanPreview(""));
        if (!OperatingSystem.IsWindows()) return;

        var dir = Directory.CreateTempSubdirectory("bevel-thumb");
        try
        {
            // 400×200, left half solid blue, right half half-transparent red.
            var bgra = new byte[400 * 200 * 4];
            for (int i = 0; i < bgra.Length; i += 4)
            {
                bool left = i / 4 % 400 < 200;
                (bgra[i], bgra[i + 2], bgra[i + 3]) = left ? ((byte)255, (byte)0, (byte)255) : ((byte)0, (byte)255, (byte)128);
            }
            var png = Path.Combine(dir.FullName, "p.png");
            File.WriteAllBytes(png, WindowsWindowManager.EncodePng(bgra, 400, 200, 0, 0, preserveAlpha: true));

            var image = await provider.GetThumbnailAsync(png.Replace('\\', '/'), 192);   // Filer's path form
            Assert.NotNull(image);
            Assert.Equal((192, 96), (image.Width, image.Height));
            byte[] At(int x) => image.Bgra[((48 * 192 + x) * 4)..((48 * 192 + x) * 4 + 4)];
            Assert.Equal(new byte[] { 255, 0, 0, 255 }, At(40));
            var right = At(150);   // premultiplied, as PalImage carries it
            Assert.InRange(right[3], 120, 136);
            Assert.InRange(right[2], 120, 136);

            var broken = Path.Combine(dir.FullName, "broken.png");
            File.WriteAllText(broken, "not a picture");
            Assert.Null(await provider.GetThumbnailAsync(broken, 192));
        }
        finally { try { dir.Delete(true); } catch { } }
    }
}
