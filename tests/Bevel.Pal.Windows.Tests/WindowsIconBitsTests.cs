using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit;

namespace Bevel.Pal.Windows.Tests;

/// <summary>
/// The HICON → BGRA conversion shared by the taskbar's window icons and the file/app type icons
/// (bevel-epsz). Portable facts run everywhere; the Windows-only ones use real icons off
/// <c>%WINDIR%</c> binaries and are gated with an early return so the file still passes on the
/// macOS/Linux CI runners.
/// </summary>
[Collection("WindowsShellSta")]   // runs alone: other tests would add to the counted GDI objects
public class WindowsIconBitsTests
{
    [Fact]
    public void A_null_handle_is_no_icon_not_an_error()
    {
        Assert.False(WindowsIconBits.TryRead(IntPtr.Zero, out int w, out int h, out var bgra));
        Assert.Equal(0, w);
        Assert.Equal(0, h);
        Assert.Empty(bgra);
    }

    [Fact]
    public void Premultiply_scales_colour_by_alpha_and_leaves_opaque_pixels_alone()
    {
        // b,g,r,a per pixel: half-transparent mid grey, then an opaque pixel that must not change.
        var bgra = new byte[] { 200, 100, 50, 128, 200, 100, 50, 255 };
        WindowsIconBits.Premultiply(bgra);
        Assert.Equal(new byte[] { 100, 50, 25, 128, 200, 100, 50, 255 }, bgra);
    }

    [Fact]
    public void Windows_reads_a_real_icon_with_its_alpha_channel_intact()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!TryExtract(@"C:\Windows\explorer.exe", 64, out var hIcon)) return;

        try
        {
            Assert.True(WindowsIconBits.TryRead(hIcon, out int w, out int h, out var bgra));
            Assert.Equal(64, w);
            Assert.Equal(64, h);
            Assert.Equal(64 * 64 * 4, bgra.Length);

            // Explorer's icon has transparent corners and opaque middle. Both halves matter: all-zero
            // alpha is the invisible-icon bug, all-255 is the solid-square bug.
            int transparent = 0, opaque = 0;
            for (int i = 3; i < bgra.Length; i += 4)
            {
                if (bgra[i] == 0) transparent++;
                else if (bgra[i] == 255) opaque++;
            }
            Assert.True(transparent > 0, "no transparent pixel: alpha was forced opaque");
            Assert.True(opaque > 0, "no opaque pixel: the icon decoded fully transparent");
        }
        finally { DestroyIcon(hIcon); }
    }

    /// <summary>
    /// The shell re-enumerates every 2 s for the life of the session and renders a cold icon for
    /// every newly-seen window, so the conversion must return every GDI object it takes:
    /// <c>GetIconInfo</c> hands over bitmap COPIES, not borrows. A leak here is unbounded.
    /// </summary>
    [Fact]
    public void Windows_repeated_reads_leak_no_gdi_objects()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!TryExtract(@"C:\Windows\explorer.exe", 32, out var hIcon)) return;

        try
        {
            var self = Process.GetCurrentProcess().Handle;
            for (var i = 0; i < 50; i++) WindowsIconBits.TryRead(hIcon, out _, out _, out _);
            uint before = GetGuiResources(self, GR_GDIOBJECTS);

            for (var i = 0; i < 500; i++)
                Assert.True(WindowsIconBits.TryRead(hIcon, out _, out _, out _));

            uint after = GetGuiResources(self, GR_GDIOBJECTS);
            // Exact equality would be brittle (the runtime owns GDI objects of its own), but 500
            // conversions leaking two bitmaps each would be +1000, so any real leak is unmissable.
            Assert.True(after <= before + 10, $"GDI objects grew {before} -> {after} over 500 reads");
        }
        finally { DestroyIcon(hIcon); }
    }

    [Fact]
    public void Windows_reads_a_shell_image_bitmap_with_straight_alpha()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(TryCreateDib(out var hbm, out var bits), "CreateDIBSection failed");

        try
        {
            // Colour is greater than alpha (straight, not premultiplied) — exactly what
            // IShellItemImageFactory hands the packaged-app icon path.
            var pixels = new byte[]
            {
                200, 100, 50, 128,   0, 0, 0, 0,
                0, 0, 0, 0,          0, 0, 0, 0,
            };
            Marshal.Copy(pixels, 0, bits, pixels.Length);

            Assert.True(WindowsIconBits.TryReadBitmap(hbm, out int w, out int h, out var bgra));
            Assert.Equal(2, w);
            Assert.Equal(2, h);
            Assert.Equal(pixels, bgra); // the caller premultiplies, so this must stay straight
        }
        finally { DeleteObject(hbm); }
    }

    [Fact]
    public void Windows_reads_a_32bpp_bitmap_with_no_alpha_as_opaque()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(TryCreateDib(out var hbm, out _), "CreateDIBSection failed");

        try
        {
            // A DIB section starts zeroed: alpha all zero. Unlike an HICON there is no AND mask to
            // recover, and forcing transparency would render the icon invisible, so it becomes opaque.
            Assert.True(WindowsIconBits.TryReadBitmap(hbm, out _, out _, out var bgra));
            for (int i = 3; i < bgra.Length; i += 4)
                Assert.Equal(255, bgra[i]);
        }
        finally { DeleteObject(hbm); }
    }

    private static bool TryCreateDib(out IntPtr hBitmap, out IntPtr bits)
    {
        hBitmap = IntPtr.Zero;
        bits = IntPtr.Zero;
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = 2,
                biHeight = -2,          // top-down, matching the reader
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,      // BI_RGB
            },
        };
        hBitmap = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out bits, IntPtr.Zero, 0);
        return hBitmap != IntPtr.Zero && bits != IntPtr.Zero;
    }

    private static bool TryExtract(string path, int edge, out IntPtr hIcon)
    {
        hIcon = IntPtr.Zero;
        if (!File.Exists(path)) return false;
        var icons = new IntPtr[1];
        uint got = PrivateExtractIcons(path, 0, edge, edge, icons, null, 1, 0);
        if (got == 0 || got == uint.MaxValue || icons[0] == IntPtr.Zero) return false;
        hIcon = icons[0];
        return true;
    }

    private const uint GR_GDIOBJECTS = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage,
        out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll", EntryPoint = "PrivateExtractIconsW", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(string file, int index, int cx, int cy,
        IntPtr[] phicon, uint[]? piconid, uint nIcons, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
}
